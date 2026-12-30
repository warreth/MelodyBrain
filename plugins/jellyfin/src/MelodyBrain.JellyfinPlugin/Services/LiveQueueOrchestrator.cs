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
    string? ClientName = null,
    string? DeviceId = null);

/// <summary>
/// Drives Live Smart Queue (Autoplay via PlayLast) and Live Smart Shuffle (PlayNext/PlayLast)
/// against controllable Jellyfin sessions while failing open if MelodyBrain is offline.
/// </summary>
public sealed class LiveQueueOrchestrator
{
    private static readonly TimeSpan ExternalQueueSuppressionWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan IgnoredPlayLastSuppressionWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ExternalRecTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ChainedContinuousWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BurstWindow = TimeSpan.FromSeconds(5);
    private const int BurstThreshold = 3;
    private const int MaxRecentItems = 150;
    private const int MaxExternalRecItems = 40;

    public sealed record ExternalQueueClientRecord(DateTimeOffset SeenAtUtc, string Source, string? ClientName);

    private sealed class SessionQueueState
    {
        public object Sync { get; } = new();
        public Guid UserId { get; set; }
        public string? DeviceId { get; set; }
        public string? ClientName { get; set; }
        public HashSet<Guid> InjectedItemIds { get; } = new();
        public Queue<Guid> RecentPlayedOrder { get; } = new();
        public HashSet<Guid> RecentPlayedItemIds { get; } = new();
        public HashSet<Guid> LastKnownQueueItemIds { get; } = new();
        public Guid LastAutoplaySeedId { get; set; }
        public Guid LastFailedAutoplaySeedId { get; set; }
        public DateTimeOffset LastFailedAutoplayAtUtc { get; set; } = DateTimeOffset.MinValue;
        public Guid LastShuffleSeedId { get; set; }
        public HashSet<Guid> LastAutoplayInjectedIds { get; } = new();
        public DateTimeOffset LastAutoplayInjectedAtUtc { get; set; } = DateTimeOffset.MinValue;
        public bool LastAutoplayHadZeroRemaining { get; set; }
        public int ConsecutiveIgnoredPlayLast { get; set; }
        public DateTimeOffset LastInjectedAtUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset LastManualStopAtUtc { get; set; } = DateTimeOffset.MinValue;
        public int ShuffleTracksSinceInsert { get; set; }
        public DateTimeOffset LastSkipReportUtc { get; set; } = DateTimeOffset.MinValue;
        public string? LastSkipReportKey { get; set; }
        public DateTimeOffset LastTouchedUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed class ExternalRecHistory
    {
        public object Sync { get; } = new();
        public Queue<(Guid Id, DateTimeOffset RecordedAtUtc)> Order { get; } = new();
        public Dictionary<Guid, DateTimeOffset> Entries { get; } = new();
    }

    private sealed class BurstTracker
    {
        public object Sync { get; } = new();
        public Queue<DateTimeOffset> Timestamps { get; } = new();
    }

    private readonly IMelodyBrainClient _client;
    private readonly ISessionControlBridge _sessionControl;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<LiveQueueOrchestrator> _logger;

    private readonly ConcurrentDictionary<string, SessionQueueState> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ExternalQueueClientRecord> _externalQueueClients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ExternalQueueClientRecord> _ignoredPlayLastDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ExternalRecHistory> _externalRecommendations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BurstTracker> _instantMixBursts = new(StringComparer.OrdinalIgnoreCase);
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

    public void RecordExternalQueueClientActivity(
        Guid userId,
        string? deviceId,
        string? clientName,
        string source,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var cleanSource = string.IsNullOrWhiteSpace(source) ? "external_radio" : source.Trim();
        var rec = new ExternalQueueClientRecord(now, cleanSource, clientName?.Trim());
        var target = string.Equals(cleanSource, "ignored_play_last", StringComparison.OrdinalIgnoreCase)
            ? _ignoredPlayLastDevices
            : _externalQueueClients;
        foreach (var key in BuildClientKeys(userId, deviceId, clientName))
        {
            target[key] = rec;
        }
        _logger.LogDebug("Recorded external queue client activity from {Source} for client={Client} device={Device}",
            cleanSource, clientName, deviceId);
    }

