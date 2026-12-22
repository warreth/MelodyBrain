using System.Collections.Concurrent;
using MediaBrowser.Model.Session;
using MelodyBrain.JellyfinPlugin.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed record SessionPlaybackSnapshot(
    string SessionId,
    Guid UserId,
    Guid ItemId,
    string? Mbid,
    string Artist,
    string Title,
    long PositionTicks,
    long RunTimeTicks,
    bool IsPaused,
    bool SupportsMediaControl,
    bool IsShuffled,
    IReadOnlyList<Guid> QueueItemIds,
    int QueueIndex,
    string? ClientName = null);

/// <summary>
/// Drives Live Smart Queue (Autoplay via PlayLast) and Live Smart Shuffle (PlayNext/PlayLast)
/// against controllable Jellyfin sessions while failing open if MelodyBrain is offline.
/// </summary>
public sealed class LiveQueueOrchestrator
{
    private sealed class SessionQueueState
    {
        public object Sync { get; } = new();
        public HashSet<Guid> InjectedItemIds { get; } = new();
        public Guid LastAutoplaySeedId { get; set; }
        public Guid LastShuffleSeedId { get; set; }
        public DateTimeOffset LastInjectedAtUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset LastManualStopAtUtc { get; set; } = DateTimeOffset.MinValue;
        public int ShuffleTracksSinceInsert { get; set; }
        public DateTimeOffset LastSkipReportUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset LastTouchedUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    private readonly IMelodyBrainClient _client;
    private readonly ISessionControlBridge _sessionControl;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<LiveQueueOrchestrator> _logger;

    private readonly ConcurrentDictionary<string, SessionQueueState> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private HubPluginConfig? _cachedConfig;
    private DateTimeOffset _configExpiresAtUtc = DateTimeOffset.MinValue;

    public LiveQueueOrchestrator(
        IMelodyBrainClient client,
        ISessionControlBridge sessionControl,
        Func<PluginConfiguration> getConfig,
        ILogger<LiveQueueOrchestrator> logger)
    {
        _client = client;
        _sessionControl = sessionControl;
        _getConfig = getConfig;
        _logger = logger;
    }

