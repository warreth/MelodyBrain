using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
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
    private readonly BrainStore _store;
    private readonly RecommendationService _recommendations;
    private readonly DownloadQueue _downloads;
    private readonly ILogger<AutomationService> _logger;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    public AutomationService(
        AppConfigStore config,
        BrainStore store,
        RecommendationService recommendations,
        DownloadQueue downloads,
        ILogger<AutomationService> logger)
    {
        _config = config;
        _store = store;
        _recommendations = recommendations;
        _downloads = downloads;
        _logger = logger;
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

    private Task<AutomationRunState> RunCoreAsync(
        string task,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
            var settings = _config.GetSettings();
            var recent = _config.ListListeningEvents(100)
                .Where(item => item.EventType is not "early_skip")
                .Select(item => new HistoryInput
                {
                    TrackId = item.TrackId,
                    Mbid = item.TrackMbid,
                    Artist = item.Artist,
                    Title = item.Title,
                    PlayedAt = item.StartedAt,
                })
                .ToList();
            if (recent.Count == 0)
            {
                throw new InvalidOperationException(
                    "No listening history is available. Connect a server plugin or import listening history first.");
            }

            var libraryIds = _config.GetLibraryTrackIds().ToList();
            var librarySet = new HashSet<long>(libraryIds);
            budget = new DownloadBudget(config.MaxDownloadsPerRun);

            if (task == AutomationTaskNames.DiscoverWeekly)
            {
                var canAutoDownload = config.AutoDownloadMissing
                    && !string.IsNullOrWhiteSpace(settings.DownloaderProvider)
                    && !string.Equals(settings.DownloaderProvider, "none", StringComparison.OrdinalIgnoreCase);
                var result = _recommendations.DiscoverWeekly(new DiscoverWeeklyRequest
                {
                    History = recent,
                    Limit = 30,
                    Adventure = 0.5,
                    ExcludeLibrary = canAutoDownload && libraryIds.Count == 0,
                    FamiliarityMix = canAutoDownload ? 15 : 25,
                    LibraryTrackIds = libraryIds,
                    UsePersonalization = settings.PersonalizationEnabled,
                });
                trackCount = result.Items.Count;
                EnqueueMissing(config, settings, librarySet, result.Items, budget);
                QueuePlaylistUpsertForServers("MelodyBrain Discover Weekly", result.Items);
            }
            else if (task == AutomationTaskNames.DailyMixes)
            {
                var result = _recommendations.DailyMixes(new DailyMixesRequest
                {
                    History = recent,
                    MixCount = 4,
                    TracksPerMix = 10,
                    Adventure = 0.5,
                    LibraryTrackIds = libraryIds,
                    UsePersonalization = settings.PersonalizationEnabled,
                });
                foreach (var mix in result.Mixes)
                {
                    trackCount += mix.Items.Count;
                    EnqueueMissing(config, settings, librarySet, mix.Items, budget);
                    QueuePlaylistUpsertForServers($"MelodyBrain Daily Mix {mix.Cluster + 1}", mix.Items);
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

        return Task.FromResult(state);
    }

    private void EnqueueMissing(
        AutomationConfig config,
        AppSettings settings,
        HashSet<long> libraryIds,
        IReadOnlyList<RecommendationItem> items,
        DownloadBudget budget)
    {
        if (!config.AutoDownloadMissing
            || string.IsNullOrWhiteSpace(settings.DownloaderProvider)
            || string.Equals(settings.DownloaderProvider, "none", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var lease = _store.Acquire();
        var tracks = lease.Snapshot.GetTracksByIds(
            items.Select(item => item.TrackId).Where(id => !libraryIds.Contains(id)));
        foreach (var item in items)
        {
            if (libraryIds.Contains(item.TrackId)
                || !tracks.TryGetValue(item.TrackId, out var track)
                || !budget.TryReserve(item.TrackId))
            {
                continue;
            }
            _downloads.Enqueue(new DownloadRequest
            {
                Isrc = track.Isrc,
                RecordingMbid = track.RecordingMbid,
                Artist = track.ArtistName,
                Title = track.Title,
                Format = string.IsNullOrWhiteSpace(settings.DownloadFormat)
                    ? "default"
                    : settings.DownloadFormat,
                Target = "library",
                TargetPlaylist = string.IsNullOrWhiteSpace(settings.DownloadTargetPlaylist)
                    ? "downloads"
                    : settings.DownloadTargetPlaylist,
            }, item.TrackId);
        }
    }

    private void QueuePlaylistUpsertForServers(string playlistName, IReadOnlyList<RecommendationItem> items)
    {
        var servers = _config.ListRegisteredServers();
        foreach (var server in servers)
        {
            var serverMap = _config.GetServerItemIdsByTrackId(server.ServerId);
            var tracks = items.Select(item =>
            {
                serverMap.TryGetValue(item.TrackId, out var serverItemId);
                return new
                {
                    serverItemId,
                    trackId = item.TrackId,
                    artist = item.ArtistName,
                    title = item.Title,
                    recordingMbid = item.RecordingMbid,
                    isrc = item.Isrc,
                };
            }).ToList();
            var trackIds = tracks
                .Where(t => !string.IsNullOrWhiteSpace(t.serverItemId))
                .Select(t => t.serverItemId!)
                .ToList();
            if (trackIds.Count == 0)
            {
                _logger.LogInformation(
                    "Skipping empty playlist upsert '{PlaylistName}' for server {ServerId}: no playable library tracks matched yet.",
                    playlistName,
                    server.ServerId);
                continue;
            }
            _config.QueuePluginAction(
                server.ServerId,
                null,
                "upsert_playlist",
                new
                {
                    name = playlistName,
                    trackIds,
                    tracks,
                });
        }
    }
}
