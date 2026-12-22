using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed class JellyfinInstantMixResolver : IInstantMixResolver
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;

    public JellyfinInstantMixResolver(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IDtoService dtoService)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
    }

    public IReadOnlyList<HubSeedInput> ResolveMixSeeds(Guid itemId, Guid userId)
    {
        if (itemId == Guid.Empty)
        {
            return Array.Empty<HubSeedInput>();
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return Array.Empty<HubSeedInput>();
        }

        var user = userId != Guid.Empty ? _userManager.GetUserById(userId) : null;

        if (item is Audio)
        {
            var authorized = GetAuthorizedTrack(itemId, userId);
            if (authorized is null)
            {
                return Array.Empty<HubSeedInput>();
            }
            return [ToSeed(authorized)];
        }

        IReadOnlyList<BaseItem> sourceItems;
        if (item is MusicArtist artist)
        {
            var q = user is not null
                ? new InternalItemsQuery(user) { ArtistIds = [artist.Id], IncludeItemTypes = [BaseItemKind.Audio], Recursive = true, Limit = 5 }
                : new InternalItemsQuery { ArtistIds = [artist.Id], IncludeItemTypes = [BaseItemKind.Audio], Recursive = true, Limit = 5 };
            sourceItems = _libraryManager.GetItemList(q);
            if (sourceItems.Count == 0 && !string.IsNullOrWhiteSpace(artist.Name))
            {
                return [new HubSeedInput { Artist = artist.Name, Query = artist.Name }];
            }
        }
        else if (item is MusicAlbum album)
        {
            var q = user is not null
                ? new InternalItemsQuery(user) { AlbumIds = [album.Id], IncludeItemTypes = [BaseItemKind.Audio], Recursive = true, Limit = 5 }
                : new InternalItemsQuery { AlbumIds = [album.Id], IncludeItemTypes = [BaseItemKind.Audio], Recursive = true, Limit = 5 };
            sourceItems = _libraryManager.GetItemList(q);
        }
        else if (item is Playlist playlist)
        {
            sourceItems = user is not null
                ? playlist.GetChildren(user, includeLinkedChildren: true, new InternalItemsQuery(user))
                : playlist.GetLinkedChildren();
        }
        else
        {
            return Array.Empty<HubSeedInput>();
        }

        return sourceItems
            .Select(JellyfinServerBridge.MapAudio)
            .Where(t => t is not null)
            .Cast<JellyfinAudioTrack>()
            .Take(5)
            .Select(ToSeed)
            .ToList();
    }

    public JellyfinAudioTrack? GetAuthorizedTrack(Guid trackId, Guid userId)
    {
        if (trackId == Guid.Empty)
        {
            return null;
        }
        var items = QueryAuthorizedAudio([trackId], userId);
        return items.Count > 0 ? JellyfinServerBridge.MapAudio(items[0]) : null;
    }

    public IReadOnlyList<JellyfinAudioTrack> ResolveTracksByIds(IEnumerable<Guid> trackIds, Guid userId)
    {
        var items = ResolveOrderedBaseItems(trackIds, userId);
        return items
            .Select(JellyfinServerBridge.MapAudio)
            .Where(t => t is not null)
            .Cast<JellyfinAudioTrack>()
            .ToList();
    }

    public object? BuildInstantMixResult(IEnumerable<Guid> trackIds, Guid userId)
        => BuildInstantMixResult(trackIds, userId, null);

    public object? BuildInstantMixResult(IEnumerable<Guid> trackIds, Guid userId, InstantMixDtoRequest? dtoRequest)
    {
        var ordered = ResolveOrderedBaseItems(trackIds, userId);
        if (ordered.Count == 0)
        {
            return null;
        }
        var user = userId != Guid.Empty ? _userManager.GetUserById(userId) : null;
        var dtos = _dtoService.GetBaseItemDtos(ordered, BuildDtoOptions(dtoRequest), user);
        return dtos.Count == 0 ? null : new QueryResult<BaseItemDto>(dtos);
    }

    public bool IsAudioTrack(Guid itemId, Guid userId)
    {
        if (itemId == Guid.Empty)
        {
            return false;
        }
        return _libraryManager.GetItemById(itemId) is Audio && GetAuthorizedTrack(itemId, userId) is not null;
    }

    public object? BuildSimilarAlbumsResult(
        Guid seedAlbumId,
        IEnumerable<Guid> similarTrackIds,
        Guid userId,
        int limit,
        IReadOnlyCollection<Guid>? excludeArtistIds,
        InstantMixDtoRequest? dtoRequest)
    {
        var orderedTracks = ResolveOrderedBaseItems(similarTrackIds, userId).OfType<Audio>().ToList();
        if (orderedTracks.Count == 0)
        {
            return null;
        }

        var albumIds = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var track in orderedTracks)
        {
            var albumId = track.AlbumEntity?.Id ?? Guid.Empty;
            if (albumId == Guid.Empty || albumId == seedAlbumId || !seen.Add(albumId))
            {
                continue;
            }
            albumIds.Add(albumId);
        }
        if (albumIds.Count == 0)
        {
            return null;
        }

        var user = userId != Guid.Empty ? _userManager.GetUserById(userId) : null;
        var query = user is not null
            ? new InternalItemsQuery(user)
            {
                ItemIds = albumIds.ToArray(),
                IncludeItemTypes = [BaseItemKind.MusicAlbum],
                ExcludeArtistIds = excludeArtistIds is { Count: > 0 } ? excludeArtistIds.ToArray() : [],
                IsVirtualItem = false,
            }
            : new InternalItemsQuery
            {
                ItemIds = albumIds.ToArray(),
                IncludeItemTypes = [BaseItemKind.MusicAlbum],
                ExcludeArtistIds = excludeArtistIds is { Count: > 0 } ? excludeArtistIds.ToArray() : [],
                IsVirtualItem = false,
            };

        var albums = _libraryManager.GetItemList(query);
        if (albums.Count == 0)
        {
            return null;
        }
        var byId = albums.ToDictionary(a => a.Id);
        var orderedAlbums = new List<BaseItem>();
        foreach (var id in albumIds)
        {
            if (byId.TryGetValue(id, out var found))
            {
                orderedAlbums.Add(found);
                if (orderedAlbums.Count >= Math.Max(1, limit))
                {
                    break;
                }
            }
        }
        if (orderedAlbums.Count == 0)
        {
            return null;
        }
        var dtos = _dtoService.GetBaseItemDtos(orderedAlbums, BuildDtoOptions(dtoRequest), user);
        return dtos.Count == 0 ? null : new QueryResult<BaseItemDto>(dtos);
    }

    public IReadOnlyList<JellyfinAudioTrack> SearchAuthorizedTracks(string query, Guid userId, int limit)
    {
        var term = (query ?? string.Empty).Trim();
        if (term.Length == 0)
        {
            return Array.Empty<JellyfinAudioTrack>();
        }
        var user = userId != Guid.Empty ? _userManager.GetUserById(userId) : null;
        var q = user is not null
            ? new InternalItemsQuery(user)
            {
                SearchTerm = term,
                IncludeItemTypes = [BaseItemKind.Audio],
                Recursive = true,
                IsVirtualItem = false,
                Limit = Math.Clamp(limit, 1, 100),
            }
            : new InternalItemsQuery
            {
                SearchTerm = term,
                IncludeItemTypes = [BaseItemKind.Audio],
                Recursive = true,
                IsVirtualItem = false,
                Limit = Math.Clamp(limit, 1, 100),
            };
        return _libraryManager.GetItemList(q)
            .Select(JellyfinServerBridge.MapAudio)
            .Where(t => t is not null)
            .Cast<JellyfinAudioTrack>()
            .ToList();
    }

    public IReadOnlyList<JellyfinAudioTrack> SearchAuthorizedTracks(string? title, string? artist, string? query, Guid userId, int limit)
    {
        var clamped = Math.Clamp(limit, 1, 100);
        var cleanTitle = (title ?? string.Empty).Trim();
        var cleanArtist = (artist ?? string.Empty).Trim();
        var cleanQuery = (query ?? string.Empty).Trim();
        if (cleanQuery.Length > 0 && cleanTitle.Length == 0 && cleanArtist.Length == 0)
        {
            return SearchAuthorizedTracks(cleanQuery, userId, clamped);
        }
        var searchTerm = cleanTitle.Length > 0 ? cleanTitle : (cleanArtist.Length > 0 ? cleanArtist : cleanQuery);
        if (searchTerm.Length == 0)
        {
            return Array.Empty<JellyfinAudioTrack>();
        }
        var candidates = SearchAuthorizedTracks(searchTerm, userId, Math.Min(100, Math.Max(clamped * 3, 30)));
        if (cleanArtist.Length > 0 && cleanTitle.Length > 0)
        {
            var filtered = candidates
                .Where(t => t.Artist.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase)
                            && t.Name.Contains(cleanTitle, StringComparison.OrdinalIgnoreCase))
                .Take(clamped)
                .ToList();
            if (filtered.Count > 0)
            {
                return filtered;
            }
        }
        return candidates.Take(clamped).ToList();
    }

    public Guid? TryFindArtistIdByName(string artistName, Guid userId)
    {
        var clean = (artistName ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            return null;
        }
        var user = userId != Guid.Empty ? _userManager.GetUserById(userId) : null;
        var q = user is not null
            ? new InternalItemsQuery(user) { Name = clean, IncludeItemTypes = [BaseItemKind.MusicArtist], Recursive = true, Limit = 1 }
            : new InternalItemsQuery { Name = clean, IncludeItemTypes = [BaseItemKind.MusicArtist], Recursive = true, Limit = 1 };
        var found = _libraryManager.GetItemList(q).FirstOrDefault();
        return found?.Id;
    }

    public string? TryGetArtistNameById(Guid artistId, Guid userId)
    {
        if (artistId == Guid.Empty)
        {
            return null;
        }
        var item = _libraryManager.GetItemById(artistId);
        return item is MusicArtist artist ? artist.Name : null;
    }

    private static DtoOptions BuildDtoOptions(InstantMixDtoRequest? dtoRequest)
    {
        var options = new DtoOptions
        {
            EnableImages = dtoRequest?.EnableImages ?? true,
            EnableUserData = dtoRequest?.EnableUserData ?? true,
        };
        if (dtoRequest?.ImageTypeLimit is > 0)
        {
            options.ImageTypeLimit = dtoRequest.ImageTypeLimit.Value;
        }
        if (dtoRequest?.Fields is { Length: > 0 } fields)
        {
            options.Fields = fields;
        }
        if (dtoRequest?.ImageTypes is { Length: > 0 } imageTypes)
        {
            options.ImageTypes = imageTypes;
        }
        return options;
    }

    private IReadOnlyList<BaseItem> ResolveOrderedBaseItems(IEnumerable<Guid> trackIds, Guid userId)
    {
        var orderedIds = trackIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (orderedIds.Length == 0)
        {
            return Array.Empty<BaseItem>();
        }
        var items = QueryAuthorizedAudio(orderedIds, userId);
        var byId = items.ToDictionary(item => item.Id);
        var result = new List<BaseItem>(orderedIds.Length);
        foreach (var id in orderedIds)
        {
            if (byId.TryGetValue(id, out var found))
            {
                result.Add(found);
            }
        }
        return result;
    }

    private IReadOnlyList<BaseItem> QueryAuthorizedAudio(Guid[] ids, Guid userId)
    {
        var user = userId != Guid.Empty ? _userManager.GetUserById(userId) : null;
        var query = user is not null
            ? new InternalItemsQuery(user)
            {
                ItemIds = ids,
                IncludeItemTypes = [BaseItemKind.Audio],
                IsVirtualItem = false,
            }
            : new InternalItemsQuery
            {
                ItemIds = ids,
                IncludeItemTypes = [BaseItemKind.Audio],
                IsVirtualItem = false,
            };
        return _libraryManager.GetItemList(query);
    }

    private static HubSeedInput ToSeed(JellyfinAudioTrack track) => new()
    {
        ServerItemId = track.Id.ToString("N"),
        Mbid = track.Mbid,
        Artist = track.Artist,
        Artists = track.Artists is { Count: > 1 } ? track.Artists.ToList() : null,
        Title = track.Name,
        Query = $"{track.Artist} {track.Name}".Trim(),
    };
}