    public void ClearExternalQueueClientActivity(Guid userId, string? deviceId, string? clientName)
    {
        foreach (var key in BuildClientKeys(userId, deviceId, clientName))
        {
            _externalQueueClients.TryRemove(key, out _);
        }
    }

    public bool TryGetIgnoredPlayLastDevice(
        Guid userId,
        string? deviceId,
        string? clientName,
        out ExternalQueueClientRecord active,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        foreach (var key in BuildClientKeys(userId, deviceId, clientName))
        {
            if (_ignoredPlayLastDevices.TryGetValue(key, out var rec)
                && now - rec.SeenAtUtc < IgnoredPlayLastSuppressionWindow)
            {
                active = rec;
                return true;
            }
        }
        active = default!;
        return false;
    }

    public bool IsExternalQueueClientActive(
        Guid userId,
        string? deviceId,
        string? clientName,
        DateTimeOffset? nowUtc = null)
        => TryGetActiveExternalQueueClient(userId, deviceId, clientName, out _, nowUtc);

    public bool TryGetActiveExternalQueueClient(
        Guid userId,
        string? deviceId,
        string? clientName,
        out ExternalQueueClientRecord active,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        foreach (var key in BuildClientKeys(userId, deviceId, clientName))
        {
            if (_externalQueueClients.TryGetValue(key, out var rec)
                && now - rec.SeenAtUtc < ExternalQueueSuppressionWindow)
            {
                active = rec;
                return true;
            }
        }
        active = default!;
        return false;
    }

    public ExternalQueueClientRecord? GetActiveExternalQueueSummary(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        ExternalQueueClientRecord? latest = null;
        foreach (var rec in _externalQueueClients.Values)
        {
            if (now - rec.SeenAtUtc >= ExternalQueueSuppressionWindow)
            {
                continue;
            }
            if (latest is null || rec.SeenAtUtc > latest.SeenAtUtc)
            {
                latest = rec;
            }
        }
        return latest;
    }

