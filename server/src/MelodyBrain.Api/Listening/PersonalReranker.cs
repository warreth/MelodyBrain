using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed record RerankCandidate(
    TrackRecord Track,
    sbyte[]? Vector,
    double BaseScore,
    bool InLibrary,
    string Reason);

public sealed record RerankResult(
    TrackRecord Track,
    double Score,
    double RawScore,
    string Reason,
    bool InLibrary,
    bool IsKnown,
    bool IsPlayedOrLiked = false,
    double BaseScore = 0);

public sealed record FamiliarityMixInfo(
    int FamiliarityMix,
    int RequestedLimit,
    int InLibraryCount,
    int DiscoveryCount,
    bool LibrarySynced,
    string? MixNote);

public sealed record RerankOutcome(
    IReadOnlyList<RerankResult> Items,
    FamiliarityMixInfo MixInfo);

public sealed class RerankRequest
{
    /// <summary>
    /// Number of slots used to compute the known/new mix. The reranker may
    /// return more candidates so the caller can backfill after diversity.
    /// </summary>
    public int Limit { get; init; } = 25;
    public int FamiliarityMix { get; init; } = 60;
    public bool UsePersonalization { get; init; } = true;
    public bool AllowRecent { get; init; }
    public bool TimeOfDayAwareness { get; init; } = true;
    public bool? LibrarySynced { get; init; }
    public bool LibraryOnly { get; init; }
    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class PersonalReranker
{
    private readonly ListeningHistoryService _history;
    private readonly AppConfigStore _config;
    private readonly ILogger<PersonalReranker> _logger;

    public PersonalReranker(
        ListeningHistoryService history,
        AppConfigStore config,
        ILogger<PersonalReranker> logger)
    {
        _history = history;
        _config = config;
        _logger = logger;
    }

    public IReadOnlyList<RerankResult> Rerank(
        BrainSnapshot snapshot,
        IReadOnlyList<RerankCandidate> candidates,
        RerankRequest request) =>
        RerankWithMetadata(snapshot, candidates, request).Items;

    public RerankOutcome RerankWithMetadata(
        BrainSnapshot snapshot,
        IReadOnlyList<RerankCandidate> candidates,
        RerankRequest request)
    {
        var mixClamped = Math.Clamp(request.FamiliarityMix, 0, 100);
        var hasLibraryInCandidates = candidates.Any(c => c.InLibrary);
        var librarySynced = request.LibrarySynced ?? hasLibraryInCandidates;
        if (candidates.Count == 0)
        {
            return new RerankOutcome(
                Array.Empty<RerankResult>(),
                new FamiliarityMixInfo(
                    mixClamped,
                    request.Limit,
                    0,
                    0,
                    librarySynced,
                    !librarySynced && mixClamped > 0
                        ? "No library synced yet. Showing new discoveries until a music server connects."
                        : null));
        }
        var profile = request.UsePersonalization
            ? _history.GetTasteProfile(snapshot, request.Now)
            : new TasteProfile { BuiltAt = request.Now };
        var settings = _config.GetSettings();
        var preset = settings.RerankerPreset;
        var timeOfDayAwareness = request.TimeOfDayAwareness && settings.TimeOfDayAwareness;
        var affinityScale = preset switch
        {
            "comfort" => 1.25,
            "discovery" => 0.75,
            _ => 1.0,
        };
        var results = new List<RerankResult>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var vector = candidate.Vector;
            var score = candidate.BaseScore;
            var reason = ReasonFor(candidate, profile, candidate.InLibrary);
            var reasonLocked = false;
            if (request.UsePersonalization && vector is not null)
            {
                if (profile.LessLikeTracks.Contains(candidate.Track.TrackId)
                    || profile.MutedArtists.Contains(candidate.Track.ArtistId))
                {
                    continue;
                }
                if (profile.BoostedTracks.Contains(candidate.Track.TrackId))
                {
                    score += 0.35;
                    reason = "Liked";
                    reasonLocked = true;
                }
                if (profile.HasEnoughHistory)
                {
                    var seedGate = candidate.BaseScore >= 0.45
                        ? 1.0
                        : Math.Clamp((candidate.BaseScore - 0.12) / 0.33, 0.15, 1.0);
                    if (profile.TasteVector is not null)
                    {
                        var similarity = Cosine(profile.TasteVector, vector);
                        score += (similarity >= 0 ? similarity * 0.18 * seedGate : similarity * 0.18);
                        if (similarity > 0.18 && !reasonLocked)
                        {
                            reason = "Matches your recent plays";
                        }
                    }
                    if (profile.NegativeVector is not null)
                    {
                        score -= Math.Max(0, Cosine(profile.NegativeVector, vector)) * 0.25;
                    }
                    if (profile.TrackWeights.TryGetValue(candidate.Track.TrackId, out var trackWeight))
                    {
                        score += Math.Tanh(trackWeight / 2.0) * 0.25 * affinityScale * seedGate;
                        if (trackWeight > 0.8)
                        {
                            reason = "Familiar favorite";
                        }
                    }
                    if (profile.ArtistWeights.TryGetValue(candidate.Track.ArtistId, out var artistWeight))
                    {
                        score += Math.Tanh(artistWeight / 3.0) * 0.12 * affinityScale * seedGate;
                    }
                    if (timeOfDayAwareness
                        && profile.SlotVector is not null
                        && profile.SlotEventCount >= 5)
                    {
                        var slotSimilarity = Cosine(profile.SlotVector, vector);
                        if (slotSimilarity > 0)
                        {
                            score += slotSimilarity * 0.08 * seedGate;
                            if (slotSimilarity > 0.2 && !reasonLocked)
                            {
                                reason = $"Matches your {ListeningEventClassifier.DayPart(request.Now.ToLocalTime().Hour)} mood";
                            }
                        }
                    }
                }
                var skips = profile.TrackSkips.GetValueOrDefault(candidate.Track.TrackId);
                if (skips >= 2)
                {
                    score -= 0.3;
                    reason = "Skipped before";
                    reasonLocked = true;
                }
                else if (skips == 1)
                {
                    score -= 0.06;
                }
                if (profile.ArtistSkips.GetValueOrDefault(candidate.Track.ArtistId) >= 2)
                {
                    score -= 0.12;
                }
                if (!request.AllowRecent
                    && profile.LastPlayed.TryGetValue(candidate.Track.TrackId, out var lastPlayed))
                {
                    var age = request.Now - lastPlayed;
                    if (age < TimeSpan.FromHours(3))
                    {
                        score -= 0.55;
                    }
                    else if (age < TimeSpan.FromDays(3))
                    {
                        score -= 0.18;
                    }
                }
            }
            if (score < -1.2)
            {
                continue;
            }
            var isPlayedOrLiked = profile.KnownTracks.Contains(candidate.Track.TrackId)
                                  || profile.BoostedTracks.Contains(candidate.Track.TrackId);
            results.Add(new RerankResult(
                candidate.Track,
                ScoreCalibration.Calibrate(score),
                score,
                reason,
                candidate.InLibrary,
                candidate.InLibrary || profile.KnownTracks.Contains(candidate.Track.TrackId),
                isPlayedOrLiked,
                candidate.BaseScore));
        }

        var ordered = results
            .OrderByDescending(item => item.RawScore)
            .ThenByDescending(item => item.Track.Popularity)
            .ToList();
        if (request.Limit <= 0 || ordered.Count == 0)
        {
            return new RerankOutcome(
                ordered,
                new FamiliarityMixInfo(mixClamped, request.Limit, 0, 0, librarySynced, null));
        }

        var useStrictLibrarySplit = request.LibrarySynced == true
            || (request.LibrarySynced is null && hasLibraryInCandidates);
        bool IsFamiliar(RerankResult item) => request.LibraryOnly
            ? item.IsPlayedOrLiked
            : (request.LibrarySynced == false
                ? false
                : (useStrictLibrarySplit ? item.InLibrary : item.IsKnown));

        // Apply a relevance floor based on actual seed similarity (BaseScore)
        // so unrelated tracks are never forced to satisfy a pool quota.
        var hasBothPools = ordered.Any(IsFamiliar) && ordered.Any(item => !IsFamiliar(item));
        var topBase = ordered.Max(item => item.BaseScore);
        var baseFloor = topBase >= 0.35
            ? Math.Max(0.25, topBase - 0.25)
            : Math.Max(0.05, topBase - 0.25);
        var eligible = (hasBothPools && mixClamped > 0 && mixClamped < 100)
            ? ordered.Where(item => item.BaseScore >= baseFloor).ToList()
            : ordered;
        if (eligible.Count == 0)
        {
            eligible.Add(ordered[0]);
        }

        var familiar = eligible.Where(IsFamiliar).ToList();
        var fresh = eligible.Where(item => !IsFamiliar(item)).ToList();

        var familiarQuota = Math.Clamp(
            (int)Math.Round(request.Limit * mixClamped / 100.0, MidpointRounding.AwayFromZero),
            0,
            request.Limit);
        var freshQuota = request.Limit - familiarQuota;

        var mixed = new List<RerankResult>(eligible.Count);
        var famTaken = 0;
        var freshTaken = 0;
        var primarySlots = Math.Min(request.Limit, eligible.Count);
        var accumulator = familiarQuota >= freshQuota ? request.Limit - familiarQuota : 0;

        for (var slot = 0; slot < primarySlots; slot++)
        {
            accumulator += familiarQuota;
            var preferFamiliar = accumulator >= request.Limit;
            if (preferFamiliar)
            {
                accumulator -= request.Limit;
            }

            if (preferFamiliar)
            {
                if (famTaken < familiarQuota && famTaken < familiar.Count)
                {
                    mixed.Add(familiar[famTaken++]);
                }
                else if (freshTaken < fresh.Count)
                {
                    mixed.Add(fresh[freshTaken++]);
                }
                else if (famTaken < familiar.Count)
                {
                    mixed.Add(familiar[famTaken++]);
                }
            }
            else
            {
                if (freshTaken < freshQuota && freshTaken < fresh.Count)
                {
                    mixed.Add(fresh[freshTaken++]);
                }
                else if (famTaken < familiar.Count)
                {
                    mixed.Add(familiar[famTaken++]);
                }
                else if (freshTaken < fresh.Count)
                {
                    mixed.Add(fresh[freshTaken++]);
                }
            }
        }

        var primaryFam = famTaken;
        var primaryFresh = freshTaken;

        // Interleave leftover eligible candidates so artist diversity backfill
        // maintains balanced proportions.
        var remFam = familiar.Skip(famTaken).ToList();
        var remFresh = fresh.Skip(freshTaken).ToList();
        var rf = 0;
        var rn = 0;
        var backAcc = 0;
        while (rf < remFam.Count || rn < remFresh.Count)
        {
            backAcc += familiarQuota;
            var preferFamiliar = backAcc >= request.Limit;
            if (preferFamiliar)
            {
                backAcc -= request.Limit;
            }
            if (preferFamiliar && rf < remFam.Count)
            {
                mixed.Add(remFam[rf++]);
            }
            else if (rn < remFresh.Count)
            {
                mixed.Add(remFresh[rn++]);
            }
            else if (rf < remFam.Count)
            {
                mixed.Add(remFam[rf++]);
            }
        }

        var mixNote = BuildMixNote(
            mixClamped,
            request.Limit,
            familiarQuota,
            freshQuota,
            primaryFam,
            primaryFresh,
            librarySynced);

        _logger.LogDebug(
            "Reranked {Count} candidates with {Familiar} familiar and {Fresh} new (mix={Mix}%)",
            mixed.Count, primaryFam, primaryFresh, mixClamped);
        return new RerankOutcome(
            mixed,
            new FamiliarityMixInfo(
                mixClamped,
                request.Limit,
                primaryFam,
                primaryFresh,
                librarySynced,
                mixNote));
    }

