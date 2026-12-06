using System.Diagnostics;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Engine;

public sealed class RecommendationException : Exception
{
    public int StatusCode { get; }

    public RecommendationException(string message, int statusCode = 400) : base(message)
    {
        StatusCode = statusCode;
    }
}

public sealed class RecommendationService
{
    private static readonly TimeSpan RecentWindow = TimeSpan.FromDays(30);
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;
    private readonly PersonalReranker? _reranker;

    public RecommendationService(BrainStore store, TrackResolver resolver)
        : this(store, resolver, null)
    {
    }

    public RecommendationService(
        BrainStore store,
        TrackResolver resolver,
        PersonalReranker? reranker)
    {
        _store = store;
        _resolver = resolver;
        _reranker = reranker;
    }

    public RecommendationResponse Radio(RadioRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var warnings = new List<string>();
        var seeds = ResolveSeeds(snapshot, request.Seeds, request.SeedTrackIds, warnings);
        if (seeds.Count == 0)
        {
            throw new RecommendationException("No seed could be resolved. Provide a track id, MBID, ISRC, artist/title or query.");
        }

        var history = ResolveHistory(snapshot, request.RecentHistory, warnings);
        var options = BuildOptions(request, history, request.LibraryTrackIds, request.RecentTrackIds, seeds);
        var vectors = seeds.Select(seed => seed.Vector).ToArray();
        var candidates = GatherCandidates(
            snapshot,
            vectors,
            options,
            useMaximumScore: false,
            minPerVector: seeds.Any(seed => seed.Track is null) ? 100 : 0);
        candidates = ApplyPersonalization(snapshot, candidates, options);
        var items = SelectWithFallback(
            candidates,
            () => ApplyPersonalization(
                snapshot,
                GatherCandidates(
                    snapshot,
                    vectors,
                    options,
                    useMaximumScore: false,
                    minPerVector: 350),
                options),
            options.Limit,
            warnings);
        return BuildResponse("radio", snapshot, seeds, items, stopwatch, warnings, null);
    }

    public RecommendationResponse PlaylistExtend(PlaylistExtendRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var warnings = new List<string>();
        var seeds = ResolveSeeds(snapshot, request.Seeds, request.SeedTrackIds, warnings);
        if (seeds.Count == 0)
        {
            throw new RecommendationException("No playlist seed could be resolved.");
        }

        var history = ResolveHistory(snapshot, request.RecentHistory, warnings);
        var options = BuildOptions(request, history, request.LibraryTrackIds, request.RecentTrackIds, seeds);
        var clusterCount = Math.Clamp(request.Clusters ?? Math.Min(3, seeds.Count), 1, 3);
        clusterCount = Math.Min(clusterCount, seeds.Count);
        var kmeans = KMeans.Fit(seeds.Select(seed => seed.Vector).ToArray(), clusterCount);
        var minPerVector = seeds.Any(seed => seed.Track is null) ? 100 : 0;

        List<Candidate> GatherClusters(int minimum)
        {
            var found = new List<Candidate>();
            for (var cluster = 0; cluster < kmeans.Clusters; cluster++)
            {
                var clusterSeeds = new[] { kmeans.Centroids[cluster] };
                var clusterCandidates = GatherCandidates(
                    snapshot,
                    clusterSeeds,
                    options,
                    useMaximumScore: true,
                    minPerVector: minimum);
                foreach (var candidate in clusterCandidates)
                {
                    candidate.Reason = $"cluster {cluster + 1}";
                }
                found.AddRange(clusterCandidates);
            }
            return found
                .GroupBy(candidate => candidate.Track.TrackId)
                .Select(group => group.OrderByDescending(candidate => candidate.Score).First())
                .ToList();
        }

        var merged = GatherClusters(minPerVector);
        merged = ApplyPersonalization(snapshot, merged, options);
        var items = SelectWithFallback(
            merged,
            () => ApplyPersonalization(snapshot, GatherClusters(350), options),
            options.Limit,
            warnings);
        return BuildResponse(
            "playlist-extend", snapshot, seeds, items, stopwatch, warnings, kmeans.Clusters);
    }

