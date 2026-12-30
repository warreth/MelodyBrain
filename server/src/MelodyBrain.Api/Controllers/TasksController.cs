using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Updater;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

public sealed class TaskItemDto
{
    public string Id { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string State { get; init; } = "idle";
    public int? Percent { get; init; }
    public string Message { get; init; } = string.Empty;
    public long? BytesDownloaded { get; init; }
    public long? TotalBytes { get; init; }
    public bool CanPause { get; init; }
    public bool CanResume { get; init; }
    public bool CanCancel { get; init; }
    public string? Route { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed class TasksResponse
{
    public IReadOnlyList<TaskItemDto> Tasks { get; init; } = Array.Empty<TaskItemDto>();
    public int ActiveCount { get; init; }
}

[ApiController]
[Route("api")]
[Route("api/v1")]
[Produces("application/json")]
public sealed class TasksController : ControllerBase
{
    private readonly ModelUpdater _updater;
    private readonly HistoryImportJobService _imports;
    private readonly AppConfigStore _config;

    public TasksController(
        ModelUpdater updater,
        HistoryImportJobService imports,
        AppConfigStore config)
    {
        _updater = updater;
        _imports = imports;
        _config = config;
    }

    [HttpGet("tasks")]
    [ProducesResponseType(typeof(TasksResponse), StatusCodes.Status200OK)]
    public ActionResult<TasksResponse> List()
    {
        var tasks = new List<TaskItemDto>();

        var model = _updater.Progress;
        if (model.Running || model.State is "paused" or "failed" or "cancelled" or "completed")
        {
            var isFreshDone = model.State is "completed" or "cancelled" or "failed"
                              && DateTimeOffset.UtcNow - model.UpdatedAt < TimeSpan.FromMinutes(2);
            if (model.Running || model.State == "paused" || isFreshDone)
            {
                tasks.Add(new TaskItemDto
                {
                    Id = "model-update",
                    Kind = "model",
                    Title = $"Model {model.Tier ?? "update"} {model.Version ?? string.Empty}".Trim(),
                    State = model.State,
                    Percent = model.Percent,
                    Message = model.Message ?? model.Stage,
                    BytesDownloaded = model.BytesDownloaded,
                    TotalBytes = model.TotalBytes,
                    CanPause = model.CanPause,
                    CanResume = model.CanResume,
                    CanCancel = model.CanCancel,
                    Route = "settings",
                    UpdatedAt = model.UpdatedAt,
                });
            }
        }

        var import = _imports.GetStatus();
        if (import.State is "running" or "paused"
            || (import.State is "completed" or "failed" or "cancelled"
                && import.FinishedAt is { } fin
                && DateTimeOffset.UtcNow - fin < TimeSpan.FromMinutes(2)))
        {
            var isLb = string.Equals(import.Source, "listenbrainz", StringComparison.OrdinalIgnoreCase);
            tasks.Add(new TaskItemDto
            {
                Id = "history-import",
                Kind = "import",
                Title = isLb ? $"ListenBrainz sync ({import.Username ?? "history"})" : $"Import {import.Username ?? "history"}",
                State = import.State,
                Percent = import.ProgressPercent,
                Message = import.Message,
                CanPause = import.State == "running",
                CanResume = import.State == "paused",
                CanCancel = import.State is "running" or "paused",
                Route = "taste",
                UpdatedAt = import.FinishedAt ?? import.StartedAt,
            });
        }

        var downloads = _config.ListRecentDownloadRequests(50)
            .Where(r => r.BridgeStatus is "queued" or "downloading")
            .ToList();
        if (downloads.Count > 0)
        {
            var avgPct = (int)Math.Round(downloads.Average(d => d.ProgressPercent));
            var downloadingCount = downloads.Count(d => d.BridgeStatus == "downloading");
            var sample = downloads.First();
            tasks.Add(new TaskItemDto
            {
                Id = "downloads",
                Kind = "downloads",
                Title = downloads.Count == 1
                    ? $"Downloading {sample.Artist} - {sample.Title}"
                    : $"Downloading {downloads.Count} tracks",
                State = downloadingCount > 0 ? "running" : "queued",
                Percent = Math.Clamp(avgPct, 5, 99),
                Message = downloads.Count == 1
                    ? $"Target: {sample.TargetPlaylist ?? "Downloads"}"
                    : $"{downloadingCount} active, {downloads.Count - downloadingCount} queued",
                CanPause = false,
                CanResume = false,
                CanCancel = false,
                Route = "activity",
                UpdatedAt = sample.RequestedAt,
            });
        }

        var activeCount = tasks.Count(t => t.State is "running" or "paused" or "queued");
        return Ok(new TasksResponse
        {
            Tasks = tasks,
            ActiveCount = activeCount,
        });
    }

    [HttpPost("tasks/{kind}/{action}")]
    public ActionResult<object> Control(string kind, string action)
    {
        var k = (kind ?? string.Empty).Trim().ToLowerInvariant();
        var a = (action ?? string.Empty).Trim().ToLowerInvariant();
        if (k == "model")
        {
            return a switch
            {
                "pause" => Ok(_updater.Pause()),
                "resume" => _updater.Resume().Started ? Accepted(_updater.Progress) : Conflict(new { message = "Cannot resume model download." }),
                "cancel" => Ok(_updater.Cancel()),
                _ => BadRequest(new { message = $"Unknown action '{a}'." }),
            };
        }
        if (k == "import")
        {
            return a switch
            {
                "pause" => Ok(_imports.Pause()),
                "resume" => Ok(_imports.Resume()),
                "cancel" => Ok(_imports.Cancel()),
                _ => BadRequest(new { message = $"Unknown action '{a}'." }),
            };
        }
        return BadRequest(new { message = $"Unknown task kind '{k}'." });
    }
}