    public void OnPlaybackStopped(string? sessionId, bool playedToCompletion, DateTimeOffset? nowUtc = null)
    {
        if (playedToCompletion || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var state = GetOrCreateState(sessionId, now);
        lock (state.Sync)
        {
            state.LastManualStopAtUtc = now;
            state.LastTouchedUtc = now;
        }
    }

    public async Task OnPlaybackStartAsync(
        SessionPlaybackSnapshot snapshot,
        CancellationToken cancellationToken = default,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(snapshot.SessionId) || snapshot.ItemId == Guid.Empty)
        {
            return;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var state = GetOrCreateState(snapshot.SessionId, now);
        var cfg = await GetConfigAsync(now, cancellationToken).ConfigureAwait(false);
        if (cfg is null || !cfg.SmartShuffleLiveEnabled)
        {
            return;
        }

        if (!snapshot.SupportsMediaControl)
        {
            ReportSkippedThrottled(state, now, snapshot, "smart_shuffle_live",
                "Smart Shuffle skipped: client does not support remote queue control.",
                "Use a controllable client (Jellyfin Web/Desktop) or generate a Smart Shuffle playlist in MelodyBrain.",
                cancellationToken);
            return;
        }

        if (!snapshot.IsShuffled || snapshot.QueueItemIds.Count < 2)
        {
            return;
        }

        var interval = Math.Clamp(cfg.SmartShuffleInsertInterval, 1, 20);
        var shouldInject = false;
        HashSet<Guid> injectedSnapshot;
        lock (state.Sync)
        {
            state.LastTouchedUtc = now;
            if (state.LastShuffleSeedId == snapshot.ItemId
                && now - state.LastInjectedAtUtc < TimeSpan.FromSeconds(5))
            {
                return;
            }
            if (state.InjectedItemIds.Contains(snapshot.ItemId))
            {
                return;
            }
            state.ShuffleTracksSinceInsert++;
            if (state.ShuffleTracksSinceInsert < interval)
            {
                return;
            }
            state.LastShuffleSeedId = snapshot.ItemId;
            shouldInject = true;
            injectedSnapshot = new HashSet<Guid>(state.InjectedItemIds);
        }

        if (!shouldInject)
        {
            return;
        }

        var pluginCfg = _getConfig();
        var similar = await _client.RecommendSimilarAsync(new HubSimilarRequest
        {
            ServerId = pluginCfg.NormalizedServerId(),
            UserId = snapshot.UserId == Guid.Empty ? "default" : snapshot.UserId.ToString("N"),
            Seed = new HubSeedInput
            {
                ServerItemId = snapshot.ItemId.ToString("N"),
                Mbid = snapshot.Mbid,
                Artist = snapshot.Artist,
                Title = snapshot.Title,
            },
            LibraryOnly = true,
            IncludeMissing = false,
            FamiliarityMix = cfg.SmartShuffleFamiliarityMix,
            Limit = 15,
            PrefetchMissingCount = cfg.AutoDownloadMissingEnabled ? 2 : 0,
            RequestSource = "smart_shuffle_live",
            ClientName = snapshot.ClientName,
        }, cancellationToken).ConfigureAwait(false);

        if (similar?.Items is not { Count: > 0 })
        {
            ReportSkippedThrottled(state, now, snapshot, "smart_shuffle_live",
                $"Smart Shuffle found no matching tracks for {snapshot.Artist} - {snapshot.Title}",
                "MelodyBrain returned zero candidates; counter kept for the next track.",
                cancellationToken);
            return;
        }

        var excluded = new HashSet<Guid>(snapshot.QueueItemIds) { snapshot.ItemId };
        foreach (var id in injectedSnapshot)
        {
            excluded.Add(id);
        }

        HubRecommendItem? pickItem = null;
        Guid? pick = null;
        foreach (var item in similar.Items)
        {
            if (Guid.TryParse(item.ServerItemId, out var parsed) && !excluded.Contains(parsed))
            {
                pick = parsed;
                pickItem = item;
                break;
            }
        }
        if (pick is null)
        {
            ReportSkippedThrottled(state, now, snapshot, "smart_shuffle_live",
                $"Smart Shuffle skipped insertion after {snapshot.Artist} - {snapshot.Title}",
                "All recommended library tracks are already in the queue or were recently injected.",
                cancellationToken);
            return;
        }

        var command = (snapshot.QueueIndex >= 0 && snapshot.QueueIndex < snapshot.QueueItemIds.Count - 1)
            || (snapshot.QueueIndex < 0 && snapshot.QueueItemIds.Count > 0)
            ? PlayCommand.PlayNext
            : PlayCommand.PlayLast;

        await _sessionControl.SendPlayCommandAsync(
            snapshot.SessionId,
            snapshot.UserId,
            [pick.Value],
            command,
            cancellationToken).ConfigureAwait(false);

        lock (state.Sync)
        {
            state.ShuffleTracksSinceInsert = 0;
            state.InjectedItemIds.Add(pick.Value);
            if (state.InjectedItemIds.Count > 500)
            {
                state.InjectedItemIds.Clear();
                state.InjectedItemIds.Add(pick.Value);
            }
            state.LastInjectedAtUtc = now;
        }

        _ = _client.ReportClientActivityAsync(new HubClientActivityRequest
        {
            Category = "queue",
            Source = "smart_shuffle_live",
            ClientName = snapshot.ClientName,
            ServerId = pluginCfg.NormalizedServerId(),
            SessionId = snapshot.SessionId,
            Action = "smart_shuffle_inject",
            TrackIds = [pick.Value.ToString("N")],
            Status = "ok",
            Summary = $"Smart Shuffle inserted {pickItem?.ArtistName} - {pickItem?.Title}",
            Decision = command == PlayCommand.PlayNext ? "Inserted next in queue" : "Appended to queue",
            Reason = pickItem?.Reason ?? $"Matched current track {snapshot.Artist} - {snapshot.Title}",
        }, CancellationToken.None);
    }

    public async Task OnPlaybackProgressAsync(
        SessionPlaybackSnapshot snapshot,
        CancellationToken cancellationToken = default,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(snapshot.SessionId)
            || snapshot.ItemId == Guid.Empty
            || !snapshot.SupportsMediaControl
            || snapshot.IsPaused
            || snapshot.RunTimeTicks <= 0
            || snapshot.PositionTicks < 0)
        {
            return;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var cfg = await GetConfigAsync(now, cancellationToken).ConfigureAwait(false);
        if (cfg is null || !cfg.SmartQueueEnabled)
        {
            return;
        }

        var triggerRatio = Math.Clamp(cfg.SmartQueueTriggerPercent, 10, 95) / 100.0;
        var ratio = snapshot.PositionTicks / (double)snapshot.RunTimeTicks;
        if (ratio < triggerRatio)
        {
            return;
        }

        var remainingAfterCurrent = snapshot.QueueIndex >= 0
            ? Math.Max(0, snapshot.QueueItemIds.Count - 1 - snapshot.QueueIndex)
            : snapshot.QueueItemIds.Count(id => id != snapshot.ItemId);
        if (remainingAfterCurrent > 1)
        {
            return;
        }

        var state = GetOrCreateState(snapshot.SessionId, now);
        HashSet<Guid> injectedSnapshot;
        lock (state.Sync)
        {
            state.LastTouchedUtc = now;
            if (now - state.LastManualStopAtUtc < TimeSpan.FromSeconds(30))
            {
                return;
            }
            if (state.LastAutoplaySeedId == snapshot.ItemId)
            {
                return;
            }
            if (now - state.LastInjectedAtUtc < TimeSpan.FromSeconds(20))
            {
                return;
            }
            state.LastAutoplaySeedId = snapshot.ItemId;
            injectedSnapshot = new HashSet<Guid>(state.InjectedItemIds);
        }

        var pluginCfg = _getConfig();
        var batchSize = Math.Clamp(cfg.SmartQueueBatchSize, 1, 15);
        var prefetch = cfg.AutoDownloadMissingEnabled
            ? Math.Min(3, batchSize)
            : 0;

        var similar = await _client.RecommendSimilarAsync(new HubSimilarRequest
        {
            ServerId = pluginCfg.NormalizedServerId(),
            UserId = snapshot.UserId == Guid.Empty ? "default" : snapshot.UserId.ToString("N"),
            Seed = new HubSeedInput
            {
                ServerItemId = snapshot.ItemId.ToString("N"),
                Mbid = snapshot.Mbid,
                Artist = snapshot.Artist,
                Title = snapshot.Title,
            },
            LibraryOnly = true,
            IncludeMissing = false,
            FamiliarityMix = cfg.SmartQueueFamiliarityMix,
            Limit = batchSize + 5,
            PrefetchMissingCount = prefetch,
            RequestSource = "smart_queue_live",
            ClientName = snapshot.ClientName,
        }, cancellationToken).ConfigureAwait(false);

        if (similar?.Items is not { Count: > 0 })
        {
            return;
        }

        var excluded = new HashSet<Guid>(snapshot.QueueItemIds) { snapshot.ItemId };
        foreach (var id in injectedSnapshot)
        {
            excluded.Add(id);
        }

        var toQueue = new List<Guid>(batchSize);
        foreach (var item in similar.Items)
        {
            if (toQueue.Count >= batchSize)
            {
                break;
            }
            if (Guid.TryParse(item.ServerItemId, out var parsed) && excluded.Add(parsed))
            {
                toQueue.Add(parsed);
            }
        }

        if (toQueue.Count == 0)
        {
            return;
        }

        await _sessionControl.SendPlayCommandAsync(
            snapshot.SessionId,
            snapshot.UserId,
            toQueue,
            PlayCommand.PlayLast,
            cancellationToken).ConfigureAwait(false);

        lock (state.Sync)
        {
            foreach (var id in toQueue)
            {
                state.InjectedItemIds.Add(id);
            }
            if (state.InjectedItemIds.Count > 500)
            {
                state.InjectedItemIds.Clear();
                foreach (var id in toQueue)
                {
                    state.InjectedItemIds.Add(id);
                }
            }
            state.LastInjectedAtUtc = now;
        }

        _logger.LogDebug(
            "Smart Queue added {Count} tracks to session {SessionId}",
            toQueue.Count, snapshot.SessionId);

        _ = _client.ReportClientActivityAsync(new HubClientActivityRequest
        {
            Category = "queue",
            Source = "smart_queue_live",
            ClientName = snapshot.ClientName,
            ServerId = pluginCfg.NormalizedServerId(),
            SessionId = snapshot.SessionId,
            Action = "smart_queue_append",
            TrackIds = toQueue.Select(id => id.ToString("N")).ToList(),
            Status = "ok",
            Summary = $"Smart Queue added {toQueue.Count} track(s) after {snapshot.Artist} - {snapshot.Title}",
            Decision = $"Appended {toQueue.Count} tracks to queue",
            Reason = $"Playback passed {Math.Clamp(cfg.SmartQueueTriggerPercent, 10, 95)}% with {remainingAfterCurrent} track(s) left.",
        }, CancellationToken.None);
    }

    private void ReportSkippedThrottled(
        SessionQueueState state,
        DateTimeOffset now,
        SessionPlaybackSnapshot snapshot,
        string source,
        string summary,
        string reason,
        CancellationToken cancellationToken)
    {
        lock (state.Sync)
        {
            if (now - state.LastSkipReportUtc < TimeSpan.FromMinutes(2))
            {
                return;
            }
            state.LastSkipReportUtc = now;
        }
        _ = _client.ReportClientActivityAsync(new HubClientActivityRequest
        {
            Category = "queue",
            Source = source,
            ClientName = snapshot.ClientName,
            ServerId = _getConfig().NormalizedServerId(),
            SessionId = snapshot.SessionId,
            Action = $"{source}_skipped",
            Status = "skipped",
            Summary = summary,
            Decision = "Skipped",
            Reason = reason,
        }, CancellationToken.None);
    }

    private async Task<HubPluginConfig?> GetConfigAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_cachedConfig is not null && now < _configExpiresAtUtc)
        {
            return _cachedConfig;
        }
        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedConfig is not null && now < _configExpiresAtUtc)
            {
                return _cachedConfig;
            }
            var serverId = _getConfig().NormalizedServerId();
            var fetched = await _client.GetPluginConfigAsync(serverId, cancellationToken).ConfigureAwait(false);
            if (fetched is not null)
            {
                _cachedConfig = fetched;
                var ttl = TimeSpan.FromSeconds(Math.Clamp(fetched.PollIntervalSeconds, 15, 300));
                _configExpiresAtUtc = now + ttl;
                return fetched;
            }
            // Retry shortly on transient failure, while returning stale cache if present.
            _configExpiresAtUtc = now + TimeSpan.FromSeconds(15);
            return _cachedConfig;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to refresh MelodyBrain plugin config (non-fatal).");
            _configExpiresAtUtc = now + TimeSpan.FromSeconds(15);
            return _cachedConfig;
        }
        finally
        {
            _configGate.Release();
        }
    }

    private SessionQueueState GetOrCreateState(string sessionId, DateTimeOffset now)
    {
        if (_sessions.Count > 500)
        {
            var cutoff = now - TimeSpan.FromHours(6);
            foreach (var kv in _sessions)
            {
                if (kv.Value.LastTouchedUtc < cutoff)
                {
                    _sessions.TryRemove(kv.Key, out _);
                }
            }
        }
        return _sessions.GetOrAdd(sessionId, _ => new SessionQueueState { LastTouchedUtc = now });
    }
}
