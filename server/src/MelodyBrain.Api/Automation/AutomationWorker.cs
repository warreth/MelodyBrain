using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;

namespace MelodyBrain.Api.Automation;

public sealed class AutomationWorker : BackgroundService
{
    private readonly AutomationService _automation;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly ILogger<AutomationWorker> _logger;

    public AutomationWorker(
        AutomationService automation,
        AppConfigStore config,
        BrainStore store,
        ILogger<AutomationWorker> logger)
    {
        _automation = automation;
        _config = config;
        _store = store;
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
                    if (!_store.HasModel)
                    {
                        continue;
                    }
                    var config = _config.GetAutomationConfig();
                    var now = DateTimeOffset.UtcNow;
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
