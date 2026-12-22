using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;

namespace MelodyBrain.Api.Automation;

public sealed class AutomationWorker : BackgroundService
{
    private readonly AutomationService _automation;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly ListeningHistoryService _history;
    private readonly HistoryImportJobService? _historyJobs;
    private readonly ILogger<AutomationWorker> _logger;
    private DateTimeOffset _lastPruneAt = DateTimeOffset.MinValue;

    public AutomationWorker(
        AutomationService automation,
        AppConfigStore config,
        BrainStore store,
        ListeningHistoryService history,
        ILogger<AutomationWorker> logger,
        HistoryImportJobService? historyJobs = null)
    {
        _automation = automation;
        _config = config;
        _store = store;
        _history = history;
        _logger = logger;
        _historyJobs = historyJobs;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _automation.RecoverInterruptedRuns();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not recover interrupted automation runs");
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    if (now - _lastPruneAt >= TimeSpan.FromHours(24))
                    {
                        _lastPruneAt = now;
                        try
                        {
                            _history.Prune();
                        }
                        catch (Exception pruneException)
                        {
                            _logger.LogWarning(pruneException, "Could not prune old listening events");
                        }
                    }

                    if (!_store.HasModel)
                    {
                        continue;
                    }
                    TryStartScheduledListenBrainzSync(now);
                    var config = _config.GetAutomationConfig();
                    foreach (var task in new[]
                             {
                                 AutomationTaskNames.DiscoverWeekly,
                                 AutomationTaskNames.DailyMixes,
                             })
                    {
                        if (!AutomationSchedule.IsDue(
                                config, task, _config.GetAutomationRun(task), now))
                        {
                            continue;
                        }
                        if (_automation.IsRunning)
                        {
                            break;
                        }

                        var result = await _automation.RunScheduledAsync(task, stoppingToken);
                        if (result is not null)
                        {
                            _logger.LogInformation(
                                "Automation task {Task} finished with {Status}",
                                task, result.Status);
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Automation scheduler tick failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private void TryStartScheduledListenBrainzSync(DateTimeOffset now)
    {
        if (_historyJobs is null) return;
        try
        {
            var settings = _config.GetSettings();
            if (!settings.ListenBrainzAutoSyncEnabled
                || string.IsNullOrWhiteSpace(settings.ListenBrainzUsername))
            {
                return;
            }
            var intervalHours = Math.Clamp(
                settings.ListenBrainzSyncIntervalHours <= 0 ? 24 : settings.ListenBrainzSyncIntervalHours, 1, 168);
            var last = settings.ListenBrainzLastSyncedAt;
            if (last is not null && now - last.Value < TimeSpan.FromHours(intervalHours))
            {
                return;
            }
            if (_historyJobs.TryStartListenBrainzImport(
                    settings.ListenBrainzUsername,
                    settings.ListenBrainzToken,
                    incremental: true,
                    maxListens: 0,
                    out _, out _, out _))
            {
                _logger.LogInformation(
                    "Started scheduled ListenBrainz incremental sync for {User}",
                    settings.ListenBrainzUsername);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Scheduled ListenBrainz sync check failed");
        }
    }
}
