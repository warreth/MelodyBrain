using System.Globalization;

namespace MelodyBrain.Api.Configuration;

public static class AutomationTaskNames
{
    public const string DiscoverWeekly = "discover-weekly";
    public const string DailyMixes = "daily-mixes";

    public static bool IsValid(string? task) =>
        task is DiscoverWeekly or DailyMixes;

    public static string Normalize(string? task) =>
        task?.Trim().ToLowerInvariant() switch
        {
            DiscoverWeekly => DiscoverWeekly,
            DailyMixes => DailyMixes,
            _ => throw new ArgumentException("Unknown automation task.", nameof(task)),
        };
}

public sealed class AutomationConfig
{
    public bool DiscoverWeeklyEnabled { get; set; }
    public string DiscoverWeeklyDay { get; set; } = "Monday";
    public string DiscoverWeeklyTime { get; set; } = "06:00";
    public bool DailyMixesEnabled { get; set; }
    public string DailyMixesTime { get; set; } = "05:00";
    public bool AutoDownloadMissing { get; set; }
    public int MaxDownloadsPerRun { get; set; } = 15;
    public bool SmartShuffleEnabled { get; set; }

    public AutomationConfig Normalized()
    {
        return new AutomationConfig
        {
            DiscoverWeeklyEnabled = DiscoverWeeklyEnabled,
            DiscoverWeeklyDay = NormalizeDay(DiscoverWeeklyDay),
            DiscoverWeeklyTime = NormalizeTime(DiscoverWeeklyTime, new TimeOnly(6, 0)),
            DailyMixesEnabled = DailyMixesEnabled,
            DailyMixesTime = NormalizeTime(DailyMixesTime, new TimeOnly(5, 0)),
            AutoDownloadMissing = AutoDownloadMissing,
            MaxDownloadsPerRun = Math.Clamp(MaxDownloadsPerRun, 1, 100),
            SmartShuffleEnabled = SmartShuffleEnabled,
        };
    }

    public static string NormalizeDay(string? value)
    {
        if (Enum.TryParse<DayOfWeek>(value?.Trim(), ignoreCase: true, out var day)
            && Enum.IsDefined(day))
        {
            return day.ToString();
        }
        return DayOfWeek.Monday.ToString();
    }

    public static string NormalizeTime(string? value, TimeOnly fallback)
    {
        if (TimeOnly.TryParse(value?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return time.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        return fallback.ToString("HH:mm", CultureInfo.InvariantCulture);
    }
}

public sealed class AutomationRunState
{
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string Status { get; set; } = "never";
    public int TrackCount { get; set; }
    public int DownloadsQueued { get; set; }
    public string? Error { get; set; }
}

public sealed class AutomationResponse
{
    public AutomationConfig Config { get; init; } = new();
    public AutomationRunState DiscoverWeekly { get; init; } = new();
    public AutomationRunState DailyMixes { get; init; } = new();
    public DateTimeOffset? DiscoverWeeklyNextRunAt { get; init; }
    public DateTimeOffset? DailyMixesNextRunAt { get; init; }
    public string TimeZone { get; init; } = TimeZoneInfo.Local.Id;
}
