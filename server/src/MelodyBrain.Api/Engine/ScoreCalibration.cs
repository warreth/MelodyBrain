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
        var sigmoid = 1.0 / (1.0 + Math.Exp(-(rawScore - 0.25) * 2.4));
        var scaled = 0.05 + 0.92 * sigmoid;
        return Math.Round(Math.Clamp(scaled, 0.05, 0.97), 4);
    }

    public static int ToMatchPercent(double calibratedScore)
    {
        return Math.Clamp((int)Math.Round(calibratedScore * 100.0, MidpointRounding.AwayFromZero), 5, 97);
    }
}
