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
    bool IsKnown);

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
        RerankRequest request)
    {
        if (candidates.Count == 0)
        {
            return Array.Empty<RerankResult>();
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
                    score -= 1.5;
                    reason = "Less like this";
                    reasonLocked = true;
                }
                if (profile.BoostedTracks.Contains(candidate.Track.TrackId))
                {
                    score += 0.35;
                    reason = "Liked";
                    reasonLocked = true;
                }
                if (profile.HasEnoughHistory)
                {
                    if (profile.TasteVector is not null)
                    {
                        var similarity = Cosine(profile.TasteVector, vector);
                        score += similarity * 0.35;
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
                        score += Math.Tanh(trackWeight / 2.0) * 0.25 * affinityScale;
                        if (trackWeight > 0.8)
                        {
                            reason = "Familiar favorite";
                        }
                    }
                    if (profile.ArtistWeights.TryGetValue(candidate.Track.ArtistId, out var artistWeight))
                    {
                        score += Math.Tanh(artistWeight / 3.0) * 0.12 * affinityScale;
                    }
                    if (timeOfDayAwareness
                        && profile.SlotVector is not null
                        && profile.SlotEventCount >= 5)
                    {
                        var slotSimilarity = Cosine(profile.SlotVector, vector);
                        if (slotSimilarity > 0)
                        {
                            score += slotSimilarity * 0.08;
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
            results.Add(new RerankResult(
                candidate.Track,
                ScoreCalibration.Calibrate(score),
                score,
                reason,
                candidate.InLibrary,
                candidate.InLibrary || profile.KnownTracks.Contains(candidate.Track.TrackId)));
        }

        var ordered = results
            .OrderByDescending(item => item.RawScore)
            .ThenByDescending(item => item.Track.Popularity)
            .ToList();
        if (request.Limit <= 0 || ordered.Count == 0)
        {
            return ordered;
        }
        var knownQuota = Math.Clamp(
            (int)Math.Round(request.Limit * Math.Clamp(request.FamiliarityMix, 0, 100) / 100.0),
            0,
            request.Limit);
        var known = ordered.Where(item => item.IsKnown).ToList();
        var fresh = ordered.Where(item => !item.IsKnown).ToList();
        var mixed = new List<RerankResult>(ordered.Count);
        var knownTaken = 0;
        var freshTaken = 0;
        while (mixed.Count < request.Limit && (knownTaken < known.Count || freshTaken < fresh.Count))
        {
            var wantKnown = knownTaken < knownQuota && knownTaken < known.Count;
            if (wantKnown || freshTaken >= fresh.Count)
            {
                if (knownTaken < known.Count)
                {
                    mixed.Add(known[knownTaken++]);
                }
                else if (freshTaken < fresh.Count)
                {
                    mixed.Add(fresh[freshTaken++]);
                }
            }
            else if (freshTaken < fresh.Count)
            {
                mixed.Add(fresh[freshTaken++]);
            }
            else
            {
                break;
            }
        }
        // Keep the remaining pool for artist diversity backfill. The caller
        // still enforces the final response limit.
        mixed.AddRange(known.Skip(knownTaken));
        mixed.AddRange(fresh.Skip(freshTaken));
        _logger.LogDebug(
            "Reranked {Count} candidates with {Known} known and {Fresh} new",
            mixed.Count, knownTaken, freshTaken);
        return mixed;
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
