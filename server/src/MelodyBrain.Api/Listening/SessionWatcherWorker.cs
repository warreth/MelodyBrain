using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;

namespace MelodyBrain.Api.Listening;

public sealed class SessionWatcherWorker : BackgroundService
{
    private readonly SessionWatcherService _watcher;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly ILogger<SessionWatcherWorker> _logger;

    public SessionWatcherWorker(
        SessionWatcherService watcher,
        AppConfigStore config,
        BrainStore store,
        ILogger<SessionWatcherWorker> logger)
    {
        _watcher = watcher;
        _config = config;
        _store = store;
        _logger = logger;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _watcher.FinishOpenEvents();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!_store.HasModel)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            var settings = _config.GetSettings();
            if (settings.TrackingEnabled)
            {
                try
                {
                    await _watcher.PollOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Listening session watcher tick failed");
                }
            }

            var delay = TimeSpan.FromSeconds(Math.Clamp(settings.TrackingPollSeconds, 5, 120));
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
