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
            options,
            warnings);
        ScoreCalibration.ApplyDisplaySpread(items);
        return BuildResponse("radio", snapshot, seeds, items, options, stopwatch, warnings, null);
    }

    public List<RecommendationItem> ScoreLibraryTracksForSeeds(
        RadioRequest request,
        IReadOnlyCollection<long> candidateTrackIds)
    {
        if (candidateTrackIds.Count == 0 || !_store.HasModel)
        {
            return new List<RecommendationItem>();
        }
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var warnings = new List<string>();
        var seeds = ResolveSeeds(snapshot, request.Seeds, request.SeedTrackIds, warnings);
        if (seeds.Count == 0)
        {
            return new List<RecommendationItem>();
        }
        var history = ResolveHistory(snapshot, request.RecentHistory, warnings);
        var options = BuildOptions(request, history, request.LibraryTrackIds, request.RecentTrackIds, seeds);
        var vectors = seeds.Select(seed => seed.Vector).ToArray();
        var queryNorms = new double[vectors.Length];
        for (var qi = 0; qi < vectors.Length; qi++)
        {
            queryNorms[qi] = KMeans.Norm(vectors[qi]);
        }

        var eligibleIds = candidateTrackIds
            .Where(id => id >= 0
                         && !options.SeedTracks.Contains(id)
                         && !options.Recent.Contains(id)
                         && (!options.LibraryOnly || options.Library.Contains(id)))
            .Distinct()
            .ToList();
        if (eligibleIds.Count == 0)
        {
            return new List<RecommendationItem>();
        }

        var metadata = LoadTracks(snapshot, eligibleIds);
        var items = new List<RecommendationItem>(metadata.Count);
        foreach (var (trackId, track) in metadata)
        {
            if (!TextNormalizer.MatchesGenre(track.Tags, options.GenreFilter))
            {
                continue;
            }
            var vec = snapshot.GetTrackVector(trackId);
            if (vec is null || vec.Length == 0)
            {
                continue;
            }
            double sum = 0;
            for (var qi = 0; qi < vectors.Length; qi++)
            {
                sum += KMeans.CosineWithPrecomputedLeftNorm(vectors[qi], queryNorms[qi], vec);
            }
            var sim = Math.Clamp(sum / Math.Max(1, vectors.Length), -1.0, 1.0);
            var candidate = MakeCandidate(
                track,
                sim,
                "radio",
                options.Library.Contains(trackId),
                options.Adventure,
                options.GenreFilter);
            items.Add(ToItem(candidate));
        }
        return items;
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
            options,
            warnings);
        ScoreCalibration.ApplyDisplaySpread(items);
        return BuildResponse(
            "playlist-extend", snapshot, seeds, items, options, stopwatch, warnings, kmeans.Clusters);
    }

    public async Task<RecommendationResponse> PlaylistExtendWithBpmAsync(
        PlaylistExtendRequest request,
        BpmLookupService bpmLookup,
        IReadOnlyDictionary<long, double>? serverLibraryBpms = null,
        IReadOnlySet<long>? extraExcluded = null,
        CancellationToken cancellationToken = default)
    {
        var bpmSpec = BpmFilterSpec.Create(request.BpmMin, request.BpmMax, request.IncludeHalfDoubleTime)
                      ?? throw new RecommendationException("Specify a BPM or BPM range (e.g. 170 or 170-175).");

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
        if (options.LibraryOnly && options.Library.Count == 0)
        {
            warnings.Add("No synced library tracks available for 'library only' mode.");
        }
        var poolLimit = Math.Clamp(options.Limit * 20, 240, 600);
        var poolOptions = new RequestOptions(
            poolLimit,
            options.Adventure,
            options.GenreFilter,
            options.ExcludeLibrary,
            options.Library,
            options.Recent,
            options.SeedTracks,
            options.FamiliarityMix,
            options.UsePersonalization,
            options.AllowRecent,
            options.LibraryOnly);

        var clusterCount = Math.Clamp(request.Clusters ?? Math.Min(3, seeds.Count), 1, 3);
        clusterCount = Math.Min(clusterCount, seeds.Count);
        var kmeans = KMeans.Fit(seeds.Select(seed => seed.Vector).ToArray(), clusterCount);

        var found = new List<Candidate>();
        for (var cluster = 0; cluster < kmeans.Clusters; cluster++)
        {
            var clusterSeeds = new[] { kmeans.Centroids[cluster] };
            var clusterCandidates = GatherCandidates(
                snapshot,
                clusterSeeds,
                poolOptions,
                useMaximumScore: true,
                extraExcluded: extraExcluded,
                minPerVector: 400);
            foreach (var candidate in clusterCandidates)
            {
                candidate.Reason = $"cluster {cluster + 1}";
            }
            found.AddRange(clusterCandidates);
        }

        var merged = found
            .GroupBy(candidate => candidate.Track.TrackId)
            .Select(group => group.OrderByDescending(candidate => candidate.Score).First())
            .ToList();
        merged = ApplyPersonalization(snapshot, merged, poolOptions);
        if (extraExcluded is { Count: > 0 })
        {
            merged = merged.Where(c => !extraExcluded.Contains(c.Track.TrackId)).ToList();
        }

        var scanQueue = OrderCandidatesForBpmScan(merged, options);
        var maxScan = Math.Min(
            scanQueue.Count,
            Math.Max(bpmLookup.Options.MaxScanCandidates, options.Limit * 8));
        var headroomTarget = options.Limit + 8;

        var matchedCandidates = new List<Candidate>();
        var bpmMeta = new Dictionary<long, (double Bpm, string Source, string MatchKind)>();
        var scanned = 0;
        var withBpm = 0;
        var cacheHits = 0;

        foreach (var batch in scanQueue.Take(maxScan).Chunk(25))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var probes = batch.Select(c => new BpmTrackProbe(
                c.Track.TrackId.ToString(),
                c.Track.TrackId,
                null,
                c.Track.RecordingMbid,
                c.Track.Isrc,
                c.Track.ArtistName,
                c.Track.Title,
                c.Track.Bpm,
                c.Track.BpmConf)).ToList();

            var lookup = await bpmLookup.ResolveBatchAsync(
                probes,
                bpmSpec,
                serverLibraryBpms,
                null,
                cancellationToken).ConfigureAwait(false);
            scanned += batch.Length;
            cacheHits += lookup.CacheHits;

            foreach (var candidate in batch)
            {
                var key = candidate.Track.TrackId.ToString();
                if (!lookup.Outcomes.TryGetValue(key, out var outcome) || outcome.Bpm is not { } bpm)
                {
                    continue;
                }
                withBpm++;
                var match = BpmMatcher.Match(bpm, bpmSpec);
                if (!match.IsMatch)
                {
                    continue;
                }
                matchedCandidates.Add(candidate);
                bpmMeta[candidate.Track.TrackId] = (bpm, outcome.Source, match.MatchKind ?? "exact");
            }

            if (HasEnoughBpmMatches(matchedCandidates, options, headroomTarget))
            {
                break;
            }
        }

        var selectionWarnings = new List<string>();
        var items = SelectWithFallback(
            matchedCandidates,
            () => matchedCandidates,
            options,
            selectionWarnings);
        ScoreCalibration.ApplyDisplaySpread(items);
        foreach (var item in items)
        {
            if (bpmMeta.TryGetValue(item.TrackId, out var meta))
            {
                item.Bpm = Math.Round(meta.Bpm, 1);
                item.BpmSource = meta.Source;
                item.BpmMatchKind = meta.MatchKind;
            }
        }

        string note;
        if (items.Count == 0)
        {
            note = $"No tracks matched {bpmSpec.RangeLabel} after checking {scanned} similar candidates.";
            warnings.Add(note);
        }
        else if (items.Count < options.Limit)
        {
            note = $"Found {items.Count} of {options.Limit} tracks in {bpmSpec.RangeLabel} (checked {scanned} candidates).";
            warnings.Add(note);
        }
        else
        {
            note = $"All {items.Count} tracks verified in {bpmSpec.RangeLabel}.";
        }

        var response = BuildResponse(
            "playlist-extend", snapshot, seeds, items, options, stopwatch, warnings, kmeans.Clusters);
        return new RecommendationResponse
        {
            Mode = response.Mode,
            Model = response.Model,
            SeedMethod = response.SeedMethod,
            SeedTrackId = response.SeedTrackId,
            Count = response.Count,
            Clusters = response.Clusters,
            FamiliarityMix = response.FamiliarityMix,
            InLibraryCount = response.InLibraryCount,
            DiscoveryCount = response.DiscoveryCount,
            MixNote = response.MixNote,
            Items = response.Items,
            Mixes = response.Mixes,
            BpmFilter = new BpmFilterSummaryDto
            {
                MinBpm = bpmSpec.MinBpm,
                MaxBpm = bpmSpec.MaxBpm,
                IncludeHalfDoubleTime = bpmSpec.IncludeHalfDoubleTime,
                CandidatesScanned = scanned,
                CandidatesWithBpm = withBpm,
                MatchedCount = items.Count,
                CacheHits = cacheHits,
                Note = note,
            },
            Warnings = response.Warnings,
            ElapsedMs = response.ElapsedMs,
        };
    }

    private static List<Candidate> OrderCandidatesForBpmScan(
        IReadOnlyList<Candidate> candidates,
        RequestOptions options)
    {
        if (options.LibraryOnly
            || options.ExcludeLibrary
            || options.Library.Count == 0
            || options.FamiliarityMix is <= 0 or >= 100)
        {
            return candidates.ToList();
        }

        var fam = candidates.Where(c => c.InLibrary).ToList();
        var fresh = candidates.Where(c => !c.InLibrary).ToList();
        var ordered = new List<Candidate>(candidates.Count);
        var famIdx = 0;
        var freshIdx = 0;
        var acc = 0;
        while (famIdx < fam.Count || freshIdx < fresh.Count)
        {
            acc += options.FamiliarityMix;
            var wantFam = acc >= 100;
            if (wantFam)
            {
                acc -= 100;
            }
            if (wantFam && famIdx < fam.Count)
            {
                ordered.Add(fam[famIdx++]);
            }
            else if (freshIdx < fresh.Count)
            {
                ordered.Add(fresh[freshIdx++]);
            }
            else if (famIdx < fam.Count)
            {
                ordered.Add(fam[famIdx++]);
            }
        }
        return ordered;
    }

    private static bool HasEnoughBpmMatches(
        IReadOnlyList<Candidate> matched,
        RequestOptions options,
        int headroomTarget)
    {
        if (matched.Count < headroomTarget)
        {
            return false;
        }
        if (options.LibraryOnly || options.ExcludeLibrary || options.Library.Count == 0 || options.FamiliarityMix is <= 0 or >= 100)
        {
            return true;
        }
        var famQuota = (int)Math.Round(options.Limit * options.FamiliarityMix / 100.0, MidpointRounding.AwayFromZero);
        var freshQuota = options.Limit - famQuota;
        var famCount = matched.Count(c => c.InLibrary);
        var freshCount = matched.Count - famCount;
        return famCount >= famQuota && freshCount >= freshQuota;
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
            options,
            warnings);
        ScoreCalibration.ApplyDisplaySpread(items);
        return BuildResponse(
            "discover-weekly", snapshot, Array.Empty<ResolvedSeed>(), items, options, stopwatch, warnings, null);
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
        var libraryOnly = request.LibraryOnly;
        var familiarity = libraryOnly ? 100 : Math.Clamp(request.FamiliarityMix ?? 60, 0, 100);
        for (var cluster = 0; cluster < kmeans.Clusters; cluster++)
        {
            var centroid = kmeans.Centroids[cluster];
            var knownTarget = (int)Math.Round(tracksPerMix * (familiarity / 100.0), MidpointRounding.AwayFromZero);

            List<RecommendationItem> knownItems;
            if (knownTarget > 0)
            {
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
                    100,
                    request.UsePersonalization,
                    request.AllowRecentPlayed);
                knownCandidates = ApplyPersonalization(snapshot, knownCandidates, knownOptions);
                knownItems = SelectWithFallback(
                    knownCandidates,
                    () => knownCandidates,
                    knownTarget,
                    warnings);
            }
            else
            {
                knownItems = new List<RecommendationItem>();
            }

            List<RecommendationItem> newItems;
            if (libraryOnly || familiarity >= 100)
            {
                newItems = new List<RecommendationItem>();
            }
            else
            {
                var options = new RequestOptions(
                    tracksPerMix,
                    Math.Clamp(request.Adventure, 0.0, 1.0),
                    request.GenreFilter,
                    true,
                    library,
                    recent,
                    new HashSet<long>(),
                    0,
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
                newItems = SelectWithFallback(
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
                    tracksPerMix,
                    warnings);
            }

            var merged = MergeDiverse(knownItems, newItems, tracksPerMix);
            ScoreCalibration.ApplyDisplaySpread(merged);
            var mix = new DailyMixResult
            {
                Name = $"Daily Mix {cluster + 1}",
                Cluster = cluster,
                Items = merged,
            };
            mixes.Add(mix);
            allItems.AddRange(merged);
        }

        var mixesInLib = allItems.Count(item => item.InLibrary);
        var mixesFresh = allItems.Count - mixesInLib;
        var mixNote = library.Count == 0 && familiarity > 0
            ? "No library synced yet. Showing new discoveries until a music server connects."
            : null;
        return new RecommendationResponse
        {
            Mode = "daily-mixes",
            Model = ModelInfo.FromSnapshot(snapshot),
            Count = allItems.Count,
            Clusters = kmeans.Clusters,
            FamiliarityMix = familiarity,
            InLibraryCount = mixesInLib,
            DiscoveryCount = mixesFresh,
            MixNote = mixNote,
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
        var unresolvedCount = 0;
        string? firstUnresolved = null;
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
                    unresolvedCount++;
                    firstUnresolved ??= DescribeHistory(item);
                }
                continue;
            }
            if (seen.Add(match.Track.TrackId))
            {
                result.Add(new HistoryTrack(match.Track, match.Vector, item.PlayedAt));
            }
        }
        if (unresolvedCount > 0 && result.Count == 0)
        {
            warnings.Add(unresolvedCount == 1
                ? $"Could not resolve history item: {firstUnresolved}"
                : $"Could not resolve {unresolvedCount} history items against the model catalog.");
        }
        else if (unresolvedCount > result.Count && result.Count < 10)
        {
            warnings.Add($"{unresolvedCount} recent history tracks were not found in the model catalog.");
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
        if (request.LibraryOnly && request.ExcludeLibrary)
        {
            throw new RecommendationException("Cannot combine libraryOnly and excludeLibrary.");
        }
        var warnings = new List<string>();
        var familiarity = request.ExcludeLibrary
            ? 0
            : (request.FamiliarityMix ?? (request.LibraryOnly ? 60 : 60));
        return new RequestOptions(
            Math.Clamp(request.Limit, 1, 500),
            Math.Clamp(request.Adventure, 0.0, 1.0),
            request.GenreFilter,
            request.ExcludeLibrary,
            new HashSet<long>(libraryTrackIds.Where(id => id >= 0)),
            BuildRecentIds(history, recentTrackIds, warnings),
            seeds.Where(seed => seed.Track is not null).Select(seed => seed.Track!.TrackId).ToHashSet(),
            familiarity,
            request.UsePersonalization,
            request.AllowRecentPlayed,
            request.LibraryOnly);
    }

    private List<Candidate> GatherCandidates(
        BrainSnapshot snapshot,
        IReadOnlyList<sbyte[]> vectors,
        RequestOptions options,
        bool useMaximumScore,
        IReadOnlySet<long>? extraExcluded = null,
        int minPerVector = 0)
    {
        if (options.LibraryOnly && options.Library.Count == 0)
        {
            return new List<Candidate>();
        }

        var perVector = Math.Clamp(Math.Max(options.Limit * 10, minPerVector), 100, 500);
        var accumulator = new Dictionary<long, Accumulator>();
        if (!options.LibraryOnly)
        {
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
        }

        // When LibraryOnly or FamiliarityMix > 0 and a library is synced, also score synced
        // library tracks directly against the seed vector(s) so relevant
        // in-library matches are available even if outside top global ANN hits.
        if ((options.LibraryOnly || (options.FamiliarityMix > 0 && !options.ExcludeLibrary)) && options.Library.Count > 0)
        {
            var extraLibIds = options.Library
                .Where(id => !accumulator.ContainsKey(id)
                             && !options.SeedTracks.Contains(id)
                             && !options.Recent.Contains(id)
                             && !(extraExcluded?.Contains(id) ?? false))
                .Take(20000)
                .ToList();
            if (extraLibIds.Count > 0)
            {
                var libCap = options.LibraryOnly
                    ? Math.Max(options.Limit * 8, 240)
                    : Math.Max(options.Limit * 4, 80);
                var queryNorms = new double[vectors.Count];
                for (var qi = 0; qi < vectors.Count; qi++)
                {
                    queryNorms[qi] = KMeans.Norm(vectors[qi]);
                }

                var topHeap = new PriorityQueue<long, double>(libCap + 1);
                foreach (var libId in extraLibIds)
                {
                    var vec = snapshot.GetTrackVector(libId);
                    if (vec is null || vec.Length == 0)
                    {
                        continue;
                    }
                    double sim;
                    if (useMaximumScore)
                    {
                        sim = double.NegativeInfinity;
                        for (var qi = 0; qi < vectors.Count; qi++)
                        {
                            var s = KMeans.CosineWithPrecomputedLeftNorm(vectors[qi], queryNorms[qi], vec);
                            if (s > sim)
                            {
                                sim = s;
                            }
                        }
                    }
                    else
                    {
                        double sum = 0;
                        for (var qi = 0; qi < vectors.Count; qi++)
                        {
                            sum += KMeans.CosineWithPrecomputedLeftNorm(vectors[qi], queryNorms[qi], vec);
                        }
                        sim = sum / Math.Max(1, vectors.Count);
                    }
                    if (sim >= 0.05)
                    {
                        var clamped = Math.Clamp(sim, -1.0, 1.0);
                        if (topHeap.Count < libCap)
                        {
                            topHeap.Enqueue(libId, clamped);
                        }
                        else if (topHeap.TryPeek(out _, out var minScore) && clamped > minScore)
                        {
                            topHeap.DequeueEnqueue(libId, clamped);
                        }
                    }
                }
                while (topHeap.TryDequeue(out var libId, out var sim))
                {
                    accumulator[libId] = new Accumulator { Score = sim, Count = 1 };
                }
            }
        }

        var metadata = LoadTracks(snapshot, accumulator.Keys);
        var candidates = new List<Candidate>(metadata.Count);
        foreach (var (trackId, value) in accumulator)
        {
            if (!metadata.TryGetValue(trackId, out var track))
            {
                continue;
            }
            if (options.LibraryOnly && !options.Library.Contains(track.TrackId))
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
            BaseScore = adjusted,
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
                // Rerank and filter every candidate here; SelectWithFallback
                // owns truncation and the familiarity mix. Mixing twice would
                // let the second pass drop the only familiar library tracks.
                Limit = 0,
                FamiliarityMix = options.FamiliarityMix,
                UsePersonalization = options.UsePersonalization,
                AllowRecent = options.AllowRecent,
                LibrarySynced = options.Library.Count > 0,
                LibraryOnly = options.LibraryOnly,
            });
        return reranked
            .Where(item => byId.ContainsKey(item.Track.TrackId))
            .Select(item => new Candidate
            {
                Track = item.Track,
                Score = item.RawScore,
                BaseScore = item.BaseScore,
                Reason = item.Reason,
                InLibrary = item.InLibrary,
                IsPlayedOrLiked = item.IsPlayedOrLiked,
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
        RequestOptions options,
        List<string> warnings) =>
        SelectWithFallback(initial, expand, options.Limit, warnings, options.FamiliarityMix, options.Library.Count > 0, options.LibraryOnly);

    private static List<RecommendationItem> SelectWithFallback(
        IReadOnlyList<Candidate> initial,
        Func<IReadOnlyList<Candidate>> expand,
        int limit,
        List<string> warnings,
        int? familiarityMix = null,
        bool librarySynced = false,
        bool libraryOnly = false)
    {
        List<RecommendationItem> PickDiverse(IReadOnlyList<Candidate> pool, int maxPerArtist, bool allowAdjacent)
        {
            if (familiarityMix is null || !librarySynced)
            {
                return SelectDiverse(pool, limit, preserveOrder: true, maxPerArtist, allowAdjacent);
            }
            // Apply artist-diversity rules while respecting the FamiliarityMix quota & interleaving.
            var famQuota = Math.Clamp(
                (int)Math.Round(limit * Math.Clamp(familiarityMix.Value, 0, 100) / 100.0, MidpointRounding.AwayFromZero),
                0,
                limit);
            var freshQuota = limit - famQuota;
            var famPool = libraryOnly
                ? pool.Where(c => c.IsPlayedOrLiked).ToList()
                : pool.Where(c => c.InLibrary).ToList();
            var freshPool = libraryOnly
                ? pool.Where(c => !c.IsPlayedOrLiked).ToList()
                : pool.Where(c => !c.InLibrary).ToList();
            if (famPool.Count > 0 && freshPool.Count > 0 && familiarityMix.Value > 0 && familiarityMix.Value < 100)
            {
                var topBase = pool.Max(c => c.BaseScore);
                var minBase = topBase >= 0.35
                    ? Math.Max(0.28, topBase - 0.24)
                    : Math.Max(0.05, topBase - 0.25);
                if (libraryOnly)
                {
                    var filteredFresh = freshPool.Where(c => c.BaseScore >= minBase).ToList();
                    if (filteredFresh.Count > 0 || famPool.Count >= limit)
                    {
                        freshPool = filteredFresh;
                    }
                }
                else
                {
                    var famTop = famPool.Max(c => c.BaseScore);
                    var freshTop = freshPool.Max(c => c.BaseScore);
                    if (freshTop < famTop)
                    {
                        var filteredFresh = freshPool.Where(c => c.BaseScore >= minBase).ToList();
                        if (filteredFresh.Count > 0 || famPool.Count >= limit)
                        {
                            freshPool = filteredFresh;
                        }
                    }
                    else
                    {
                        var filteredFam = famPool.Where(c => c.BaseScore >= minBase).ToList();
                        if (filteredFam.Count > 0 || freshPool.Count >= limit)
                        {
                            famPool = filteredFam;
                        }
                    }
                }
            }
            return SelectDiverseWithMix(famPool, freshPool, limit, famQuota, freshQuota, maxPerArtist, allowAdjacent);
        }

        var selected = PickDiverse(initial, 2, false);
        if (selected.Count >= limit)
        {
            return selected;
        }

        var expanded = expand();
        foreach (var maxPerArtist in new[] { 2, 3, 4, 0 })
        {
            var attempt = PickDiverse(expanded, maxPerArtist, maxPerArtist == 0);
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

    private static List<RecommendationItem> SelectDiverseWithMix(
        IReadOnlyList<Candidate> famPool,
        IReadOnlyList<Candidate> freshPool,
        int limit,
        int famQuota,
        int freshQuota,
        int maxPerArtist,
        bool allowAdjacent)
    {
        var selected = new List<RecommendationItem>();
        if (limit <= 0)
        {
            return selected;
        }

        var perArtistKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var perArtistId = new Dictionary<long, int>();
        var selectedIds = new HashSet<long>();
        var previousArtistKey = string.Empty;
        long previousArtistId = -1;
        var famRemaining = famPool.ToList();
        var freshRemaining = freshPool.ToList();
        var famTaken = 0;
        var freshTaken = 0;
        var acc = famQuota >= freshQuota ? limit - famQuota : 0;

        bool TryPickNext(List<Candidate> pool)
        {
            for (var i = 0; i < pool.Count; i++)
            {
                var candidate = pool[i];
                var artistKey = DiversityKey(candidate.Track);
                var artistId = candidate.Track.ArtistId;
                if (selectedIds.Contains(candidate.Track.TrackId)
                    || (maxPerArtist > 0
                        && (perArtistKey.GetValueOrDefault(artistKey) >= maxPerArtist
                            || perArtistId.GetValueOrDefault(artistId) >= maxPerArtist))
                    || (!allowAdjacent
                        && (artistKey == previousArtistKey || artistId == previousArtistId)))
                {
                    continue;
                }
                selected.Add(ToItem(candidate));
                selectedIds.Add(candidate.Track.TrackId);
                perArtistKey[artistKey] = perArtistKey.GetValueOrDefault(artistKey) + 1;
                perArtistId[artistId] = perArtistId.GetValueOrDefault(artistId) + 1;
                previousArtistKey = artistKey;
                previousArtistId = artistId;
                pool.RemoveAt(i);
                return true;
            }
            return false;
        }

        while (selected.Count < limit && (famRemaining.Count > 0 || freshRemaining.Count > 0))
        {
            acc += famQuota;
            var preferFamiliar = acc >= limit;
            if (preferFamiliar)
            {
                acc -= limit;
            }
            if (selected.Count == 0 && famRemaining.Count > 0 && freshRemaining.Count > 0 && famQuota > 0 && freshQuota > 0)
            {
                preferFamiliar = famRemaining[0].Score >= freshRemaining[0].Score;
            }

            var picked = false;
            if (preferFamiliar)
            {
                if (famTaken < famQuota && TryPickNext(famRemaining))
                {
                    famTaken++;
                    picked = true;
                }
                else if (TryPickNext(freshRemaining))
                {
                    freshTaken++;
                    picked = true;
                }
                else if (TryPickNext(famRemaining))
                {
                    famTaken++;
                    picked = true;
                }
            }
            else
            {
                if (freshTaken < freshQuota && TryPickNext(freshRemaining))
                {
                    freshTaken++;
                    picked = true;
                }
                else if (TryPickNext(famRemaining))
                {
                    famTaken++;
                    picked = true;
                }
                else if (TryPickNext(freshRemaining))
                {
                    freshTaken++;
                    picked = true;
                }
            }
            if (!picked)
            {
                break;
            }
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
            RawScore = candidate.Score,
            BaseScore = candidate.BaseScore,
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

    public PathResponse FindPath(
        SeedInput startSeed,
        SeedInput endSeed,
        int maxSteps = 15,
        IReadOnlyCollection<long>? allowedTrackIds = null)
    {
        var stopwatch = Stopwatch.StartNew();
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        var startResolved = _resolver.Resolve(snapshot, startSeed)
            ?? throw new RecommendationException($"Could not resolve start track: {DescribeSeed(startSeed)}", 404);
        var endResolved = _resolver.Resolve(snapshot, endSeed)
            ?? throw new RecommendationException($"Could not resolve end track: {DescribeSeed(endSeed)}", 404);

        var startTrack = startResolved.Track
            ?? throw new RecommendationException($"Start seed must match a catalog track: {DescribeSeed(startSeed)}", 404);
        var endTrack = endResolved.Track
            ?? throw new RecommendationException($"End seed must match a catalog track: {DescribeSeed(endSeed)}", 404);

        var allowedSet = allowedTrackIds is { Count: > 0 }
            ? new HashSet<long>(allowedTrackIds)
            : null;
        return FindPathOnSnapshot(snapshot, startTrack, startResolved.Vector, endTrack, endResolved.Vector, maxSteps, allowedSet, stopwatch);
    }

    internal static PathResponse FindPathOnSnapshot(
        BrainSnapshot snapshot,
        TrackRecord startTrack,
        sbyte[] startVector,
        TrackRecord endTrack,
        sbyte[] endVector,
        int maxSteps,
        HashSet<long>? allowedSet,
        Stopwatch stopwatch)
    {
        var clampedSteps = Math.Clamp(maxSteps, 2, 50);
        var steps = new List<PathStep>
        {
            new()
            {
                TrackId = startTrack.TrackId,
                RecordingMbid = startTrack.RecordingMbid,
                Isrc = startTrack.Isrc,
                ArtistName = startTrack.ArtistName,
                Title = startTrack.Title,
                Distance = 0.0,
            },
        };

        if (startTrack.TrackId == endTrack.TrackId)
        {
            return new PathResponse
            {
                Path = steps,
                TotalDistance = 0.0,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var used = new HashSet<long> { startTrack.TrackId, endTrack.TrackId };
        var artistCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [DiversityKey(startTrack)] = 1,
        };
        var prevArtistKey = DiversityKey(startTrack);
        var prevVector = startVector;
        var totalDistance = 0.0;
        var intermediateCount = Math.Max(0, clampedSteps - 2);

        List<long>? libraryPool = allowedSet is not null
            ? allowedSet.Where(id => id != startTrack.TrackId && id != endTrack.TrackId).Take(5000).ToList()
            : null;

        for (var k = 1; k <= intermediateCount; k++)
        {
            var t = k / (double)(clampedSteps - 1);
            var targetVec = InterpolateQuantize(startVector, endVector, t);

            IReadOnlyList<long> candidateIds = libraryPool is not null
                ? libraryPool
                : snapshot.SearchTracks(targetVec, 120).Select(h => (long)h.Key).ToList();

            var poolIds = candidateIds.Where(id => !used.Contains(id)).Take(120).ToList();
            if (poolIds.Count == 0)
            {
                break;
            }
            var tracksById = snapshot.GetTracksByIds(poolIds);

            TrackRecord? bestTrack = null;
            sbyte[]? bestVec = null;
            var bestBlend = double.NegativeInfinity;

            foreach (var pass in new[] { false, true })
            {
                foreach (var tid in poolIds)
                {
                    if (!tracksById.TryGetValue(tid, out var tr))
                    {
                        continue;
                    }
                    var artistKey = DiversityKey(tr);
                    if (!pass)
                    {
                        if (artistKey == prevArtistKey || artistCounts.GetValueOrDefault(artistKey) >= 2)
                        {
                            continue;
                        }
                    }
                    var vec = snapshot.GetTrackVector(tid);
                    if (vec is null || vec.Length == 0)
                    {
                        continue;
                    }
                    var toTarget = KMeans.Cosine(targetVec, vec);
                    var fromPrev = KMeans.Cosine(prevVector, vec);
                    var blend = 0.65 * toTarget + 0.35 * fromPrev;
                    if (blend > bestBlend)
                    {
                        bestBlend = blend;
                        bestTrack = tr;
                        bestVec = vec;
                    }
                }
                if (bestTrack is not null)
                {
                    break;
                }
            }

            if (bestTrack is null || bestVec is null)
            {
                break;
            }

            var dist = Math.Round(Math.Clamp(1.0 - KMeans.Cosine(prevVector, bestVec), 0.0, 2.0), 4);
            totalDistance += dist;
            used.Add(bestTrack.TrackId);
            var chosenArtistKey = DiversityKey(bestTrack);
            artistCounts[chosenArtistKey] = artistCounts.GetValueOrDefault(chosenArtistKey) + 1;
            prevArtistKey = chosenArtistKey;
            prevVector = bestVec;

            steps.Add(new PathStep
            {
                TrackId = bestTrack.TrackId,
                RecordingMbid = bestTrack.RecordingMbid,
                Isrc = bestTrack.Isrc,
                ArtistName = bestTrack.ArtistName,
                Title = bestTrack.Title,
                Distance = dist,
            });
        }

        var finalDist = Math.Round(Math.Clamp(1.0 - KMeans.Cosine(prevVector, endVector), 0.0, 2.0), 4);
        totalDistance += finalDist;
        steps.Add(new PathStep
        {
            TrackId = endTrack.TrackId,
            RecordingMbid = endTrack.RecordingMbid,
            Isrc = endTrack.Isrc,
            ArtistName = endTrack.ArtistName,
            Title = endTrack.Title,
            Distance = finalDist,
        });

        return new PathResponse
        {
            Path = steps,
            TotalDistance = Math.Round(totalDistance, 4),
            ElapsedMs = stopwatch.ElapsedMilliseconds,
        };
    }

    private static sbyte[] InterpolateQuantize(sbyte[] start, sbyte[] end, double t)
    {
        var len = Math.Min(start.Length, end.Length);
        var tmp = new double[len];
        var normSq = 0.0;
        for (var i = 0; i < len; i++)
        {
            var v = (1.0 - t) * start[i] + t * end[i];
            tmp[i] = v;
            normSq += v * v;
        }
        var norm = Math.Sqrt(normSq);
        var quantized = new sbyte[len];
        var scale = norm > 1e-6 ? 127.0 / norm : 1.0;
        for (var i = 0; i < len; i++)
        {
            quantized[i] = (sbyte)Math.Clamp((int)Math.Round(tmp[i] * scale), -127, 127);
        }
        return quantized;
    }

    private static RecommendationResponse BuildResponse(
        string mode,
        BrainSnapshot snapshot,
        IReadOnlyList<ResolvedSeed> seeds,
        IReadOnlyList<RecommendationItem> items,
        RequestOptions options,
        Stopwatch stopwatch,
        List<string> warnings,
        int? clusters)
    {
        var first = seeds.FirstOrDefault();
        var inLibraryCount = items.Count(item => item.InLibrary);
        var discoveryCount = items.Count - inLibraryCount;
        var famQuota = Math.Clamp(
            (int)Math.Round(options.Limit * options.FamiliarityMix / 100.0, MidpointRounding.AwayFromZero),
            0,
            options.Limit);
        var freshQuota = options.Limit - famQuota;
        var mixNote = PersonalReranker.BuildMixNote(
            options.FamiliarityMix,
            options.Limit,
            famQuota,
            freshQuota,
            inLibraryCount,
            discoveryCount,
            options.Library.Count > 0);
        return new RecommendationResponse
        {
            Mode = mode,
            Model = ModelInfo.FromSnapshot(snapshot),
            SeedMethod = first?.Method,
            SeedTrackId = first?.Track?.TrackId,
            Count = items.Count,
            Clusters = clusters,
            FamiliarityMix = options.FamiliarityMix,
            InLibraryCount = inLibraryCount,
            DiscoveryCount = discoveryCount,
            MixNote = mixNote,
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
        public bool LibraryOnly { get; }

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
            bool allowRecent = false,
            bool libraryOnly = false)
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
            LibraryOnly = libraryOnly;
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
        public double BaseScore { get; init; }
        public string Reason { get; set; } = "radio";
        public bool InLibrary { get; init; }
        public bool IsPlayedOrLiked { get; set; }
        public sbyte[]? Vector { get; set; }
    }

    private sealed record HistoryTrack(TrackRecord Track, sbyte[] Vector, DateTimeOffset? PlayedAt);
}
