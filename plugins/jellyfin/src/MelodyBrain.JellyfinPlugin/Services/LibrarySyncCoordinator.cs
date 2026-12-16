using MelodyBrain.JellyfinPlugin.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed record SyncSummary(int TracksSynced, int PlaylistsSynced, int FavoriteUsersSynced);

/// <summary>
/// Coordinates read-only metadata push to MelodyBrain without touching disk or calling Jellyfin library scans.
/// </summary>
public sealed class LibrarySyncCoordinator
{
    private readonly IJellyfinBridge _bridge;
    private readonly IMelodyBrainClient _client;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<LibrarySyncCoordinator> _logger;

    public LibrarySyncCoordinator(
        IJellyfinBridge bridge,
        IMelodyBrainClient client,
        Func<PluginConfiguration> getConfig,
        ILogger<LibrarySyncCoordinator> logger)
    {
        _bridge = bridge;
        _client = client;
        _getConfig = getConfig;
        _logger = logger;
    }

    public async Task<SyncSummary> SyncAllAsync(CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        var serverId = cfg.NormalizedServerId();
        var pluginVersion = typeof(LibrarySyncCoordinator).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

        await _client.RegisterServerAsync(new HubServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = cfg.NormalizedServerName(),
            PluginVersion = pluginVersion,
            Capabilities =
            [
                "events",
                "library_sync",
                "playlists_sync",
                "favorites_sync",
                "pending_playlist_actions",
                "smart_queue",
                "smart_shuffle_live",
            ],
        }, cancellationToken).ConfigureAwait(false);

        var tracks = _bridge.GetAllAudioTracks();
        var batchSize = Math.Clamp(cfg.SyncBatchSize, 50, 1000);
        var syncedTracks = 0;

        if (tracks.Count == 0)
        {
            await _client.SyncLibraryAsync(new HubLibrarySyncRequest
            {
                ServerId = serverId,
                ReplaceAll = true,
                Items = new List<HubLibraryItemInput>(),
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var first = true;
            for (var i = 0; i < tracks.Count; i += batchSize)
            {
                var chunk = tracks.Skip(i).Take(batchSize).Select(t => new HubLibraryItemInput
                {
                    ServerItemId = t.Id.ToString("N"),
                    Mbid = t.Mbid,
                    Artist = t.Artist,
                    Title = t.Name,
                    Album = t.Album,
                    Year = t.Year,
                }).ToList();

                var resp = await _client.SyncLibraryAsync(new HubLibrarySyncRequest
                {
                    ServerId = serverId,
                    ReplaceAll = first,
                    Items = chunk,
                }, cancellationToken).ConfigureAwait(false);

                if (resp is null)
                {
                    if (first)
                    {
                        _logger.LogWarning("Aborting MelodyBrain library sync because initial replaceAll batch failed.");
                        break;
                    }
                    continue;
                }

                first = false;
                syncedTracks += chunk.Count;
            }
        }

        var playlists = _bridge.GetAllPlaylists();
        var syncPlaylistsReq = new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Playlists = playlists.Select(p => new HubPlaylistSyncItem
            {
                PlaylistId = p.Id.ToString("N"),
                Name = p.Name,
                Tracks = p.Tracks.Select(ToPlaylistTrackInput).ToList(),
            }).ToList(),
        };
        var playlistsOk = await _client.SyncPlaylistsAsync(syncPlaylistsReq, cancellationToken).ConfigureAwait(false);

        var users = _bridge.GetUsers();
        var favUsers = 0;
        foreach (var user in users)
        {
            var favs = _bridge.GetFavoriteAudioTracks(user.Id);
            var ok = await _client.SyncFavoritesAsync(new HubFavoritesSyncRequest
            {
                ServerId = serverId,
                UserId = user.Id.ToString("N"),
                Items = favs.Select(ToPlaylistTrackInput).ToList(),
            }, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                favUsers++;
            }
        }

        _logger.LogInformation(
            "MelodyBrain sync complete: {Tracks} tracks, {Playlists} playlists, {Users} users favorites",
            syncedTracks,
            playlistsOk ? playlists.Count : 0,
            favUsers);

        return new SyncSummary(syncedTracks, playlistsOk ? playlists.Count : 0, favUsers);
    }

    public async Task SyncIncrementalChangesAsync(
        IReadOnlyList<JellyfinAudioTrack> addedOrUpdated,
        IReadOnlyList<Guid> removedIds,
        CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        if (!cfg.EnableLibrarySync)
        {
            return;
        }
        var serverId = cfg.NormalizedServerId();

        if (addedOrUpdated.Count > 0)
        {
            await _client.SyncLibraryAsync(new HubLibrarySyncRequest
            {
                ServerId = serverId,
                ReplaceAll = false,
                Items = addedOrUpdated.Select(t => new HubLibraryItemInput
                {
                    ServerItemId = t.Id.ToString("N"),
                    Mbid = t.Mbid,
                    Artist = t.Artist,
                    Title = t.Name,
                    Album = t.Album,
                    Year = t.Year,
                }).ToList(),
            }, cancellationToken).ConfigureAwait(false);
        }

        if (removedIds.Count > 0)
        {
            await _client.DeleteLibraryItemsAsync(new HubLibraryDeleteRequest
            {
                ServerId = serverId,
                ServerItemIds = removedIds.Select(id => id.ToString("N")).ToList(),
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SyncFavoritesForUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var cfg = _getConfig();
        if (!cfg.EnableLibrarySync && !cfg.EnableEventTracking)
        {
            return;
        }
        var favs = _bridge.GetFavoriteAudioTracks(userId);
        await _client.SyncFavoritesAsync(new HubFavoritesSyncRequest
        {
            ServerId = cfg.NormalizedServerId(),
            UserId = userId.ToString("N"),
            Items = favs.Select(ToPlaylistTrackInput).ToList(),
        }, cancellationToken).ConfigureAwait(false);
    }

    private static HubPlaylistTrackInput ToPlaylistTrackInput(JellyfinAudioTrack t) => new()
    {
        ServerItemId = t.Id.ToString("N"),
        Mbid = t.Mbid,
        Artist = t.Artist,
        Title = t.Name,
    };
}
