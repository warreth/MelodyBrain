using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Services;

namespace MelodyBrain.Api.Downloads;

public sealed class DownloadQueue : BackgroundService
{
    private readonly AppConfigStore _config;
    private readonly DownloaderFactory _downloaders;
    private readonly ActivityService? _activity;
    private readonly ILogger<DownloadQueue> _logger;
    private readonly object _refreshGate = new();
    private CancellationTokenSource? _refreshDebounceCts;
    private readonly object _queueLock = new();
    private readonly Queue<DownloadJobRecord>[] _priorityQueues =
    {
        new(), // high
        new(), // normal
        new(), // low
    };
    private readonly SemaphoreSlim _queueSignal = new(0);

    public DownloadQueue(
        AppConfigStore config,
        DownloaderFactory downloaders,
        ILogger<DownloadQueue> logger,
        ActivityService? activity = null)
    {
        _config = config;
        _downloaders = downloaders;
        _logger = logger;
        _activity = activity;
    }

    public DownloadJobRecord Enqueue(
        DownloadRequest request,
        long? trackId = null,
        string source = "user",
        string? serverId = null)
    {
        var settings = _config.GetSettings();
        var normalizedSource = NormalizeSource(source);
        var priority = NormalizePriority(request.Priority, normalizedSource);
        var job = new DownloadJobRecord
        {
            TrackId = trackId,
            RecordingMbid = request.RecordingMbid,
            Isrc = request.Isrc,
            Artist = request.Artist,
            Title = request.Title,
            DurationSeconds = request.DurationSeconds,
            Format = NormalizeFormat(request.Format ?? settings.DownloadFormat),
            Target = NormalizeTarget(request.Target ?? settings.DownloadTarget),
            TargetPlaylist = NormalizeTargetPlaylist(
                request.TargetPlaylist ?? settings.DownloadTargetPlaylist),
            Source = normalizedSource,
            Priority = priority,
            Status = "queued",
        };
        _config.SaveDownloadJob(job);
        var resolvedServerId = !string.IsNullOrWhiteSpace(serverId)
            ? serverId.Trim()
            : null;
        _config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = job.Id,
            ServerId = resolvedServerId,
            TrackId = job.TrackId,
            TrackMbid = job.RecordingMbid,
            Isrc = job.Isrc,
            Artist = job.Artist,
            Title = job.Title,
            TargetPlaylist = job.TargetPlaylist,
            RequestedAt = job.CreatedAt,
            BridgeStatus = "queued",
            ProgressPercent = 10,
        });
        EnqueuePriority(job);
        return job;
    }

    internal void EnqueuePriority(DownloadJobRecord job)
    {
        var bucket = PriorityBucket(job.Priority);
        lock (_queueLock)
        {
            _priorityQueues[bucket].Enqueue(job);
        }
        _queueSignal.Release();
    }

    internal async Task<DownloadJobRecord> DequeuePriorityAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await _queueSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_queueLock)
            {
                for (var i = 0; i < _priorityQueues.Length; i++)
                {
                    if (_priorityQueues[i].Count > 0)
                    {
                        return _priorityQueues[i].Dequeue();
                    }
                }
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var pending in _config.GetPendingDownloadJobs())
            {
                if (string.Equals(pending.Status, "downloading", StringComparison.OrdinalIgnoreCase))
                {
                    pending.Status = "failed";
                    pending.Error = "Interrupted by an application restart.";
                    pending.UpdatedAt = DateTimeOffset.UtcNow;
                    _config.SaveDownloadJob(pending);
                    _config.UpdateDownloadRequestProgress(
                        pending.Id,
                        remoteJobId: null,
                        bridgeStatus: "failed",
                        bridgeError: pending.Error,
                        progressPercent: 0,
                        completedAt: null);
                    continue;
                }
                EnqueuePriority(pending);
            }

            using var concurrency = new SemaphoreSlim(3, 3);
            var inFlight = new List<Task>();
            while (!stoppingToken.IsCancellationRequested)
            {
                await concurrency.WaitAsync(stoppingToken);
                DownloadJobRecord job;
                try
                {
                    job = await DequeuePriorityAsync(stoppingToken);
                }
                catch
                {
                    concurrency.Release();
                    throw;
                }
                var task = Task.Run(async () =>
                {
                    try
                    {
                        await ProcessAsync(job, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        // Normal shutdown.
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "Download job {JobId} failed", job.Id);
                        job.Status = "failed";
                        job.Error = exception.Message;
                        job.UpdatedAt = DateTimeOffset.UtcNow;
                        _config.SaveDownloadJob(job);
                        _config.UpdateDownloadRequestProgress(
                            job.Id,
                            remoteJobId: null,
                            bridgeStatus: "failed",
                            bridgeError: exception.Message,
                            progressPercent: 0,
                            completedAt: null);
                    }
                    finally
                    {
                        concurrency.Release();
                    }
                }, CancellationToken.None);
                inFlight.RemoveAll(t => t.IsCompleted);
                inFlight.Add(task);
            }
            if (inFlight.Count > 0)
            {
                await Task.WhenAll(inFlight);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown while waiting for the next job.
        }
    }

    private async Task ProcessAsync(DownloadJobRecord job, CancellationToken cancellationToken)
    {
        var settings = _config.GetSettings();
        var downloader = _downloaders.Create(settings);
        if (downloader is null)
        {
            job.Status = "failed";
            job.Error = "No downloader is configured.";
            job.UpdatedAt = DateTimeOffset.UtcNow;
            _config.SaveDownloadJob(job);
            _config.UpdateDownloadRequestProgress(
                job.Id, null, "failed", job.Error, 0, null);
            return;
        }

        job.Attempts++;
        job.Status = "downloading";
        job.UpdatedAt = DateTimeOffset.UtcNow;
        _config.SaveDownloadJob(job);
        _config.UpdateDownloadRequestProgress(
            job.Id, null, "downloading", null, 30, null);

        var requested = await downloader.RequestAsync(new DownloadRequest
        {
            Isrc = job.Isrc,
            RecordingMbid = job.RecordingMbid,
            Artist = job.Artist,
            Title = job.Title,
            DurationSeconds = job.DurationSeconds,
            Format = job.Format,
            Target = job.Target,
            TargetPlaylist = job.TargetPlaylist,
            Priority = job.Priority,
        }, cancellationToken);

        if (requested.AlreadyExists
            || string.Equals(requested.Status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            var completedAt = DateTimeOffset.UtcNow;
            job.Status = "completed";
            job.Path = requested.Path;
            job.Error = null;
            job.UpdatedAt = completedAt;
            _config.SaveDownloadJob(job);
            _config.UpdateDownloadRequestProgress(
                job.Id, requested.JobId ?? requested.Id, "completed", null, 100, completedAt);
            _activity?.Record(new ActivityEventInput
            {
                Category = ActivityCategories.Downloads,
                Source = job.Source,
                Status = "ok",
                Summary = $"Ready in library: {job.Artist} - {job.Title}",
                Decision = requested.AlreadyExists ? "Already existed in MelodyBridge" : "Downloaded",
                Reason = $"Target playlist: {job.TargetPlaylist}",
                Tracks = [new ActivityTrackEntry(job.TrackId, job.Artist, job.Title, requested.AlreadyExists ? "in_library" : "downloaded")],
            });
            SchedulePostDownloadRefresh(settings);
            return;
        }

        var remoteJobId = requested.GetJobId();

        _config.UpdateDownloadRequestProgress(
            job.Id, remoteJobId, "downloading", null, 40, null);

        var deadline = DateTimeOffset.UtcNow.AddMinutes(20);
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var status = await downloader.GetStatusAsync(remoteJobId, cancellationToken);
            job.Status = status.Status.ToLowerInvariant() switch
            {
                "completed" or "done" or "success" => "completed",
                "failed" or "error" => "failed",
                "downloading" or "running" => "downloading",
                _ => "queued",
            };
            job.Path = status.Path;
            job.Error = status.Error;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            _config.SaveDownloadJob(job);
            _config.UpdateDownloadRequestProgress(
                job.Id,
                remoteJobId,
                job.Status,
                job.Error,
                job.Status switch
                {
                    "completed" => 100,
                    "failed" => 0,
                    "downloading" => 65,
                    _ => 15,
                },
                job.Status == "completed" ? DateTimeOffset.UtcNow : null);
            if (job.Status is "completed" or "failed")
            {
                _activity?.Record(new ActivityEventInput
                {
                    Category = ActivityCategories.Downloads,
                    Source = job.Source,
                    Status = job.Status == "completed" ? "ok" : "error",
                    Summary = job.Status == "completed"
                        ? $"Downloaded: {job.Artist} - {job.Title}"
                        : $"Download failed: {job.Artist} - {job.Title}",
                    Decision = job.Status == "completed" ? "Completed via MelodyBridge" : "Failed",
                    Reason = job.Status == "completed" ? $"Saved to {job.TargetPlaylist}" : job.Error,
                    Tracks = [new ActivityTrackEntry(job.TrackId, job.Artist, job.Title, job.Status)],
                });
                if (job.Status == "completed")
                {
                    SchedulePostDownloadRefresh(settings);
                }
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }

        job.Status = "failed";
        job.Error = "Downloader status polling timed out.";
        job.UpdatedAt = DateTimeOffset.UtcNow;
        _config.SaveDownloadJob(job);
        _config.UpdateDownloadRequestProgress(
            job.Id, remoteJobId, "failed", job.Error, 0, null);
    }

    private void SchedulePostDownloadRefresh(AppSettings settings)
    {
        if (!settings.AutoRefreshAfterDownload) return;
        CancellationTokenSource cts;
        lock (_refreshGate)
        {
            _refreshDebounceCts?.Cancel();
            _refreshDebounceCts?.Dispose();
            cts = new CancellationTokenSource();
            _refreshDebounceCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                var currentSettings = _config.GetSettings();
                var downloader = _downloaders.Create(currentSettings);
                var syncedBridge = false;
                if (downloader is MelodyBridgeDownloader bridge)
                {
                    syncedBridge = await bridge.TriggerJellyfinSyncAsync(cts.Token);
                }

                var queuedServers = 0;
                if (!syncedBridge)
                {
                    foreach (var server in _config.ListRegisteredServers())
                    {
                        if (server.IsBlocked || !string.Equals(server.ServerType, "jellyfin", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (_config.HasPendingPluginAction(server.ServerId, "refresh_library"))
                            continue;
                        _config.QueuePluginAction(
                            server.ServerId,
                            null,
                            "refresh_library",
                            new { reason = "post_download" });
                        queuedServers++;
                    }
                }

                _activity?.Record(new ActivityEventInput
                {
                    Category = ActivityCategories.Sync,
                    Source = "download_queue",
                    Status = "ok",
                    Summary = "Triggered post-download library sync",
                    Decision = syncedBridge ? "MelodyBridge synced managed Jellyfin folders" : "Queued Jellyfin refresh",
                    Reason = syncedBridge
                        ? "Skipped duplicate plugin refresh_library action."
                        : $"Queued refresh_library for {queuedServers} Jellyfin server(s).",
                });
            }
            catch (OperationCanceledException)
            {
                // Coalesced into a newer download completion.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Post-download refresh failed");
            }
        });
    }

    private static string NormalizeFormat(string? value)
    {
        var format = (value ?? "default").Trim().ToLowerInvariant();
        return format is "opus" or "flac" or "mp3" ? format : "default";
    }

    private static string NormalizeTarget(string? value)
    {
        var target = (value ?? "discovery").Trim().ToLowerInvariant();
        return target is "library" ? "library" : "discovery";
    }

    private static string NormalizeTargetPlaylist(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "downloads" : value.Trim();

    public static string NormalizeSource(string? value)
    {
        var source = (value ?? "user").Trim().ToLowerInvariant();
        return source is "autoplay" or "smart_shuffle" or "automation" or "user" ? source : "user";
    }

    public static string NormalizePriority(string? explicitPriority, string source)
    {
        var p = (explicitPriority ?? string.Empty).Trim().ToLowerInvariant();
        if (p is "high" or "normal" or "low")
        {
            return p;
        }
        if (p is "background" or "prefetch")
        {
            return "low";
        }
        return source is "autoplay" or "smart_shuffle" or "automation"
            ? "low"
            : "high";
    }

    private static int PriorityBucket(string? priority) =>
        (priority ?? "normal").Trim().ToLowerInvariant() switch
        {
            "high" => 0,
            "low" or "background" or "prefetch" => 2,
            _ => 1,
        };
}
