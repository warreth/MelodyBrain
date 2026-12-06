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

    private readonly ConcurrentDictionary<string, SessionTrackState> _sessions = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentCompletions = new();

    public void RecordStart(string sessionKey, TrackSnapshot track, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return;
        }
        var ts = now ?? DateTimeOffset.UtcNow;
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
        _sessions.TryRemove(sessionKey, out var prior);
        var track = prior?.Track ?? fallbackTrack;
        if (track is null)
        {
            return null;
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
        var replayKey = $"{track.UserId}:{track.ServerItemId}";
        if (eventType == "completed")
        {
            if (_recentCompletions.TryGetValue(replayKey, out var prevAt)
                && ts - prevAt <= TimeSpan.FromMinutes(30))
            {
                eventType = "replayed";
            }
            _recentCompletions[replayKey] = ts;
        }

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
            if (ratio < 0.25 || listenedSeconds < 30)
            {
                return "early_skip";
            }
            return "mid_skip";
        }
        return listenedSeconds < 30 ? "early_skip" : "completed";
    }
}
