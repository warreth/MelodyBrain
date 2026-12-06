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
    private readonly ILogger<AutomationWorker> _logger;
    private DateTimeOffset _lastPruneAt = DateTimeOffset.MinValue;

    public AutomationWorker(
        AutomationService automation,
        AppConfigStore config,
        BrainStore store,
        ListeningHistoryService history,
        ILogger<AutomationWorker> logger)
    {
        _automation = automation;
        _config = config;
        _store = store;
        _history = history;
        _logger = logger;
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
}
