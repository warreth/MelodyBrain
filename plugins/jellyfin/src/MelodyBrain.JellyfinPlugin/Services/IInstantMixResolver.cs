using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed record InstantMixDtoRequest(
    ItemFields[]? Fields = null,
    bool EnableImages = true,
    int? ImageTypeLimit = null,
    ImageType[]? ImageTypes = null,
    bool EnableUserData = true);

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
    object? BuildInstantMixResult(IEnumerable<Guid> trackIds, Guid userId, InstantMixDtoRequest? dtoRequest)
        => BuildInstantMixResult(trackIds, userId);
    bool IsAudioTrack(Guid itemId, Guid userId) => GetAuthorizedTrack(itemId, userId) is not null;
    object? BuildSimilarAlbumsResult(
        Guid seedAlbumId,
        IEnumerable<Guid> similarTrackIds,
        Guid userId,
        int limit,
        IReadOnlyCollection<Guid>? excludeArtistIds,
        InstantMixDtoRequest? dtoRequest) => null;
    IReadOnlyList<JellyfinAudioTrack> SearchAuthorizedTracks(string query, Guid userId, int limit)
        => Array.Empty<JellyfinAudioTrack>();
    IReadOnlyList<JellyfinAudioTrack> SearchAuthorizedTracks(string? title, string? artist, string? query, Guid userId, int limit)
    {
        var combined = !string.IsNullOrWhiteSpace(query)
            ? query.Trim()
            : $"{artist} {title}".Trim();
        return combined.Length == 0 ? Array.Empty<JellyfinAudioTrack>() : SearchAuthorizedTracks(combined, userId, limit);
    }
    Guid? TryFindArtistIdByName(string artistName, Guid userId) => null;
    string? TryGetArtistNameById(Guid artistId, Guid userId) => null;
}
