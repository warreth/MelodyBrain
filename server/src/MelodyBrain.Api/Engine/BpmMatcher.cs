using System.Globalization;

namespace MelodyBrain.Api.Engine;

public sealed record BpmFilterSpec(double MinBpm, double MaxBpm, bool IncludeHalfDoubleTime)
{
    public bool IsExact => Math.Abs(MaxBpm - MinBpm) < 0.05;

    public string RangeLabel => BpmMatcher.FormatRangeLabel(MinBpm, MaxBpm);

    public static BpmFilterSpec? Create(double? bpmMin, double? bpmMax, bool includeHalfDoubleTime)
    {
        if (bpmMin is null && bpmMax is null)
        {
            return null;
        }

        var min = bpmMin ?? bpmMax!.Value;
        var max = bpmMax ?? bpmMin!.Value;
        if (!double.IsFinite(min) || !double.IsFinite(max))
        {
            throw new RecommendationException("BPM values must be finite numbers.");
        }
        if (min < BpmMatcher.MinValidBpm || max > BpmMatcher.MaxValidBpm || min > max)
        {
            throw new RecommendationException(
                $"BPM range must be between {BpmMatcher.MinValidBpm:0} and {BpmMatcher.MaxValidBpm:0} with min <= max.");
        }
        return new BpmFilterSpec(min, max, includeHalfDoubleTime);
    }
}

public readonly record struct BpmMatchResult(bool IsMatch, string? MatchKind, double? EffectiveBpm);

public static class BpmMatcher
{
    public const double MinValidBpm = 40.0;
    public const double MaxValidBpm = 240.0;
    public const double RoundingTolerance = 0.5;
    private const double MinHalfTimeSourceBpm = 55.0;

    public static bool IsValidBpm(double? bpm) =>
        bpm is { } value && double.IsFinite(value) && value >= MinValidBpm && value <= MaxValidBpm;

    public static BpmMatchResult Match(double? bpm, BpmFilterSpec spec)
    {
        if (bpm is not { } raw || !IsValidBpm(raw))
        {
            return default;
        }

        var low = spec.MinBpm - RoundingTolerance;
        var high = spec.MaxBpm + RoundingTolerance;
        if (raw >= low && raw <= high)
        {
            return new BpmMatchResult(true, "exact", raw);
        }

        if (spec.IncludeHalfDoubleTime)
        {
            if (raw >= MinHalfTimeSourceBpm && raw * 2.0 >= low && raw * 2.0 <= high)
            {
                return new BpmMatchResult(true, "half_time", raw * 2.0);
            }
            if (raw <= MaxValidBpm && raw / 2.0 >= low && raw / 2.0 <= high)
            {
                return new BpmMatchResult(true, "double_time", raw / 2.0);
            }
        }

        return default;
    }

    /// <summary>
    /// Detects when an audio analyzer (such as AcousticBrainz/Essentia) likely tagged a fast
    /// track at half-tempo (e.g. 86 BPM for a 172 BPM track) so we can cross-check against Deezer.
    /// </summary>
    public static bool IsHalfTimeOctaveCandidate(double bpm, BpmFilterSpec spec)
    {
        if (!IsValidBpm(bpm) || bpm >= spec.MinBpm - RoundingTolerance)
        {
            return false;
        }
        return bpm >= MinHalfTimeSourceBpm
               && bpm * 2.0 >= spec.MinBpm - 1.5
               && bpm * 2.0 <= spec.MaxBpm + 1.5;
    }

    public static string FormatRangeLabel(double min, double max)
    {
        if (Math.Abs(max - min) < 0.05)
        {
            return $"{min.ToString("0.#", CultureInfo.InvariantCulture)} BPM";
        }
        return $"{min.ToString("0.#", CultureInfo.InvariantCulture)}-{max.ToString("0.#", CultureInfo.InvariantCulture)} BPM";
    }
}
