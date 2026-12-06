using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MelodyBrain.Api.Listening;

namespace MelodyBrain.Api.Connectors;

public sealed class JellyfinConnector : IMusicServer, ILiveSessionSource, ILiveQueueController
{
    private readonly HttpClient _http;
    private readonly ServerConnection _connection;

    public JellyfinConnector(HttpClient http, ServerConnection connection)
    {
        _http = http;
        _connection = connection;
    }

    public string Provider => "jellyfin";

    private string BaseUrl => _connection.BaseUrl.TrimEnd('/');

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var document = await GetJsonAsync("/System/Info", timeout.Token);
            var version = document.RootElement.TryGetProperty("Version", out var value)
                ? value.GetString()
                : null;
            return new ConnectionTestResult(true, Provider, "Jellyfin reached.", version);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, Provider, "Jellyfin did not respond within 10 seconds.");
        }
        catch (HttpRequestException exception)
        {
            return new ConnectionTestResult(false, Provider, exception.Message);
        }
        catch (JsonException)
        {
            return new ConnectionTestResult(false, Provider, "Jellyfin returned an invalid response.");
        }
    }

    public async Task<IReadOnlyList<MusicTrack>> GetLibraryAsync(CancellationToken cancellationToken = default)
    {
        var tracks = new List<MusicTrack>();
        const int pageSize = 500;
        var start = 0;
        while (true)
        {
            using var document = await GetJsonAsync(
                "/Items",
                cancellationToken,
                ScopeToUser(
                    ("Recursive", "true"),
                    ("IncludeItemTypes", "Audio"),
                    ("Fields", "Path,ProviderIds,RunTimeTicks,Album,Artists,AlbumArtist"),
                    ("EnableImages", "false"),
                    ("StartIndex", start.ToString(CultureInfo.InvariantCulture)),
                    ("Limit", pageSize.ToString(CultureInfo.InvariantCulture))));
            if (!document.RootElement.TryGetProperty("Items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                tracks.Add(MapTrack(item));
            }
            if (count < pageSize)
            {
                break;
            }
            start += pageSize;
        }
        return tracks;
    }

    public async Task<IReadOnlyList<MusicTrack>> GetFavoriteTracksAsync(
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 500;
        var favorites = new List<MusicTrack>();
        var start = 0;
        while (true)
        {
            using var document = await GetJsonAsync(
                "/Items",
                cancellationToken,
                ScopeToUser(
                    ("Recursive", "true"),
                    ("IncludeItemTypes", "Audio"),
                    ("Filters", "IsFavorite"),
                    ("Fields", "Path,ProviderIds,RunTimeTicks,Album,Artists,AlbumArtist"),
                    ("EnableImages", "false"),
                    ("StartIndex", start.ToString(CultureInfo.InvariantCulture)),
                    ("Limit", pageSize.ToString(CultureInfo.InvariantCulture))));
            if (!document.RootElement.TryGetProperty("Items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                favorites.Add(MapTrack(item));
            }
            if (count < pageSize)
            {
                break;
            }
            start += pageSize;
        }
        return favorites;
    }

    public async Task<IReadOnlyList<RecentPlay>> GetRecentPlaysAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        using var document = await GetJsonAsync(
            "/Items",
            cancellationToken,
            ScopeToUser(
                ("Recursive", "true"),
                ("IncludeItemTypes", "Audio"),
                ("Fields", "Path,ProviderIds,RunTimeTicks,Album,Artists,UserData"),
                ("EnableImages", "false"),
                ("SortBy", "DatePlayed"),
                ("SortOrder", "Descending"),
                ("Filters", "IsPlayed"),
                ("Limit", Math.Clamp(limit, 1, 200).ToString(CultureInfo.InvariantCulture))));
        if (!document.RootElement.TryGetProperty("Items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<RecentPlay>();
        }

        var plays = new List<RecentPlay>();
        foreach (var item in items.EnumerateArray())
        {
            DateTimeOffset? playedAt = null;
            int? playCount = null;
            if (item.TryGetProperty("UserData", out var userData)
                && userData.ValueKind == JsonValueKind.Object)
            {
                if (userData.TryGetProperty("LastPlayedDate", out var played)
                    && DateTimeOffset.TryParse(played.GetString(), out var parsed))
                {
                    playedAt = parsed;
                }
                if (userData.TryGetProperty("PlayCount", out var count)
                    && count.TryGetInt32(out var parsedCount))
                {
                    playCount = parsedCount;
                }
            }
            plays.Add(new RecentPlay(MapTrack(item), playedAt, playCount));
        }
        return plays;
    }

    public async Task<IReadOnlyList<MusicPlaylist>> GetPlaylistsAsync(CancellationToken cancellationToken = default)
    {
        const int pageSize = 500;
        var playlists = new List<MusicPlaylist>();
        var start = 0;
        while (true)
        {
            // Jellyfin 12 removed the GET /Playlists list route; an item
            // query with IncludeItemTypes=Playlist is the supported way
            // and works on 10 and 11 too.
            using var document = await GetJsonAsync(
                "/Items",
                cancellationToken,
                ScopeToUser(
                    ("Recursive", "true"),
                    ("IncludeItemTypes", "Playlist"),
                    ("Fields", "ChildCount"),
                    ("EnableImages", "false"),
                    ("StartIndex", start.ToString(CultureInfo.InvariantCulture)),
                    ("Limit", pageSize.ToString(CultureInfo.InvariantCulture))));
            if (!document.RootElement.TryGetProperty("Items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                playlists.Add(new MusicPlaylist(
                    item.GetProperty("Id").GetString() ?? string.Empty,
                    item.TryGetProperty("Name", out var name) ? name.GetString() ?? "Playlist" : "Playlist",
                    item.TryGetProperty("ChildCount", out var childCount)
                    && childCount.TryGetInt32(out var childCountValue)
                        ? childCountValue
                        : 0,
                    Provider));
            }
            if (count < pageSize)
            {
                break;
            }
            start += pageSize;
        }
        return playlists;
    }

    public async Task<PlaylistDetail> GetPlaylistAsync(
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        var playlist = (await GetPlaylistsAsync(cancellationToken))
            .FirstOrDefault(item => string.Equals(item.Id, playlistId, StringComparison.Ordinal))
            ?? new MusicPlaylist(playlistId, playlistId, 0, Provider);
        var items = await GetPlaylistItemsAsync(
            playlistId,
            "Path,ProviderIds,RunTimeTicks,Album,Artists",
            cancellationToken);
        return new PlaylistDetail(playlist, items.Select(item => item.Track).ToList());
    }

    public async Task<MusicPlaylist> CreatePlaylistAsync(
        string name,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["Name"] = name,
            ["Ids"] = trackIds,
            ["MediaType"] = "Audio",
        };
        if (!string.IsNullOrWhiteSpace(_connection.UserId))
        {
            payload["UserId"] = _connection.UserId;
        }

        using var request = CreateRequest(HttpMethod.Post, "/Playlists");
        request.Content = JsonContent.Create(payload);
        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var id = document.RootElement.TryGetProperty("Id", out var value)
            ? value.GetString() ?? Guid.NewGuid().ToString("N")
            : Guid.NewGuid().ToString("N");
        return new MusicPlaylist(id, name, trackIds.Count, Provider);
    }

    public async Task UpdatePlaylistAsync(
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        var currentItems = await GetPlaylistItemsAsync(
            playlistId,
            "Path",
            cancellationToken);
        var current = currentItems
            .Where(item => !string.IsNullOrWhiteSpace(item.PlaylistItemId))
            .Select(item => (ItemId: item.PlaylistItemId!, TrackId: item.Track.ServerId))
            .ToList();

        var wanted = trackIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        var remove = current.Where(item => !wanted.Contains(item.TrackId))
            .Select(item => item.ItemId)
            .ToArray();
        foreach (var chunk in remove.Chunk(200))
        {
            using var delete = CreateRequest(
                HttpMethod.Delete,
                $"/Playlists/{Uri.EscapeDataString(playlistId)}/Items",
                ("entryIds", string.Join(',', chunk)));
            using var response = await _http.SendAsync(delete, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
        }

        var existing = current.Select(item => item.TrackId).ToHashSet(StringComparer.Ordinal);
        var add = trackIds.Where(id => !existing.Contains(id)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var chunk in add.Chunk(200))
        {
            using var request = CreateRequest(
                HttpMethod.Post,
                $"/Playlists/{Uri.EscapeDataString(playlistId)}/Items",
                ("ids", string.Join(',', chunk)));
            using var response = await _http.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
        }
    }

    public async Task<bool> TriggerLibraryScanAsync(CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Post, "/Library/Refresh");
        using var response = await _http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyList<LiveSessionSnapshot>> GetLiveSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        using var document = await GetJsonAsync("/Sessions", cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<LiveSessionSnapshot>();
        }
        var sessions = new List<LiveSessionSnapshot>();
        foreach (var session in document.RootElement.EnumerateArray())
        {
            if (!session.TryGetProperty("NowPlayingItem", out var nowPlaying)
                || nowPlaying.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var sessionUserId = ReadString(session, "UserId");
            if (!string.IsNullOrWhiteSpace(_connection.UserId)
                && !string.Equals(
                    sessionUserId,
                    _connection.UserId,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (nowPlaying.TryGetProperty("MediaType", out var mediaType)
                && mediaType.ValueKind == JsonValueKind.String
                && !string.Equals(mediaType.GetString(), "Audio", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var playState = session.TryGetProperty("PlayState", out var state)
                            && state.ValueKind == JsonValueKind.Object
                ? state
                : default;
            var positionTicks = playState.ValueKind == JsonValueKind.Object
                                && playState.TryGetProperty("PositionTicks", out var position)
                                && position.TryGetInt64(out var parsedPosition)
                ? parsedPosition
                : 0;
            var isPaused = playState.ValueKind == JsonValueKind.Object
                           && playState.TryGetProperty("IsPaused", out var paused)
                           && paused.ValueKind == JsonValueKind.True;
            var track = MapTrack(nowPlaying);
            var duration = track.DurationMs is { } ms ? ms / 1000.0 : (double?)null;
            // Jellyfin 12 reports the effective flag under Capabilities and
            // leaves the session-level copy at false, older servers only
            // have the session-level one. Accept either.
            var supportsMediaControl =
                (session.TryGetProperty("SupportsMediaControl", out var control)
                 && control.ValueKind == JsonValueKind.True)
                || (session.TryGetProperty("Capabilities", out var capabilities)
                    && capabilities.ValueKind == JsonValueKind.Object
                    && capabilities.TryGetProperty("SupportsMediaControl", out var capabilityControl)
                    && capabilityControl.ValueKind == JsonValueKind.True);
            sessions.Add(new LiveSessionSnapshot
            {
                SessionId = ReadString(session, "Id") ?? string.Empty,
                DeviceName = ReadString(session, "DeviceName"),
                Client = ReadString(session, "Client"),
                UserId = ReadString(session, "UserId"),
                SupportsMediaControl = supportsMediaControl,
                IsPaused = isPaused,
                NowPlaying = track,
                PositionSeconds = positionTicks / 10_000_000.0,
                DurationSeconds = duration,
                ObservedAt = DateTimeOffset.UtcNow,
            });
        }
        return sessions;
    }

    public async Task<bool> QueueLastAsync(
        string sessionId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || trackIds.Count == 0)
        {
            return false;
        }
        using var request = CreateRequest(
            HttpMethod.Post,
            $"/Sessions/{Uri.EscapeDataString(sessionId)}/Playing",
            ("playCommand", "PlayLast"),
            // Jellyfin names this query parameter "itemIds"; the older
            // "ids" spelling is not read and queues nothing.
            ("itemIds", string.Join(',', trackIds)));
        using var response = await _http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    private async Task<List<(string? PlaylistItemId, MusicTrack Track)>> GetPlaylistItemsAsync(
        string playlistId,
        string fields,
        CancellationToken cancellationToken)
    {
        const int pageSize = 1000;
        var items = new List<(string? PlaylistItemId, MusicTrack Track)>();
        var start = 0;
        while (true)
        {
            using var document = await GetJsonAsync(
                $"/Playlists/{Uri.EscapeDataString(playlistId)}/Items",
                cancellationToken,
                ScopeToUser(
                    ("Fields", fields),
                    ("EnableImages", "false"),
                    ("StartIndex", start.ToString(CultureInfo.InvariantCulture)),
                    ("Limit", pageSize.ToString(CultureInfo.InvariantCulture))));
            if (!document.RootElement.TryGetProperty("Items", out var page)
                || page.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            var count = 0;
            foreach (var item in page.EnumerateArray())
            {
                count++;
                var playlistItemId = item.TryGetProperty("PlaylistItemId", out var id)
                    ? id.GetString()
                    : null;
                items.Add((playlistItemId, MapTrack(item)));
            }
            if (count < pageSize)
            {
                break;
            }
            start += pageSize;
        }
        return items;
    }

    private (string Key, string Value)[] ScopeToUser(
        params (string Key, string Value)[] query)
    {
        if (string.IsNullOrWhiteSpace(_connection.UserId))
        {
            return query;
        }
        return query
            .Append(("UserId", _connection.UserId))
            .ToArray();
    }

    private MusicTrack MapTrack(JsonElement item)
    {
        var providerIds = item.TryGetProperty("ProviderIds", out var ids) && ids.ValueKind == JsonValueKind.Object
            ? ids
            : default;
        var artist = ReadString(item, "AlbumArtist")
                     ?? ReadFirstString(item, "Artists")
                     ?? "Unknown Artist";
        return new MusicTrack(
            ReadString(item, "Id") ?? Guid.NewGuid().ToString("N"),
            ReadString(item, "Name") ?? "Untitled",
            artist,
            ReadString(item, "Album") ?? string.Empty,
            ReadProviderId(providerIds, "Isrc"),
            ReadProviderId(providerIds, "MusicBrainzTrack") ?? ReadProviderId(providerIds, "MusicBrainzRecording"),
            ReadString(item, "Path"),
            item.TryGetProperty("RunTimeTicks", out var ticks) && ticks.TryGetInt64(out var value)
                ? value / 10_000
                : null,
            ReadString(item, "AlbumArtist"));
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadFirstString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
            .FirstOrDefault(item => !string.IsNullOrWhiteSpace(item));
    }

    private static string? ReadProviderId(JsonElement providerIds, string name) =>
        providerIds.ValueKind == JsonValueKind.Object
        && providerIds.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private async Task<JsonDocument> GetJsonAsync(
        string path,
        CancellationToken cancellationToken,
        params (string Key, string Value)[] query)
    {
        using var request = CreateRequest(HttpMethod.Get, path, query);
        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(content);
    }

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        params (string Key, string Value)[] query)
    {
        var url = BaseUrl + path;
        if (query.Length > 0)
        {
            url += "?" + string.Join('&', query.Select(item =>
                $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value)}"));
        }
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(_connection.ApiKey))
        {
            request.Headers.TryAddWithoutValidation("X-Emby-Token", _connection.ApiKey);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "MediaBrowser", $"Token=\"{_connection.ApiKey}\"");
        }
        return request;
    }

    private static Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return Task.CompletedTask;
        }
        throw new HttpRequestException(
            $"Jellyfin returned {(int)response.StatusCode}.",
            null,
            response.StatusCode);
    }
}
