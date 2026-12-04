using System.Globalization;
using MelodyBrain.Api.Configuration;

namespace MelodyBrain.Api.Automation;

public static class AutomationSchedule
{
    public static bool IsEnabled(AutomationConfig config, string task) =>
        AutomationTaskNames.Normalize(task) switch
        {
            AutomationTaskNames.DiscoverWeekly => config.DiscoverWeeklyEnabled,
            AutomationTaskNames.DailyMixes => config.DailyMixesEnabled,
            _ => false,
        };

    public static DateTimeOffset? NextRun(
        AutomationConfig config,
        string task,
        AutomationRunState state,
        DateTimeOffset now,
        TimeZoneInfo? timeZone = null)
    {
        if (!IsEnabled(config, task))
        {
            return null;
        }

        var zone = timeZone ?? TimeZoneInfo.Local;
        var lastRun = state.FinishedAt ?? state.StartedAt;
        var reference = TimeZoneInfo.ConvertTime(lastRun ?? now, zone);
        var next = AutomationTaskNames.Normalize(task) switch
        {
            AutomationTaskNames.DiscoverWeekly => NextWeekly(config, reference, zone),
            AutomationTaskNames.DailyMixes => NextDaily(config, reference, zone),
            _ => throw new ArgumentException("Unknown automation task.", nameof(task)),
        };
        return next.ToUniversalTime();
    }

    public static bool IsDue(
        AutomationConfig config,
        string task,
        AutomationRunState state,
        DateTimeOffset now,
        TimeZoneInfo? timeZone = null)
    {
        if (string.Equals(state.Status, "running", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var next = NextRun(config, task, state, now, timeZone);
        return next is not null && next <= now;
    }

    private static DateTimeOffset NextWeekly(
        AutomationConfig config,
        DateTimeOffset reference,
        TimeZoneInfo zone)
    {
        var day = Enum.TryParse<DayOfWeek>(config.DiscoverWeeklyDay?.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : DayOfWeek.Monday;
        var time = ParseTime(config.DiscoverWeeklyTime, new TimeOnly(6, 0));
        var daysAhead = ((int)day - (int)reference.DayOfWeek + 7) % 7;
        var date = reference.Date.AddDays(daysAhead);
        var candidate = CreateLocal(date, time, zone);
        if (candidate <= reference)
        {
            candidate = CreateLocal(date.AddDays(7), time, zone);
        }
        return candidate;
    }

    private static DateTimeOffset NextDaily(
        AutomationConfig config,
        DateTimeOffset reference,
        TimeZoneInfo zone)
    {
        var time = ParseTime(config.DailyMixesTime, new TimeOnly(5, 0));
        var candidate = CreateLocal(reference.Date, time, zone);
        if (candidate <= reference)
        {
            candidate = CreateLocal(reference.Date.AddDays(1), time, zone);
        }
        return candidate;
    }

    private static DateTimeOffset CreateLocal(DateTime date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(date.Date + time.ToTimeSpan(), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static TimeOnly ParseTime(string? value, TimeOnly fallback) =>
        TimeOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : fallback;
}