    public RecommendationResponse DiscoverWeekly(DiscoverWeeklyRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var warnings = new List<string>();
        var history = ResolveHistory(snapshot, request.History, warnings);
        if (history.Count == 0)
        {
            throw new RecommendationException("Discover Weekly needs at least one resolvable history track.");
        }

        var options = new RequestOptions(
            Math.Clamp(request.Limit, 1, 100),
            Math.Clamp(request.Adventure, 0.0, 1.0),
            request.GenreFilter,
            request.ExcludeLibrary,
            new HashSet<long>(request.LibraryTrackIds.Where(id => id >= 0)),
            BuildRecentIds(history, request.RecentTrackIds, warnings),
            new HashSet<long>(),
            request.FamiliarityMix ?? 20,
            request.UsePersonalization,
            request.AllowRecentPlayed);
        var historyIds = history.Select(item => item.Track.TrackId).ToHashSet();
        var centroid = KMeans.Centroid(history.Select(item => item.Vector).ToArray());
        var candidates = GatherCandidates(
            snapshot,
            new[] { centroid },
            options,
            useMaximumScore: true,
            extraExcluded: historyIds);
        candidates = ApplyPersonalization(snapshot, candidates, options);
        var items = SelectWithFallback(
            candidates,
            () => ApplyPersonalization(
                snapshot,
                GatherCandidates(
                    snapshot,
                    new[] { centroid },
                    options,
                    useMaximumScore: true,
                    extraExcluded: historyIds,
                    minPerVector: 350),
                options),
            options.Limit,
            warnings);
        return BuildResponse(
            "discover-weekly", snapshot, Array.Empty<ResolvedSeed>(), items, stopwatch, warnings, null);
    }

    public RecommendationResponse DailyMixes(DailyMixesRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var warnings = new List<string>();
        var history = ResolveHistory(snapshot, request.History, warnings);
        if (history.Count == 0)
        {
            throw new RecommendationException("Daily Mixes needs at least one resolvable history track.");
        }

        var tracksPerMix = Math.Clamp(request.TracksPerMix, 5, 50);
        var requestedMixes = Math.Clamp(request.MixCount, 3, 5);
        var mixCount = Math.Min(requestedMixes, Math.Max(1, history.Count));
        var kmeans = KMeans.Fit(history.Select(item => item.Vector).ToArray(), mixCount);
        var library = new HashSet<long>(request.LibraryTrackIds.Where(id => id >= 0));
        var recent = BuildRecentIds(history, request.RecentTrackIds, warnings);
        var historyIds = history.Select(item => item.Track.TrackId).ToHashSet();

        var knownTracks = library.Count > 0
            ? LoadTracks(snapshot, library).Values.ToList()
            : history
                .GroupBy(item => item.Track.TrackId)
                .Select(group => group.First().Track)
                .ToList();

        var mixes = new List<DailyMixResult>();
        var allItems = new List<RecommendationItem>();
        for (var cluster = 0; cluster < kmeans.Clusters; cluster++)
        {
            var centroid = kmeans.Centroids[cluster];
            var knownTarget = (int)Math.Round(tracksPerMix * 0.6, MidpointRounding.AwayFromZero);

            var knownCandidates = knownTracks
                .Select(track =>
                {
                    var vector = snapshot.GetTrackVector(track.TrackId);
                    return vector is null
                        ? null
                        : MakeCandidate(
                            track,
                            KMeans.Cosine(centroid, vector),
                            "known",
                            true,
                            request.Adventure,
                            request.GenreFilter);
                })
                .Where(candidate => candidate is not null)
                .Select(candidate => candidate!)
                .Where(candidate => !recent.Contains(candidate.Track.TrackId))
                .ToList();
            var knownOptions = new RequestOptions(
                knownTarget,
                Math.Clamp(request.Adventure, 0.0, 1.0),
                request.GenreFilter,
                false,
                library,
                recent,
                new HashSet<long>(),
                request.FamiliarityMix ?? 60,
                request.UsePersonalization,
                request.AllowRecentPlayed);
            knownCandidates = ApplyPersonalization(snapshot, knownCandidates, knownOptions);
            var knownItems = SelectWithFallback(
                knownCandidates,
                () => knownCandidates,
                knownTarget,
                warnings);
            var newTarget = Math.Max(0, tracksPerMix - knownItems.Count);

            var options = new RequestOptions(
                tracksPerMix,
                Math.Clamp(request.Adventure, 0.0, 1.0),
                request.GenreFilter,
                true,
                library,
                recent,
                new HashSet<long>(),
                request.FamiliarityMix ?? 60,
                request.UsePersonalization,
                request.AllowRecentPlayed);
            var newCandidates = GatherCandidates(
                snapshot,
                new[] { centroid },
                options,
                useMaximumScore: true,
                extraExcluded: historyIds);
            foreach (var candidate in newCandidates)
            {
                candidate.Reason = "new";
            }
            newCandidates = ApplyPersonalization(snapshot, newCandidates, options);
            var newItems = SelectWithFallback(
                newCandidates,
                () => ApplyPersonalization(
                    snapshot,
                    GatherCandidates(
                        snapshot,
                        new[] { centroid },
                        options,
                        useMaximumScore: true,
                        extraExcluded: historyIds,
                        minPerVector: 350),
                    options),
                newTarget,
                warnings);

            var merged = MergeDiverse(knownItems, newItems, tracksPerMix);
            var mix = new DailyMixResult
            {
                Name = $"Daily Mix {cluster + 1}",
                Cluster = cluster,
                Items = merged,
            };
            mixes.Add(mix);
            allItems.AddRange(merged);
        }

        return new RecommendationResponse
        {
            Mode = "daily-mixes",
            Model = ModelInfo.FromSnapshot(snapshot),
            Count = allItems.Count,
            Clusters = kmeans.Clusters,
            Items = allItems,
            Mixes = mixes,
            Warnings = warnings,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
        };
    }

