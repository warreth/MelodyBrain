namespace MelodyBrain.Api.Connectors;

public sealed record MusicTrack(
    string ServerId,
    string Title,
    string Artist,
    string Album,
    string? Isrc,
    string? RecordingMbid,
    string? Path,
    long? DurationMs,
    string? AlbumArtist = null);

public sealed record MusicPlaylist(
    string Id,
    string Name,
    int TrackCount,
    string Provider);

public sealed record PlaylistDetail(
    MusicPlaylist Playlist,
    IReadOnlyList<MusicTrack> Tracks);

public sealed record RecentPlay(MusicTrack Track, DateTimeOffset? PlayedAt, int? PlayCount = null);

public sealed record ConnectionTestResult(
    bool Ok,
    string Provider,
    string Message,
    string? Version = null);

public sealed record ServerConnection(
    string Provider,
    string BaseUrl,
    string? ApiKey = null,
    string? Username = null,
    string? Password = null,
    string? UserId = null);

public interface ILiveSessionSource
{
    Task<IReadOnlyList<MelodyBrain.Api.Listening.LiveSessionSnapshot>> GetLiveSessionsAsync(
        CancellationToken cancellationToken = default);
}

public interface ILiveQueueController
{
    Task<bool> QueueLastAsync(
        string sessionId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default);
}

public interface IMusicServer
{
    string Provider { get; }

    Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MusicTrack>> GetLibraryAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MusicTrack>> GetFavoriteTracksAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MusicTrack>>(Array.Empty<MusicTrack>());

    Task<IReadOnlyList<RecentPlay>> GetRecentPlaysAsync(
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MusicPlaylist>> GetPlaylistsAsync(CancellationToken cancellationToken = default);

    Task<PlaylistDetail> GetPlaylistAsync(
        string playlistId,
        CancellationToken cancellationToken = default);

    Task<MusicPlaylist> CreatePlaylistAsync(
        string name,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default);

    Task UpdatePlaylistAsync(
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken = default);

    Task<bool> TriggerLibraryScanAsync(CancellationToken cancellationToken = default);
}
