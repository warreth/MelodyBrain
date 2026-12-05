using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Automation;

public sealed class AutomationBusyException : Exception
{
    public AutomationBusyException() : base("An automation run is already in progress.")
    {
    }
}

public sealed class AutomationService
{
    private readonly AppConfigStore _config;
    private readonly LibrarySyncService _library;
    private readonly RecommendationService _recommendations;
    private readonly SmartShuffleService? _smartShuffle;
    private readonly ILogger<AutomationService> _logger;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    public AutomationService(
        AppConfigStore config,
        LibrarySyncService library,
        RecommendationService recommendations,
        ILogger<AutomationService> logger,
        SmartShuffleService? smartShuffle = null)
    {
        _config = config;
        _library = library;
        _recommendations = recommendations;
        _logger = logger;
        _smartShuffle = smartShuffle;
    }

    public bool IsRunning => _runLock.CurrentCount == 0;

    public AutomationResponse GetStatus()
    {
        var config = _config.GetAutomationConfig();
        var discover = _config.GetAutomationRun(AutomationTaskNames.DiscoverWeekly);
        var daily = _config.GetAutomationRun(AutomationTaskNames.DailyMixes);
        var now = DateTimeOffset.UtcNow;
        return new AutomationResponse
        {
            Config = config,
            DiscoverWeekly = discover,
            DailyMixes = daily,
            DiscoverWeeklyNextRunAt = AutomationSchedule.NextRun(
                config, AutomationTaskNames.DiscoverWeekly, discover, now),
            DailyMixesNextRunAt = AutomationSchedule.NextRun(
                config, AutomationTaskNames.DailyMixes, daily, now),
            TimeZone = TimeZoneInfo.Local.Id,
        };
    }

    public AutomationResponse SaveConfig(AutomationConfig config)
    {
        _config.SaveAutomationConfig(config.Normalized());
        return GetStatus();
    }

    public void RecoverInterruptedRuns()
    {
        if (IsRunning)
        {
            return;
        }
        foreach (var task in new[]
                 {
                     AutomationTaskNames.DiscoverWeekly,
                     AutomationTaskNames.DailyMixes,
                 })
        {
            var state = _config.GetAutomationRun(task);
            if (!string.Equals(state.Status, "running", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            state.Status = "failed";
            state.Error = "Run was interrupted by a server restart.";
            state.FinishedAt ??= DateTimeOffset.UtcNow;
            _config.SaveAutomationRun(task, state);
            _logger.LogWarning("Recovered interrupted automation task {Task}", task);
        }
    }

    public async Task<AutomationRunState> RunNowAsync(
        string task,
        CancellationToken cancellationToken = default)
    {
        var normalized = AutomationTaskNames.Normalize(task);
        if (!await _runLock.WaitAsync(0, cancellationToken))
        {
            throw new AutomationBusyException();
        }
        try
        {
            return await RunCoreAsync(normalized, cancellationToken);
        }
        finally
        {
            _runLock.Release();
        }
    }

    public async Task<AutomationRunState?> RunScheduledAsync(
        string task,
        CancellationToken cancellationToken = default)
    {
        var normalized = AutomationTaskNames.Normalize(task);
        if (!AutomationSchedule.IsEnabled(_config.GetAutomationConfig(), normalized))
        {
            return null;
        }
        if (!await _runLock.WaitAsync(0, cancellationToken))
        {
            return null;
        }
        try
        {
            return await RunCoreAsync(normalized, cancellationToken);
        }
        finally
        {
            _runLock.Release();
        }
    }

    private async Task MaybeSmartShuffleAsync(
        AutomationConfig config,
        PlaylistRefreshResult refreshed,
        CancellationToken cancellationToken)
    {
        if (!config.SmartShuffleEnabled
            || _smartShuffle is null
            || refreshed.ServerTrackCount == 0)
        {
            return;
        }
        var settings = _config.GetSettings();
        try
        {
            await _smartShuffle.ApplyAsync(new SmartShuffleRequest
            {
                PlaylistId = refreshed.PlaylistId,
                InsertEvery = settings.SmartShuffleInsertEvery,
                FamiliarityMix = settings.SmartShuffleFamiliarityMix,
                PrefetchMissing = false,
            }, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            _logger.LogWarning(exception, "Smart Shuffle failed for {Playlist}", refreshed.Name);
        }
    }

    private async Task<AutomationRunState> RunCoreAsync(
        string task,
        CancellationToken cancellationToken)
    {
        var state = new AutomationRunState
        {
            StartedAt = DateTimeOffset.UtcNow,
            Status = "running",
        };
        _config.SaveAutomationRun(task, state);
        var trackCount = 0;
        DownloadBudget? budget = null;

        try
        {
            var config = _config.GetAutomationConfig();
            await _library.SyncAsync(cancellationToken);
            var history = await _library.GetRecentHistoryAsync(50, cancellationToken);
            if (history.Items.Count == 0)
            {
                throw new InvalidOperationException(
                    "No recent listening history is available. Configure a music server and sync the library first.");
            }

            var libraryIds = _config.GetLibraryTrackIds().ToList();
            budget = new DownloadBudget(config.MaxDownloadsPerRun);

            if (task == AutomationTaskNames.DiscoverWeekly)
            {
                var result = _recommendations.DiscoverWeekly(new DiscoverWeeklyRequest
                {
                    History = history.Items.ToList(),
                    Limit = 30,
                    Adventure = 0.5,
                    ExcludeLibrary = true,
                    LibraryTrackIds = libraryIds,
                });
                trackCount = result.Items.Count;
                var refreshed = await _library.RefreshPlaylistAsync(
                    "MelodyBrain Discover Weekly",
                    result.Items.Select(item => item.TrackId).ToList(),
                    config.AutoDownloadMissing,
                    budget,
                    cancellationToken);
                await MaybeSmartShuffleAsync(config, refreshed, cancellationToken);
            }
            else if (task == AutomationTaskNames.DailyMixes)
            {
                var result = _recommendations.DailyMixes(new DailyMixesRequest
                {
                    History = history.Items.ToList(),
                    MixCount = 4,
                    TracksPerMix = 10,
                    Adventure = 0.5,
                    LibraryTrackIds = libraryIds,
                });
                foreach (var mix in result.Mixes)
                {
                    trackCount += mix.Items.Count;
                    var refreshed = await _library.RefreshPlaylistAsync(
                        $"MelodyBrain Daily Mix {mix.Cluster + 1}",
                        mix.Items.Select(item => item.TrackId).ToList(),
                        config.AutoDownloadMissing,
                        budget,
                        cancellationToken);
                    await MaybeSmartShuffleAsync(config, refreshed, cancellationToken);
                }
            }
            else
            {
                throw new ArgumentException("Unknown automation task.", nameof(task));
            }

            state.Status = "ok";
            state.Error = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            state.Status = "failed";
            state.Error = "Run was canceled.";
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Automation task {Task} failed", task);
            state.Status = "failed";
            state.Error = exception.Message;
        }
        finally
        {
            state.TrackCount = trackCount;
            state.DownloadsQueued = budget?.Used ?? 0;
            state.FinishedAt = DateTimeOffset.UtcNow;
            _config.SaveAutomationRun(task, state);
        }

        return state;
    }
}
