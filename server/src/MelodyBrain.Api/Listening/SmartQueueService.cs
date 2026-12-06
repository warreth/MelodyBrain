using System.Collections.Concurrent;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed class SmartQueueService
{
    private readonly AppConfigStore _config;
    private readonly IMusicServerFactory _servers;
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;
    private readonly RecommendationService _recommendations;
    private readonly ListeningHistoryService _history;
    private readonly DownloadQueue _downloads;
    private readonly ILogger<SmartQueueService> _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new();

    public SmartQueueService(
        AppConfigStore config,
        IMusicServerFactory servers,
        BrainStore store,
        TrackResolver resolver,
        RecommendationService recommendations,
        ListeningHistoryService history,
        DownloadQueue downloads,
        ILogger<SmartQueueService> logger,
        Func<DateTimeOffset>? now = null)
    {
        _config = config;
        _servers = servers;
        _store = store;
        _resolver = resolver;
        _recommendations = recommendations;
        _history = history;
        _downloads = downloads;
        _logger = logger;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<QueueActionResult?> MaybeAutoplayAsync(
        LiveSessionSnapshot session,
        CancellationToken cancellationToken = default)
    {
        var settings = _config.GetSettings();
        if (!settings.AutoplayEnabled
            || !session.SupportsMediaControl
            || session.IsPaused
            || session.NowPlaying is null
            || string.IsNullOrWhiteSpace(session.SessionId))
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(settings.AutoplayDeviceFilter)
            && !(session.DeviceName ?? string.Empty).Contains(
                settings.AutoplayDeviceFilter, StringComparison.OrdinalIgnoreCase)
            && !(session.Client ?? string.Empty).Contains(
                settings.AutoplayDeviceFilter, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var duration = session.DurationSeconds
                       ?? (session.NowPlaying.DurationMs is { } ms ? ms / 1000.0 : 0);
        if (duration <= 0 || session.PositionSeconds < duration * 0.5)
        {
            return null;
        }
        var state = _sessions.GetOrAdd(session.SessionId, _ => new SessionState());
        var now = _now();
        if (state.LastItemId == session.NowPlaying.ServerId
            && state.LastActionAt is { } last
            && now - last < TimeSpan.FromMinutes(2))
        {
            return null;
        }
        if (state.LastActionAt is { } previous && now - previous < TimeSpan.FromSeconds(60))
        {
            return null;
        }
        var trackId = ResolveTrackId(session);
        if (trackId is null)
        {
            return null;
        }

        RecommendationResponse response;
        try
        {
            response = _recommendations.Radio(new RadioRequest
            {
                Seeds = [new SeedInput { TrackId = trackId }],
                Limit = 6,
                Adventure = 0.45,
                FamiliarityMix = settings.FamiliarityMix,
                UsePersonalization = true,
                // The reranker's familiarity mix needs the real library to
                // reserve slots for playable tracks; without it autoplay
                // can end up with only discovery candidates and queue
                // nothing while it prefetches.
                LibraryTrackIds = _config.GetLibraryTrackIds().ToList(),
            });
        }
        catch (Exception exception) when (exception is RecommendationException or InvalidOperationException)
        {
            _logger.LogDebug(exception, "Autoplay recommendation failed");
            return null;
        }

        var server = _servers.Create(settings);
        if (server is not ILiveQueueController controller)
        {
            return null;
        }
        var map = _config.GetLibraryMap(server.Provider);
        var byTrack = map.Values
            .Where(item => item.TrackId is not null)
            .GroupBy(item => item.TrackId!.Value)
            .ToDictionary(group => group.Key, group => group.First().ServerTrackId);
        var queueIds = new List<string>();
        var queuedTrackIds = new List<long>();
        var seen = new HashSet<long>();
        var prefetched = 0;
        var dailyLimit = Math.Max(0, settings.AutoPrefetchDailyLimit);
        var usedToday = _config.CountPrefetchJobsSince(StartOfTodayUtc());
        foreach (var item in response.Items)
        {
            if (!seen.Add(item.TrackId) || state.QueuedTrackIds.Contains(item.TrackId))
            {
                continue;
            }
            if (byTrack.TryGetValue(item.TrackId, out var serverId))
            {
                queueIds.Add(serverId);
                queuedTrackIds.Add(item.TrackId);
                continue;
            }
            if (state.PrefetchedTrackIds.Contains(item.TrackId)
                || !settings.AutoPrefetchMissing
                || usedToday + prefetched >= dailyLimit)
            {
                continue;
            }
            _downloads.Enqueue(new DownloadRequest
            {
                RecordingMbid = item.RecordingMbid,
                Isrc = item.Isrc,
                Artist = item.ArtistName,
                Title = item.Title,
                Format = settings.DownloadFormat,
                Target = "library",
                TargetPlaylist = "downloads",
            }, item.TrackId, "autoplay");
            state.PrefetchedTrackIds.Add(item.TrackId);
            prefetched++;
        }

        state.LastItemId = session.NowPlaying.ServerId;
        state.LastActionAt = now;

        if (queueIds.Count == 0)
        {
            var message = prefetched > 0
                ? $"Prefetched {prefetched} missing tracks for the next autoplay pass."
                : "No library tracks were available for autoplay.";
            _history.RecordQueueAction(new QueueActionRecord
            {
                SessionId = session.SessionId,
                DeviceName = session.DeviceName,
                Action = "autoplay",
                TrackIds = string.Empty,
                Status = "skipped",
                Message = message,
                CreatedAt = now,
            });
            return new QueueActionResult
            {
                Queued = false,
                PrefetchQueued = prefetched,
                Message = message,
            };
        }

        var success = await controller.QueueLastAsync(session.SessionId, queueIds, cancellationToken);
        if (success)
        {
            state.QueuedTrackIds.UnionWith(queuedTrackIds);
        }
        var status = success ? "ok" : "failed";
        var resultMessage = success
            ? $"Queued {queueIds.Count} tracks after the current song."
            : "Jellyfin rejected the queue update.";
        _history.RecordQueueAction(new QueueActionRecord
        {
            SessionId = session.SessionId,
            DeviceName = session.DeviceName,
            Action = "autoplay",
            TrackIds = string.Join(',', queueIds),
            Status = status,
            Message = prefetched > 0 ? $"{resultMessage} Prefetched {prefetched} missing tracks." : resultMessage,
            CreatedAt = now,
        });
        _logger.LogInformation(
            "Autoplay queued {Count} tracks for session {Session} ({Status})",
            queueIds.Count, session.SessionId, status);
        return new QueueActionResult
        {
            Queued = success,
            Added = queueIds.Count,
            PrefetchQueued = prefetched,
            Message = resultMessage,
        };
    }

    public void ForgetSession(string sessionId)
    {
        _sessions.TryRemove(sessionId, out _);
    }

    public IReadOnlyList<QueueActionRecord> GetRecentActions(int limit = 20) =>
        _history.GetQueueActions(limit);

    private long? ResolveTrackId(LiveSessionSnapshot session)
    {
        var map = _config.GetLibraryMap(_config.GetSettings().MusicServerProvider);
        if (map.TryGetValue(session.NowPlaying!.ServerId, out var match) && match.TrackId is { } mapped)
        {
            return mapped;
        }
        using var lease = _store.Acquire();
        var resolved = _resolver.Resolve(lease.Snapshot, new SeedInput
        {
            Mbid = session.NowPlaying.RecordingMbid,
            Isrc = session.NowPlaying.Isrc,
            Artist = session.NowPlaying.Artist,
            Title = session.NowPlaying.Title,
        });
        return resolved?.Track?.TrackId;
    }

    private DateTimeOffset StartOfTodayUtc()
    {
        var now = _now();
        return new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class SessionState
    {
        public string? LastItemId { get; set; }
        public DateTimeOffset? LastActionAt { get; set; }
        public HashSet<long> QueuedTrackIds { get; } = new();
        public HashSet<long> PrefetchedTrackIds { get; } = new();
    }
}