    private List<ResolvedSeed> ResolveSeeds(
        BrainSnapshot snapshot,
        IEnumerable<SeedInput> seeds,
        IEnumerable<long> seedTrackIds,
        List<string> warnings)
    {
        var inputs = seeds.ToList();
        inputs.AddRange(seedTrackIds
            .Where(id => id >= 0)
            .Select(id => new SeedInput { TrackId = id }));
        var resolved = new List<ResolvedSeed>();
        foreach (var seed in inputs)
        {
            var match = _resolver.Resolve(snapshot, seed);
            if (match is null)
            {
                warnings.Add($"Could not resolve seed: {DescribeSeed(seed)}");
            }
            else
            {
                resolved.Add(match);
            }
        }
        return resolved;
    }

    private List<HistoryTrack> ResolveHistory(
        BrainSnapshot snapshot,
        IEnumerable<HistoryInput> history,
        List<string> warnings)
    {
        var result = new List<HistoryTrack>();
        var seen = new HashSet<long>();
        foreach (var item in history)
        {
            var seed = new SeedInput
            {
                TrackId = item.TrackId,
                Mbid = item.Mbid,
                Isrc = item.Isrc,
                Artist = item.Artist,
                Title = item.Title,
            };
            var match = _resolver.Resolve(snapshot, seed);
            if (match?.Track is null || match.Vector.Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(item.TrackId?.ToString())
                    || !string.IsNullOrWhiteSpace(item.Mbid)
                    || !string.IsNullOrWhiteSpace(item.Artist))
                {
                    warnings.Add($"Could not resolve history item: {DescribeHistory(item)}");
                }
                continue;
            }
            if (seen.Add(match.Track.TrackId))
            {
                result.Add(new HistoryTrack(match.Track, match.Vector, item.PlayedAt));
            }
        }
        return result;
    }

    private static HashSet<long> BuildRecentIds(
        IReadOnlyList<HistoryTrack> history,
        IEnumerable<long> explicitIds,
        List<string> warnings)
    {
        var cutoff = DateTimeOffset.UtcNow - RecentWindow;
        var ids = new HashSet<long>(explicitIds.Where(id => id >= 0));
        foreach (var item in history)
        {
            if (item.PlayedAt is not null && item.PlayedAt >= cutoff)
            {
                ids.Add(item.Track.TrackId);
            }
        }
        return ids;
    }

    private static RequestOptions BuildOptions(
        RecommendationRequestBase request,
        IReadOnlyList<HistoryTrack> history,
        IEnumerable<long> libraryTrackIds,
        IEnumerable<long> recentTrackIds,
        IReadOnlyList<ResolvedSeed> seeds)
    {
        var warnings = new List<string>();
        return new RequestOptions(
            Math.Clamp(request.Limit, 1, 500),
            Math.Clamp(request.Adventure, 0.0, 1.0),
            request.GenreFilter,
            request.ExcludeLibrary,
            new HashSet<long>(libraryTrackIds.Where(id => id >= 0)),
            BuildRecentIds(history, recentTrackIds, warnings),
            seeds.Where(seed => seed.Track is not null).Select(seed => seed.Track!.TrackId).ToHashSet(),
            request.FamiliarityMix ?? 60,
            request.UsePersonalization,
            request.AllowRecentPlayed);
    }

    private List<Candidate> GatherCandidates(
        BrainSnapshot snapshot,
        IReadOnlyList<sbyte[]> vectors,
        RequestOptions options,
        bool useMaximumScore,
        IReadOnlySet<long>? extraExcluded = null,
        int minPerVector = 0)
    {
        var perVector = Math.Clamp(Math.Max(options.Limit * 10, minPerVector), 100, 500);
        var accumulator = new Dictionary<long, Accumulator>();
        foreach (var vector in vectors)
        {
            foreach (var hit in snapshot.SearchTracks(vector, perVector))
            {
                var trackId = (long)hit.Key;
                if (options.SeedTracks.Contains(trackId)
                    || options.Recent.Contains(trackId)
                    || (extraExcluded?.Contains(trackId) ?? false))
                {
                    continue;
                }
                var similarity = Math.Clamp(1.0 - hit.Distance, -1.0, 1.0);
                if (!accumulator.TryGetValue(trackId, out var value))
                {
                    value = new Accumulator();
                    accumulator[trackId] = value;
                }
                if (useMaximumScore)
                {
                    value.Score = Math.Max(value.Score, similarity);
                }
                else
                {
                    value.Score += similarity;
                    value.Count++;
                }
            }
        }

        var metadata = snapshot.GetTracksByIds(accumulator.Keys);
        var candidates = new List<Candidate>(metadata.Count);
        foreach (var (trackId, value) in accumulator)
        {
            if (!metadata.TryGetValue(trackId, out var track))
            {
                continue;
            }
            if (options.ExcludeLibrary && options.Library.Contains(track.TrackId))
            {
                continue;
            }
            if (!TextNormalizer.MatchesGenre(track.Tags, options.GenreFilter))
            {
                continue;
            }
            var score = useMaximumScore ? value.Score : value.Score / Math.Max(1, value.Count);
            var candidate = MakeCandidate(
                track,
                score,
                "radio",
                options.Library.Contains(track.TrackId),
                options.Adventure,
                options.GenreFilter);
            candidate.Vector = snapshot.GetTrackVector(track.TrackId);
            candidates.Add(candidate);
        }
        return candidates;
    }

    private static Candidate MakeCandidate(
        TrackRecord track,
        double score,
        string reason,
        bool inLibrary,
        double adventure,
        string? genreFilter)
    {
        var adjusted = score + (0.5 - adventure) * (track.Popularity - 0.5) * 0.35;
        return new Candidate
        {
            Track = track,
            Score = adjusted,
            Reason = reason,
            InLibrary = inLibrary,
        };
    }

    private List<Candidate> ApplyPersonalization(
        BrainSnapshot snapshot,
        IReadOnlyList<Candidate> candidates,
        RequestOptions options)
    {
        if (_reranker is null || candidates.Count == 0)
        {
            return candidates.ToList();
        }
        var byId = candidates.ToDictionary(candidate => candidate.Track.TrackId);
        var reranked = _reranker.Rerank(
            snapshot,
            candidates.Select(candidate => new RerankCandidate(
                candidate.Track,
                candidate.Vector,
                candidate.Score,
                candidate.InLibrary,
                candidate.Reason)).ToList(),
            new RerankRequest
            {
                Limit = options.Limit,
                FamiliarityMix = options.FamiliarityMix,
                UsePersonalization = options.UsePersonalization,
                AllowRecent = options.AllowRecent,
            });
        return reranked
            .Where(item => byId.ContainsKey(item.Track.TrackId))
            .Select(item => new Candidate
            {
                Track = item.Track,
                Score = item.RawScore,
                Reason = item.Reason,
                InLibrary = item.InLibrary,
                Vector = byId[item.Track.TrackId].Vector,
            })
            .ToList();
    }

    private static List<RecommendationItem> SelectDiverse(
        IEnumerable<Candidate> candidates,
        int limit,
        bool preserveOrder = false,
        int maxPerArtist = 2,
        bool allowAdjacent = false)
    {
        var selected = new List<RecommendationItem>();
        if (limit <= 0)
        {
            return selected;
        }

        var perArtistKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var perArtistId = new Dictionary<long, int>();
        var selectedIds = new HashSet<long>();
        string previousArtistKey = string.Empty;
        long previousArtistId = -1;
        var remaining = preserveOrder
            ? candidates.ToList()
            : candidates
                .OrderByDescending(candidate => candidate.Score)
                .ThenByDescending(candidate => candidate.Track.Popularity)
                .ToList();

        // A second pass is needed: candidates for a strong artist can be
        // adjacent in score order, while the no-consecutive-artist rule still
        // allows a second track from that artist once another artist is picked.
        while (selected.Count < limit && remaining.Count > 0)
        {
            var added = false;
            for (var index = 0; index < remaining.Count && selected.Count < limit;)
            {
                var candidate = remaining[index];
                var artistKey = DiversityKey(candidate.Track);
                var artistId = candidate.Track.ArtistId;
                if (selectedIds.Contains(candidate.Track.TrackId)
                    || (maxPerArtist > 0
                        && (perArtistKey.GetValueOrDefault(artistKey) >= maxPerArtist
                            || perArtistId.GetValueOrDefault(artistId) >= maxPerArtist))
                    || (!allowAdjacent
                        && (artistKey == previousArtistKey || artistId == previousArtistId)))
                {
                    index++;
                    continue;
                }
                selected.Add(ToItem(candidate));
                selectedIds.Add(candidate.Track.TrackId);
                perArtistKey[artistKey] = perArtistKey.GetValueOrDefault(artistKey) + 1;
                perArtistId[artistId] = perArtistId.GetValueOrDefault(artistId) + 1;
                previousArtistKey = artistKey;
                previousArtistId = artistId;
                remaining.RemoveAt(index);
                added = true;
            }
            if (!added)
            {
                break;
            }
        }
        return selected;
    }

    private static List<RecommendationItem> SelectWithFallback(
        IReadOnlyList<Candidate> initial,
        Func<IReadOnlyList<Candidate>> expand,
        int limit,
        List<string> warnings)
    {
        var selected = SelectDiverse(initial, limit, preserveOrder: true);
        if (selected.Count >= limit)
        {
            return selected;
        }

        var expanded = expand();
        foreach (var maxPerArtist in new[] { 2, 3, 4, 0 })
        {
            var attempt = SelectDiverse(
                expanded,
                limit,
                preserveOrder: true,
                maxPerArtist,
                allowAdjacent: maxPerArtist == 0);
            if (attempt.Count > selected.Count)
            {
                selected = attempt;
            }
            if (selected.Count >= limit)
            {
                break;
            }
        }
        if (selected.Count < limit)
        {
            warnings.Add(
                $"Only {selected.Count} tracks passed the diversity and filtering rules.");
        }
        return selected;
    }

    private static List<RecommendationItem> MergeDiverse(
        IEnumerable<RecommendationItem> known,
        IEnumerable<RecommendationItem> newItems,
        int limit)
    {
        var result = new List<RecommendationItem>();
        var perArtistKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var perArtistId = new Dictionary<long, int>();
        var seen = new HashSet<long>();
        string previousArtistKey = string.Empty;
        long previousArtistId = -1;
        foreach (var item in known.Concat(newItems))
        {
            if (result.Count >= limit)
            {
                break;
            }
            var artistKey = DiversityKey(item.ArtistName, item.ArtistId);
            if (!seen.Add(item.TrackId)
                || perArtistKey.GetValueOrDefault(artistKey) >= 2
                || perArtistId.GetValueOrDefault(item.ArtistId) >= 2
                || artistKey == previousArtistKey
                || item.ArtistId == previousArtistId)
            {
                continue;
            }
            result.Add(item);
            perArtistKey[artistKey] = perArtistKey.GetValueOrDefault(artistKey) + 1;
            perArtistId[item.ArtistId] = perArtistId.GetValueOrDefault(item.ArtistId) + 1;
            previousArtistKey = artistKey;
            previousArtistId = item.ArtistId;
        }
        return result;
    }

    private static string DiversityKey(TrackRecord track) =>
        DiversityKey(track.ArtistName, track.ArtistId);

    private static string DiversityKey(string artistName, long artistId)
    {
        var key = TextNormalizer.PrimaryArtistKey(artistName);
        return key.Length > 0 ? key : $"id:{artistId}";
    }

    private static RecommendationItem ToItem(Candidate candidate)
    {
        var calibrated = ScoreCalibration.Calibrate(candidate.Score);
        return new RecommendationItem
        {
            TrackId = candidate.Track.TrackId,
            RecordingMbid = candidate.Track.RecordingMbid,
            Isrc = candidate.Track.Isrc,
            ArtistId = candidate.Track.ArtistId,
            ArtistName = candidate.Track.ArtistName,
            Title = candidate.Track.Title,
            ReleaseYear = candidate.Track.ReleaseYear,
            Popularity = candidate.Track.Popularity,
            Tags = candidate.Track.Tags,
            Score = calibrated,
            MatchPercent = ScoreCalibration.ToMatchPercent(calibrated),
            InLibrary = candidate.InLibrary,
            Reason = candidate.Reason,
        };
    }

    private static IReadOnlyDictionary<long, TrackRecord> LoadTracks(
        BrainSnapshot snapshot,
        IEnumerable<long> ids)
    {
        var result = new Dictionary<long, TrackRecord>();
        foreach (var chunk in ids.Distinct().Chunk(500))
        {
            foreach (var (id, track) in snapshot.GetTracksByIds(chunk))
            {
                result[id] = track;
            }
        }
        return result;
    }

    private static RecommendationResponse BuildResponse(
        string mode,
        BrainSnapshot snapshot,
        IReadOnlyList<ResolvedSeed> seeds,
        IReadOnlyList<RecommendationItem> items,
        Stopwatch stopwatch,
        List<string> warnings,
        int? clusters)
    {
        var first = seeds.FirstOrDefault();
        return new RecommendationResponse
        {
            Mode = mode,
            Model = ModelInfo.FromSnapshot(snapshot),
            SeedMethod = first?.Method,
            SeedTrackId = first?.Track?.TrackId,
            Count = items.Count,
            Clusters = clusters,
            Items = items.ToList(),
            Warnings = warnings,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
        };
    }

    private static string DescribeSeed(SeedInput seed) =>
        seed.TrackId?.ToString()
        ?? seed.Mbid
        ?? seed.Isrc
        ?? seed.Query
        ?? $"{seed.Artist} - {seed.Title}";

    private static string DescribeHistory(HistoryInput history) =>
        history.TrackId?.ToString()
        ?? history.Mbid
        ?? $"{history.Artist} - {history.Title}";

    private sealed class RequestOptions
    {
        public int Limit { get; }
        public double Adventure { get; }
        public string? GenreFilter { get; }
        public bool ExcludeLibrary { get; }
        public HashSet<long> Library { get; }
        public HashSet<long> Recent { get; }
        public HashSet<long> SeedTracks { get; }
        public int FamiliarityMix { get; }
        public bool UsePersonalization { get; }
        public bool AllowRecent { get; }

        public RequestOptions(
            int limit,
            double adventure,
            string? genreFilter,
            bool excludeLibrary,
            HashSet<long> library,
            HashSet<long> recent,
            HashSet<long> seedTracks,
            int familiarityMix = 60,
            bool usePersonalization = true,
            bool allowRecent = false)
        {
            Limit = limit;
            Adventure = adventure;
            GenreFilter = genreFilter;
            ExcludeLibrary = excludeLibrary;
            Library = library;
            Recent = recent;
            SeedTracks = seedTracks;
            FamiliarityMix = Math.Clamp(familiarityMix, 0, 100);
            UsePersonalization = usePersonalization;
            AllowRecent = allowRecent;
        }
    }

    private sealed class Accumulator
    {
        public double Score { get; set; }
        public int Count { get; set; }
    }

    private sealed class Candidate
    {
        public required TrackRecord Track { get; init; }
        public double Score { get; set; }
        public string Reason { get; set; } = "radio";
        public bool InLibrary { get; init; }
        public sbyte[]? Vector { get; set; }
    }

    private sealed record HistoryTrack(TrackRecord Track, sbyte[] Vector, DateTimeOffset? PlayedAt);
}
