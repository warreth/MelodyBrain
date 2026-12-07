namespace MelodyBrain.Api.Engine;

public static class ScoreCalibration
{
    /// <summary>
    /// Maps an unbounded ranking score smoothly into [0.05, 0.97] so top matches
    /// retain distinct, realistic percentages and never clamp at 1.000 (100%).
    /// </summary>
    public static double Calibrate(double rawScore)
    {
        if (double.IsNaN(rawScore) || double.IsInfinity(rawScore))
        {
            return 0.50;
        }
        var sigmoid = 1.0 / (1.0 + Math.Exp(-(rawScore - 0.22) * 3.8));
        var scaled = 0.05 + 0.92 * sigmoid;
        return Math.Round(Math.Clamp(scaled, 0.05, 0.97), 4);
    }

    public static int ToMatchPercent(double calibratedScore)
    {
        return Math.Clamp((int)Math.Round(calibratedScore * 100.0, MidpointRounding.AwayFromZero), 5, 97);
    }

    /// <summary>
    /// Spreads a ranked recommendation batch naturally across display percentages using
    /// the real raw cosine/reranked range blended with light rank resolution when quantized
    /// int8 ANN scores cluster tightly.
    /// </summary>
    public static void ApplyDisplaySpread(IList<MelodyBrain.Api.Models.RecommendationItem> items)
    {
        if (items.Count == 0)
        {
            return;
        }
        if (items.Count == 1)
        {
            var single = Calibrate(items[0].RawScore);
            items[0].Score = single;
            items[0].MatchPercent = ToMatchPercent(single);
            return;
        }

        var maxRaw = items.Max(x => x.RawScore);
        var minRaw = items.Min(x => x.RawScore);
        var rawSpan = maxRaw - minRaw;
        var topAnchor = Math.Clamp(Calibrate(maxRaw), 0.35, 0.96);
        var targetSpan = Math.Clamp(0.18 + Math.Min(0.18, rawSpan * 0.55), 0.18, 0.36);
        var bottomFloor = Math.Max(0.18, topAnchor - targetSpan);
        var denom = Math.Max(1, items.Count - 1);

        for (var i = 0; i < items.Count; i++)
        {
            var rankNorm = 1.0 - (i / (double)denom);
            var rawNorm = rawSpan > 1e-4
                ? Math.Clamp((items[i].RawScore - minRaw) / rawSpan, 0.0, 1.0)
                : rankNorm;
            var blended = 0.72 * rawNorm + 0.28 * rankNorm;
            var displayScore = Math.Round(
                Math.Clamp(bottomFloor + (topAnchor - bottomFloor) * blended, 0.05, 0.97),
                4);
            items[i].Score = displayScore;
            items[i].MatchPercent = ToMatchPercent(displayScore);
        }
    }
}