    public bool IsChainedInstantMixSeed(
        Guid userId,
        string? deviceId,
        string? clientName,
        Guid itemId,
        DateTimeOffset? nowUtc = null)
    {
        if (itemId == Guid.Empty)
        {
            return false;
        }
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var cutoff = now - ChainedContinuousWindow;
        foreach (var key in BuildClientKeys(userId, deviceId, clientName))
        {
            if (_externalRecommendations.TryGetValue(key, out var history))
            {
                lock (history.Sync)
                {
                    if (history.Entries.TryGetValue(itemId, out var recordedAt) && recordedAt >= cutoff)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static string FormatExternalQueueSourceLabel(string? clientName, string? source)
    {
        var client = string.IsNullOrWhiteSpace(clientName) ? "client" : clientName.Trim();
        var src = (source ?? string.Empty).Trim().ToLowerInvariant();
        if (src.Contains("continuous")) return $"{client} Radio (Continuous)";
        if (src.Contains("similar") && src.Contains("finamp")) return $"{client} Radio (Similar)";
        if (src.Contains("audiomuse")) return "AudioMuse-AI";
        if (src.Contains("ignored_play_last")) return "client-managed playback (PlayLast ignored)";
        if (src.Contains("instant_mix") || src.Contains("instantmix")) return $"{client} InstantMix";
        return $"{client} radio mode";
    }

    public bool RecordInstantMixRequestAndCheckBurst(
        Guid userId,
        string? deviceId,
        string? clientName,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var keys = BuildClientKeys(userId, deviceId, clientName).ToList();
        if (keys.Count == 0)
        {
            return false;
        }
        var isBurst = false;
        var cutoff = now - BurstWindow;
        foreach (var key in keys)
        {
            var tracker = _instantMixBursts.GetOrAdd(key, _ => new BurstTracker());
            lock (tracker.Sync)
            {
                while (tracker.Timestamps.Count > 0 && tracker.Timestamps.Peek() < cutoff)
                {
                    tracker.Timestamps.Dequeue();
                }
                tracker.Timestamps.Enqueue(now);
                if (tracker.Timestamps.Count >= BurstThreshold)
                {
                    isBurst = true;
                }
            }
        }
        return isBurst;
    }

    public IReadOnlyList<Guid> GetExcludedItemIdsForClient(
        Guid userId,
        string? deviceId,
        string? clientName,
        int maxItems = 500,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var recCutoff = now - ExternalRecTtl;
        var excluded = new HashSet<Guid>();
        var trimmedDevice = deviceId?.Trim();
        var trimmedClient = clientName?.Trim();

        foreach (var state in _sessions.Values)
        {
            var matched = false;
            lock (state.Sync)
            {
                if (!string.IsNullOrWhiteSpace(trimmedDevice)
                    && !string.IsNullOrWhiteSpace(state.DeviceId)
                    && string.Equals(state.DeviceId, trimmedDevice, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                }
                else if (userId != Guid.Empty
                         && state.UserId == userId
                         && !string.IsNullOrWhiteSpace(trimmedClient)
                         && !string.IsNullOrWhiteSpace(state.ClientName)
                         && string.Equals(state.ClientName, trimmedClient, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                }

                if (!matched)
                {
                    continue;
                }
                foreach (var id in state.LastKnownQueueItemIds)
                {
                    excluded.Add(id);
                }
                foreach (var id in state.RecentPlayedItemIds)
                {
                    excluded.Add(id);
                }
                foreach (var id in state.InjectedItemIds)
                {
                    excluded.Add(id);
                }
            }
        }

        foreach (var key in BuildClientKeys(userId, deviceId, clientName))
        {
            if (_externalRecommendations.TryGetValue(key, out var history))
            {
                lock (history.Sync)
                {
                    PruneExpiredExternalRecs(history, recCutoff);
                    foreach (var id in history.Entries.Keys)
                    {
                        excluded.Add(id);
                    }
                }
            }
        }

        return excluded.Count <= maxItems
            ? excluded.ToList()
            : excluded.Take(maxItems).ToList();
    }

    public void RecordExternalRecommendations(
        Guid userId,
        string? deviceId,
        string? clientName,
        IEnumerable<Guid> itemIds,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var recCutoff = now - ExternalRecTtl;
        var ids = itemIds.Where(id => id != Guid.Empty).ToList();
        if (ids.Count == 0)
        {
            return;
        }
        foreach (var key in BuildClientKeys(userId, deviceId, clientName))
        {
            var history = _externalRecommendations.GetOrAdd(key, _ => new ExternalRecHistory());
            lock (history.Sync)
            {
                PruneExpiredExternalRecs(history, recCutoff);
                foreach (var id in ids)
                {
                    history.Entries[id] = now;
                    history.Order.Enqueue((id, now));
                }
                while (history.Entries.Count > MaxExternalRecItems && history.Order.Count > 0)
                {
                    var (oldestId, oldestTs) = history.Order.Dequeue();
                    if (history.Entries.TryGetValue(oldestId, out var currentTs) && currentTs == oldestTs)
                    {
                        history.Entries.Remove(oldestId);
                    }
                }
            }
        }
    }

    private static void PruneExpiredExternalRecs(ExternalRecHistory history, DateTimeOffset cutoff)
    {
        while (history.Order.Count > 0 && history.Order.Peek().RecordedAtUtc < cutoff)
        {
            var (oldestId, oldestTs) = history.Order.Dequeue();
            if (history.Entries.TryGetValue(oldestId, out var currentTs) && currentTs == oldestTs)
            {
                history.Entries.Remove(oldestId);
            }
        }
    }

    private static IEnumerable<string> BuildClientKeys(Guid userId, string? deviceId, string? clientName)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            yield return $"device:{deviceId.Trim()}";
        }
        if (!string.IsNullOrWhiteSpace(clientName))
        {
            yield return $"userclient:{userId:N}:{clientName.Trim().ToLowerInvariant()}";
        }
    }

    private static void RecordSessionContext(SessionQueueState state, SessionPlaybackSnapshot snapshot, DateTimeOffset now, bool recordItemAsPlayed)
    {
        lock (state.Sync)
        {
            state.LastTouchedUtc = now;
            if (snapshot.UserId != Guid.Empty)
            {
                state.UserId = snapshot.UserId;
            }
            if (!string.IsNullOrWhiteSpace(snapshot.DeviceId))
            {
                state.DeviceId = snapshot.DeviceId.Trim();
            }
            if (!string.IsNullOrWhiteSpace(snapshot.ClientName))
            {
                state.ClientName = snapshot.ClientName.Trim();
            }
            if (snapshot.QueueItemIds.Count > 0)
            {
                state.LastKnownQueueItemIds.Clear();
                foreach (var id in snapshot.QueueItemIds)
                {
                    if (id != Guid.Empty)
                    {
                        state.LastKnownQueueItemIds.Add(id);
                    }
                }
            }
            if (recordItemAsPlayed && snapshot.ItemId != Guid.Empty)
            {
                AddBounded(state.RecentPlayedOrder, state.RecentPlayedItemIds, snapshot.ItemId, MaxRecentItems);
            }
        }
    }

    private static void AddBounded(Queue<Guid> order, HashSet<Guid> set, Guid id, int limit)
    {
        if (!set.Add(id))
        {
            return;
        }
        order.Enqueue(id);
        while (order.Count > limit)
        {
            var oldest = order.Dequeue();
            set.Remove(oldest);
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
        RecordSessionContext(state, snapshot, now, recordItemAsPlayed: true);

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

        if (TryGetActiveExternalQueueClient(snapshot.UserId, snapshot.DeviceId, snapshot.ClientName, out var activeRadio, now))
        {
            var modeLabel = FormatExternalQueueSourceLabel(activeRadio.ClientName ?? snapshot.ClientName, activeRadio.Source);
            ReportSkippedThrottled(state, now, snapshot, "smart_shuffle_live",
                $"Live Smart Shuffle temporarily paused while {modeLabel} is active",
                $"Paused server-side queue injection for 15 minutes because this client is running {modeLabel} directly.",
                cancellationToken);
            return;
        }

        var interval = Math.Clamp(cfg.SmartShuffleInsertInterval, 1, 20);
        var shouldInject = false;
        HashSet<Guid> excludedSnapshot;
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
            excludedSnapshot = new HashSet<Guid>(snapshot.QueueItemIds) { snapshot.ItemId };
            excludedSnapshot.UnionWith(state.RecentPlayedItemIds);
            excludedSnapshot.UnionWith(state.InjectedItemIds);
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
            ExcludeServerItemIds = excludedSnapshot.Take(500).Select(id => id.ToString("N")).ToList(),
            ExcludeRecentPlayed = true,
        }, cancellationToken).ConfigureAwait(false);

        if (similar?.Items is not { Count: > 0 })
        {
            ReportSkippedThrottled(state, now, snapshot, "smart_shuffle_live",
                $"Smart Shuffle found no matching tracks for {snapshot.Artist} - {snapshot.Title}",
                "MelodyBrain returned zero candidates; counter kept for the next track.",
                cancellationToken);
            return;
        }

        HubRecommendItem? pickItem = null;
        Guid? pick = null;
        foreach (var item in similar.Items)
        {
            if (Guid.TryParse(item.ServerItemId, out var parsed) && !excludedSnapshot.Contains(parsed))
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
            || snapshot.IsPaused
            || snapshot.RunTimeTicks <= 0
            || snapshot.PositionTicks < 0)
        {
            return;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var state = GetOrCreateState(snapshot.SessionId, now);
        RecordSessionContext(state, snapshot, now, recordItemAsPlayed: false);

        var cfg = await GetConfigAsync(now, cancellationToken).ConfigureAwait(false);
        if (cfg is null || !cfg.SmartQueueEnabled)
        {
            return;
        }

        if (!snapshot.SupportsMediaControl)
        {
            ReportSkippedThrottled(state, now, snapshot, "smart_queue_live",
                "Smart Queue skipped: client does not support remote queue control.",
                "Use a controllable client (Jellyfin Web/Desktop) or enable AudioMuse-AI in your client.",
                cancellationToken);
            return;
        }

        if (TryGetActiveExternalQueueClient(snapshot.UserId, snapshot.DeviceId, snapshot.ClientName, out var activeRadio, now))
        {
            var clientLabel = string.IsNullOrWhiteSpace(snapshot.ClientName) ? "client" : snapshot.ClientName;
            var modeLabel = FormatExternalQueueSourceLabel(activeRadio.ClientName ?? snapshot.ClientName, activeRadio.Source);
            ReportSkippedThrottled(state, now, snapshot, "smart_queue_live",
                $"Smart Queue deferred for {clientLabel}: using {modeLabel}",
                $"Skipped server-side queue injection because this client used {modeLabel} within the last 15 minutes.",
                cancellationToken,
                throttleWindow: ExternalQueueSuppressionWindow,
                reportKey: $"radio:{activeRadio.Source}:{activeRadio.SeenAtUtc.ToUnixTimeSeconds()}");
            return;
        }

        if (TryGetIgnoredPlayLastDevice(snapshot.UserId, snapshot.DeviceId, snapshot.ClientName, out var ignoredRec, now))
        {
            var clientLabel = string.IsNullOrWhiteSpace(snapshot.ClientName) ? "client" : snapshot.ClientName;
            ReportSkippedThrottled(state, now, snapshot, "smart_queue_live",
                $"Smart Queue paused for {clientLabel}: client ignored remote PlayLast queue commands",
                "Skipped server-side queue injection because this client ignored consecutive PlayLast commands within the last 30 minutes.",
                cancellationToken,
                throttleWindow: IgnoredPlayLastSuppressionWindow,
                reportKey: $"ignored:{ignoredRec.SeenAtUtc.ToUnixTimeSeconds()}");
            return;
        }

        var triggerRatio = Math.Clamp(cfg.SmartQueueTriggerPercent, 10, 95) / 100.0;
        var ratio = snapshot.PositionTicks / (double)snapshot.RunTimeTicks;
        if (ratio < triggerRatio)
        {
            return;
        }

        HashSet<Guid> recentPlayedSnapshot;
        lock (state.Sync)
        {
            recentPlayedSnapshot = new HashSet<Guid>(state.RecentPlayedItemIds);
        }

        var remainingAfterCurrent = snapshot.QueueIndex >= 0
            ? Math.Max(0, snapshot.QueueItemIds.Count - 1 - snapshot.QueueIndex)
            : snapshot.QueueItemIds.Count(id => id != snapshot.ItemId && !recentPlayedSnapshot.Contains(id));
        if (remainingAfterCurrent > 1)
        {
            return;
        }

        var clientIgnoredPlayLast = false;
        HashSet<Guid> excludedSnapshot;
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
            if (state.LastFailedAutoplaySeedId == snapshot.ItemId
                && now - state.LastFailedAutoplayAtUtc < TimeSpan.FromSeconds(20))
            {
                return;
            }
            if (state.LastFailedAutoplaySeedId != Guid.Empty && state.LastFailedAutoplaySeedId != snapshot.ItemId)
            {
                state.LastFailedAutoplaySeedId = Guid.Empty;
                state.LastFailedAutoplayAtUtc = DateTimeOffset.MinValue;
            }
            if (now - state.LastInjectedAtUtc < TimeSpan.FromSeconds(20))
            {
                return;
            }

            if (state.LastAutoplayHadZeroRemaining
                && state.LastAutoplayInjectedIds.Count > 0
                && now - state.LastAutoplayInjectedAtUtc >= TimeSpan.FromSeconds(10))
            {
                var queuedAnyInjected = snapshot.QueueItemIds.Any(id => state.LastAutoplayInjectedIds.Contains(id));
                var playingInjected = state.LastAutoplayInjectedIds.Contains(snapshot.ItemId);
                if (remainingAfterCurrent == 0 && !queuedAnyInjected && !playingInjected)
                {
                    state.ConsecutiveIgnoredPlayLast++;
                    if (state.ConsecutiveIgnoredPlayLast >= 2)
                    {
                        clientIgnoredPlayLast = true;
                        state.LastAutoplayHadZeroRemaining = false;
                        state.LastAutoplayInjectedIds.Clear();
                    }
                }
                else
                {
                    state.ConsecutiveIgnoredPlayLast = 0;
                    state.LastAutoplayHadZeroRemaining = false;
                }
            }

            if (!clientIgnoredPlayLast)
            {
                state.LastAutoplaySeedId = snapshot.ItemId;
                excludedSnapshot = new HashSet<Guid>(snapshot.QueueItemIds) { snapshot.ItemId };
                excludedSnapshot.UnionWith(state.RecentPlayedItemIds);
                excludedSnapshot.UnionWith(state.InjectedItemIds);
            }
            else
            {
                excludedSnapshot = new HashSet<Guid>();
            }
        }

        if (clientIgnoredPlayLast)
        {
            var clientLabel = string.IsNullOrWhiteSpace(snapshot.ClientName) ? "client" : snapshot.ClientName;
            RecordExternalQueueClientActivity(snapshot.UserId, snapshot.DeviceId, snapshot.ClientName, "ignored_play_last", now);
            ReportSkippedThrottled(state, now, snapshot, "smart_queue_live",
                $"Smart Queue paused for {clientLabel}: client ignored remote PlayLast queue commands (use AudioMuse-AI in client instead)",
                "Paused server-side queue injection and prefetch downloads for 30 minutes because the client still reported 0 remaining tracks after consecutive PlayLast commands.",
                cancellationToken,
                throttleWindow: IgnoredPlayLastSuppressionWindow,
                reportKey: $"ignored:{now.ToUnixTimeSeconds()}");
            return;
        }

        var pluginCfg = _getConfig();
        var batchSize = Math.Clamp(cfg.SmartQueueBatchSize, 1, 15);
        var prefetch = cfg.AutoDownloadMissingEnabled
            ? Math.Min(3, batchSize)
            : 0;

        HubSimilarResponse? similar;
        try
        {
            similar = await _client.RecommendSimilarAsync(new HubSimilarRequest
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
                ExcludeServerItemIds = excludedSnapshot.Take(500).Select(id => id.ToString("N")).ToList(),
                ExcludeRecentPlayed = true,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (state.Sync)
            {
                if (state.LastAutoplaySeedId == snapshot.ItemId)
                {
                    state.LastAutoplaySeedId = Guid.Empty;
                }
            }
            throw;
        }

        if (similar?.Items is not { Count: > 0 })
        {
            lock (state.Sync)
            {
                state.LastFailedAutoplaySeedId = snapshot.ItemId;
                state.LastFailedAutoplayAtUtc = now;
                if (state.LastAutoplaySeedId == snapshot.ItemId)
                {
                    state.LastAutoplaySeedId = Guid.Empty;
                }
            }
            return;
        }

        var toQueue = new List<Guid>(batchSize);
        foreach (var item in similar.Items)
        {
            if (toQueue.Count >= batchSize)
            {
                break;
            }
            if (Guid.TryParse(item.ServerItemId, out var parsed) && excludedSnapshot.Add(parsed))
            {
                toQueue.Add(parsed);
            }
        }

        if (toQueue.Count == 0)
        {
            lock (state.Sync)
            {
                if (state.LastAutoplaySeedId == snapshot.ItemId)
                {
                    state.LastAutoplaySeedId = Guid.Empty;
                }
            }
            return;
        }

        try
        {
            await _sessionControl.SendPlayCommandAsync(
                snapshot.SessionId,
                snapshot.UserId,
                toQueue,
                PlayCommand.PlayLast,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (state.Sync)
            {
                if (state.LastAutoplaySeedId == snapshot.ItemId)
                {
                    state.LastAutoplaySeedId = Guid.Empty;
                }
            }
            throw;
        }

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
            state.LastAutoplayInjectedIds.Clear();
            foreach (var id in toQueue)
            {
                state.LastAutoplayInjectedIds.Add(id);
            }
            state.LastAutoplayInjectedAtUtc = now;
            state.LastAutoplayHadZeroRemaining = remainingAfterCurrent == 0;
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
        CancellationToken cancellationToken,
        TimeSpan? throttleWindow = null,
        string? reportKey = null)
    {
        var window = throttleWindow ?? TimeSpan.FromMinutes(2);
        var key = reportKey ?? $"{source}:{summary}";
        lock (state.Sync)
        {
            if (string.Equals(state.LastSkipReportKey, key, StringComparison.Ordinal)
                && now - state.LastSkipReportUtc < window)
            {
                return;
            }
            if (reportKey is null && now - state.LastSkipReportUtc < window)
            {
                return;
            }
            state.LastSkipReportKey = key;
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
