using MelodyBrain.JellyfinPlugin.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed record SyncSummary(int TracksSynced, int PlaylistsSynced, int FavoriteUsersSynced);

public sealed record SyncStatusSnapshot(
    bool IsRunning,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    SyncSummary? LastSummary,
    int LastPendingActionsApplied,
    string? LastError);

/// <summary>
/// Coordinates read-only metadata push to MelodyBrain without touching disk or calling Jellyfin library scans.
/// </summary>
public sealed class LibrarySyncCoordinator
{
    private readonly IJellyfinBridge _bridge;
    private readonly IMelodyBrainClient _client;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<LibrarySyncCoordinator> _logger;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly object _statusLock = new();
    private bool _isRunning;
    private DateTimeOffset? _startedAtUtc;
    private DateTimeOffset? _completedAtUtc;
    private SyncSummary? _lastSummary;
    private int _lastPendingActionsApplied;
    private string? _lastError;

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

    public SyncStatusSnapshot GetStatus()
    {
        lock (_statusLock)
        {
            return new SyncStatusSnapshot(
                _isRunning,
                _startedAtUtc,
                _completedAtUtc,
                _lastSummary,
                _lastPendingActionsApplied,
                _lastError);
        }
    }

    public bool TryStartBackgroundSync(Func<CancellationToken, Task<int>>? applyPendingActions = null)
    {
        if (!_syncGate.Wait(0))
        {
            return false;
        }

        lock (_statusLock)
        {
            _isRunning = true;
            _startedAtUtc = DateTimeOffset.UtcNow;
            _lastError = null;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteHeldSyncAsync(applyPendingActions, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background MelodyBrain sync failed.");
            }
            finally
            {
                _syncGate.Release();
            }
        }, CancellationToken.None);

        return true;
    }

    public Task<SyncSummary> SyncAllAsync(CancellationToken cancellationToken) =>
        SyncAllCoreAsync(null, cancellationToken);

    public async Task<(SyncSummary Summary, int PendingActionsApplied)> SyncAndApplyAsync(
        Func<CancellationToken, Task<int>> applyPendingActions,
        CancellationToken cancellationToken)
    {
        await SyncAllCoreAsync(applyPendingActions, cancellationToken).ConfigureAwait(false);
        var snap = GetStatus();
        return (snap.LastSummary ?? new SyncSummary(0, 0, 0), snap.LastPendingActionsApplied);
    }

    private async Task<SyncSummary> SyncAllCoreAsync(
        Func<CancellationToken, Task<int>>? applyPendingActions,
        CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_statusLock)
            {
                _isRunning = true;
                _startedAtUtc = DateTimeOffset.UtcNow;
                _lastError = null;
            }
            return await ExecuteHeldSyncAsync(applyPendingActions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<SyncSummary> ExecuteHeldSyncAsync(
        Func<CancellationToken, Task<int>>? applyPendingActions,
        CancellationToken cancellationToken)
    {
        try
        {
            var summary = await RunSyncAllStepsAsync(cancellationToken).ConfigureAwait(false);
            var applied = applyPendingActions is not null
                ? await applyPendingActions(cancellationToken).ConfigureAwait(false)
                : 0;
            lock (_statusLock)
            {
                _isRunning = false;
                _completedAtUtc = DateTimeOffset.UtcNow;
                _lastSummary = summary;
                _lastPendingActionsApplied = applied;
                _lastError = null;
            }
            return summary;
        }
        catch (Exception ex)
        {
            lock (_statusLock)
            {
                _isRunning = false;
                _completedAtUtc = DateTimeOffset.UtcNow;
                _lastError = ex.Message;
            }
            throw;
        }
    }

    private async Task<SyncSummary> RunSyncAllStepsAsync(CancellationToken cancellationToken)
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
                var end = Math.Min(i + batchSize, tracks.Count);
                var chunk = new List<HubLibraryItemInput>(end - i);
                for (var j = i; j < end; j++)
                {
                    var t = tracks[j];
                    chunk.Add(new HubLibraryItemInput
                    {
                        ServerItemId = t.Id.ToString("N"),
                        Mbid = t.Mbid,
                        Isrc = t.Isrc,
                        Artist = t.Artist,
                        Title = t.Name,
                        Album = t.Album,
                        Year = t.Year,
                    });
                }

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
                    Isrc = t.Isrc,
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
