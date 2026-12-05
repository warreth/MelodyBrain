using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Connectors;

public sealed record LibrarySyncResult(
    string Provider,
    int Total,
    int Matched,
    int Unmatched,
    DateTimeOffset SyncedAt);

public sealed record PlaylistTrackDto(
    string ServerId,
    long? TrackId,
    string Title,
    string Artist,
    string Album,
    string? Isrc,
    string? RecordingMbid);

public sealed record PlaylistSummaryDto(
    string Id,
    string Name,
    int TrackCount,
    string Provider);

public sealed record PlaylistDetailDto(
    string Id,
    string Name,
    string Provider,
    IReadOnlyList<PlaylistTrackDto> Tracks);

public sealed record PlaylistActionRequest
{
    public List<long> TrackIds { get; set; } = new();
    public string? Format { get; set; }
    public string? Target { get; set; }
}

public sealed record PlaylistActionResult(
    string PlaylistId,
    int AddedToPlaylist,
    int DownloadsQueued,
    IReadOnlyList<string> DownloadJobIds);

public sealed record PlaylistRefreshResult(
    string PlaylistId,
    string Name,
    int ServerTrackCount,
    bool Created,
    int DownloadsQueued);

public sealed record HistoryResponse(
    string Provider,
    IReadOnlyList<HistoryInput> Items,
    string? Message = null);

public sealed class LibrarySyncService
{
    private readonly AppConfigStore _config;
    private readonly IMusicServerFactory _servers;
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;
    private readonly DownloadQueue _downloads;
    private readonly ListeningHistoryService? _history;
    private readonly ILogger<LibrarySyncService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public LibrarySyncService(
        AppConfigStore config,
        IMusicServerFactory servers,
        BrainStore store,
        TrackResolver resolver,
        DownloadQueue downloads,
        ILogger<LibrarySyncService> logger,
        ListeningHistoryService? history = null)
    {
        _config = config;
        _servers = servers;
        _store = store;
        _resolver = resolver;
        _downloads = downloads;
        _history = history;
        _logger = logger;
    }

    public async Task<LibrarySyncResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            return await SyncCoreAsync(cancellationToken);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<LibrarySyncResult> SyncCoreAsync(CancellationToken cancellationToken)
    {
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var tracks = await server.GetLibraryAsync(cancellationToken);
        var existing = _config.GetLibraryStatus(server.Provider);
        if (tracks.Count == 0 && existing.Total > 0)
        {
            _logger.LogWarning(
                "Library sync {Provider} returned no tracks; keeping the existing map",
                server.Provider);
            return new LibrarySyncResult(
                server.Provider,
                existing.Total,
                existing.Matched,
                existing.Total - existing.Matched,
                existing.UpdatedAt ?? DateTimeOffset.UtcNow);
        }

        var matches = new List<LibraryMatch>(tracks.Count);
        var matched = 0;
        using (var lease = _store.Acquire())
        {
            var snapshot = lease.Snapshot;
            foreach (var track in tracks)
            {
                var resolved = _resolver.Resolve(snapshot, new SeedInput
                {
                    Mbid = track.RecordingMbid,
                    Isrc = track.Isrc,
                    Artist = track.Artist,
                    Title = track.Title,
                });
                if (resolved?.Track is not null)
                {
                    matched++;
                }
                matches.Add(new LibraryMatch(
                    server.Provider,
                    track.ServerId,
                    resolved?.Track?.TrackId,
                    resolved?.Track?.RecordingMbid ?? track.RecordingMbid,
                    resolved?.Track?.Isrc ?? track.Isrc,
                    track.Artist,
                    track.Title,
                    track.Album,
                    track.Path,
                    DateTimeOffset.UtcNow));
            }
        }

        _config.ReplaceLibrary(server.Provider, matches);
        if (_history is not null)
        {
            await _history.SyncRecentPlaysAsync(server, cancellationToken);
            await _history.SyncFavoritesAsync(server, cancellationToken);
        }
        _logger.LogInformation(
            "Library sync {Provider}: {Matched}/{Total} tracks matched",
            server.Provider, matched, tracks.Count);
        return new LibrarySyncResult(server.Provider, tracks.Count, matched, tracks.Count - matched, DateTimeOffset.UtcNow);
    }

    public Task<LibraryStatus> GetStatusAsync()
    {
        var settings = _config.GetSettings();
        return Task.FromResult(_config.GetLibraryStatus(NormalizeProvider(settings.MusicServerProvider)));
    }

