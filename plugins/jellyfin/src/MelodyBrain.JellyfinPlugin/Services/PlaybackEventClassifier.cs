using System.Collections.Concurrent;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed record TrackSnapshot(
    string ServerItemId,
    string UserId,
    string Artist,
    string Title,
    string? Mbid,
    int? DurationSeconds);

/// <summary>
/// Tracks live playback state in memory and classifies stops into early_skip, mid_skip, completed, or replayed.
/// </summary>
public sealed class PlaybackEventClassifier
{
    private sealed class SessionTrackState
    {
        public TrackSnapshot Track { get; set; } = default!;
        public DateTimeOffset StartedAt { get; set; }
        public long MaxPositionTicks { get; set; }
    }

    private const int MaxEntries = 2000;
    private static readonly TimeSpan SessionTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan CompletionTtl = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, SessionTrackState> _sessions = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentCompletions = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentEmittedStops = new();

    public int ActiveSessionCount => _sessions.Count;
    public int RecentCompletionCount => _recentCompletions.Count;

    public void RecordStart(string sessionKey, TrackSnapshot track, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return;
        }
        var ts = now ?? DateTimeOffset.UtcNow;
        PruneExpired(ts);
        var replayKey = $"{track.UserId}:{track.ServerItemId}";
        _recentEmittedStops.TryRemove(replayKey, out _);
        _sessions[sessionKey] = new SessionTrackState
        {
            Track = track,
            StartedAt = ts,
            MaxPositionTicks = 0,
        };
    }

    public void RecordProgress(string sessionKey, long? positionTicks)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) || positionTicks is null or < 0)
        {
            return;
        }
        if (_sessions.TryGetValue(sessionKey, out var state) && positionTicks.Value > state.MaxPositionTicks)
        {
            state.MaxPositionTicks = positionTicks.Value;
        }
    }

    public HubEventInput? CompleteAndClassify(
        string sessionKey,
        TrackSnapshot? fallbackTrack,
        long? stopPositionTicks,
        bool playedToCompletion,
        string serverId,
        DateTimeOffset? now = null)
    {
        var ts = now ?? DateTimeOffset.UtcNow;
        PruneExpired(ts);
        _sessions.TryRemove(sessionKey, out var prior);
        if (prior is not null
            && fallbackTrack is not null
            && !string.Equals(prior.Track.ServerItemId, fallbackTrack.ServerItemId, StringComparison.Ordinal))
        {
            prior = null;
        }

        // Secondary lookup if PlaySessionId differed between start and stop events.
        if (prior is null && fallbackTrack is not null)
        {
            foreach (var pair in _sessions)
            {
                if (string.Equals(pair.Value.Track.UserId, fallbackTrack.UserId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(pair.Value.Track.ServerItemId, fallbackTrack.ServerItemId, StringComparison.OrdinalIgnoreCase))
                {
                    if (_sessions.TryRemove(pair.Key, out var secondary))
                    {
                        prior = secondary;
                        break;
                    }
                }
            }
        }

        var track = prior?.Track ?? fallbackTrack;
        if (track is null)
        {
            return null;
        }

        var replayKey = $"{track.UserId}:{track.ServerItemId}";
        if (prior is null && _recentEmittedStops.TryGetValue(replayKey, out var prevStopAt))
        {
            // Suppress duplicate PlaybackStopped fired after a stop with no intervening start.
            var suppressWindow = track.DurationSeconds is > 0
                ? TimeSpan.FromSeconds(Math.Max(120, track.DurationSeconds.Value + 60))
                : TimeSpan.FromMinutes(10);
            if (ts - prevStopAt <= suppressWindow)
            {
                return null;
            }
        }

        var maxTicks = Math.Max(prior?.MaxPositionTicks ?? 0, stopPositionTicks ?? 0);
        var listenedSeconds = (int)Math.Round(TimeSpan.FromTicks(maxTicks).TotalSeconds);
        if (listenedSeconds <= 3 && !playedToCompletion && prior is not null)
        {
            var wallSeconds = (int)Math.Round((ts - prior.StartedAt).TotalSeconds);
            if (wallSeconds > listenedSeconds && wallSeconds <= (track.DurationSeconds ?? int.MaxValue))
            {
                listenedSeconds = wallSeconds;
            }
        }

        // Ignore instantaneous glitches / rapid skip-throughs <= 3 seconds.
        if (listenedSeconds <= 3 && !playedToCompletion)
        {
            return null;
        }

        var eventType = ClassifyStop(listenedSeconds, track.DurationSeconds, playedToCompletion);
        if (eventType == "completed")
        {
            if (_recentCompletions.TryGetValue(replayKey, out var prevAt)
                && ts - prevAt <= TimeSpan.FromMinutes(30))
            {
                eventType = "replayed";
            }
            _recentCompletions[replayKey] = ts;
        }
        _recentEmittedStops[replayKey] = ts;

        return new HubEventInput
        {
            ServerId = serverId,
            UserId = track.UserId,
            ServerItemId = track.ServerItemId,
            Mbid = track.Mbid,
            Artist = track.Artist,
            Title = track.Title,
            EventType = eventType,
            DurationSeconds = track.DurationSeconds,
            ListenedSeconds = Math.Max(0, listenedSeconds),
            PlayedAt = prior?.StartedAt ?? ts,
        };
    }

    public static string ClassifyStop(int listenedSeconds, int? durationSeconds, bool playedToCompletion)
    {
        if (playedToCompletion)
        {
            return "completed";
        }
        if (durationSeconds is > 0)
        {
            var ratio = (double)listenedSeconds / durationSeconds.Value;
            if (ratio >= 0.75)
            {
                return "completed";
            }
            if (listenedSeconds <= 25 && ratio < 0.25)
            {
                return "early_skip";
            }
            return "mid_skip";
        }
        return listenedSeconds < 30 ? "early_skip" : "completed";
    }

    private void PruneExpired(DateTimeOffset now)
    {
        if (_sessions.Count > 0)
        {
            foreach (var pair in _sessions)
            {
                if (now - pair.Value.StartedAt > SessionTtl)
                {
                    _sessions.TryRemove(pair.Key, out _);
                }
            }
            if (_sessions.Count > MaxEntries)
            {
                var overflow = _sessions
                    .OrderBy(p => p.Value.StartedAt)
                    .Take(_sessions.Count - MaxEntries)
                    .Select(p => p.Key)
                    .ToList();
                foreach (var k in overflow)
                {
                    _sessions.TryRemove(k, out _);
                }
            }
        }

        if (_recentCompletions.Count > 0)
        {
            foreach (var pair in _recentCompletions)
            {
                if (now - pair.Value > CompletionTtl)
                {
                    _recentCompletions.TryRemove(pair.Key, out _);
                }
            }
            if (_recentCompletions.Count > MaxEntries)
            {
                var overflow = _recentCompletions
                    .OrderBy(p => p.Value)
                    .Take(_recentCompletions.Count - MaxEntries)
                    .Select(p => p.Key)
                    .ToList();
                foreach (var k in overflow)
                {
                    _recentCompletions.TryRemove(k, out _);
                }
            }
        }

        if (_recentEmittedStops.Count > 0)
        {
            foreach (var pair in _recentEmittedStops)
            {
                if (now - pair.Value > CompletionTtl)
                {
                    _recentEmittedStops.TryRemove(pair.Key, out _);
                }
            }
            if (_recentEmittedStops.Count > MaxEntries)
            {
                var overflow = _recentEmittedStops
                    .OrderBy(p => p.Value)
                    .Take(_recentEmittedStops.Count - MaxEntries)
                    .Select(p => p.Key)
                    .ToList();
                foreach (var k in overflow)
                {
                    _recentEmittedStops.TryRemove(k, out _);
                }
            }
        }
    }
}
