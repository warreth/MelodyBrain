using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Configuration;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Providers;

/// <summary>
/// Feeds Jellyfin's native "More Like This" row from MelodyBrain while failing open when offline.
/// </summary>
public sealed class MelodyBrainSimilarItemsProvider :
    ILocalSimilarItemsProvider<Audio>,
    ILocalSimilarItemsProvider<MusicAlbum>,
    ILocalSimilarItemsProvider<MusicArtist>,
    ILocalSimilarItemsProvider<Playlist>
{
    private readonly IMelodyBrainClient _client;
    private readonly ILibraryManager _libraryManager;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<MelodyBrainSimilarItemsProvider> _logger;

    public MelodyBrainSimilarItemsProvider(
        IMelodyBrainClient client,
        ILibraryManager libraryManager,
        Func<PluginConfiguration> getConfig,
        ILogger<MelodyBrainSimilarItemsProvider> logger)
    {
        _client = client;
        _libraryManager = libraryManager;
        _getConfig = getConfig;
        _logger = logger;
    }

    public string Name => "MelodyBrain";

    public MetadataPluginType Type => MetadataPluginType.LocalSimilarityProvider;

    public bool Supports(Type itemType)
        => typeof(Audio).IsAssignableFrom(itemType)
           || typeof(MusicAlbum).IsAssignableFrom(itemType)
           || typeof(MusicArtist).IsAssignableFrom(itemType)
           || typeof(Playlist).IsAssignableFrom(itemType);

    public Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(BaseItem item, SimilarItemsQuery query, CancellationToken cancellationToken)
        => item switch
        {
            Audio song => GetSimilarItemsAsync(song, query, cancellationToken),
            MusicAlbum album => GetSimilarItemsAsync(album, query, cancellationToken),
            MusicArtist artist => GetSimilarItemsAsync(artist, query, cancellationToken),
            Playlist playlist => GetSimilarItemsAsync(playlist, query, cancellationToken),
            _ => Task.FromResult<IReadOnlyList<BaseItem>>(Array.Empty<BaseItem>()),
        };

    public async Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(Audio item, SimilarItemsQuery query, CancellationToken cancellationToken)
    {
        var track = JellyfinServerBridge.MapAudio(item);
        if (track is null)
        {
            return Array.Empty<BaseItem>();
        }
        var ids = await SimilarTrackIdsAsync([ToSeed(track)], Limit(query), query.User?.Id ?? Guid.Empty, cancellationToken).ConfigureAwait(false);
        ids.Remove(item.Id);
        return Resolve(ids, BaseItemKind.Audio, query);
    }

    public async Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(MusicArtist item, SimilarItemsQuery query, CancellationToken cancellationToken)
    {
        var seed = new HubSeedInput { Artist = item.Name, Query = item.Name };
        var ids = await SimilarTrackIdsAsync([seed], Math.Min(100, Limit(query) * 4), query.User?.Id ?? Guid.Empty, cancellationToken).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return Array.Empty<BaseItem>();
        }
        var tracks = _libraryManager.GetItemList(new InternalItemsQuery(query.User)
        {
            ItemIds = ids.ToArray(),
            IncludeItemTypes = [BaseItemKind.Audio],
            DtoOptions = query.DtoOptions ?? new DtoOptions(),
        });
        var artistNames = Order(tracks, ids)
            .OfType<Audio>()
            .SelectMany(t => t.Artists ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name)
                           && !string.Equals(name.Trim(), item.Name?.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Limit(query) * 2)
            .ToList();
        var artistIds = new List<Guid>();
        foreach (var name in artistNames)
        {
            var found = _libraryManager.GetItemList(new InternalItemsQuery(query.User)
            {
                Name = name,
                IncludeItemTypes = [BaseItemKind.MusicArtist],
                Recursive = true,
                Limit = 1,
            }).FirstOrDefault();
            if (found is not null && found.Id != Guid.Empty && found.Id != item.Id && !artistIds.Contains(found.Id))
            {
                artistIds.Add(found.Id);
                if (artistIds.Count >= Limit(query))
                {
                    break;
                }
            }
        }
        return Resolve(artistIds, BaseItemKind.MusicArtist, query);
    }

    public async Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(MusicAlbum item, SimilarItemsQuery query, CancellationToken cancellationToken)
    {
        var seed = FirstAudio(item, query.User);
        if (seed is null)
        {
            return Array.Empty<BaseItem>();
        }
        var track = JellyfinServerBridge.MapAudio(seed);
        if (track is null)
        {
            return Array.Empty<BaseItem>();
        }
        var trackIds = await SimilarTrackIdsAsync([ToSeed(track)], Math.Min(100, Limit(query) * 4), query.User?.Id ?? Guid.Empty, cancellationToken).ConfigureAwait(false);
        if (trackIds.Count == 0)
        {
            return Array.Empty<BaseItem>();
        }
        var tracks = _libraryManager.GetItemList(new InternalItemsQuery(query.User)
        {
            ItemIds = trackIds.ToArray(),
            IncludeItemTypes = [BaseItemKind.Audio],
            DtoOptions = query.DtoOptions ?? new DtoOptions(),
        });
        var albumIds = Order(tracks, trackIds)
            .OfType<Audio>()
            .Select(t => t.AlbumEntity?.Id ?? Guid.Empty)
            .Where(id => id != Guid.Empty && id != item.Id)
            .Distinct()
            .ToList();
        return Resolve(albumIds, BaseItemKind.MusicAlbum, query);
    }

    public async Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(Playlist item, SimilarItemsQuery query, CancellationToken cancellationToken)
    {
        var seed = FirstAudio(item, query.User);
        if (seed is null)
        {
            return Array.Empty<BaseItem>();
        }
        var track = JellyfinServerBridge.MapAudio(seed);
        if (track is null)
        {
            return Array.Empty<BaseItem>();
        }
        var ids = await SimilarTrackIdsAsync([ToSeed(track)], Limit(query), query.User?.Id ?? Guid.Empty, cancellationToken).ConfigureAwait(false);
        return Resolve(ids, BaseItemKind.Audio, query);
    }

    private async Task<List<Guid>> SimilarTrackIdsAsync(
        IReadOnlyList<HubSeedInput> seeds,
        int limit,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        if (!cfg.EnableInstantMix || seeds.Count == 0)
        {
            return new List<Guid>();
        }
        try
        {
            var res = await _client.RecommendSimilarAsync(new HubSimilarRequest
            {
                ServerId = cfg.NormalizedServerId(),
                UserId = userId != Guid.Empty ? userId.ToString("N") : null,
                Seeds = seeds.ToList(),
                LibraryOnly = true,
                IncludeMissing = false,
                Limit = Math.Clamp(limit, 1, 100),
                PrefetchMissingCount = 3,
                RequestSource = "jellyfin_more_like_this",
            }, cancellationToken).ConfigureAwait(false);
            return (res?.Items ?? new List<HubRecommendItem>())
                .Select(i => Guid.TryParse(i.ServerItemId, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .Distinct()
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "MelodyBrain More Like This lookup failed (failing open).");
            return new List<Guid>();
        }
    }

    private IReadOnlyList<BaseItem> Resolve(List<Guid> ids, BaseItemKind kind, SimilarItemsQuery query)
    {
        if (ids.Count == 0)
        {
            return Array.Empty<BaseItem>();
        }
        var items = _libraryManager.GetItemList(new InternalItemsQuery(query.User)
        {
            ItemIds = ids.ToArray(),
            IncludeItemTypes = [kind],
            ExcludeItemIds = query.ExcludeItemIds.ToArray(),
            ExcludeArtistIds = query.ExcludeArtistIds.ToArray(),
            DtoOptions = query.DtoOptions ?? new DtoOptions(),
        });
        return Order(items, ids).Take(Limit(query)).ToList();
    }

    private static int Limit(SimilarItemsQuery query) => Math.Max(1, query.Limit ?? 25);

    private static Audio? FirstAudio(Folder folder, User? user)
        => user is null ? null : folder.GetChildren(user, true).OfType<Audio>().FirstOrDefault();

    private static IReadOnlyList<BaseItem> Order(IReadOnlyList<BaseItem> items, List<Guid> ids)
        => items.OrderBy(item => ids.IndexOf(item.Id)).ToList();

    private static HubSeedInput ToSeed(JellyfinAudioTrack track) => new()
    {
        ServerItemId = track.Id.ToString("N"),
        Mbid = track.Mbid,
        Artist = track.Artist,
        Title = track.Name,
        Query = $"{track.Artist} {track.Name}".Trim(),
    };
}
