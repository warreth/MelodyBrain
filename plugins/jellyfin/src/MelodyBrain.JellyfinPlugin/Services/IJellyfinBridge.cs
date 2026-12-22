namespace MelodyBrain.JellyfinPlugin.Services;

public sealed record JellyfinAudioTrack(
    Guid Id,
    string Name,
    string Artist,
    string Album,
    int? Year,
    int? DurationSeconds,
    string? Mbid,
    string? Isrc = null,
    IReadOnlyList<string>? Artists = null);

public sealed record JellyfinPlaylistSummary(
    Guid Id,
    string Name,
    Guid OwnerUserId,
    IReadOnlyList<JellyfinAudioTrack> Tracks);

public sealed record JellyfinPlaylistHeader(
    Guid Id,
    string Name,
    Guid OwnerUserId,
    int TrackCount);

public sealed record JellyfinUserRef(Guid Id, string Name);

/// <summary>
/// Read/write bridge over Jellyfin managers. Never triggers library scans and never deletes audio files.
/// </summary>
public interface IJellyfinBridge
{
    IReadOnlyList<JellyfinUserRef> GetUsers();
    bool IsUserAdmin(Guid userId);
    IReadOnlyList<JellyfinAudioTrack> GetAllAudioTracks();
    JellyfinAudioTrack? TryGetAudioTrack(Guid itemId);
    IReadOnlyList<JellyfinPlaylistSummary> GetAllPlaylists();
    IReadOnlyList<JellyfinPlaylistSummary> GetPlaylistsForUser(Guid userId);
    IReadOnlyList<JellyfinPlaylistHeader> GetAllPlaylistHeaders() =>
        GetAllPlaylists().Select(p => new JellyfinPlaylistHeader(p.Id, p.Name, p.OwnerUserId, p.Tracks.Count)).ToList();
    IReadOnlyList<JellyfinPlaylistHeader> GetPlaylistHeadersForUser(Guid userId) =>
        GetPlaylistsForUser(userId).Select(p => new JellyfinPlaylistHeader(p.Id, p.Name, p.OwnerUserId, p.Tracks.Count)).ToList();
    bool CanUserAccessPlaylist(Guid playlistId, Guid userId, bool requireEdit);
    JellyfinPlaylistSummary? GetPlaylist(Guid playlistId);
    IReadOnlyList<JellyfinAudioTrack> GetFavoriteAudioTracks(Guid userId);
    Task<string?> CreatePlaylistAsync(string name, Guid userId, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken);
    Task ReplacePlaylistTracksAsync(Guid playlistId, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken);
    bool DeletePlaylistOnly(Guid playlistId);
    Task TriggerLibraryRefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
