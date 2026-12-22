namespace MelodyBrain.Api.Listening;

public static class ListeningEventClassifier
{
    public static string? Classify(
        double listenedSeconds,
        double? durationSeconds,
        bool trackChanged,
        bool wasPaused,
        int minimumSeconds = 3)
    {
        if (listenedSeconds < Math.Max(0, minimumSeconds))
        {
            return null;
        }
        if (wasPaused && !trackChanged)
        {
            return null;
        }
        if (durationSeconds is null || durationSeconds <= 0)
        {
            return trackChanged
                ? (listenedSeconds < 30 ? ListeningEventTypes.EarlySkip : ListeningEventTypes.Completed)
                : null;
        }

        var duration = durationSeconds.Value;
        var ratio = Math.Clamp(listenedSeconds / duration, 0, 1);
        if (ratio >= 0.75 || duration - listenedSeconds <= 15)
        {
            return ListeningEventTypes.Completed;
        }
        if (!trackChanged)
        {
            return null;
        }
        if (listenedSeconds <= Math.Max(minimumSeconds, 25) && ratio < 0.25)
        {
            return ListeningEventTypes.EarlySkip;
        }
        return ListeningEventTypes.MidSkip;
    }

    public static string DayPart(int hourOfDay) => hourOfDay switch
    {
        >= 5 and < 12 => "morning",
        >= 12 and < 18 => "afternoon",
        >= 18 and < 23 => "evening",
        _ => "night",
    };

    public static string Slot(int hourOfDay, DayOfWeek dayOfWeek) =>
        $"{(dayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "weekend" : "weekday")}:{DayPart(hourOfDay)}";
}
