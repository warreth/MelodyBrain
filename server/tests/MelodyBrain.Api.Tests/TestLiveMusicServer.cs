using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Listening;

namespace MelodyBrain.Api.Tests;

internal sealed class TestLiveMusicServer : IMusicServer, ILiveSessionSource, ILiveQueueController
{
    public string Provider => "jellyfin";
    public List<MusicTrack> Library { get; } = new();
    public List<RecentPlay> Recent { get; } = new();
    public List<MusicTrack> Favorites { get; } = new();
    public Dictionary<string, MusicPlaylist> Playlists { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> PlaylistTrackIds { get; } = new(StringComparer.Ordinal);
    public List<LiveSessionSnapshot> Sessions { get; } = new();
    public List<(string SessionId, IReadOnlyList<string> TrackIds)> QueueCalls { get; } = new();
    public bool QueueResult { get; set; } = true;
    public int CreateCalls { get; private set; }
    public int UpdateCalls { get; private set; }
    private int _nextPlaylist = 1;

    public Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ConnectionTestResult(true, Provider, "ok"));

    public Task<IReadOnlyList<MusicTrack>> GetLibraryAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MusicTrack>>(Library);

    public Task<IReadOnlyList<RecentPlay>> GetRecentPlaysAsync(
        int limit = 50,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RecentPlay>>(Recent.Take(limit).ToList());

    public Task<IReadOnlyList<MusicTrack>> GetFavoriteTracksAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MusicTrack>>(Favorites.ToList());

    public Task<IReadOnlyList<MusicPlaylist>> GetPlaylistsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MusicPlaylist>>(
            Playlists.Values.OrderBy(item => item.Id, StringComparer.Ordinal).ToList());

    public Task<PlaylistDetail> GetPlaylistAsync(
        string playlistId,
        CancellationToken cancellationToken = default)
    {
        if (!Playlists.TryGetValue(playlistId, out var playlist))
        {
            throw new InvalidOperationException("Playlist not found.");
        }
        var tracks = PlaylistTrackIds.GetValueOrDefault(playlistId) ?? new List<string>();
        var detail = tracks.Select(id =>
                Library.FirstOrDefault(track => track.ServerId == id)
                ?? new MusicTrack(id, id, "Unknown artist", string.Empty, null, null, null, null))
            .ToList();
        return Task.FromResult(new PlaylistDetail(playlist, detail));
    }

    public Task<MusicPlaylist> CreatePlaylistAsync(
        string name,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        CreateCalls++;
        string id;
        do
        {
            id = $"p{_nextPlaylist++}";
        }
        while (Playlists.ContainsKey(id));
        var playlist = new MusicPlaylist(id, name, trackIds.Count, Provider);
        Playlists[id] = playlist;
        PlaylistTrackIds[id] = trackIds.ToList();
        return Task.FromResult(playlist);
    }

    public Task UpdatePlaylistAsync(
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        UpdateCalls++;
        PlaylistTrackIds[playlistId] = trackIds.ToList();
        if (Playlists.TryGetValue(playlistId, out var playlist))
        {
            Playlists[playlistId] = playlist with { TrackCount = trackIds.Count };
        }
        return Task.CompletedTask;
    }

    public Task<bool> TriggerLibraryScanAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task<IReadOnlyList<LiveSessionSnapshot>> GetLiveSessionsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LiveSessionSnapshot>>(Sessions.ToList());

    public Task<bool> QueueLastAsync(
        string sessionId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default)
    {
        QueueCalls.Add((sessionId, trackIds.ToList()));
        return Task.FromResult(QueueResult);
    }
}

internal sealed class TestMusicServerFactory : IMusicServerFactory
{
    private readonly IMusicServer _server;

    public TestMusicServerFactory(IMusicServer server)
    {
        _server = server;
    }

    public IMusicServer? Create() => _server;
    public IMusicServer? Create(AppSettings settings) => _server;
}