    public static string? BuildMixNote(
        int familiarityMix,
        int requestedLimit,
        int familiarQuota,
        int freshQuota,
        int actualFamiliar,
        int actualFresh,
        bool librarySynced)
    {
        if (!librarySynced && familiarityMix > 0)
        {
            return "No library synced yet. Showing new discoveries until a music server connects.";
        }
        if (familiarQuota > 0 && actualFamiliar < familiarQuota && actualFresh > freshQuota)
        {
            return $"Library has {actualFamiliar} matching {(actualFamiliar == 1 ? "track" : "tracks")}; remaining {actualFresh} {(actualFresh == 1 ? "is a new discovery" : "are new discoveries")}.";
        }
        if (freshQuota > 0 && actualFresh < freshQuota && actualFamiliar > familiarQuota)
        {
            return $"Found {actualFresh} matching new {(actualFresh == 1 ? "discovery" : "discoveries")}; remaining {actualFamiliar} {(actualFamiliar == 1 ? "is" : "are")} from your library.";
        }
        return null;
    }

    private static string ReasonFor(
        RerankCandidate candidate,
        TasteProfile profile,
        bool inLibrary)
    {
        if (profile.LessLikeTracks.Contains(candidate.Track.TrackId)
            || profile.MutedArtists.Contains(candidate.Track.ArtistId))
        {
            return "Less like this";
        }
        if (profile.BoostedTracks.Contains(candidate.Track.TrackId))
        {
            return "Liked";
        }
        if (profile.TrackWeights.TryGetValue(candidate.Track.TrackId, out var weight) && weight > 0.8)
        {
            return "Familiar favorite";
        }
        if (inLibrary)
        {
            return "Familiar favorite";
        }
        return candidate.Reason switch
        {
            "known" => "Familiar favorite",
            "new" => "New discovery",
            "radio" => "Similar vibe",
            _ => candidate.Reason,
        };
    }

    private static double Cosine(float[] left, sbyte[] right)
    {
        if (left.Length != right.Length || right.Length == 0)
        {
            return 0;
        }
        var dot = 0.0;
        var norm = 0.0;
        for (var i = 0; i < left.Length; i++)
        {
            var value = right[i] / 127.0;
            dot += left[i] * value;
            norm += value * value;
        }
        return norm < 1e-9 ? 0 : dot / Math.Sqrt(norm);
    }
}
