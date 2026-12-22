namespace MelodyBrain.JellyfinPlugin.Services;

/// <summary>
/// Resolves Jellyfin library items, user visibility, and BaseItemDto QueryResult responses
/// for InstantMix interception and client compatibility endpoints.
/// </summary>
public interface IInstantMixResolver
{
    IReadOnlyList<HubSeedInput> ResolveMixSeeds(Guid itemId, Guid userId);
    JellyfinAudioTrack? GetAuthorizedTrack(Guid trackId, Guid userId);
    IReadOnlyList<JellyfinAudioTrack> ResolveTracksByIds(IEnumerable<Guid> trackIds, Guid userId);
    object? BuildInstantMixResult(IEnumerable<Guid> trackIds, Guid userId);
    IReadOnlyList<JellyfinAudioTrack> SearchAuthorizedTracks(string query, Guid userId, int limit) => Array.Empty<JellyfinAudioTrack>();
}
