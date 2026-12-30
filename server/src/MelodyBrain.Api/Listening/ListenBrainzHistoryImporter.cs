using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed record HistoryImportLimits
{
    public int MaxEntries { get; init; } = 5000;
    public long MaxTotalUncompressedBytes { get; init; } = 1024L * 1024 * 1024;
    public long MaxEntryUncompressedBytes { get; init; } = 256L * 1024 * 1024;
    public long MaxInputBytes { get; init; } = 250L * 1024 * 1024;
    public int MaxPlays { get; init; } = 1_000_000;
}

public sealed record HistoryImportProgress(
    int Imported,
    int Matched,
    int Skipped,
    int PagesFetched,
    DateTimeOffset? OldestDate,
    DateTimeOffset? NewestDate,
    string Message,
    int AlreadyImported = 0,
    long? TotalListens = null,
    int? ProgressPercent = null);

public sealed class ListenBrainzHistoryImporter
{
    private const int BatchSize = 500;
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

    public Task<HistoryImportResult> ImportListenBrainzAsync(
        string username,
        int maxListens = 0,
        CancellationToken cancellationToken = default) =>
        ImportListenBrainzAsync(username, maxListens, null, false, null, cancellationToken);

    public static string? NormalizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        if (clean.StartsWith("Token ", StringComparison.OrdinalIgnoreCase))
            clean = clean[6..].Trim();
        return clean.Length > 0 ? clean : null;
    }

    public async Task<ListenBrainzTestResult> TestConnectionAsync(
        string username,
        string? userToken,
        CancellationToken cancellationToken = default)
    {
        var user = (username ?? string.Empty).Trim();
        if (!UsernamePattern.IsMatch(user))
        {
            return new ListenBrainzTestResult
            {
                Ok = false,
                Message = "ListenBrainz username must be 1 to 64 letters, numbers, underscores or hyphens.",
            };
        }

        var token = NormalizeToken(userToken);
        var listenCount = await TryFetchListenCountAsync(user, token, cancellationToken);
        if (listenCount is null)
        {
            return new ListenBrainzTestResult
            {
                Ok = false,
                Username = user,
                Message = "Could not reach ListenBrainz or the user was not found.",
            };
        }

        bool? tokenValid = null;
        if (token is not null)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.listenbrainz.org/1/validate-token");
                req.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
                req.Headers.TryAddWithoutValidation("Authorization", $"Token {token}");
                using var res = await _http.SendAsync(req, cancellationToken);
                if (res.IsSuccessStatusCode)
                {
                    using var stream = await res.Content.ReadAsStreamAsync(cancellationToken);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                    if (doc.RootElement.TryGetProperty("valid", out var validProp))
                    {
                        tokenValid = validProp.ValueKind == JsonValueKind.True;
                    }
                }
                else if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    tokenValid = false;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "ListenBrainz token validation failed for {User}", user);
            }
        }

        if (tokenValid == false)
        {
            return new ListenBrainzTestResult
            {
                Ok = false,
                Username = user,
                ListenCount = listenCount,
                TokenValid = false,
                Message = $"Found user '{user}' ({listenCount:N0} listens), but the user token was rejected.",
            };
        }

        return new ListenBrainzTestResult
        {
            Ok = true,
            Username = user,
            ListenCount = listenCount,
            TokenValid = tokenValid,
            Message = tokenValid == true
                ? $"Connected to '{user}' ({listenCount:N0} listens). Token is valid."
                : $"Found user '{user}' ({listenCount:N0} listens).",
        };
    }

    private async Task<HistoryImportResult?> TryImportViaExportApiAsync(
        string user,
        string normalizedToken,
        long? totalListens,
        Action<HistoryImportProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        long? exportId = null;
        var createdByUs = false;
        var tempZip = Path.Combine(Path.GetTempPath(), $"mb-lb-export-{Guid.NewGuid():N}.zip");
        try
        {
            var reuseCutoff = DateTimeOffset.UtcNow.AddHours(-6);
            using (var listReq = new HttpRequestMessage(HttpMethod.Get, "https://api.listenbrainz.org/1/export/list"))
            {
                listReq.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
                listReq.Headers.TryAddWithoutValidation("Authorization", $"Token {normalizedToken}");
                using var listRes = await _http.SendAsync(listReq, cancellationToken);
                if (listRes.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new HistoryImportResult
                    {
                        Ok = false,
                        Message = "ListenBrainz rejected the user token.",
                    };
                }
                if (!listRes.IsSuccessStatusCode)
                {
                    _logger.LogDebug("ListenBrainz export list returned {Status}; falling back to listens API.", (int)listRes.StatusCode);
                    return null;
                }
                using var listStream = await listRes.Content.ReadAsStreamAsync(cancellationToken);
                using var listDoc = await JsonDocument.ParseAsync(listStream, cancellationToken: cancellationToken);
                if (listDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in listDoc.RootElement.EnumerateArray())
                    {
                        var status = ReadString(item, "status")?.ToLowerInvariant();
                        var created = ReadDate(item, "created");
                        if (status == "completed"
                            && created is { } createdAt && createdAt >= reuseCutoff
                            && item.TryGetProperty("export_id", out var idProp)
                            && idProp.TryGetInt64(out var parsedId))
                        {
                            exportId = parsedId;
                            break;
                        }
                    }
                }
            }

            if (exportId is null)
            {
                onProgress?.Invoke(new HistoryImportProgress(
                    0, 0, 0, 0, null, null,
                    "Requesting full history export archive from ListenBrainz...",
                    0, totalListens, 5));
                using var createReq = new HttpRequestMessage(HttpMethod.Post, "https://api.listenbrainz.org/1/export/")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
                createReq.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
                createReq.Headers.TryAddWithoutValidation("Authorization", $"Token {normalizedToken}");
                using var createRes = await _http.SendAsync(createReq, cancellationToken);
                if (createRes.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new HistoryImportResult
                    {
                        Ok = false,
                        Message = "ListenBrainz rejected the user token.",
                    };
                }
                if (!createRes.IsSuccessStatusCode)
                {
                    _logger.LogDebug("ListenBrainz export create returned {Status}; falling back to listens API.", (int)createRes.StatusCode);
                    return null;
                }
                using var createStream = await createRes.Content.ReadAsStreamAsync(cancellationToken);
                using var createDoc = await JsonDocument.ParseAsync(createStream, cancellationToken: cancellationToken);
                if (!createDoc.RootElement.TryGetProperty("export_id", out var idProp) || !idProp.TryGetInt64(out var createdId))
                {
                    return null;
                }
                exportId = createdId;
                createdByUs = true;
            }

            var pollDeadline = DateTimeOffset.UtcNow.AddMinutes(5);
            var pollDelay = _requestDelay == TimeSpan.Zero ? TimeSpan.FromMilliseconds(10) : TimeSpan.FromSeconds(2);
            var maxPollDelay = _requestDelay == TimeSpan.Zero ? TimeSpan.FromMilliseconds(25) : TimeSpan.FromSeconds(10);
            var completed = false;
            while (DateTimeOffset.UtcNow < pollDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var statusReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.listenbrainz.org/1/export/{exportId.Value}");
                statusReq.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
                statusReq.Headers.TryAddWithoutValidation("Authorization", $"Token {normalizedToken}");
                using var statusRes = await _http.SendAsync(statusReq, cancellationToken);
                if (!statusRes.IsSuccessStatusCode)
                {
                    _logger.LogDebug("ListenBrainz export status returned {Status}; falling back to listens API.", (int)statusRes.StatusCode);
                    return null;
                }
                using var statusStream = await statusRes.Content.ReadAsStreamAsync(cancellationToken);
                using var statusDoc = await JsonDocument.ParseAsync(statusStream, cancellationToken: cancellationToken);
                var status = ReadString(statusDoc.RootElement, "status")?.ToLowerInvariant() ?? string.Empty;
                var detail = ReadString(statusDoc.RootElement, "progress") ?? $"Export status: {status}";
                if (status == "completed")
                {
                    completed = true;
                    break;
                }
                if (status is "failed" or "error" or "expired" or "deleted")
                {
                    _logger.LogDebug("ListenBrainz export {ExportId} ended with status {Status}; falling back to listens API.", exportId.Value, status);
                    return null;
                }
                onProgress?.Invoke(new HistoryImportProgress(
                    0, 0, 0, 0, null, null,
                    $"Waiting for ListenBrainz export archive... {detail}",
                    0, totalListens, 10));
                await Task.Delay(pollDelay, cancellationToken);
                pollDelay = TimeSpan.FromMilliseconds(Math.Min(maxPollDelay.TotalMilliseconds, pollDelay.TotalMilliseconds * 1.5));
            }

            if (!completed)
            {
                _logger.LogDebug("ListenBrainz export {ExportId} timed out waiting; falling back to listens API.", exportId.Value);
                return null;
            }

            onProgress?.Invoke(new HistoryImportProgress(
                0, 0, 0, 0, null, null,
                "Downloading ListenBrainz export archive...",
                0, totalListens, 20));
            using (var dlReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.listenbrainz.org/1/export/{exportId.Value}/download"))
            {
                dlReq.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
                dlReq.Headers.TryAddWithoutValidation("Authorization", $"Token {normalizedToken}");
                using var dlRes = await _http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!dlRes.IsSuccessStatusCode)
                {
                    _logger.LogDebug("ListenBrainz export download returned {Status}; falling back to listens API.", (int)dlRes.StatusCode);
                    return null;
                }
                await using var netStream = await dlRes.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileOut = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var copied = await CopyWithLimitAsync(netStream, fileOut, new HistoryImportLimits().MaxInputBytes, cancellationToken);
                if (copied is null or 0)
                {
                    return null;
                }
            }

            await using var zipIn = new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var importResult = await ImportFileAsync(
                zipIn,
                $"listenbrainz-{user}.zip",
                cancellationToken,
                onProgress: p =>
                {
                    int? pct = p.ProgressPercent;
                    if (pct is null && totalListens is > 0)
                    {
                        var seen = (long)p.Matched + p.Skipped;
                        pct = (int)Math.Clamp(25 + Math.Round(seen * 74.0 / totalListens.Value), 25, 99);
                    }
                    onProgress?.Invoke(p with
                    {
                        TotalListens = totalListens,
                        ProgressPercent = pct,
                        Message = $"Importing export archive: {p.Imported} new, {p.Skipped} unmatched.",
                    });
                },
                serverUserId: user,
                source: "listenbrainz_sync");

            if (!importResult.Ok)
            {
                _logger.LogDebug("ListenBrainz export archive import failed ({Msg}); falling back to listens API.", importResult.Message);
                return null;
            }

            return new HistoryImportResult
            {
                Ok = true,
                Imported = importResult.Imported,
                AlreadyImported = Math.Max(0, importResult.Matched - importResult.Imported),
                Matched = importResult.Matched,
                Skipped = importResult.Skipped,
                PagesFetched = 1,
                TotalListens = totalListens,
                ProgressPercent = 100,
                OldestDate = importResult.OldestDate,
                NewestDate = importResult.NewestDate,
                Message = importResult.Imported > 0
                    ? $"Imported {importResult.Imported} listens from ListenBrainz export archive ({importResult.Skipped} unmatched)."
                    : "ListenBrainz export archive synced: no new listens found.",
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CancelledResult(0, 0, 0, 0, null, null, 0, totalListens, null);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ListenBrainz Export API failed; falling back to listens API.");
            return null;
        }
        finally
        {
            if (createdByUs && exportId is { } idToDelete)
            {
                try
                {
                    using var delReq = new HttpRequestMessage(HttpMethod.Post, $"https://api.listenbrainz.org/1/export/{idToDelete}/delete");
                    delReq.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
                    delReq.Headers.TryAddWithoutValidation("Authorization", $"Token {normalizedToken}");
                    using var _ = await _http.SendAsync(delReq, CancellationToken.None);
                }
                catch
                {
                    // Best-effort cleanup on ListenBrainz servers.
                }
            }
            try
            {
                if (File.Exists(tempZip))
                {
                    File.Delete(tempZip);
                }
            }
            catch (IOException)
            {
                // Best-effort local temp zip cleanup.
            }
        }
    }

    private async Task<long?> TryFetchListenCountAsync(
        string user,
        string? normalizedToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.listenbrainz.org/1/user/{Uri.EscapeDataString(user)}/listen-count");
            req.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
            if (!string.IsNullOrWhiteSpace(normalizedToken))
            {
                req.Headers.TryAddWithoutValidation("Authorization", $"Token {normalizedToken}");
            }
            using var res = await _http.SendAsync(req, cancellationToken);
            if (!res.IsSuccessStatusCode) return null;
            using var stream = await res.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (doc.RootElement.TryGetProperty("payload", out var payload)
                && payload.TryGetProperty("count", out var countProp)
                && countProp.TryGetInt64(out var count))
            {
                return count;
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not fetch ListenBrainz listen count for {User}", user);
            return null;
        }
    }

    public async Task<HistoryImportResult> ImportListenBrainzAsync(
        string username,
        int maxListens,
        string? userToken,
        bool incremental = false,
        Action<HistoryImportProgress>? onProgress = null,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? waitIfPaused = null)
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

        var normalizedToken = NormalizeToken(userToken);
        var totalListens = await TryFetchListenCountAsync(user, normalizedToken, cancellationToken);
        var unbounded = maxListens <= 0;
        var limit = unbounded ? int.MaxValue : maxListens;
        long? watermark = incremental ? _history.GetListenBrainzWatermark(user) : null;
        long? cursor = incremental ? _history.GetListenBrainzCursor(user) : null;

        // Per ListenBrainz API docs, use the Export API for full/initial history imports
        // when a user token is available instead of paginating through /listens.
        if (unbounded && !string.IsNullOrWhiteSpace(normalizedToken) && (!incremental || (watermark is null && cursor is null)))
        {
            var exportAttempt = await TryImportViaExportApiAsync(
                user, normalizedToken, totalListens, onProgress, cancellationToken);
            if (exportAttempt is not null)
            {
                if (exportAttempt.Ok && exportAttempt.NewestDate is { } exportNewest)
                {
                    var ts = exportNewest.ToUnixTimeSeconds();
                    if (watermark is null || ts > watermark.Value)
                    {
                        _history.SaveListenBrainzWatermark(user, ts);
                    }
                    _history.ClearListenBrainzCursor(user);
                }
                return exportAttempt;
            }
        }

        long? maxTimestamp = cursor;
        long? newestSeen = watermark;
        DateTimeOffset? oldestDate = null;
        DateTimeOffset? newestDate = null;
        var imported = 0;
        var alreadyImported = 0;
        var matched = 0;
        var skipped = 0;
        var seenTotal = 0;
        var pagesFetched = 0;
        var consecutive429 = 0;
        const int maxConsecutive429 = 5;

        int? CalcPercent()
        {
            var denom = !unbounded ? (long)limit : (totalListens ?? 0);
            if (denom <= 0) return null;
            return (int)Math.Clamp(Math.Round(seenTotal * 100.0 / denom), 0, 99);
        }

        try
        {
            while (unbounded || imported + alreadyImported + skipped < limit)
            {
                if (waitIfPaused is not null)
                {
                    await waitIfPaused(cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                var count = unbounded ? 1000 : Math.Min(1000, limit - imported - alreadyImported - skipped);
                var url = $"https://api.listenbrainz.org/1/user/{Uri.EscapeDataString(user)}/listens?count={count}";
                if (maxTimestamp is not null)
                {
                    url += $"&max_ts={maxTimestamp.Value}";
                }

                HttpResponseMessage response;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.TryAddWithoutValidation("User-Agent", "MelodyBrain/1.0 (local discovery)");
                    if (!string.IsNullOrWhiteSpace(normalizedToken))
                    {
                        request.Headers.TryAddWithoutValidation("Authorization", $"Token {normalizedToken}");
                    }
                    response = await _http.SendAsync(request, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return CancelledResult(imported, matched, skipped, pagesFetched, oldestDate, newestDate, alreadyImported, totalListens, CalcPercent());
                }

                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        consecutive429++;
                        if (consecutive429 > maxConsecutive429)
                        {
                            return new HistoryImportResult
                            {
                                Ok = false,
                                Imported = imported,
                                Matched = matched,
                                Skipped = skipped,
                                PagesFetched = pagesFetched,
                                OldestDate = oldestDate,
                                NewestDate = newestDate,
                                Message = "ListenBrainz rate limit persisted after multiple retries.",
                            };
                        }
                        var baseDelay = ReadRateLimitReset(response) ?? TimeSpan.FromSeconds(5);
                        var backoffDelay = TimeSpan.FromMilliseconds(baseDelay.TotalMilliseconds * Math.Pow(2, consecutive429 - 1));
                        if (backoffDelay > TimeSpan.FromSeconds(60))
                        {
                            backoffDelay = TimeSpan.FromSeconds(60);
                        }
                        if (_requestDelay == TimeSpan.Zero && backoffDelay > TimeSpan.FromMilliseconds(50))
                        {
                            backoffDelay = TimeSpan.FromMilliseconds(50);
                        }
                        await Task.Delay(backoffDelay, cancellationToken);
                        continue;
                    }

                    consecutive429 = 0;

                    if (!response.IsSuccessStatusCode)
                    {
                        return new HistoryImportResult
                        {
                            Ok = false,
                            Imported = imported,
                            Matched = matched,
                            Skipped = skipped,
                            PagesFetched = pagesFetched,
                            OldestDate = oldestDate,
                            NewestDate = newestDate,
                            Message = response.StatusCode switch
                            {
                                HttpStatusCode.NotFound => "ListenBrainz user was not found.",
                                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "ListenBrainz rejected the user token.",
                                _ => $"ListenBrainz returned {(int)response.StatusCode}.",
                            },
                        };
                    }

                    pagesFetched++;
                    using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                    if (!document.RootElement.TryGetProperty("payload", out var payload)
                        || !payload.TryGetProperty("listens", out var listens)
                        || listens.ValueKind != JsonValueKind.Array)
                    {
                        break;
                    }

                    var pageCount = 0;
                    long? pageMin = null;
                    var batch = new List<ImportedPlay>(100);
                    foreach (var listen in listens.EnumerateArray())
                    {
                        pageCount++;
                        if (!TryReadListenBrainzListen(listen, out var play))
                        {
                            skipped++;
                            continue;
                        }
                        var ts = play.PlayedAt.ToUnixTimeSeconds();
                        pageMin = pageMin is null || ts < pageMin ? ts : pageMin;
                        if (watermark is { } wm && ts <= wm)
                        {
                            alreadyImported++;
                            continue;
                        }
                        if (newestSeen is null || ts > newestSeen.Value)
                        {
                            newestSeen = ts;
                        }
                        if (oldestDate is null || play.PlayedAt < oldestDate.Value)
                        {
                            oldestDate = play.PlayedAt;
                        }
                        if (newestDate is null || play.PlayedAt > newestDate.Value)
                        {
                            newestDate = play.PlayedAt;
                        }
                        batch.Add(play);
                    }

                    seenTotal += pageCount;
                    if (batch.Count > 0)
                    {
                        var (batchImported, batchMatched, batchDuplicates, batchUnmatched) = FlushBatch(batch, user, "listenbrainz_sync");
                        imported += batchImported;
                        matched += batchMatched;
                        alreadyImported += batchDuplicates;
                        skipped += batchUnmatched;
                    }
                    if (pageMin is > 0 && incremental)
                    {
                        // Save backward-walk cursor so crash/cancel resumes older pages instead of
                        // skipping them by committing watermark prematurely on page 1.
                        _history.SaveListenBrainzCursor(user, pageMin.Value);
                    }

                    onProgress?.Invoke(new HistoryImportProgress(
                        imported,
                        matched,
                        skipped,
                        pagesFetched,
                        oldestDate,
                        newestDate,
                        $"Page {pagesFetched}: {imported} new, {alreadyImported} already synced, {skipped} unmatched.",
                        alreadyImported,
                        totalListens,
                        CalcPercent()));

                    if (pageCount == 0 || pageMin is null)
                    {
                        break;
                    }
                    if (watermark is { } wmLimit && pageMin.Value <= wmLimit)
                    {
                        break;
                    }
                    if (maxTimestamp is not null && pageMin.Value >= maxTimestamp.Value)
                    {
                        break;
                    }
                    maxTimestamp = pageMin.Value;
                    if (pageCount < Math.Min(count, 100))
                    {
                        break;
                    }

                    var delay = ComputeNextPageDelay(response);
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cancellationToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CancelledResult(imported, matched, skipped, pagesFetched, oldestDate, newestDate, alreadyImported, totalListens, CalcPercent());
        }

        if (newestSeen is > 0 && (watermark is null || newestSeen.Value > watermark.Value))
        {
            _history.SaveListenBrainzWatermark(user, newestSeen.Value);
        }
        if (incremental)
        {
            _history.ClearListenBrainzCursor(user);
        }

        return new HistoryImportResult
        {
            Ok = true,
            Imported = imported,
            AlreadyImported = alreadyImported,
            Matched = matched,
            Skipped = skipped,
            PagesFetched = pagesFetched,
            TotalListens = totalListens,
            ProgressPercent = 100,
            OldestDate = oldestDate,
            NewestDate = newestDate,
            Message = imported > 0
                ? $"Imported {imported} listens ({alreadyImported} already synced, {skipped} unmatched) across {pagesFetched} {(pagesFetched == 1 ? "page" : "pages")}."
                : $"No new listens were imported ({alreadyImported} already synced).",
        };
    }

    public async Task<HistoryImportResult> ImportFileAsync(
        Stream stream,
        string fileName,
        CancellationToken cancellationToken = default,
        HistoryImportLimits? limits = null,
        Action<HistoryImportProgress>? onProgress = null,
        string? serverUserId = null,
        string source = "history_upload",
        Func<CancellationToken, Task>? waitIfPaused = null)
    {
        limits ??= new HistoryImportLimits();
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "history";
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"mb-import-{Guid.NewGuid():N}.tmp");
        try
        {
            long inputBytes;
            await using (var fs = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var copied = await CopyWithLimitAsync(stream, fs, limits.MaxInputBytes, cancellationToken);
                if (copied is null)
                {
                    return new HistoryImportResult
                    {
                        Ok = false,
                        Message = $"The upload is larger than {FormatMegabytes(limits.MaxInputBytes)}.",
                    };
                }
                inputBytes = copied.Value;
            }

            if (inputBytes == 0)
            {
                return new HistoryImportResult { Ok = false, Message = "The uploaded file is empty." };
            }

            await using var fileStream = new FileStream(
                tempFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);

            if (safeName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || IsZip(fileStream))
            {
                fileStream.Position = 0;
                try
                {
                    return await ImportZipStreamAsync(fileStream, safeName, limits, onProgress, serverUserId, source, waitIfPaused, cancellationToken);
                }
                catch (InvalidDataException)
                {
                    return new HistoryImportResult
                    {
                        Ok = false,
                        Message = "The zip file could not be read.",
                    };
                }
            }

            var accumulator = new StreamingImportState(limits.MaxPlays, serverUserId, source, inputBytes, () => fileStream.Position);
            var bounded = new BoundedReadStream(fileStream, limits.MaxEntryUncompressedBytes, limits.MaxTotalUncompressedBytes);
            await ParseSingleStreamAsync(bounded, safeName, accumulator, onProgress, waitIfPaused, cancellationToken);
            FlushRemaining(accumulator, onProgress);

            return new HistoryImportResult
            {
                Ok = true,
                Imported = accumulator.Imported,
                Matched = accumulator.Matched,
                Skipped = accumulator.Skipped,
                ProgressPercent = 100,
                OldestDate = accumulator.OldestDate,
                NewestDate = accumulator.NewestDate,
                Message = accumulator.Imported > 0
                    ? $"Imported {accumulator.Imported} {(accumulator.Imported == 1 ? "play" : "plays")} from {safeName}."
                    : "No plays in the file matched the local model.",
            };
        }
        catch (ImportLimitException exception)
        {
            return new HistoryImportResult { Ok = false, Message = exception.Message };
        }
        catch (JsonException)
        {
            return new HistoryImportResult { Ok = false, Message = "The JSON file could not be parsed." };
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp import buffer.
            }
        }
    }

    private async Task<HistoryImportResult> ImportZipStreamAsync(
        Stream zipStream,
        string fileName,
        HistoryImportLimits limits,
        Action<HistoryImportProgress>? onProgress,
        string? serverUserId,
        string source,
        Func<CancellationToken, Task>? waitIfPaused,
        CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > limits.MaxEntries)
        {
            return new HistoryImportResult
            {
                Ok = false,
                Message = $"The zip has more than {limits.MaxEntries} entries.",
            };
        }

        var textFiles = 0;
        long declaredBytes = 0;
        long expandedBytesTotal = 0;
        var hasListensFolder = archive.Entries.Any(e =>
            !string.IsNullOrEmpty(e.Name)
            && IsSafeEntryName(e.FullName)
            && IsHistoryFile(e.Name)
            && e.FullName.Replace('\\', '/').Contains("/listens/", StringComparison.OrdinalIgnoreCase));
        var validEntries = archive.Entries.Where(e =>
            !string.IsNullOrEmpty(e.Name)
            && IsSafeEntryName(e.FullName)
            && IsHistoryFile(e.Name)
            && (!hasListensFolder || e.FullName.Replace('\\', '/').Contains("/listens/", StringComparison.OrdinalIgnoreCase))).ToList();
        var totalEntryBytes = validEntries.Sum(e => Math.Max(0L, e.Length));
        var processedEntryBytes = 0L;
        var state = new StreamingImportState(limits.MaxPlays, serverUserId, source, totalEntryBytes, () => processedEntryBytes);

        foreach (var entry in validEntries)
        {
            if (waitIfPaused is not null)
            {
                await waitIfPaused(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Length > limits.MaxEntryUncompressedBytes)
            {
                return new HistoryImportResult
                {
                    Ok = false,
                    Message = $"{entry.FullName} is larger than {FormatMegabytes(limits.MaxEntryUncompressedBytes)}.",
                };
            }
            declaredBytes += entry.Length;
            if (declaredBytes > limits.MaxTotalUncompressedBytes)
            {
                return new HistoryImportResult
                {
                    Ok = false,
                    Message = $"The zip expands beyond the {FormatMegabytes(limits.MaxTotalUncompressedBytes)} safety limit.",
                };
            }

            textFiles++;
            var remainingGlobal = Math.Max(0L, limits.MaxTotalUncompressedBytes - expandedBytesTotal);
            using var entryStream = entry.Open();
            using var bounded = new BoundedReadStream(
                entryStream,
                limits.MaxEntryUncompressedBytes,
                remainingGlobal,
                entry.FullName);

            try
            {
                var baseBytes = expandedBytesTotal;
                state.ReadPosition = () => baseBytes + bounded.BytesRead;
                await ParseSingleStreamAsync(bounded, entry.Name, state, onProgress, waitIfPaused, cancellationToken);
                expandedBytesTotal += bounded.BytesRead;
                processedEntryBytes = expandedBytesTotal;
            }
            catch (JsonException)
            {
                return new HistoryImportResult
                {
                    Ok = false,
                    Message = $"{entry.FullName} could not be parsed as JSON.",
                };
            }

            FlushIfNeeded(state, force: true, onProgress);
            if (state.TotalSeen >= limits.MaxPlays)
            {
                break;
            }
        }

        if (textFiles == 0)
        {
            return new HistoryImportResult
            {
                Ok = false,
                Message = "The zip has no .json or .csv files to import.",
            };
        }

        FlushRemaining(state, onProgress);
        var sourceLabel = textFiles == 1 ? fileName : $"{textFiles} files in {fileName}";
        return new HistoryImportResult
        {
            Ok = true,
            Imported = state.Imported,
            Matched = state.Matched,
            Skipped = state.Skipped,
            OldestDate = state.OldestDate,
            NewestDate = state.NewestDate,
            Message = state.Imported > 0
                ? $"Imported {state.Imported} {(state.Imported == 1 ? "play" : "plays")} from {sourceLabel}."
                : "No plays in the file matched the local model.",
        };
    }

    private async Task ParseSingleStreamAsync(
        Stream stream,
        string entryName,
        StreamingImportState state,
        Action<HistoryImportProgress>? onProgress,
        Func<CancellationToken, Task>? waitIfPaused,
        CancellationToken cancellationToken)
    {
        if (entryName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            || entryName.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase))
        {
            await ParseJsonLinesAsync(stream, state, onProgress, waitIfPaused, cancellationToken);
            return;
        }
        if (entryName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            await ParseCsvStreamAsync(stream, state, onProgress, waitIfPaused, cancellationToken);
            return;
        }
        await ParseJsonStreamAsync(stream, state, onProgress, waitIfPaused, cancellationToken);
    }

    private async Task ParseJsonLinesAsync(
        Stream stream,
        StreamingImportState state,
        Action<HistoryImportProgress>? onProgress,
        Func<CancellationToken, Task>? waitIfPaused,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);
        while (state.TotalSeen < state.MaxPlays)
        {
            if (waitIfPaused is not null)
            {
                await waitIfPaused(cancellationToken);
            }
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            using var doc = JsonDocument.Parse(trimmed);
            AddPlaysFromElement(doc.RootElement, state);
            FlushIfNeeded(state, force: false, onProgress);
        }
    }

    private async Task ParseJsonStreamAsync(
        Stream stream,
        StreamingImportState state,
        Action<HistoryImportProgress>? onProgress,
        Func<CancellationToken, Task>? waitIfPaused,
        CancellationToken cancellationToken)
    {
        // Peek the first non-whitespace byte without buffering the entire file in memory.
        var firstByte = await ReadFirstNonWhitespaceByteAsync(stream, cancellationToken);
        if (firstByte is null)
        {
            return;
        }

        await using var prepend = new PrependStream(firstByte.Value, stream);
        if (firstByte.Value == (byte)'[')
        {
            await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(
                               prepend, cancellationToken: cancellationToken))
            {
                if (waitIfPaused is not null)
                {
                    await waitIfPaused(cancellationToken);
                }
                if (state.TotalSeen >= state.MaxPlays)
                {
                    break;
                }
                AddPlaysFromElement(element, state);
                FlushIfNeeded(state, force: false, onProgress);
            }
            return;
        }

        // Starts with '{': read first line to check if JSONL line or multi-line JSON document.
        using var reader = new StreamReader(prepend, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);
        var restOfFirstLine = await reader.ReadLineAsync(cancellationToken) ?? string.Empty;
        var firstLine = restOfFirstLine.Trim();
        try
        {
            using var firstDoc = JsonDocument.Parse(firstLine);
            AddPlaysFromElement(firstDoc.RootElement, state);
            FlushIfNeeded(state, force: false, onProgress);
            while (state.TotalSeen < state.MaxPlays)
            {
                if (waitIfPaused is not null)
                {
                    await waitIfPaused(cancellationToken);
                }
                var nextLine = await reader.ReadLineAsync(cancellationToken);
                if (nextLine is null)
                {
                    break;
                }
                var trimmed = nextLine.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }
                using var doc = JsonDocument.Parse(trimmed);
                AddPlaysFromElement(doc.RootElement, state);
                FlushIfNeeded(state, force: false, onProgress);
            }
        }
        catch (JsonException)
        {
            var builder = new StringBuilder(restOfFirstLine);
            builder.AppendLine();
            builder.Append(await reader.ReadToEndAsync(cancellationToken));
            using var doc = JsonDocument.Parse(builder.ToString());
            AddPlaysFromElement(doc.RootElement, state);
        }
    }

    private static async Task<byte?> ReadFirstNonWhitespaceByteAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var single = new byte[1];
        var position = 0;
        byte b0 = 0;
        byte b1 = 0;
        while (true)
        {
            var read = await stream.ReadAsync(single.AsMemory(0, 1), cancellationToken);
            if (read == 0)
            {
                return position == 1 ? b0 : position == 2 ? b0 : null;
            }
            var value = single[0];
            if (position == 0 && value == 0xEF)
            {
                b0 = value;
                position = 1;
                continue;
            }
            if (position == 1)
            {
                if (value == 0xBB)
                {
                    b1 = value;
                    position = 2;
                    continue;
                }
                if (!IsAsciiWhitespace(b0))
                {
                    return b0;
                }
                position = 3;
            }
            else if (position == 2)
            {
                if (value == 0xBF)
                {
                    position = 3;
                    continue;
                }
                return b0;
            }

            if (!IsAsciiWhitespace(value))
            {
                return value;
            }
            position = 3;
        }
    }

    private static bool IsAsciiWhitespace(byte value) =>
        value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private sealed class PrependStream : Stream
    {
        private readonly byte _firstByte;
        private readonly Stream _inner;
        private bool _hasByte = true;

        public PrependStream(byte firstByte, Stream inner)
        {
            _firstByte = firstByte;
            _inner = inner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
            {
                return 0;
            }
            if (_hasByte)
            {
                buffer[offset] = _firstByte;
                _hasByte = false;
                return 1;
            }
            return _inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }
            if (_hasByte)
            {
                buffer.Span[0] = _firstByte;
                _hasByte = false;
                return ValueTask.FromResult(1);
            }
            return _inner.ReadAsync(buffer, cancellationToken);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task ParseCsvStreamAsync(
        Stream stream,
        StreamingImportState state,
        Action<HistoryImportProgress>? onProgress,
        Func<CancellationToken, Task>? waitIfPaused,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);
        var header = await reader.ReadLineAsync(cancellationToken);
        if (header is null)
        {
            return;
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

        var line = hasHeader ? await reader.ReadLineAsync(cancellationToken) : header;
        while (line is not null && state.TotalSeen < state.MaxPlays)
        {
            if (waitIfPaused is not null)
            {
                await waitIfPaused(cancellationToken);
            }
            var values = ParseCsvLine(line);
            if (values.Count > Math.Max(artistIndex, titleIndex) && artistIndex >= 0 && titleIndex >= 0)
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
                             && long.TryParse(values[msIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMs)
                        ? parsedMs
                        : (long?)null;
                    state.Buffer.Add(new ImportedPlay(
                        artist,
                        title,
                        playedAt,
                        null,
                        ms is null ? null : (int?)(ms.Value / 1000),
                        ms is null ? null : (int?)(ms.Value / 1000)));
                    state.TotalSeen++;
                    FlushIfNeeded(state, force: false, onProgress);
                }
            }
            line = await reader.ReadLineAsync(cancellationToken);
        }
    }

    private void AddPlaysFromElement(JsonElement root, StreamingImportState state)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                if (state.TotalSeen >= state.MaxPlays)
                {
                    break;
                }
                if (TryReadJsonPlay(item, out var play))
                {
                    state.Buffer.Add(play);
                    state.TotalSeen++;
                }
            }
            return;
        }
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (state.TotalSeen >= state.MaxPlays)
                    {
                        break;
                    }
                    if (TryReadJsonPlay(item, out var play))
                    {
                        state.Buffer.Add(play);
                        state.TotalSeen++;
                    }
                }
                return;
            }
            if (TryReadJsonPlay(root, out var single))
            {
                state.Buffer.Add(single);
                state.TotalSeen++;
            }
        }
    }

    private static bool TryReadJsonPlay(JsonElement item, out ImportedPlay play)
    {
        play = default!;
        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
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
        string? mbid = ReadString(item, "recording_mbid");
        if (item.TryGetProperty("track_metadata", out var metadata)
            && metadata.ValueKind == JsonValueKind.Object)
        {
            artist ??= ReadString(metadata, "artist_name");
            title ??= ReadString(metadata, "track_name");
            if (mbid is null && metadata.TryGetProperty("additional_info", out var extra)
                && extra.ValueKind == JsonValueKind.Object)
            {
                mbid = ReadString(extra, "recording_mbid");
            }
        }
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
        {
            return false;
        }
        var ms = ReadLong(item, "ms_played") ?? ReadLong(item, "msPlayed");
        play = new ImportedPlay(
            artist,
            title,
            playedAt ?? DateTimeOffset.UtcNow,
            mbid,
            ms is null ? null : (int?)(ms.Value / 1000),
            ms is null ? null : (int?)(ms.Value / 1000));
        return true;
    }

    private void FlushIfNeeded(StreamingImportState state, bool force, Action<HistoryImportProgress>? onProgress)
    {
        if (!force && state.Buffer.Count < BatchSize)
        {
            return;
        }
        if (state.Buffer.Count == 0)
        {
            return;
        }
        var (imported, matched, duplicates, unmatched) = FlushBatch(state.Buffer, state.ServerUserId, state.Source);
        foreach (var play in state.Buffer)
        {
            if (state.OldestDate is null || play.PlayedAt < state.OldestDate.Value)
            {
                state.OldestDate = play.PlayedAt;
            }
            if (state.NewestDate is null || play.PlayedAt > state.NewestDate.Value)
            {
                state.NewestDate = play.PlayedAt;
            }
        }
        state.Imported += imported;
        state.Matched += matched;
        state.AlreadyImported += duplicates;
        state.Skipped += unmatched;
        state.Buffer.Clear();
        int? pct = null;
        if (state.TotalBytes > 0 && state.ReadPosition is not null)
        {
            pct = (int)Math.Clamp(Math.Round(state.ReadPosition() * 98.0 / state.TotalBytes), 1, 99);
        }
        onProgress?.Invoke(new HistoryImportProgress(
            state.Imported,
            state.Matched,
            state.Skipped,
            0,
            state.OldestDate,
            state.NewestDate,
            $"Imported {state.Imported} plays ({state.AlreadyImported} already synced, {state.Skipped} unmatched).",
            state.AlreadyImported,
            null,
            pct));
    }

    private void FlushRemaining(StreamingImportState state, Action<HistoryImportProgress>? onProgress) =>
        FlushIfNeeded(state, force: true, onProgress);

    private (int Imported, int Matched, int Duplicates, int Unmatched) FlushBatch(
        IReadOnlyList<ImportedPlay> plays,
        string? serverUserId,
        string source)
    {
        var resolvedBatch = new List<(TrackRecord Track, string Artist, string Title, DateTimeOffset PlayedAt, int? DurationSeconds, int ListenedSeconds, string? UserId, string? ItemId, string Source)>(plays.Count);
        var unmatched = 0;
        var cache = new Dictionary<string, TrackRecord?>(StringComparer.Ordinal);
        using (var lease = _store.Acquire())
        {
            var snapshot = lease.Snapshot;
            using var readScope = snapshot.BeginReadScope();
            foreach (var play in plays)
            {
                var cacheKey = string.Concat(
                    play.RecordingMbid?.Trim().ToLowerInvariant() ?? string.Empty,
                    "|",
                    TextNormalizer.Normalize(play.Artist),
                    "|",
                    TextNormalizer.Normalize(play.Title));
                if (!cache.TryGetValue(cacheKey, out var track))
                {
                    var resolved = _resolver.Resolve(snapshot, new SeedInput
                    {
                        Mbid = play.RecordingMbid,
                        Artist = play.Artist,
                        Title = play.Title,
                    }, allowArtistFallback: false);
                    track = resolved?.Track;
                    cache[cacheKey] = track;
                }
                if (track is null)
                {
                    unmatched++;
                    continue;
                }
                var duration = play.DurationSeconds;
                var listened = play.ListenedSeconds
                               ?? (duration is { } value ? (int)Math.Round(value * 0.9) : 0);
                resolvedBatch.Add((
                    track,
                    play.Artist,
                    play.Title,
                    play.PlayedAt,
                    duration,
                    listened,
                    serverUserId,
                    source == "history_upload" ? "history_upload" : null,
                    source));
            }
        }
        var inserted = _history.RecordSyncedPlaysBatch(resolvedBatch);
        var duplicates = Math.Max(0, resolvedBatch.Count - inserted);
        return (inserted, resolvedBatch.Count, duplicates, unmatched);
    }

    private TimeSpan ComputeNextPageDelay(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remValues)
            && int.TryParse(remValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remaining)
            && remaining <= 1)
        {
            var reset = ReadRateLimitReset(response);
            if (reset is not null && reset.Value > TimeSpan.Zero)
            {
                return _requestDelay == TimeSpan.Zero && reset.Value > TimeSpan.FromMilliseconds(50)
                    ? TimeSpan.FromMilliseconds(50)
                    : reset.Value;
            }
        }
        return _requestDelay;
    }

    private static TimeSpan? ReadRateLimitReset(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-RateLimit-Reset-In", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0)
        {
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60));
        }
        return null;
    }

    private static HistoryImportResult CancelledResult(
        int imported,
        int matched,
        int skipped,
        int pagesFetched,
        DateTimeOffset? oldest,
        DateTimeOffset? newest,
        int alreadyImported = 0,
        long? totalListens = null,
        int? progressPercent = null) => new()
    {
        Ok = false,
        Cancelled = true,
        Imported = imported,
        AlreadyImported = alreadyImported,
        Matched = matched,
        Skipped = skipped,
        PagesFetched = pagesFetched,
        TotalListens = totalListens,
        ProgressPercent = progressPercent,
        OldestDate = oldest,
        NewestDate = newest,
        Message = $"Import cancelled after {imported} imported plays.",
    };

    private static async Task<long?> CopyWithLimitAsync(
        Stream source,
        Stream destination,
        long limit,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return total;
            }
            total += read;
            if (total > limit)
            {
                return null;
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static bool IsZip(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < 4)
        {
            return false;
        }
        var position = stream.Position;
        Span<byte> header = stackalloc byte[4];
        var read = stream.Read(header);
        stream.Position = position;
        return read == 4
               && header[0] == 0x50
               && header[1] == 0x4B
               && header[2] is 0x03 or 0x05 or 0x07
               && header[3] is 0x04 or 0x06 or 0x08;
    }

    private static bool IsHistoryFile(string name) =>
        name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeEntryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        var normalized = name.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            return false;
        }
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0
               && parts.All(part => part is not "." and not "..");
    }

    private static string FormatMegabytes(long bytes) =>
        $"{Math.Max(1, bytes / (1024 * 1024))} MB";

    private static bool TryReadListenBrainzListen(JsonElement listen, out ImportedPlay play)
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

    private sealed class StreamingImportState
    {
        public StreamingImportState(int maxPlays, string? serverUserId = null, string source = "history_upload", long totalBytes = 0, Func<long>? readPosition = null)
        {
            MaxPlays = maxPlays;
            ServerUserId = serverUserId;
            Source = source;
            TotalBytes = totalBytes;
            ReadPosition = readPosition;
        }
        public int MaxPlays { get; }
        public string? ServerUserId { get; }
        public string Source { get; }
        public long TotalBytes { get; }
        public Func<long>? ReadPosition { get; set; }
        public List<ImportedPlay> Buffer { get; } = new(BatchSize);
        public int TotalSeen { get; set; }
        public int Imported { get; set; }
        public int AlreadyImported { get; set; }
        public int Matched { get; set; }
        public int Skipped { get; set; }
        public DateTimeOffset? OldestDate { get; set; }
        public DateTimeOffset? NewestDate { get; set; }
    }

    private sealed class ImportLimitException : Exception
    {
        public ImportLimitException(string message) : base(message) { }
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _entryLimit;
        private readonly long _totalRemainingLimit;
        private readonly string? _entryName;

        public BoundedReadStream(Stream inner, long entryLimit, long totalRemainingLimit, string? entryName = null)
        {
            _inner = inner;
            _entryLimit = entryLimit;
            _totalRemainingLimit = totalRemainingLimit;
            _entryName = entryName;
        }

        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            Enforce(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken);
            Enforce(read);
            return read;
        }

        private void Enforce(int read)
        {
            if (read <= 0)
            {
                return;
            }
            BytesRead += read;
            if (BytesRead > _entryLimit)
            {
                var label = string.IsNullOrWhiteSpace(_entryName) ? "The file" : _entryName;
                throw new ImportLimitException($"{label} is larger than {FormatMegabytes(_entryLimit)}.");
            }
            if (BytesRead > _totalRemainingLimit)
            {
                throw new ImportLimitException("The zip expands beyond the safety limit.");
            }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed record ImportedPlay(
        string Artist,
        string Title,
        DateTimeOffset PlayedAt,
        string? RecordingMbid,
        int? DurationSeconds,
        int? ListenedSeconds);
}
