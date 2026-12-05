using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MelodyBrain.Api.Listening;

namespace MelodyBrain.Api.Connectors;

public sealed class OpenSubsonicConnector : IMusicServer, ILiveSessionSource
{
    private readonly HttpClient _http;
    private readonly ServerConnection _connection;

    public OpenSubsonicConnector(HttpClient http, ServerConnection connection)
    {
        _http = http;
        _connection = connection;
    }

    public string Provider => "navidrome";

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var document = await GetAsync("ping", timeout.Token);
            var version = document.RootElement
                .GetProperty("subsonic-response")
                .TryGetProperty("version", out var value)
                ? value.GetString()
                : null;
            return new ConnectionTestResult(true, Provider, "OpenSubsonic reached.", version);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, Provider, "OpenSubsonic did not respond within 10 seconds.");
        }
        catch (HttpRequestException exception)
        {
            return new ConnectionTestResult(false, Provider, exception.Message);
        }
        catch (JsonException)
        {
            return new ConnectionTestResult(false, Provider, "OpenSubsonic returned an invalid response.");
        }
        catch (KeyNotFoundException)
        {
            return new ConnectionTestResult(false, Provider, "OpenSubsonic returned an unexpected response.");
        }
    }

    public async Task<IReadOnlyList<MusicTrack>> GetLibraryAsync(CancellationToken cancellationToken = default)
    {
        var tracks = new List<MusicTrack>();
        const int pageSize = 500;
        var offset = 0;
        while (true)
        {
            using var document = await GetAsync(
                "getAlbumList2",
                cancellationToken,
                ("type", "alphabeticalByName"),
                ("size", pageSize.ToString(CultureInfo.InvariantCulture)),
                ("offset", offset.ToString(CultureInfo.InvariantCulture)));
            var albums = ReadArray(document.RootElement, "subsonic-response", "albumList2", "album");
            if (albums.Count == 0)
            {
                break;
            }
            foreach (var album in albums)
            {
                var albumId = ReadString(album, "id");
                if (string.IsNullOrWhiteSpace(albumId))
                {
                    continue;
                }
                using var albumDocument = await GetAsync(
                    "getAlbum", cancellationToken, ("id", albumId));
                var response = albumDocument.RootElement.GetProperty("subsonic-response");
                var songs = ReadArray(response, "album", "song");
                tracks.AddRange(songs.Select(MapSong));
            }
            if (albums.Count < pageSize)
            {
                break;
            }
            offset += pageSize;
        }
        return tracks;
    }

    public async Task<IReadOnlyList<MusicTrack>> GetFavoriteTracksAsync(
        CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync("getStarred2", cancellationToken);
        var songs = ReadArray(
            document.RootElement, "subsonic-response", "starred2", "song");
        return songs.Select(MapSong).ToList();
    }

    public async Task<IReadOnlyList<RecentPlay>> GetRecentPlaysAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync(
            "getAlbumList2",
            cancellationToken,
            ("type", "recent"),
            ("size", Math.Clamp(limit, 1, 200).ToString(CultureInfo.InvariantCulture)));
        var albums = ReadArray(document.RootElement, "subsonic-response", "albumList2", "album");
        var plays = new List<RecentPlay>();
        foreach (var album in albums.Take(Math.Clamp(limit, 1, 200)))
        {
            var albumId = ReadString(album, "id");
            if (string.IsNullOrWhiteSpace(albumId))
            {
                continue;
            }
            using var albumDocument = await GetAsync("getAlbum", cancellationToken, ("id", albumId));
            var songs = ReadArray(albumDocument.RootElement, "subsonic-response", "album", "song");
            plays.AddRange(songs.Select(song => new RecentPlay(MapSong(song), null)));
        }
        return plays.Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    public async Task<IReadOnlyList<LiveSessionSnapshot>> GetLiveSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync("getNowPlaying", cancellationToken);
        var entries = ReadArray(
            document.RootElement, "subsonic-response", "nowPlaying", "entry");
        var sessions = new List<LiveSessionSnapshot>();
        foreach (var entry in entries)
        {
            var track = MapSong(entry);
            var position = entry.TryGetProperty("position", out var value)
                           && value.TryGetInt64(out var parsed)
                ? parsed / 1000.0
                : 0;
            var duration = track.DurationMs is { } ms ? ms / 1000.0 : (double?)null;
            sessions.Add(new LiveSessionSnapshot
            {
                SessionId = ReadString(entry, "playerId")
                            ?? ReadString(entry, "playerName")
                            ?? track.ServerId,
                DeviceName = ReadString(entry, "playerName"),
                Client = ReadString(entry, "playerName"),
                UserId = ReadString(entry, "username"),
                SupportsMediaControl = false,
                IsPaused = false,
                NowPlaying = track,
                PositionSeconds = position,
                DurationSeconds = duration,
                ObservedAt = DateTimeOffset.UtcNow,
            });
        }
        return sessions;
    }

    public async Task<IReadOnlyList<MusicPlaylist>> GetPlaylistsAsync(CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync("getPlaylists", cancellationToken);
        var playlists = ReadObjectOrArray(
            document.RootElement.GetProperty("subsonic-response"),
            "playlists",
            "playlist");
        return playlists.Select(item => new MusicPlaylist(
            ReadString(item, "id") ?? string.Empty,
            ReadString(item, "name") ?? "Playlist",
            item.TryGetProperty("songCount", out var count) && count.TryGetInt32(out var songCount) ? songCount : 0,
            Provider)).ToList();
    }

    public async Task<PlaylistDetail> GetPlaylistAsync(
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        using var document = await GetAsync("getPlaylist", cancellationToken, ("id", playlistId));
        var response = document.RootElement.GetProperty("subsonic-response");
        var playlistElement = response.GetProperty("playlist");
        var playlist = new MusicPlaylist(
            playlistId,
            ReadString(playlistElement, "name") ?? playlistId,
            playlistElement.TryGetProperty("songCount", out var count) && count.TryGetInt32(out var songCount)
                ? songCount
                : 0,
            Provider);
        var tracks = ReadArrayOrObject(playlistElement, "entry").Select(MapSong).ToList();
        return new PlaylistDetail(playlist, tracks);
    }

    public async Task<MusicPlaylist> CreatePlaylistAsync(
        string name,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        var parameters = new List<(string, string)> { ("name", name) };
        parameters.AddRange(trackIds.Select(id => ("songId", id)));
        using var document = await GetAsync("createPlaylist", cancellationToken, parameters.ToArray());
        var playlist = document.RootElement
            .GetProperty("subsonic-response")
            .TryGetProperty("playlist", out var value)
            ? value
            : default;
        return new MusicPlaylist(
            playlist.ValueKind == JsonValueKind.Object ? ReadString(playlist, "id") ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N"),
            name,
            trackIds.Count,
            Provider);
    }

    public async Task UpdatePlaylistAsync(
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        var current = await GetPlaylistAsync(playlistId, cancellationToken);
        var wanted = trackIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var currentIds = current.Tracks.Select(track => track.ServerId).ToList();
        var parameters = new List<(string, string)> { ("playlistId", playlistId) };
        for (var index = currentIds.Count - 1; index >= 0; index--)
        {
            if (!wanted.Contains(currentIds[index]))
            {
                parameters.Add(("songIndexToRemove", index.ToString(CultureInfo.InvariantCulture)));
            }
        }
        parameters.AddRange(trackIds
            .Where(id => !currentIds.Contains(id, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Select(id => ("songIdToAdd", id)));
        if (parameters.Count == 1)
        {
            return;
        }
        using var document = await GetAsync("updatePlaylist", cancellationToken, parameters.ToArray());
        _ = document.RootElement.GetProperty("subsonic-response");
    }

    public async Task<bool> TriggerLibraryScanAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = await GetAsync("startScan", cancellationToken);
            return document.RootElement
                .GetProperty("subsonic-response")
                .GetProperty("status")
                .GetString() == "ok";
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private MusicTrack MapSong(JsonElement song)
    {
        var duration = song.TryGetProperty("duration", out var durationElement)
                       && durationElement.TryGetInt64(out var seconds)
            ? seconds * 1000
            : (long?)null;
        return new MusicTrack(
            ReadString(song, "id") ?? Guid.NewGuid().ToString("N"),
            ReadString(song, "title") ?? "Untitled",
            ReadString(song, "displayArtist") ?? ReadString(song, "artist") ?? "Unknown Artist",
            ReadString(song, "album") ?? string.Empty,
            ReadString(song, "isrc"),
            ReadString(song, "musicBrainzId"),
            ReadString(song, "path"),
            duration,
            ReadString(song, "displayArtist"));
    }

    private async Task<JsonDocument> GetAsync(
        string method,
        CancellationToken cancellationToken,
        params (string Key, string Value)[] parameters)
    {
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var password = _connection.Password ?? _connection.ApiKey ?? string.Empty;
        var token = Convert.ToHexString(
            MD5.HashData(Encoding.UTF8.GetBytes(password + salt))).ToLowerInvariant();
        var query = new List<string>
        {
            "u=" + Uri.EscapeDataString(_connection.Username ?? "admin"),
            "t=" + token,
            "s=" + salt,
            "v=1.16.1",
            "c=MelodyBrain",
            "f=json",
        };
        query.AddRange(parameters.Select(parameter =>
            $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString(parameter.Value)}"));
        var url = $"{_connection.BaseUrl.TrimEnd('/')}/rest/{method}.view?{string.Join('&', query)}";
        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var document = JsonDocument.Parse(content);
        var root = document.RootElement.GetProperty("subsonic-response");
        if (root.TryGetProperty("status", out var status)
            && !string.Equals(status.GetString(), "ok", StringComparison.OrdinalIgnoreCase))
        {
            var code = root.TryGetProperty("error", out var error)
                       && error.TryGetProperty("code", out var errorCode)
                       && errorCode.TryGetInt32(out var parsedCode)
                ? parsedCode
                : 0;
            document.Dispose();
            throw new HttpRequestException(code switch
            {
                40 or 41 => "OpenSubsonic rejected the credentials.",
                10 => "OpenSubsonic rejected the request parameters.",
                50 => "OpenSubsonic denied access for this user.",
                _ => $"OpenSubsonic returned error {code}.",
            });
        }
        return document;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static List<JsonElement> ReadArray(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var part in path)
        {
            if (current.ValueKind != JsonValueKind.Object
                || !current.TryGetProperty(part, out current))
            {
                return new List<JsonElement>();
            }
        }
        return current.ValueKind == JsonValueKind.Array
            ? current.EnumerateArray().ToList()
            : new List<JsonElement> { current };
    }

    private static List<JsonElement> ReadArrayOrObject(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return new List<JsonElement>();
        }
        return value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().ToList()
            : new List<JsonElement> { value };
    }

    private static List<JsonElement> ReadObjectOrArray(JsonElement element, string wrapper, string property) =>
        element.TryGetProperty(wrapper, out var wrapperElement)
            ? ReadArrayOrObject(wrapperElement, property)
            : new List<JsonElement>();
}
