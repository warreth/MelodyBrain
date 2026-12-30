using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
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
    private readonly LiveQueueOrchestrator? _liveQueue;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<MelodyBrainEventHostedService> _logger;

    private readonly object _debounceLock = new();
    private readonly HashSet<Guid> _pendingUpserts = new();
    private readonly HashSet<Guid> _pendingDeletes = new();
    private readonly HashSet<Guid> _pendingFavoriteUsers = new();
    private readonly Dictionary<(Guid UserId, Guid ItemId), bool> _knownFavorites = new();
    private readonly Dictionary<string, (DateTimeOffset LastQueueTickUtc, DateTimeOffset LastNowPlayingPushUtc, bool LastPaused, Guid LastItemId)> _sessionPushState = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _sessionPushGates = new(StringComparer.Ordinal);
    private Timer? _debounceTimer;
    private Timer? _favoritesTimer;
    private int _disposed;

    public MelodyBrainEventHostedService(
        ISessionManager sessionManager,
        IUserDataManager userDataManager,
        ILibraryManager libraryManager,
        IMelodyBrainClient client,
        LibrarySyncCoordinator syncCoordinator,
        PlaybackEventClassifier classifier,
        Func<PluginConfiguration> getConfig,
        ILogger<MelodyBrainEventHostedService> logger,
        LiveQueueOrchestrator? liveQueue = null)
    {
        _sessionManager = sessionManager;
        _userDataManager = userDataManager;
        _libraryManager = libraryManager;
        _client = client;
        _syncCoordinator = syncCoordinator;
        _classifier = classifier;
        _liveQueue = liveQueue;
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
                    PluginVersion = typeof(MelodyBrainEventHostedService).Assembly.GetName().Version?.ToString(3) ?? "0.2.0",
                    Capabilities = ["events", "library_sync", "playlists_sync", "favorites_sync", "pending_playlist_actions", "smart_queue", "smart_shuffle_live"],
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
        lock (_debounceLock)
        {
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _favoritesTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        return Task.CompletedTask;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is not Audio audio)
        {
            return;
        }
        var cfg = _getConfig();
        var userId = ResolveUserId(e.Users, e.Session?.UserId ?? Guid.Empty);
        if (cfg.EnableEventTracking)
        {
            var snapshot = ToSnapshot(audio, userId);
            var sessionKey = BuildSessionKey(e.PlaySessionId, e.DeviceId, userId, audio.Id);
            _classifier.RecordStart(sessionKey, snapshot);
        }

        if (_liveQueue is not null && e.Session is not null)
        {
            var queueSnapshot = BuildLiveSnapshot(e.Session, audio, userId, e.PlaybackPositionTicks ?? 0, e.IsPaused);
            lock (_debounceLock)
            {
                _sessionPushState[queueSnapshot.SessionId] = (DateTimeOffset.MinValue, DateTimeOffset.UtcNow, queueSnapshot.IsPaused, audio.Id);
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await PushNowPlayingAsync(queueSnapshot, audio, isPlaying: true, CancellationToken.None).ConfigureAwait(false);
                    await _liveQueue.OnPlaybackStartAsync(queueSnapshot, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Live Smart Shuffle start hook failed (non-fatal).");
                }
            }, CancellationToken.None);
        }
        else if (e.Session is not null)
        {
            var queueSnapshot = BuildLiveSnapshot(e.Session, audio, userId, e.PlaybackPositionTicks ?? 0, e.IsPaused);
            _ = Task.Run(() => PushNowPlayingAsync(queueSnapshot, audio, isPlaying: true, CancellationToken.None), CancellationToken.None);
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is not Audio audio)
        {
            return;
        }
        var userId = ResolveUserId(e.Users, e.Session?.UserId ?? Guid.Empty);
        if (_getConfig().EnableEventTracking)
        {
            var sessionKey = BuildSessionKey(e.PlaySessionId, e.DeviceId, userId, audio.Id);
            _classifier.RecordProgress(sessionKey, e.PlaybackPositionTicks);
        }

        if (e.Session is not null)
        {
            var now = DateTimeOffset.UtcNow;
            var isPaused = e.IsPaused || (e.Session.PlayState?.IsPaused ?? false);
            var shouldRunQueue = false;
            var shouldPushNowPlaying = false;
            lock (_debounceLock)
            {
                _sessionPushState.TryGetValue(e.Session.Id, out var prev);
                if (now - prev.LastQueueTickUtc >= TimeSpan.FromSeconds(3))
                {
                    shouldRunQueue = _liveQueue is not null;
                    prev.LastQueueTickUtc = now;
                }
                if (prev.LastItemId != audio.Id
                    || prev.LastPaused != isPaused
                    || now - prev.LastNowPlayingPushUtc >= TimeSpan.FromSeconds(5))
                {
                    shouldPushNowPlaying = true;
                    prev.LastNowPlayingPushUtc = now;
                    prev.LastPaused = isPaused;
                    prev.LastItemId = audio.Id;
                }
                _sessionPushState[e.Session.Id] = prev;
            }
            if (shouldRunQueue || shouldPushNowPlaying)
            {
                var queueSnapshot = BuildLiveSnapshot(e.Session, audio, userId, e.PlaybackPositionTicks ?? 0, e.IsPaused);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (shouldPushNowPlaying)
                        {
                            await PushNowPlayingAsync(queueSnapshot, audio, isPlaying: true, CancellationToken.None).ConfigureAwait(false);
                        }
                        if (shouldRunQueue && _liveQueue is not null)
                        {
                            await _liveQueue.OnPlaybackProgressAsync(queueSnapshot, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Live Smart Queue progress hook failed (non-fatal).");
                    }
                }, CancellationToken.None);
            }
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Session is not null)
        {
            lock (_debounceLock)
            {
                _sessionPushState.Remove(e.Session.Id);
            }
            _liveQueue?.OnPlaybackStopped(e.Session.Id, e.PlayedToCompletion);
            var stoppedServerId = _getConfig().NormalizedServerId();
            var stoppedSessionId = e.Session.Id;
            var stoppedItemId = (e.Item as Audio)?.Id;
            var stoppedUserId = ResolveUserId(e.Users, e.Session.UserId);
            var stoppedDeviceId = e.Session.DeviceId;
            var stoppedClientName = e.Session.Client;
            LiveQueueOrchestrator.ExternalQueueClientRecord? activeRadio = null;
            DateTimeOffset? activeRadioExpires = null;
            if (_liveQueue is not null)
            {
                if (_liveQueue.TryGetActiveExternalQueueClient(stoppedUserId, stoppedDeviceId, stoppedClientName, out var radioRec))
                {
                    activeRadio = radioRec;
                    activeRadioExpires = radioRec.SeenAtUtc.AddMinutes(15);
                }
                else if (_liveQueue.TryGetIgnoredPlayLastDevice(stoppedUserId, stoppedDeviceId, stoppedClientName, out var ignoredRec))
                {
                    activeRadio = ignoredRec;
                    activeRadioExpires = ignoredRec.SeenAtUtc.AddMinutes(30);
                }
            }
            var gate = _sessionPushGates.GetOrAdd(stoppedSessionId, _ => new SemaphoreSlim(1, 1));
            _ = Task.Run(async () =>
            {
                await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    await _client.SendNowPlayingAsync(new HubNowPlayingRequest
                    {
                        ServerId = stoppedServerId,
                        SessionId = stoppedSessionId,
                        ItemId = stoppedItemId.HasValue && stoppedItemId.Value != Guid.Empty ? stoppedItemId.Value.ToString("N") : null,
                        IsPlaying = false,
                        ClientRadioActive = activeRadio is not null,
                        ClientRadioClientName = activeRadio?.ClientName,
                        ClientRadioSource = activeRadio?.Source,
                        ClientRadioExpiresAt = activeRadioExpires,
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Non-fatal UI status update.
                }
                finally
                {
                    gate.Release();
                }
            }, CancellationToken.None);
        }
        var cfg = _getConfig();
        if (!cfg.EnableEventTracking || e.Item is not Audio audio)
        {
            return;
        }
        var userId = ResolveUserId(e.Users, e.Session?.UserId ?? Guid.Empty);
        var sessionKey = BuildSessionKey(e.PlaySessionId, e.DeviceId, userId, audio.Id);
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
        if ((e.SaveReason != UserDataSaveReason.UpdateUserRating && e.SaveReason != UserDataSaveReason.UpdateUserData)
            || e.Item is not Audio audio
            || e.UserId == Guid.Empty)
        {
            return;
        }

        var isFav = e.UserData?.IsFavorite ?? false;
        lock (_debounceLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            var key = (e.UserId, audio.Id);
            var hasPrior = _knownFavorites.TryGetValue(key, out var priorFav);
            if (_knownFavorites.Count >= 10000)
            {
                _knownFavorites.Clear();
            }
            _knownFavorites[key] = isFav;

            if (hasPrior && priorFav == isFav)
            {
                return;
            }
            // UpdateUserData fires on play counts/positions too. Only trigger a full recursive
            // favorites sync when the user explicitly toggles rating, or when a previously seen
            // item flips IsFavorite. First-time sighting of a non-favorited track just seeds state.
            if (e.SaveReason == UserDataSaveReason.UpdateUserData && !hasPrior && !isFav)
            {
                return;
            }
            _pendingFavoriteUsers.Add(e.UserId);
            _favoritesTimer ??= new Timer(_ => _ = FlushFavoritesAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _favoritesTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        }
    }

    private async Task PushNowPlayingAsync(SessionPlaybackSnapshot snapshot, Audio audio, bool isPlaying, CancellationToken ct)
    {
        var gate = _sessionPushGates.GetOrAdd(snapshot.SessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var serverId = _getConfig().NormalizedServerId();
            LiveQueueOrchestrator.ExternalQueueClientRecord? activeRadio = null;
            DateTimeOffset? activeRadioExpires = null;
            if (_liveQueue is not null)
            {
                if (_liveQueue.TryGetActiveExternalQueueClient(snapshot.UserId, snapshot.DeviceId, snapshot.ClientName, out var radioRec))
                {
                    activeRadio = radioRec;
                    activeRadioExpires = radioRec.SeenAtUtc.AddMinutes(15);
                }
                else if (_liveQueue.TryGetIgnoredPlayLastDevice(snapshot.UserId, snapshot.DeviceId, snapshot.ClientName, out var ignoredRec))
                {
                    activeRadio = ignoredRec;
                    activeRadioExpires = ignoredRec.SeenAtUtc.AddMinutes(30);
                }
            }
            var res = await _client.SendNowPlayingAsync(new HubNowPlayingRequest
            {
                ServerId = serverId,
                SessionId = snapshot.SessionId,
                UserId = snapshot.UserId == Guid.Empty ? null : snapshot.UserId.ToString("N"),
                ClientName = snapshot.ClientName,
                DeviceId = snapshot.DeviceId,
                ItemId = snapshot.ItemId.ToString("N"),
                Artist = snapshot.Artist,
                Title = snapshot.Title,
                Album = audio.Album,
                IsPlaying = isPlaying,
                IsPaused = snapshot.IsPaused,
                PositionMs = snapshot.PositionTicks / TimeSpan.TicksPerMillisecond,
                DurationMs = snapshot.RunTimeTicks > 0 ? snapshot.RunTimeTicks / TimeSpan.TicksPerMillisecond : null,
                ClientRadioActive = activeRadio is not null,
                ClientRadioClientName = activeRadio?.ClientName,
                ClientRadioSource = activeRadio?.Source,
                ClientRadioExpiresAt = activeRadioExpires,
            }, ct).ConfigureAwait(false);

            if (res?.WantsArtwork == true && isPlaying)
            {
                await TryUploadArtworkAsync(serverId, audio, snapshot.ItemId.ToString("N"), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Now Playing push failed (non-fatal).");
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task TryUploadArtworkAsync(string serverId, Audio audio, string itemId, CancellationToken ct)
    {
        const int maxBytes = 2 * 1024 * 1024;
        try
        {
            var path = audio.GetImagePath(ImageType.Primary);
            if (string.IsNullOrWhiteSpace(path) && audio.AlbumEntity is not null)
            {
                path = audio.AlbumEntity.GetImagePath(ImageType.Primary);
            }
            if (string.IsNullOrWhiteSpace(path) && audio.ParentId != Guid.Empty)
            {
                path = _libraryManager.GetItemById(audio.ParentId)?.GetImagePath(ImageType.Primary);
            }
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > maxBytes)
            {
                return;
            }
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var mime = ext switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".jpg" or ".jpeg" => "image/jpeg",
                _ => null,
            };
            if (mime is null)
            {
                return;
            }
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            await _client.SendNowPlayingArtworkAsync(new HubNowPlayingArtworkRequest
            {
                ServerId = serverId,
                ItemId = itemId,
                ContentType = mime,
                Base64 = Convert.ToBase64String(bytes),
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "On-demand artwork upload skipped (non-fatal).");
        }
    }

    private async Task FlushFavoritesAsync()
    {
        List<Guid> userIds;
        lock (_debounceLock)
        {
            userIds = _pendingFavoriteUsers.ToList();
            _pendingFavoriteUsers.Clear();
        }
        foreach (var userId in userIds)
        {
            try
            {
                await _syncCoordinator.SyncFavoritesForUserAsync(userId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to push favorite change to MelodyBrain (non-fatal).");
            }
        }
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

    private static Guid ResolveUserId(
        IReadOnlyList<Jellyfin.Database.Implementations.Entities.User>? users,
        Guid sessionUserId)
    {
        if (users is { Count: > 0 })
        {
            return users[0].Id;
        }
        return sessionUserId;
    }

    private static string BuildSessionKey(string? playSessionId, string? deviceId, Guid userId, Guid itemId)
    {
        if (!string.IsNullOrWhiteSpace(playSessionId))
        {
            return $"{userId:N}:{playSessionId}";
        }
        return $"{userId:N}:{deviceId ?? "session"}:{itemId:N}";
    }

    private static SessionPlaybackSnapshot BuildLiveSnapshot(
        SessionInfo session,
        Audio audio,
        Guid userId,
        long positionTicks,
        bool isPaused)
    {
        string? mbid = null;
        audio.ProviderIds?.TryGetValue(nameof(MetadataProvider.MusicBrainzTrack), out mbid);
        var queue = session.NowPlayingQueue;
        var queueIds = new List<Guid>(queue?.Count ?? 0);
        if (queue is not null)
        {
            for (var i = 0; i < queue.Count; i++)
            {
                queueIds.Add(queue[i].Id);
            }
        }
        var queueIndex = ResolveQueueIndex(queue, audio.Id, session.PlaylistItemId);
        var isShuffled = session.PlayState?.PlaybackOrder == PlaybackOrder.Shuffle;
        return new SessionPlaybackSnapshot(
            session.Id,
            userId,
            audio.Id,
            mbid,
            audio.Artists.FirstOrDefault() ?? audio.AlbumArtists.FirstOrDefault() ?? string.Empty,
            audio.Name ?? string.Empty,
            positionTicks,
            audio.RunTimeTicks ?? 0,
            isPaused || (session.PlayState?.IsPaused ?? false),
            session.SupportsMediaControl,
            isShuffled,
            queueIds,
            queueIndex,
            session.Client,
            session.DeviceId);
    }

    public static int ResolveQueueIndex(
        IReadOnlyList<QueueItem>? queue,
        Guid audioId,
        string? sessionPlaylistItemId)
    {
        if (queue is null || queue.Count == 0)
        {
            return -1;
        }

        var fallbackIndex = -1;
        for (var i = 0; i < queue.Count; i++)
        {
            var qItem = queue[i];
            if (qItem.Id != audioId)
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(sessionPlaylistItemId)
                && string.Equals(qItem.PlaylistItemId, sessionPlaylistItemId, StringComparison.Ordinal))
            {
                return i;
            }
            if (fallbackIndex < 0)
            {
                fallbackIndex = i;
            }
        }
        return fallbackIndex;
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
        lock (_debounceLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _favoritesTimer?.Dispose();
            _favoritesTimer = null;
        }
    }
}
