using System.Collections.Concurrent;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed class SessionWatcherService
{
    private readonly AppConfigStore _config;
    private readonly IMusicServerFactory _servers;
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;
    private readonly ListeningHistoryService _history;
    private readonly SmartQueueService _queue;
    private readonly ILogger<SessionWatcherService> _logger;
    private readonly ConcurrentDictionary<string, ActivePlayback> _active = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public SessionWatcherService(
        AppConfigStore config,
        IMusicServerFactory servers,
        BrainStore store,
        TrackResolver resolver,
        ListeningHistoryService history,
        SmartQueueService queue,
        ILogger<SessionWatcherService> logger)
    {
        _config = config;
        _servers = servers;
        _store = store;
        _resolver = resolver;
        _history = history;
        _queue = queue;
        _logger = logger;
    }

    public async Task PollOnceAsync(CancellationToken cancellationToken = default)
    {
        var settings = _config.GetSettings();
        if (!settings.TrackingEnabled)
        {
            return;
        }
        var server = _servers.Create(settings);
        if (server is not ILiveSessionSource source)
        {
            return;
        }

        IReadOnlyList<LiveSessionSnapshot> snapshots;
        try
        {
            snapshots = await source.GetLiveSessionsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Live session poll failed");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            if (string.IsNullOrWhiteSpace(snapshot.SessionId) || snapshot.NowPlaying is null)
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(settings.MusicServerUserId)
                && !string.IsNullOrWhiteSpace(snapshot.UserId)
                && !string.Equals(
                    settings.MusicServerUserId,
                    snapshot.UserId,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            seen.Add(snapshot.SessionId);
            var state = _active.GetOrAdd(snapshot.SessionId, _ => new ActivePlayback());
            if (state.EventId == 0)
            {
                Start(snapshot, state, now);
            }
            else if (!string.Equals(
                         state.ServerItemId,
                         snapshot.NowPlaying.ServerId,
                         StringComparison.Ordinal))
            {
                Finish(state, now, trackChanged: true);
                Start(snapshot, state, now);
            }
            else if (snapshot.PositionSeconds + 5 < state.LastPosition
                     && state.LastPosition > 10)
            {
                Finish(state, now, trackChanged: true);
                Start(snapshot, state, now, replay: true);
            }
            else
            {
                state.LastPosition = Math.Max(state.LastPosition, snapshot.PositionSeconds);
                state.LastObserved = now;
                state.WasPaused = snapshot.IsPaused;
            }

            if (snapshot.SupportsMediaControl && !snapshot.IsPaused)
            {
                try
                {
                    await _queue.MaybeAutoplayAsync(snapshot, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogDebug(exception, "Autoplay evaluation failed");
                }
            }
        }

        foreach (var (sessionId, state) in _active)
        {
            if (seen.Contains(sessionId) || state.EventId == 0)
            {
                continue;
            }
            // A session that stops reporting a now-playing item was stopped
            // or closed by the listener. That is an end, not a track change,
            // but the classifier still has to see it so a stop after a few
            // seconds lands as an early skip instead of disappearing.
            Finish(state, now, trackChanged: true);
            _active.TryRemove(sessionId, out _);
            _queue.ForgetSession(sessionId);
        }

        if (now - _lastPrune > TimeSpan.FromHours(1))
        {
            _history.Prune();
            _lastPrune = now;
        }
    }

    public void FinishOpenEvents()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var state in _active.Values.ToList())
        {
            Finish(state, now, trackChanged: false, keepIncomplete: true);
        }
        _active.Clear();
    }

    private void Start(
        LiveSessionSnapshot snapshot,
        ActivePlayback state,
        DateTimeOffset now,
        bool replay = false)
    {
        var track = ResolveTrack(snapshot);
        var isReplay = replay
                       || (state.RecentEnds.TryGetValue(
                               snapshot.NowPlaying!.ServerId, out var last)
                           && now - last < TimeSpan.FromMinutes(2));
        state.EventId = _history.StartLiveEvent(snapshot, track, now);
        _logger.LogInformation(
            "Live session {Session} started '{Title}' at {Position:0.0}s of {Duration:0.0}s",
            snapshot.SessionId, track?.Title ?? snapshot.NowPlaying?.Title ?? "unknown",
            snapshot.PositionSeconds, snapshot.DurationSeconds ?? 0);
        state.SessionId = snapshot.SessionId;
        state.ServerItemId = snapshot.NowPlaying!.ServerId;
        state.TrackId = track?.TrackId;
        state.DurationSeconds = snapshot.DurationSeconds
                                ?? (snapshot.NowPlaying.DurationMs is { } ms ? ms / 1000.0 : null);
        state.LastPosition = Math.Max(0, snapshot.PositionSeconds);
        state.LastObserved = now;
        state.WasPaused = snapshot.IsPaused;
        state.IsReplay = isReplay;
    }

    private void Finish(
        ActivePlayback state,
        DateTimeOffset now,
        bool trackChanged,
        bool keepIncomplete = false)
    {
        if (state.EventId == 0)
        {
            return;
        }
        var eventType = ListeningEventClassifier.Classify(
            state.LastPosition,
            state.DurationSeconds,
            trackChanged,
            state.WasPaused,
            _config.GetSettings().EarlySkipSeconds);
        if (eventType is null && keepIncomplete)
        {
            eventType = ListeningEventTypes.SyncedPlay;
        }
        if (eventType is null)
        {
            _history.DeleteListeningEvent(state.EventId);
        }
        else
        {
            if (state.IsReplay)
            {
                eventType = ListeningEventTypes.Replayed;
            }
            _logger.LogInformation(
                "Live session {Session} ended as {EventType} after {Position:0.0}s of {Duration:0.0}s",
                state.SessionId, eventType, state.LastPosition, state.DurationSeconds ?? 0);
            _history.FinishLiveEvent(
                state.EventId,
                now,
                state.LastPosition,
                state.DurationSeconds,
                eventType);
        }
        state.RecentEnds[state.ServerItemId] = now;
        state.LastEndedAt = now;
        state.LastTrackId = state.ServerItemId;
        state.EventId = 0;
        state.IsReplay = false;
        state.LastPosition = 0;
    }

    private TrackRecord? ResolveTrack(LiveSessionSnapshot snapshot)
    {
        var track = snapshot.NowPlaying;
        if (track is null)
        {
            return null;
        }
        var settings = _config.GetSettings();
        var map = _config.GetLibraryMap(settings.MusicServerProvider);
        if (map.TryGetValue(track.ServerId, out var match) && match.TrackId is { } trackId)
        {
            using var lease = _store.Acquire();
            var known = lease.Snapshot.GetTrack(trackId);
            if (known is not null)
            {
                return known;
            }
        }
        using var brain = _store.Acquire();
        var resolved = _resolver.Resolve(brain.Snapshot, new SeedInput
        {
            Mbid = track.RecordingMbid,
            Isrc = track.Isrc,
            Artist = track.Artist,
            Title = track.Title,
        });
        return resolved?.Track;
    }

    private sealed class ActivePlayback
    {
        public string SessionId { get; set; } = string.Empty;
        public string ServerItemId { get; set; } = string.Empty;
        public long? TrackId { get; set; }
        public long EventId { get; set; }
        public double LastPosition { get; set; }
        public double? DurationSeconds { get; set; }
        public DateTimeOffset LastObserved { get; set; }
        public DateTimeOffset? LastEndedAt { get; set; }
        public string? LastTrackId { get; set; }
        public Dictionary<string, DateTimeOffset> RecentEnds { get; } = new(StringComparer.Ordinal);
        public bool WasPaused { get; set; }
        public bool IsReplay { get; set; }
    }
}
