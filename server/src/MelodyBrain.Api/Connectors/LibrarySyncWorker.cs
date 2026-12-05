using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;

namespace MelodyBrain.Api.Connectors;

/// <summary>Refreshes the in-library cache periodically when a server is configured.</summary>
public sealed class LibrarySyncWorker : BackgroundService
{
    private readonly LibrarySyncService _library;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly ILogger<LibrarySyncWorker> _logger;

    public LibrarySyncWorker(
        LibrarySyncService library,
        AppConfigStore config,
        BrainStore store,
        ILogger<LibrarySyncWorker> logger)
    {
        _library = library;
        _config = config;
        _store = store;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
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
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            try
            {
                var settings = _config.GetSettings();
                if (settings.MusicServerProvider is not ("none" or ""))
                {
                    var result = await _library.SyncAsync(stoppingToken);
                    _logger.LogInformation(
                        "Periodic library sync: {Matched}/{Total} tracks matched",
                        result.Matched, result.Total);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Periodic library sync failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
