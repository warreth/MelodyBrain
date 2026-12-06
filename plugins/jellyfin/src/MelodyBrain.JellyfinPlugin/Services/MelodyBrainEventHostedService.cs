using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MelodyBrain.JellyfinPlugin.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Services;

/// <summary>
/// Hooks native Jellyfin session playback, favorite changes, and library item updates without polling or scanning.
/// </summary>
public sealed class MelodyBrainEventHostedService : IHostedService, IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IMelodyBrainClient _client;
    private readonly LibrarySyncCoordinator _syncCoordinator;
    private readonly PlaybackEventClassifier _classifier;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<MelodyBrainEventHostedService> _logger;

    private readonly object _debounceLock = new();
    private readonly HashSet<Guid> _pendingUpserts = new();
    private readonly HashSet<Guid> _pendingDeletes = new();
    private Timer? _debounceTimer;
    private int _disposed;

    public MelodyBrainEventHostedService(
        ISessionManager sessionManager,
        IUserDataManager userDataManager,
        ILibraryManager libraryManager,
        IMelodyBrainClient client,
        LibrarySyncCoordinator syncCoordinator,
        PlaybackEventClassifier classifier,
        Func<PluginConfiguration> getConfig,
        ILogger<MelodyBrainEventHostedService> logger)
    {
        _sessionManager = sessionManager;
        _userDataManager = userDataManager;
        _libraryManager = libraryManager;
        _client = client;
        _syncCoordinator = syncCoordinator;
        _classifier = classifier;
        _getConfig = getConfig;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _userDataManager.UserDataSaved += OnUserDataSaved;
        _libraryManager.ItemAdded += OnLibraryItemChanged;
        _libraryManager.ItemUpdated += OnLibraryItemChanged;
        _libraryManager.ItemRemoved += OnLibraryItemRemoved;

        // Register cleanly in the background on startup without delaying Jellyfin boot.
        _ = Task.Run(async () =>
        {
            try
            {
                var cfg = _getConfig();
                await _client.RegisterServerAsync(new HubServerRegisterRequest
                {
                    ServerId = cfg.NormalizedServerId(),
                    ServerType = "jellyfin",
                    ServerName = cfg.NormalizedServerName(),
                    PluginVersion = typeof(MelodyBrainEventHostedService).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                    Capabilities = ["events", "library_sync", "playlists_sync", "favorites_sync", "pending_playlist_actions"],
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Startup MelodyBrain registration skipped (non-fatal).");
            }
        }, CancellationToken.None);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        _libraryManager.ItemAdded -= OnLibraryItemChanged;
        _libraryManager.ItemUpdated -= OnLibraryItemChanged;
        _libraryManager.ItemRemoved -= OnLibraryItemRemoved;
        _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        var cfg = _getConfig();
        if (!cfg.EnableEventTracking || e.Item is not Audio audio)
        {
            return;
        }
        var userId = ResolveUserId(e.Users, e.Session?.UserId ?? Guid.Empty);
        var snapshot = ToSnapshot(audio, userId);
        var sessionKey = BuildSessionKey(e.PlaySessionId, e.DeviceId, userId);
        _classifier.RecordStart(sessionKey, snapshot);
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        if (!_getConfig().EnableEventTracking || e.Item is not Audio audio)
        {
            return;
        }
        var userId = ResolveUserId(e.Users, e.Session?.UserId ?? Guid.Empty);
        var sessionKey = BuildSessionKey(e.PlaySessionId, e.DeviceId, userId);
        _classifier.RecordProgress(sessionKey, e.PlaybackPositionTicks);
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        var cfg = _getConfig();
        if (!cfg.EnableEventTracking || e.Item is not Audio audio)
        {
            return;
        }
        var userId = ResolveUserId(e.Users, e.Session?.UserId ?? Guid.Empty);
        var sessionKey = BuildSessionKey(e.PlaySessionId, e.DeviceId, userId);
        var fallback = ToSnapshot(audio, userId);
        var ev = _classifier.CompleteAndClassify(
            sessionKey,
            fallback,
            e.PlaybackPositionTicks,
            e.PlayedToCompletion,
            cfg.NormalizedServerId());
        if (ev is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _client.SendEventAsync(ev, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to push playback event to MelodyBrain (non-fatal).");
            }
        }, CancellationToken.None);
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (e.SaveReason != UserDataSaveReason.UpdateUserRating || e.Item is not Audio || e.UserId == Guid.Empty)
        {
            return;
        }

        var userId = e.UserId;
        _ = Task.Run(async () =>
        {
            try
            {
                await _syncCoordinator.SyncFavoritesForUserAsync(userId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to push favorite change to MelodyBrain (non-fatal).");
            }
        }, CancellationToken.None);
    }

    private void OnLibraryItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (!_getConfig().EnableLibrarySync || e.Item is not Audio audio || audio.IsVirtualItem)
        {
            return;
        }
        lock (_debounceLock)
        {
            _pendingDeletes.Remove(audio.Id);
            _pendingUpserts.Add(audio.Id);
            ResetDebounceTimer();
        }
    }

    private void OnLibraryItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (!_getConfig().EnableLibrarySync || e.Item is not Audio audio)
        {
            return;
        }
        lock (_debounceLock)
        {
            _pendingUpserts.Remove(audio.Id);
            _pendingDeletes.Add(audio.Id);
            ResetDebounceTimer();
        }
    }

    private void ResetDebounceTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        _debounceTimer ??= new Timer(_ => _ = FlushIncrementalAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _debounceTimer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
    }

    private async Task FlushIncrementalAsync()
    {
        List<Guid> upsertIds;
        List<Guid> deleteIds;
        lock (_debounceLock)
        {
            upsertIds = _pendingUpserts.ToList();
            deleteIds = _pendingDeletes.ToList();
            _pendingUpserts.Clear();
            _pendingDeletes.Clear();
        }
        if (upsertIds.Count == 0 && deleteIds.Count == 0)
        {
            return;
        }

        try
        {
            var upserts = new List<JellyfinAudioTrack>(upsertIds.Count);
            foreach (var id in upsertIds)
            {
                if (_libraryManager.GetItemById(id) is Audio audio)
                {
                    var mapped = JellyfinServerBridge.MapAudio(audio);
                    if (mapped is not null)
                    {
                        upserts.Add(mapped);
                    }
                }
            }
            await _syncCoordinator.SyncIncrementalChangesAsync(upserts, deleteIds, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Incremental library sync failed (non-fatal).");
        }
    }

    private static Guid ResolveUserId(IReadOnlyList<Jellyfin.Data.Entities.User>? users, Guid sessionUserId)
    {
        if (users is { Count: > 0 })
        {
            return users[0].Id;
        }
        return sessionUserId;
    }

    private static string BuildSessionKey(string? playSessionId, string? deviceId, Guid userId)
    {
        if (!string.IsNullOrWhiteSpace(playSessionId))
        {
            return $"{userId:N}:{playSessionId}";
        }
        return $"{userId:N}:{deviceId ?? "session"}";
    }

    private static TrackSnapshot ToSnapshot(Audio audio, Guid userId)
    {
        string? mbid = null;
        audio.ProviderIds?.TryGetValue(nameof(MetadataProvider.MusicBrainzTrack), out mbid);
        int? dur = audio.RunTimeTicks is > 0
            ? (int)Math.Round(TimeSpan.FromTicks(audio.RunTimeTicks.Value).TotalSeconds)
            : null;
        return new TrackSnapshot(
            audio.Id.ToString("N"),
            userId == Guid.Empty ? "default" : userId.ToString("N"),
            audio.Artists.FirstOrDefault() ?? audio.AlbumArtists.FirstOrDefault() ?? string.Empty,
            audio.Name ?? string.Empty,
            mbid,
            dur);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _debounceTimer?.Dispose();
    }
}