    public async Task<IReadOnlyList<PlaylistSummaryDto>> GetPlaylistsAsync(
        CancellationToken cancellationToken = default)
    {
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var playlists = await server.GetPlaylistsAsync(cancellationToken);
        return playlists.Select(playlist => new PlaylistSummaryDto(
            playlist.Id, playlist.Name, playlist.TrackCount, playlist.Provider)).ToList();
    }

    public async Task<PlaylistDetailDto> GetPlaylistAsync(
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var detail = await server.GetPlaylistAsync(playlistId, cancellationToken);
        var map = _config.GetLibraryMap(server.Provider);
        return new PlaylistDetailDto(
            detail.Playlist.Id,
            detail.Playlist.Name,
            detail.Playlist.Provider,
            detail.Tracks.Select(track =>
            {
                map.TryGetValue(track.ServerId, out var match);
                return new PlaylistTrackDto(
                    track.ServerId,
                    match?.TrackId,
                    track.Title,
                    track.Artist,
                    track.Album,
                    track.Isrc,
                    track.RecordingMbid);
            }).ToList());
    }

    public async Task<HistoryResponse> GetRecentHistoryAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var recent = await server.GetRecentPlaysAsync(limit, cancellationToken);
        var map = _config.GetLibraryMap(server.Provider);
        var items = new List<HistoryInput>();
        foreach (var play in recent)
        {
            map.TryGetValue(play.Track.ServerId, out var match);
            items.Add(new HistoryInput
            {
                TrackId = match?.TrackId,
                Mbid = match?.RecordingMbid ?? play.Track.RecordingMbid,
                Isrc = match?.Isrc ?? play.Track.Isrc,
                Artist = play.Track.Artist,
                Title = play.Track.Title,
                PlayedAt = play.PlayedAt,
            });
        }
        return new HistoryResponse(server.Provider, items);
    }

    public async Task<PlaylistActionResult> AddToPlaylistAsync(
        string playlistId,
        PlaylistActionRequest request,
        CancellationToken cancellationToken = default)
    {
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var settings = _config.GetSettings();
        var detail = await server.GetPlaylistAsync(playlistId, cancellationToken);
        var map = _config.GetLibraryMap(server.Provider);
        var matchByTrackId = BuildTrackIdMap(map);
        var serverTrackIds = detail.Tracks.Select(track => track.ServerId).ToList();
        var knownServerIds = serverTrackIds.ToHashSet(StringComparer.Ordinal);
        var jobs = new List<string>();
        var added = 0;

        using var lease = _store.Acquire();
        var tracks = lease.Snapshot.GetTracksByIds(request.TrackIds.Where(id => id >= 0));
        foreach (var trackId in request.TrackIds.Distinct())
        {
            if (!tracks.TryGetValue(trackId, out var track))
            {
                continue;
            }
            matchByTrackId.TryGetValue(trackId, out var match);
            if (match is not null)
            {
                if (knownServerIds.Add(match.ServerTrackId))
                {
                    serverTrackIds.Add(match.ServerTrackId);
                    added++;
                }
            }
            else
            {
                var job = _downloads.Enqueue(new DownloadRequest
                {
                    Isrc = track.Isrc,
                    RecordingMbid = track.RecordingMbid,
                    Artist = track.ArtistName,
                    Title = track.Title,
                    Format = request.Format ?? settings.DownloadFormat,
                    Target = request.Target ?? "library",
                    TargetPlaylist = string.IsNullOrWhiteSpace(settings.DownloadTargetPlaylist)
                        ? "downloads"
                        : settings.DownloadTargetPlaylist,
                }, trackId);
                jobs.Add(job.Id);
            }
        }

        if (added > 0)
        {
            await server.UpdatePlaylistAsync(playlistId, serverTrackIds, cancellationToken);
        }
        return new PlaylistActionResult(playlistId, added, jobs.Count, jobs);
    }

    public async Task<PlaylistActionResult> CreatePlaylistAsync(
        string name,
        PlaylistActionRequest request,
        CancellationToken cancellationToken = default)
    {
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var settings = _config.GetSettings();
        var map = _config.GetLibraryMap(server.Provider);
        var matchByTrackId = BuildTrackIdMap(map);
        using var lease = _store.Acquire();
        var tracks = lease.Snapshot.GetTracksByIds(request.TrackIds.Where(id => id >= 0));
        var serverTrackIds = new List<string>();
        var jobs = new List<string>();
        foreach (var trackId in request.TrackIds.Distinct())
        {
            if (!tracks.TryGetValue(trackId, out var track))
            {
                continue;
            }
            matchByTrackId.TryGetValue(trackId, out var match);
            if (match is not null)
            {
                serverTrackIds.Add(match.ServerTrackId);
            }
            else
            {
                var job = _downloads.Enqueue(new DownloadRequest
                {
                    Isrc = track.Isrc,
                    RecordingMbid = track.RecordingMbid,
                    Artist = track.ArtistName,
                    Title = track.Title,
                    Format = request.Format ?? settings.DownloadFormat,
                    Target = request.Target ?? "library",
                    TargetPlaylist = string.IsNullOrWhiteSpace(settings.DownloadTargetPlaylist)
                        ? "downloads"
                        : settings.DownloadTargetPlaylist,
                }, trackId);
                jobs.Add(job.Id);
            }
        }

        var playlist = await server.CreatePlaylistAsync(name, serverTrackIds.Distinct().ToList(), cancellationToken);
        return new PlaylistActionResult(playlist.Id, serverTrackIds.Count, jobs.Count, jobs);
    }

    public async Task<PlaylistRefreshResult> RefreshPlaylistAsync(
        string name,
        IReadOnlyList<long> trackIds,
        bool autoDownloadMissing,
        DownloadBudget budget,
        CancellationToken cancellationToken = default)
    {
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var settings = _config.GetSettings();
        var map = _config.GetLibraryMap(server.Provider);
        var matchByTrackId = BuildTrackIdMap(map);
        var serverTrackIds = new List<string>();
        var seenServerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trackId in trackIds.Distinct())
        {
            if (matchByTrackId.TryGetValue(trackId, out var match)
                && seenServerIds.Add(match.ServerTrackId))
            {
                serverTrackIds.Add(match.ServerTrackId);
            }
        }

        var downloadsQueued = 0;
        if (autoDownloadMissing
            && !string.IsNullOrWhiteSpace(settings.DownloaderProvider)
            && !string.Equals(settings.DownloaderProvider, "none", StringComparison.OrdinalIgnoreCase))
        {
            var missing = trackIds
                .Distinct()
                .Where(trackId => !matchByTrackId.ContainsKey(trackId))
                .ToList();
            if (missing.Count > 0)
            {
                using var lease = _store.Acquire();
                var tracks = lease.Snapshot.GetTracksByIds(missing);
                foreach (var trackId in missing)
                {
                    if (!tracks.TryGetValue(trackId, out var track)
                        || !budget.TryReserve(trackId))
                    {
                        continue;
                    }
                    _downloads.Enqueue(new DownloadRequest
                    {
                        Isrc = track.Isrc,
                        RecordingMbid = track.RecordingMbid,
                        Artist = track.ArtistName,
                        Title = track.Title,
                        Format = string.IsNullOrWhiteSpace(settings.DownloadFormat)
                            ? "default"
                            : settings.DownloadFormat,
                        Target = "library",
                        TargetPlaylist = string.IsNullOrWhiteSpace(settings.DownloadTargetPlaylist)
                            ? "downloads"
                            : settings.DownloadTargetPlaylist,
                    }, trackId);
                    downloadsQueued++;
                }
            }
        }

        var playlists = await server.GetPlaylistsAsync(cancellationToken);
        var existing = playlists.FirstOrDefault(playlist =>
            string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            var created = await server.CreatePlaylistAsync(name, serverTrackIds, cancellationToken);
            return new PlaylistRefreshResult(
                created.Id, name, serverTrackIds.Count, true, downloadsQueued);
        }

        await server.UpdatePlaylistAsync(existing.Id, serverTrackIds, cancellationToken);
        return new PlaylistRefreshResult(
            existing.Id, name, serverTrackIds.Count, false, downloadsQueued);
    }

    public async Task<bool> TriggerScanAsync(CancellationToken cancellationToken = default)
    {
        var server = _servers.Create();
        return server is not null && await server.TriggerLibraryScanAsync(cancellationToken);
    }

    private static Dictionary<long, LibraryMatch> BuildTrackIdMap(
        IReadOnlyDictionary<string, LibraryMatch> map) =>
        map.Values
            .Where(match => match.TrackId is not null)
            .GroupBy(match => match.TrackId!.Value)
            .ToDictionary(group => group.Key, group => group.First());

    private static string NormalizeProvider(string? provider) =>
        (provider ?? "none").Trim().ToLowerInvariant() switch
        {
            "opensubsonic" or "subsonic" => "navidrome",
            var value => value,
        };
}
