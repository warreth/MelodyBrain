using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed class ListenBrainzHistoryImporter
{
    private static readonly Regex UsernamePattern = new(
        "^[A-Za-z0-9_-]{1,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly HttpClient _http;
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;
    private readonly ListeningHistoryService _history;
    private readonly ILogger<ListenBrainzHistoryImporter> _logger;
    private readonly TimeSpan _requestDelay;

    public ListenBrainzHistoryImporter(
        HttpClient http,
        BrainStore store,
        TrackResolver resolver,
        ListeningHistoryService history,
        ILogger<ListenBrainzHistoryImporter> logger,
        TimeSpan? requestDelay = null)
    {
        _http = http;
        _store = store;
        _resolver = resolver;
        _history = history;
        _logger = logger;
        _requestDelay = requestDelay ?? TimeSpan.FromSeconds(1);
    }

    public async Task<HistoryImportResult> ImportListenBrainzAsync(
        string username,
        int maxListens,
        CancellationToken cancellationToken = default)
    {
        var user = (username ?? string.Empty).Trim();
        if (!UsernamePattern.IsMatch(user))
        {
            return new HistoryImportResult
            {
                Ok = false,
                Message = "ListenBrainz username must be 1 to 64 letters, numbers, underscores or hyphens.",
            };
        }
        var limit = Math.Clamp(maxListens, 1, 5000);
        var imported = 0;
        var matched = 0;
        var skipped = 0;
        long? maxTimestamp = null;
        while (imported + skipped < limit)
        {
            var count = Math.Min(100, limit - imported - skipped);
            var url = $"https://api.listenbrainz.org/1/user/{Uri.EscapeDataString(user)}/listens?count={count}";
            if (maxTimestamp is not null)
            {
                url += $"&max_ts={maxTimestamp.Value}";
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new HistoryImportResult
                {
                    Ok = false,
                    Imported = imported,
                    Matched = matched,
                    Skipped = skipped,
                    Message = response.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? "ListenBrainz user was not found."
                        : $"ListenBrainz returned {(int)response.StatusCode}.",
                };
            }
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("payload", out var payload)
                || !payload.TryGetProperty("listens", out var listens)
                || listens.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            var pageCount = 0;
            long? pageMin = null;
            using (var lease = _store.Acquire())
            {
                var snapshot = lease.Snapshot;
                foreach (var listen in listens.EnumerateArray())
                {
                    pageCount++;
                    if (!TryReadListenBrainzListen(listen, out var play))
                    {
                        skipped++;
                        continue;
                    }
                    pageMin = pageMin is null || play.PlayedAt.ToUnixTimeSeconds() < pageMin
                        ? play.PlayedAt.ToUnixTimeSeconds()
                        : pageMin;
                    if (RecordPlay(snapshot, play, user, null))
                    {
                        imported++;
                        matched++;
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }
            if (pageCount == 0 || pageMin is null)
            {
                break;
            }
            maxTimestamp = pageMin.Value - 1;
            if (pageCount < count)
            {
                break;
            }
            if (_requestDelay > TimeSpan.Zero)
            {
                await Task.Delay(_requestDelay, cancellationToken);
            }
        }
        return new HistoryImportResult
        {
            Ok = true,
            Imported = imported,
            Matched = matched,
            Skipped = skipped,
            Message = imported > 0
                ? $"Imported {imported} listens and matched them to the local model."
                : "No listens were imported.",
        };
    }

    public async Task<HistoryImportResult> ImportFileAsync(
        Stream stream,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        if (text.Length == 0)
        {
            return new HistoryImportResult { Ok = false, Message = "The uploaded file is empty." };
        }
        var plays = new List<ImportedPlay>();
        try
        {
            var trimmed = text.TrimStart();
            if (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith('[')
                || trimmed.StartsWith('{'))
            {
                plays.AddRange(ParseJson(trimmed));
            }
            else
            {
                plays.AddRange(ParseCsv(text));
            }
        }
        catch (JsonException)
        {
            return new HistoryImportResult { Ok = false, Message = "The JSON file could not be parsed." };
        }
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var imported = 0;
        var skipped = 0;
        foreach (var play in plays.Take(10_000))
        {
            if (RecordPlay(snapshot, play, null, "history_upload"))
            {
                imported++;
            }
            else
            {
                skipped++;
            }
        }
        return new HistoryImportResult
        {
            Ok = true,
            Imported = imported,
            Matched = imported,
            Skipped = skipped,
            Message = imported > 0
                ? $"Imported {imported} plays from {fileName}."
                : "No plays in the file matched the local model.",
        };
    }

    private bool RecordPlay(
        BrainSnapshot snapshot,
        ImportedPlay play,
        string? serverUserId,
        string? serverItemId)
    {
        var resolved = _resolver.Resolve(snapshot, new SeedInput
        {
            Mbid = play.RecordingMbid,
            Artist = play.Artist,
            Title = play.Title,
        });
        if (resolved?.Track is null)
        {
            return false;
        }
        var duration = play.DurationSeconds;
        var listened = play.ListenedSeconds
                       ?? (duration is { } value ? (int)Math.Round(value * 0.9) : 0);
        return _history.RecordSyncedPlay(
            serverUserId,
            serverItemId,
            resolved.Track,
            play.Artist,
            play.Title,
            play.PlayedAt,
            duration,
            listened);
    }

    private static bool TryReadListenBrainzListen(
        JsonElement listen,
        out ImportedPlay play)
    {
        play = default!;
        if (!listen.TryGetProperty("listened_at", out var listenedAt)
            || !listenedAt.TryGetInt64(out var seconds)
            || !listen.TryGetProperty("track_metadata", out var metadata)
            || metadata.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        var artist = ReadString(metadata, "artist_name") ?? string.Empty;
        var title = ReadString(metadata, "track_name") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(artist) && string.IsNullOrWhiteSpace(title))
        {
            return false;
        }
        string? mbid = null;
        if (metadata.TryGetProperty("additional_info", out var extra)
            && extra.ValueKind == JsonValueKind.Object)
        {
            mbid = ReadString(extra, "recording_mbid");
        }
        play = new ImportedPlay(
            artist,
            title,
            DateTimeOffset.FromUnixTimeSeconds(seconds),
            mbid,
            null,
            null);
        return true;
    }

    private static IEnumerable<ImportedPlay> ParseJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var items = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray().ToList()
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var nested)
              && nested.ValueKind == JsonValueKind.Array
                ? nested.EnumerateArray().ToList()
                : [root];
        foreach (var item in items)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var playedAt = ReadDate(item, "ts")
                           ?? ReadDate(item, "played_at")
                           ?? ReadDate(item, "endTime");
            if (playedAt is null && item.TryGetProperty("listened_at", out var listened)
                && listened.TryGetInt64(out var seconds))
            {
                playedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
            var artist = ReadString(item, "master_metadata_album_artist_name")
                         ?? ReadString(item, "artist")
                         ?? ReadString(item, "artist_name");
            var title = ReadString(item, "master_metadata_track_name")
                        ?? ReadString(item, "title")
                        ?? ReadString(item, "track_name");
            if (item.TryGetProperty("track_metadata", out var metadata)
                && metadata.ValueKind == JsonValueKind.Object)
            {
                artist ??= ReadString(metadata, "artist_name");
                title ??= ReadString(metadata, "track_name");
            }
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            {
                continue;
            }
            var ms = ReadLong(item, "ms_played") ?? ReadLong(item, "msPlayed");
            yield return new ImportedPlay(
                artist,
                title,
                playedAt ?? DateTimeOffset.UtcNow,
                ReadString(item, "recording_mbid"),
                ms is null ? null : (int?)(ms.Value / 1000),
                ms is null ? null : (int?)(ms.Value / 1000));
        }
    }

    private static IEnumerable<ImportedPlay> ParseCsv(string text)
    {
        using var reader = new StringReader(text);
        var header = reader.ReadLine();
        if (header is null)
        {
            yield break;
        }
        var columns = ParseCsvLine(header);
        var hasHeader = columns.Any(column =>
            column.Equals("artist", StringComparison.OrdinalIgnoreCase)
            || column.Equals("title", StringComparison.OrdinalIgnoreCase)
            || column.Equals("played_at", StringComparison.OrdinalIgnoreCase));
        var artistIndex = hasHeader ? IndexOf(columns, "artist") : 0;
        var titleIndex = hasHeader ? IndexOf(columns, "title") : 1;
        var timeIndex = hasHeader ? IndexOf(columns, "played_at") : 2;
        var msIndex = hasHeader ? IndexOf(columns, "ms_played") : -1;
        var line = hasHeader ? reader.ReadLine() : header;
        while (line is not null)
        {
            var values = ParseCsvLine(line);
            if (values.Count > Math.Max(artistIndex, titleIndex))
            {
                var artist = values[artistIndex].Trim();
                var title = values[titleIndex].Trim();
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
                {
                    var playedAt = timeIndex >= 0 && timeIndex < values.Count
                                   && DateTimeOffset.TryParse(
                                       values[timeIndex],
                                       CultureInfo.InvariantCulture,
                                       DateTimeStyles.AssumeUniversal,
                                       out var parsed)
                        ? parsed
                        : DateTimeOffset.UtcNow;
                    var ms = msIndex >= 0 && msIndex < values.Count
                             && long.TryParse(values[msIndex], out var parsedMs)
                        ? parsedMs
                        : (long?)null;
                    yield return new ImportedPlay(
                        artist,
                        title,
                        playedAt,
                        null,
                        ms is null ? null : (int?)(ms.Value / 1000),
                        ms is null ? null : (int?)(ms.Value / 1000));
                }
            }
            line = reader.ReadLine();
        }
    }

    private static List<string> ParseCsvLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == ',' && !quoted)
            {
                values.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }
        values.Add(current.ToString());
        return values;
    }

    private static int IndexOf(IReadOnlyList<string> columns, string name)
    {
        for (var index = 0; index < columns.Count; index++)
        {
            if (columns[index].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }
        return -1;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var parsed)
            ? parsed
            : null;

    private static DateTimeOffset? ReadDate(JsonElement element, string name)
    {
        var value = ReadString(element, name);
        return DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private sealed record ImportedPlay(
        string Artist,
        string Title,
        DateTimeOffset PlayedAt,
        string? RecordingMbid,
        int? DurationSeconds,
        int? ListenedSeconds);
}
