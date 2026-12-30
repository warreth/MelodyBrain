using MelodyBrain.Api.Configuration;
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

    public void InvalidateProfileCache()
    {
        lock (_profileGate)
        {
            _cachedProfile = null;
            _cachedVersion = null;
            _cachedSlot = null;
        }
    }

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
        var local = playedAt.ToLocalTime();
        var duration = durationSeconds ?? 0;
        var listened = Math.Max(0, listenedSeconds);
        var resolvedArtist = string.IsNullOrWhiteSpace(track.ArtistName)
            ? artist
            : track.ArtistName;
        var writeResult = _config.RecordOrUpgradeListeningEvent(new ListeningEventRecord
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
        if (writeResult == AppConfigStore.ListeningEventWriteResult.Inserted)
        {
            InvalidateProfileCache();
            return true;
        }
        return false;
    }

    public int RecordSyncedPlaysBatch(
        IReadOnlyList<(TrackRecord Track, string Artist, string Title, DateTimeOffset PlayedAt, int? DurationSeconds, int ListenedSeconds, string? UserId, string? ItemId, string Source)> items)
    {
        if (items.Count == 0)
        {
            return 0;
        }
        var now = DateTimeOffset.UtcNow;
        var records = new List<ListeningEventRecord>(items.Count);
        foreach (var item in items)
        {
            var local = item.PlayedAt.ToLocalTime();
            var duration = item.DurationSeconds ?? 0;
            var listened = Math.Max(0, item.ListenedSeconds);
            var resolvedArtist = string.IsNullOrWhiteSpace(item.Track.ArtistName)
                ? item.Artist
                : item.Track.ArtistName;
            records.Add(new ListeningEventRecord
            {
                ServerUserId = item.UserId,
                TrackId = item.Track.TrackId,
                TrackMbid = item.Track.RecordingMbid,
                ServerItemId = item.ItemId,
                Artist = resolvedArtist,
                Title = string.IsNullOrWhiteSpace(item.Track.Title) ? item.Title : item.Track.Title,
                ArtistKey = TextNormalizer.PrimaryArtistKey(resolvedArtist),
                StartedAt = item.PlayedAt,
                EndedAt = duration > 0 ? item.PlayedAt.AddSeconds(duration) : null,
                ListenedSeconds = duration > 0 ? Math.Min(listened == 0 ? duration : listened, duration) : listened,
                DurationSeconds = duration > 0 ? duration : null,
                CompletionRatio = duration > 0 ? Math.Clamp((double)listened / duration, 0, 1) : 1,
                EventType = ListeningEventTypes.SyncedPlay,
                HourOfDay = local.Hour,
                DayOfWeek = (int)local.DayOfWeek,
                Source = item.Source,
                CreatedAt = now,
            });
        }
        var inserted = _config.AddListeningEventsBatch(records);
        if (inserted > 0)
        {
            InvalidateProfileCache();
        }
        return inserted;
    }

    public long? GetListenBrainzWatermark(string username) => _config.GetListenBrainzWatermark(username);

    public void SaveListenBrainzWatermark(string username, long latestUnixSeconds) =>
        _config.SaveListenBrainzWatermark(username, latestUnixSeconds);

    public long? GetListenBrainzCursor(string username) => _config.GetListenBrainzCursor(username);

    public void SaveListenBrainzCursor(string username, long maxUnixSeconds) =>
        _config.SaveListenBrainzCursor(username, maxUnixSeconds);

    public void ClearListenBrainzCursor(string username) =>
        _config.ClearListenBrainzCursor(username);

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
                var weight = 0.5 * Math.Max(decay, 0.35);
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
                    negativeVectors.Add((negativeTrack, 2.0));
                }
                if (feedback.Action == FeedbackActions.ArtistMute && feedback.ArtistId is { } mutedArtist)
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
                negativeVectors.Add((resolvedId.Value, Math.Abs(weight)));
            }
        }

        profile.TasteVector = WeightedVector(snapshot, positiveVectors);
        profile.NegativeVector = WeightedVector(snapshot, negativeVectors);
        profile.SlotVector = profile.SlotEventCount >= 5 ? WeightedVector(snapshot, slotVectors) : null;
        return profile;
    }

    public TasteSummary GetTasteSummary(BrainSnapshot? snapshot)
    {
        var settings = _config.GetSettings();
        var events = _config.ListListeningEvents(1000);
        var feedback = _config.GetFeedbackResponses(200, FeedbackSources.User);
        var listeningCounts = _config.GetListeningCounts();
        var hourCounts = events.GroupBy(item => ListeningEventClassifier.DayPart(item.HourOfDay))
            .OrderByDescending(group => group.Count())
            .FirstOrDefault();
        var tagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<long, TrackRecord> feedbackTracks;
        var feedbackArtists = new Dictionary<long, ArtistRecord>();
        if (snapshot is not null)
        {
            var positiveTrackIds = events
                .Where(item => item.TrackId is not null && item.EventType is
                    ListeningEventTypes.Completed or ListeningEventTypes.Replayed or ListeningEventTypes.SyncedPlay)
                .Select(item => item.TrackId!.Value)
                .Distinct()
                .Take(500)
                .ToList();
            var tracks = snapshot.GetTracksByIds(positiveTrackIds);
            foreach (var track in tracks.Values)
            {
                foreach (var tag in (track.Tags ?? string.Empty)
                             .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    tagCounts[tag] = tagCounts.GetValueOrDefault(tag) + 1;
                }
            }

            feedbackTracks = snapshot.GetTracksByIds(
                feedback.Where(item => item.TrackId is not null).Select(item => item.TrackId!.Value));
            foreach (var artistId in feedback
                         .Where(item => item.TrackId is null && item.ArtistId is not null)
                         .Select(item => item.ArtistId!.Value)
                         .Distinct())
            {
                var artist = snapshot.GetArtist(artistId);
                if (artist is not null)
                {
                    feedbackArtists[artistId] = artist;
                }
            }
        }
        else
        {
            feedbackTracks = new Dictionary<long, TrackRecord>();
        }
        var feedbackResponses = feedback.Select(item =>
        {
            var track = item.TrackId is { } id && feedbackTracks.TryGetValue(id, out var value) ? value : null;
            var mutedArtist = track is null && item.ArtistId is { } aid && feedbackArtists.TryGetValue(aid, out var artist)
                ? artist
                : null;
            return new FeedbackResponse
            {
                Id = item.Id,
                TrackId = item.TrackId,
                ArtistId = item.ArtistId ?? track?.ArtistId,
                RecordingMbid = item.RecordingMbid,
                Action = item.Action,
                ArtistName = track?.ArtistName ?? mutedArtist?.Name ?? string.Empty,
                Title = track?.Title ?? string.Empty,
                CreatedAt = item.CreatedAt,
            };
        }).ToList();

        var topArtists = _config.GetTopListeningArtists(8)
            .Select(artist =>
            {
                if (artist.ArtistId is not null || snapshot is null || string.IsNullOrWhiteSpace(artist.Name))
                {
                    return artist;
                }
                var resolvedArtist = snapshot.FindArtist(artist.Name);
                if (resolvedArtist is null)
                {
                    var primary = TextNormalizer.PrimaryArtistKey(artist.Name);
                    if (primary.Length > 0)
                    {
                        resolvedArtist = snapshot.FindArtist(primary);
                    }
                }
                return resolvedArtist is null
                    ? artist
                    : new TasteArtist
                    {
                        ArtistId = resolvedArtist.ArtistId,
                        Name = artist.Name,
                        Plays = artist.Plays,
                    };
            })
            .ToList();

        return new TasteSummary
        {
            TotalEvents = listeningCounts.Total,
            Completed = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.Completed),
            EarlySkips = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.EarlySkip),
            MidSkips = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.MidSkip),
            Replayed = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.Replayed),
            SyncedPlays = listeningCounts.ByType.GetValueOrDefault(ListeningEventTypes.SyncedPlay),
            LivePlays = listeningCounts.Live,
            ActiveTimeSlot = ListeningEventClassifier.Slot(DateTimeOffset.Now.Hour, DateTimeOffset.Now.DayOfWeek),
            ActiveDayPart = ListeningEventClassifier.DayPart(DateTimeOffset.Now.Hour),
            TopArtists = topArtists,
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
            PersonalizationEnabled = settings.PersonalizationEnabled,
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
        InvalidateProfileCache();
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

    public bool RemoveFeedback(long id)
    {
        var removed = _config.DeleteFeedback(id);
        if (removed)
        {
            InvalidateProfileCache();
        }
        return removed;
    }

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
