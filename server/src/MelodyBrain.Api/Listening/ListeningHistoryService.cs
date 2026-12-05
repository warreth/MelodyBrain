using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed class TasteProfile
{
    public Dictionary<long, double> TrackWeights { get; } = new();
    public Dictionary<long, double> ArtistWeights { get; } = new();
    public Dictionary<long, int> TrackSkips { get; } = new();
    public Dictionary<long, int> ArtistSkips { get; } = new();
    public HashSet<long> LessLikeTracks { get; } = new();
    public HashSet<long> MutedArtists { get; } = new();
    public HashSet<long> BoostedTracks { get; } = new();
    public HashSet<long> KnownTracks { get; } = new();
    public Dictionary<long, DateTimeOffset> LastPlayed { get; } = new();
    public float[]? TasteVector { get; set; }
    public float[]? NegativeVector { get; set; }
    public float[]? SlotVector { get; set; }
    public int SlotEventCount { get; set; }
    public int PositiveEvents { get; set; }
    public int NegativeEvents { get; set; }
    public string Slot { get; set; } = string.Empty;
    public DateTimeOffset BuiltAt { get; set; }
    public bool HasEnoughHistory => PositiveEvents + NegativeEvents >= 10;
}

public sealed class ListeningHistoryService
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(180);
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;
    private readonly ILogger<ListeningHistoryService> _logger;
    private readonly object _profileGate = new();
    private TasteProfile? _cachedProfile;
    private string? _cachedVersion;
    private string? _cachedSlot;

    public ListeningHistoryService(
        AppConfigStore config,
        BrainStore store,
        TrackResolver resolver,
        ILogger<ListeningHistoryService> logger)
    {
        _config = config;
        _store = store;
        _resolver = resolver;
        _logger = logger;
    }

    public long StartLiveEvent(LiveSessionSnapshot session, TrackRecord? track, DateTimeOffset observedAt)
    {
        var duration = session.DurationSeconds
                       ?? (session.NowPlaying?.DurationMs is { } ms ? ms / 1000.0 : (double?)null);
        var local = observedAt.ToLocalTime();
        var startedAt = observedAt.AddSeconds(-Math.Max(0, session.PositionSeconds));
        var item = new ListeningEventRecord
        {
            ServerUserId = session.UserId,
            TrackId = track?.TrackId,
            TrackMbid = track?.RecordingMbid ?? session.NowPlaying?.RecordingMbid,
            ServerItemId = session.NowPlaying?.ServerId,
            Artist = track?.ArtistName ?? session.NowPlaying?.Artist ?? "Unknown artist",
            Title = track?.Title ?? session.NowPlaying?.Title ?? "Unknown title",
            ArtistKey = TextNormalizer.PrimaryArtistKey(
                track?.ArtistName ?? session.NowPlaying?.Artist),
            StartedAt = startedAt,
            ListenedSeconds = (int)Math.Max(0, session.PositionSeconds),
            DurationSeconds = duration is null ? null : (int)Math.Round(duration.Value),
            CompletionRatio = duration is > 0 ? Math.Clamp(session.PositionSeconds / duration.Value, 0, 1) : 0,
            EventType = ListeningEventTypes.SyncedPlay,
            HourOfDay = local.Hour,
            DayOfWeek = (int)local.DayOfWeek,
            Source = "session_live",
            CreatedAt = observedAt,
        };
        return _config.AddListeningEvent(item);
    }

    public void FinishLiveEvent(
        long eventId,
        DateTimeOffset endedAt,
        double listenedSeconds,
        double? durationSeconds,
        string eventType)
    {
        var ratio = durationSeconds is > 0
            ? Math.Clamp(listenedSeconds / durationSeconds.Value, 0, 1)
            : 0;
        _config.UpdateListeningEvent(
            eventId, endedAt, (int)Math.Round(listenedSeconds), ratio, eventType);
    }

    public void DeleteListeningEvent(long eventId) => _config.DeleteListeningEvent(eventId);

    public bool RecordSyncedPlay(
        string? serverUserId,
        string? serverItemId,
        TrackRecord? track,
        string artist,
        string title,
        DateTimeOffset playedAt,
        int? durationSeconds,
        int listenedSeconds,
        string source = "playcount_sync")
    {
        if (track is null)
        {
            return false;
        }
        if (_config.HasTrackEventNear(track.TrackId, playedAt, TimeSpan.FromMinutes(2)))
        {
            return false;
        }
        var local = playedAt.ToLocalTime();
        var duration = durationSeconds ?? 0;
        var listened = Math.Max(0, listenedSeconds);
        var resolvedArtist = string.IsNullOrWhiteSpace(track.ArtistName)
            ? artist
            : track.ArtistName;
        _config.AddListeningEvent(new ListeningEventRecord
        {
            ServerUserId = serverUserId,
            TrackId = track.TrackId,
            TrackMbid = track.RecordingMbid,
            ServerItemId = serverItemId,
            Artist = resolvedArtist,
            Title = string.IsNullOrWhiteSpace(track.Title) ? title : track.Title,
            ArtistKey = TextNormalizer.PrimaryArtistKey(resolvedArtist),
            StartedAt = playedAt,
            EndedAt = duration > 0 ? playedAt.AddSeconds(duration) : null,
            ListenedSeconds = duration > 0 ? Math.Min(listened == 0 ? duration : listened, duration) : listened,
            DurationSeconds = duration > 0 ? duration : null,
            CompletionRatio = duration > 0 ? Math.Clamp((double)listened / duration, 0, 1) : 1,
            EventType = ListeningEventTypes.SyncedPlay,
            HourOfDay = local.Hour,
            DayOfWeek = (int)local.DayOfWeek,
            Source = source,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        return true;
    }

    public async Task<int> SyncRecentPlaysAsync(
        IMusicServer server,
        CancellationToken cancellationToken = default)
    {
        var settings = _config.GetSettings();
        if (!settings.TrackingEnabled)
        {
            return 0;
        }
        IReadOnlyList<RecentPlay> plays;
        try
        {
            plays = await server.GetRecentPlaysAsync(100, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(exception, "Recent play sync skipped");
            return 0;
        }
        var added = 0;
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var map = _config.GetLibraryMap(server.Provider);
        foreach (var play in plays)
        {
            if (play.PlayedAt is null)
            {
                continue;
            }
            map.TryGetValue(play.Track.ServerId, out var match);
            var track = match?.TrackId is { } trackId
                ? snapshot.GetTrack(trackId)
                : null;
            if (track is null)
            {
                var resolved = _resolver.Resolve(snapshot, new SeedInput
                {
                    Mbid = play.Track.RecordingMbid,
                    Isrc = play.Track.Isrc,
                    Artist = play.Track.Artist,
                    Title = play.Track.Title,
                });
                track = resolved?.Track;
            }
            if (track is null)
            {
                continue;
            }
            if (_config.HasListeningEventNear(
                    play.Track.ServerId, play.PlayedAt.Value, TimeSpan.FromMinutes(30), "session_live"))
            {
                continue;
            }
            var state = _config.GetSyncState(server.Provider, play.Track.ServerId);
            var playCount = play.PlayCount ?? 1;
            if (state is not null
                && state.LastPlayedAt == play.PlayedAt
                && state.LastPlayCount >= playCount)
            {
                continue;
            }
            var duration = play.Track.DurationMs is { } ms ? (int?)(ms / 1000) : null;
            if (RecordSyncedPlay(
                    settings.MusicServerUserId,
                    play.Track.ServerId,
                    track,
                    play.Track.Artist,
                    play.Track.Title,
                    play.PlayedAt.Value,
                    duration,
                    duration is { } value ? (int)Math.Round(value * 0.9) : 0))
            {
                added++;
            }
            _config.SaveSyncState(new ListeningSyncState
            {
                Provider = server.Provider,
                ServerItemId = play.Track.ServerId,
                LastPlayCount = playCount,
                LastPlayedAt = play.PlayedAt,
            });
        }
        if (added > 0)
        {
            _logger.LogInformation("Synced {Count} recent plays into listening history", added);
        }
        return added;
    }

    public async Task<int> SyncFavoritesAsync(
        IMusicServer server,
        CancellationToken cancellationToken = default)
    {
        if (!_config.GetSettings().TrackingEnabled)
        {
            return 0;
        }
        IReadOnlyList<MusicTrack> favorites;
        try
        {
            favorites = await server.GetFavoriteTracksAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(exception, "Favorite sync skipped");
            return 0;
        }
        if (favorites.Count == 0)
        {
            return _config.ReplaceFavoriteFeedback(Array.Empty<TrackFeedbackRecord>());
        }
        using var lease = _store.Acquire();
        var map = _config.GetLibraryMap(server.Provider);
        var resolvedFavorites = new List<TrackFeedbackRecord>();
        foreach (var favorite in favorites)
        {
            map.TryGetValue(favorite.ServerId, out var match);
            var track = match?.TrackId is { } id ? lease.Snapshot.GetTrack(id) : null;
            if (track is null)
            {
                var resolved = _resolver.Resolve(lease.Snapshot, new SeedInput
                {
                    Mbid = favorite.RecordingMbid,
                    Isrc = favorite.Isrc,
                    Artist = favorite.Artist,
                    Title = favorite.Title,
                });
                track = resolved?.Track;
            }
            if (track is null)
            {
                continue;
            }
            resolvedFavorites.Add(new TrackFeedbackRecord
            {
                TrackId = track.TrackId,
                ArtistId = track.ArtistId,
                RecordingMbid = track.RecordingMbid,
                Action = FeedbackActions.Liked,
                Source = FeedbackSources.Favorite,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }
        if (favorites.Count > 0 && resolvedFavorites.Count == 0)
        {
            _logger.LogWarning(
                "Favorite sync resolved none of {Total} tracks; keeping existing feedback",
                favorites.Count);
            return 0;
        }
        var added = _config.ReplaceFavoriteFeedback(resolvedFavorites);
        if (added > 0)
        {
            _logger.LogInformation("Synced {Count} server favorites into taste feedback", added);
        }
        return added;
    }

    public TasteProfile GetTasteProfile(
        BrainSnapshot snapshot,
        DateTimeOffset now,
        TimeSpan? cacheAge = null)
    {
        var local = now.ToLocalTime();
        var slot = ListeningEventClassifier.Slot(local.Hour, local.DayOfWeek);
        var version = _config.GetListeningVersion();
        var maxAge = cacheAge ?? TimeSpan.FromMinutes(5);
        lock (_profileGate)
        {
            if (_cachedProfile is not null
                && _cachedVersion == version
                && _cachedSlot == slot
                && now - _cachedProfile.BuiltAt < maxAge)
            {
                return _cachedProfile;
            }
        }

        var profile = BuildTasteProfile(snapshot, now, slot);
        lock (_profileGate)
        {
            _cachedProfile = profile;
            _cachedVersion = version;
            _cachedSlot = slot;
        }
        return profile;
    }

    public TasteProfile BuildTasteProfile(
        BrainSnapshot snapshot,
        DateTimeOffset now,
        string? slot = null)
    {
        var local = now.ToLocalTime();
        slot ??= ListeningEventClassifier.Slot(local.Hour, local.DayOfWeek);
        var profile = new TasteProfile
        {
            Slot = slot,
            BuiltAt = now,
        };
        var events = _config.ListListeningEvents(800);
        var positiveVectors = new List<(long TrackId, double Weight)>();
        var slotVectors = new List<(long TrackId, double Weight)>();
        var negativeVectors = new List<(long TrackId, double Weight)>();
        foreach (var item in events)
        {
            if (item.TrackId is not { } trackId)
            {
                continue;
            }
            var ageDays = Math.Max(0, (now - item.StartedAt).TotalDays);
            var decay = Math.Pow(0.5, ageDays / 30.0);
            profile.KnownTracks.Add(trackId);
            profile.LastPlayed[trackId] = item.StartedAt > profile.LastPlayed.GetValueOrDefault(trackId)
                ? item.StartedAt
                : profile.LastPlayed.GetValueOrDefault(trackId);
            if (item.EventType == ListeningEventTypes.EarlySkip)
            {
                profile.TrackSkips[trackId] = profile.TrackSkips.GetValueOrDefault(trackId) + 1;
                profile.ArtistSkips[TryArtistId(snapshot, trackId)] =
                    profile.ArtistSkips.GetValueOrDefault(TryArtistId(snapshot, trackId)) + 1;
                profile.NegativeEvents++;
                var weight = -0.5 * Math.Max(decay, 0.35);
                negativeVectors.Add((trackId, weight));
                continue;
            }
            if (item.EventType == ListeningEventTypes.MidSkip)
            {
                profile.NegativeEvents++;
                profile.TrackSkips[trackId] = profile.TrackSkips.GetValueOrDefault(trackId) + 1;
                continue;
            }
            if (item.EventType is not (ListeningEventTypes.Completed
                or ListeningEventTypes.Replayed
                or ListeningEventTypes.SyncedPlay))
            {
                continue;
            }
            var baseWeight = item.EventType switch
            {
                ListeningEventTypes.Replayed => 1.3,
                ListeningEventTypes.Completed => 1.0,
                _ => 0.35,
            };
            var weightValue = baseWeight * decay;
            profile.PositiveEvents++;
            profile.TrackWeights[trackId] = profile.TrackWeights.GetValueOrDefault(trackId) + weightValue;
            var artistId = TryArtistId(snapshot, trackId);
            profile.ArtistWeights[artistId] = profile.ArtistWeights.GetValueOrDefault(artistId) + weightValue * 0.6;
            positiveVectors.Add((trackId, weightValue));
            if (ListeningEventClassifier.Slot(item.HourOfDay, (DayOfWeek)item.DayOfWeek) == slot)
            {
                profile.SlotEventCount++;
                slotVectors.Add((trackId, weightValue));
            }
        }

        foreach (var feedback in _config.ListFeedback(400, FeedbackSources.User))
        {
            if (feedback.TrackId is { } trackId)
            {
                profile.KnownTracks.Add(trackId);
            }
            if (FeedbackActions.IsNegative(feedback.Action))
            {
                profile.NegativeEvents++;
                if (feedback.TrackId is { } negativeTrack)
                {
                    profile.LessLikeTracks.Add(negativeTrack);
                    profile.TrackWeights[negativeTrack] =
                        profile.TrackWeights.GetValueOrDefault(negativeTrack) - 2.5;
                    negativeVectors.Add((negativeTrack, -2.0));
                }
                if (feedback.ArtistId is { } mutedArtist)
                {
                    profile.MutedArtists.Add(mutedArtist);
                    profile.ArtistWeights[mutedArtist] =
                        profile.ArtistWeights.GetValueOrDefault(mutedArtist) - 2.0;
                }
            }
            else if (FeedbackActions.IsPositive(feedback.Action) && feedback.TrackId is { } likedTrack)
            {
                profile.PositiveEvents++;
                profile.BoostedTracks.Add(likedTrack);
                profile.TrackWeights[likedTrack] =
                    profile.TrackWeights.GetValueOrDefault(likedTrack) + 2.0;
                positiveVectors.Add((likedTrack, 2.0));
            }
        }

        foreach (var favoriteTrackId in _config.GetFavoriteTrackIds())
        {
            profile.KnownTracks.Add(favoriteTrackId);
            if (profile.BoostedTracks.Contains(favoriteTrackId)
                || profile.LessLikeTracks.Contains(favoriteTrackId))
            {
                continue;
            }
            profile.PositiveEvents++;
            profile.BoostedTracks.Add(favoriteTrackId);
            profile.TrackWeights[favoriteTrackId] =
                profile.TrackWeights.GetValueOrDefault(favoriteTrackId) + 2.0;
            positiveVectors.Add((favoriteTrackId, 2.0));
        }

        foreach (var aggregate in _config.ListListeningAggregates(5000))
        {
            var track = aggregate.TrackId is { } trackId
                ? snapshot.GetTrack(trackId)
                : null;
            if (track is null && !string.IsNullOrWhiteSpace(aggregate.TrackMbid))
            {
                track = snapshot.GetTrackByMbid(aggregate.TrackMbid);
            }
            var resolvedId = track?.TrackId ?? aggregate.TrackId;
            if (resolvedId is null)
            {
                continue;
            }
            var ageDays = Math.Max(0, (now - aggregate.LastPlayedAt).TotalDays);
            var decay = Math.Pow(0.5, ageDays / 90.0);
            var weight = (aggregate.CompletedCount * 0.12 - aggregate.SkipCount * 0.08) * decay;
            profile.KnownTracks.Add(resolvedId.Value);
            if (!profile.LastPlayed.TryGetValue(resolvedId.Value, out var last)
                || last < aggregate.LastPlayedAt)
            {
                profile.LastPlayed[resolvedId.Value] = aggregate.LastPlayedAt;
            }
            if (aggregate.CompletedCount > 0)
            {
                profile.PositiveEvents += Math.Min(aggregate.CompletedCount, 5);
            }
            if (aggregate.SkipCount > 0)
            {
                profile.NegativeEvents++;
                if (aggregate.SkipCount >= 2)
                {
                    profile.TrackSkips[resolvedId.Value] =
                        Math.Max(profile.TrackSkips.GetValueOrDefault(resolvedId.Value), 1);
                }
            }
            if (Math.Abs(weight) < 0.005)
            {
                continue;
            }
            profile.TrackWeights[resolvedId.Value] =
                profile.TrackWeights.GetValueOrDefault(resolvedId.Value) + weight;
            if (track is not null)
            {
                profile.ArtistWeights[track.ArtistId] =
                    profile.ArtistWeights.GetValueOrDefault(track.ArtistId) + weight * 0.4;
            }
            if (weight > 0)
            {
                positiveVectors.Add((resolvedId.Value, weight));
            }
            else
            {
                negativeVectors.Add((resolvedId.Value, weight));
            }
        }

        profile.TasteVector = WeightedVector(snapshot, positiveVectors);
        profile.NegativeVector = WeightedVector(snapshot, negativeVectors);
        profile.SlotVector = profile.SlotEventCount >= 5 ? WeightedVector(snapshot, slotVectors) : null;
        return profile;
    }

    public TasteSummary GetTasteSummary(BrainSnapshot snapshot)
    {
        var settings = _config.GetSettings();
        var events = _config.ListListeningEvents(1000);
        var feedback = _config.GetFeedbackResponses(200, FeedbackSources.User);
        var listeningCounts = _config.GetListeningCounts();
        var hourCounts = events.GroupBy(item => ListeningEventClassifier.DayPart(item.HourOfDay))
            .OrderByDescending(group => group.Count())
            .FirstOrDefault();
        var positiveTrackIds = events
            .Where(item => item.TrackId is not null && item.EventType is
                ListeningEventTypes.Completed or ListeningEventTypes.Replayed or ListeningEventTypes.SyncedPlay)
            .Select(item => item.TrackId!.Value)
            .Distinct()
            .Take(500)
            .ToList();
        var tracks = snapshot.GetTracksByIds(positiveTrackIds);
        var tagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks.Values)
        {
            foreach (var tag in (track.Tags ?? string.Empty)
                         .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                tagCounts[tag] = tagCounts.GetValueOrDefault(tag) + 1;
            }
        }

        var feedbackTracks = snapshot.GetTracksByIds(
            feedback.Where(item => item.TrackId is not null).Select(item => item.TrackId!.Value));
        var feedbackResponses = feedback.Select(item =>
        {
            var track = item.TrackId is { } id && feedbackTracks.TryGetValue(id, out var value) ? value : null;
            return new FeedbackResponse
            {
                Id = item.Id,
                TrackId = item.TrackId,
                ArtistId = item.ArtistId,
                RecordingMbid = item.RecordingMbid,
                Action = item.Action,
                ArtistName = track?.ArtistName ?? string.Empty,
                Title = track?.Title ?? string.Empty,
                CreatedAt = item.CreatedAt,
            };
        }).ToList();

        return new TasteSummary
        {
            TotalEvents = listeningCounts.Total,
            Completed = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.Completed),
            EarlySkips = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.EarlySkip),
            MidSkips = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.MidSkip),
            Replayed = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.Replayed),
            SyncedPlays = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.SyncedPlay),
            LivePlays = listeningCounts.Live,
            ActiveTimeSlot = hourCounts?.Key ?? "unknown",
            ActiveDayPart = hourCounts?.Key ?? "unknown",
            TopArtists = _config.GetTopListeningArtists(8),
            TopTags = tagCounts.OrderByDescending(item => item.Value)
                .ThenBy(item => item.Key, StringComparer.Ordinal)
                .Take(8)
                .Select(item => item.Key)
                .ToList(),
            LessLike = feedbackResponses
                .Where(item => FeedbackActions.IsNegative(item.Action))
                .Take(50)
                .ToList(),
            Recent = events.Take(20).Select(item => new TasteEvent
            {
                Id = item.Id,
                Artist = item.Artist,
                Title = item.Title,
                EventType = item.EventType,
                StartedAt = item.StartedAt,
                ListenedSeconds = item.ListenedSeconds,
                DurationSeconds = item.DurationSeconds,
                Source = item.Source,
            }).ToList(),
            LibraryTracks = _config.GetLibraryTrackIds().Count,
            TrackingEnabled = settings.TrackingEnabled,
            AutoplayEnabled = settings.AutoplayEnabled,
            HasEnoughHistory = events.Count >= 10,
        };
    }

    public FeedbackResponse? RecordFeedback(FeedbackRequest request)
    {
        if (!FeedbackActions.IsValid(request.Action))
        {
            throw new ArgumentException("Unknown feedback action.", nameof(request));
        }
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        TrackRecord? track = null;
        ArtistRecord? artist = null;
        if (request.TrackId is { } trackId)
        {
            track = snapshot.GetTrack(trackId);
        }
        else if (!string.IsNullOrWhiteSpace(request.RecordingMbid))
        {
            track = snapshot.GetTrackByMbid(request.RecordingMbid);
        }
        if (request.ArtistId is { } artistId)
        {
            artist = snapshot.GetArtist(artistId);
        }
        if (track is null && artist is null)
        {
            return null;
        }
        if (request.Action == FeedbackActions.ArtistMute && artist is null)
        {
            return null;
        }
        var record = new TrackFeedbackRecord
        {
            TrackId = track?.TrackId,
            ArtistId = artist?.ArtistId ?? track?.ArtistId,
            RecordingMbid = track?.RecordingMbid ?? request.RecordingMbid,
            Action = request.Action,
            Source = FeedbackSources.User,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        record.Id = _config.AddFeedback(record);
        return new FeedbackResponse
        {
            Id = record.Id,
            TrackId = record.TrackId,
            ArtistId = record.ArtistId,
            RecordingMbid = record.RecordingMbid,
            Action = record.Action,
            ArtistName = track?.ArtistName ?? artist?.Name ?? string.Empty,
            Title = track?.Title ?? string.Empty,
            CreatedAt = record.CreatedAt,
        };
    }

    public bool RemoveFeedback(long id) => _config.DeleteFeedback(id);

    public int Prune()
    {
        var removed = _config.PruneListeningEvents(DateTimeOffset.UtcNow.Subtract(Retention));
        if (removed > 0)
        {
            _logger.LogInformation(
                "Aggregated and pruned {Count} listening events older than 180 days",
                removed);
        }
        return removed;
    }

    public IReadOnlyList<QueueActionRecord> GetQueueActions(int limit = 20) =>
        _config.ListQueueActions(limit);

    public long RecordQueueAction(QueueActionRecord action) => _config.AddQueueAction(action);

    public DateTimeOffset? GetLastQueueAction(string sessionId) =>
        _config.GetLastQueueAction(sessionId);

    private static long TryArtistId(BrainSnapshot snapshot, long trackId)
    {
        var track = snapshot.GetTrack(trackId);
        return track?.ArtistId ?? 0;
    }

    private static float[]? WeightedVector(
        BrainSnapshot snapshot,
        IEnumerable<(long TrackId, double Weight)> values)
    {
        var first = snapshot.GetTrackVector(values.FirstOrDefault().TrackId);
        if (first is null)
        {
            foreach (var (trackId, _) in values)
            {
                first = snapshot.GetTrackVector(trackId);
                if (first is not null)
                {
                    break;
                }
            }
        }
        if (first is null)
        {
            return null;
        }
        var sum = new float[first.Length];
        var total = 0.0;
        foreach (var (trackId, weight) in values)
        {
            var vector = snapshot.GetTrackVector(trackId);
            if (vector is null || vector.Length != sum.Length)
            {
                continue;
            }
            total += Math.Abs(weight);
            for (var i = 0; i < sum.Length; i++)
            {
                sum[i] += vector[i] / 127f * (float)weight;
            }
        }
        if (total < 1e-9)
        {
            return null;
        }
        var norm = Math.Sqrt(sum.Sum(value => value * value));
        if (norm < 1e-9)
        {
            return null;
        }
        for (var i = 0; i < sum.Length; i++)
        {
            sum[i] /= (float)norm;
        }
        return sum;
    }
}
