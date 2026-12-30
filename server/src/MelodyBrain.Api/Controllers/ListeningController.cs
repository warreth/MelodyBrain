using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api")]
[Route("api/v1")]
[Produces("application/json")]
public sealed class ListeningController : ControllerBase
{
    private readonly ListeningHistoryService _history;
    private readonly ListenBrainzHistoryImporter _importer;
    private readonly HistoryImportJobService _jobs;
    private readonly BrainStore _store;
    private readonly AppConfigStore _config;

    public ListeningController(
        ListeningHistoryService history,
        ListenBrainzHistoryImporter importer,
        HistoryImportJobService jobs,
        BrainStore store,
        AppConfigStore config)
    {
        _history = history;
        _importer = importer;
        _jobs = jobs;
        _store = store;
        _config = config;
    }

    [HttpGet("taste")]
    [ProducesResponseType(typeof(TasteSummary), StatusCodes.Status200OK)]
    public ActionResult<TasteSummary> Taste()
    {
        if (!_store.HasModel)
        {
            return Ok(_history.GetTasteSummary(null));
        }
        try
        {
            using var lease = _store.Acquire();
            return Ok(_history.GetTasteSummary(lease.Snapshot));
        }
        catch (ModelNotInstalledException)
        {
            return Ok(_history.GetTasteSummary(null));
        }
    }

    [HttpGet("taste/events")]
    [ProducesResponseType(typeof(IReadOnlyList<ListeningEventRecord>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ListeningEventRecord>> Events([FromQuery] int limit = 50) =>
        Ok(_config.ListListeningEvents(Math.Clamp(limit, 1, 200)));

    [HttpGet("feedback")]
    [ProducesResponseType(typeof(IReadOnlyList<TrackFeedbackRecord>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<TrackFeedbackRecord>> Feedback() =>
        Ok(_config.ListFeedback(200));

    [HttpPost("feedback")]
    [ProducesResponseType(typeof(FeedbackResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<FeedbackResponse> AddFeedback([FromBody] FeedbackRequest request)
    {
        if (!FeedbackActions.IsValid(request.Action))
        {
            return BadRequest(new { message = "Unknown feedback action." });
        }
        var response = _history.RecordFeedback(request);
        return response is null
            ? BadRequest(new { message = "The track or artist could not be matched." })
            : Ok(response);
    }

    [HttpDelete("feedback/{id:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult DeleteFeedback(long id) =>
        _history.RemoveFeedback(id) ? NoContent() : NotFound();

    [HttpGet("queue/actions")]
    [ProducesResponseType(typeof(IReadOnlyList<QueueActionRecord>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<QueueActionRecord>> QueueActions([FromQuery] int limit = 20) =>
        Ok(_history.GetQueueActions(Math.Clamp(limit, 1, 100)));

    [HttpPost("history/listenbrainz/test")]
    [ProducesResponseType(typeof(ListenBrainzTestResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<ListenBrainzTestResult>> TestListenBrainz(
        [FromBody] ListenBrainzTestRequest request,
        CancellationToken cancellationToken)
    {
        var settings = _config.GetSettings();
        var user = string.IsNullOrWhiteSpace(request.Username) ? settings.ListenBrainzUsername ?? string.Empty : request.Username.Trim();
        var token = string.IsNullOrWhiteSpace(request.Token) ? settings.ListenBrainzToken : request.Token.Trim();
        var result = await _importer.TestConnectionAsync(user, token, cancellationToken);
        return Ok(result);
    }

    [HttpPost("history/import/listenbrainz")]
    [ProducesResponseType(typeof(HistoryImportStatus), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<HistoryImportStatus> ImportListenBrainz(
        [FromBody] ListenBrainzImportRequest request)
    {
        var settings = _config.GetSettings();
        var token = string.IsNullOrWhiteSpace(request.Token) ? settings.ListenBrainzToken : request.Token;
        if (!_jobs.TryStartListenBrainzImport(
                request.Username,
                token,
                request.Incremental,
                request.MaxListens,
                out var status,
                out var statusCode,
                out var error,
                request.SaveCredentials))
        {
            return statusCode == StatusCodes.Status409Conflict
                ? Conflict(new { message = error, status })
                : BadRequest(new { message = error, status });
        }
        return Accepted(status);
    }

    [HttpGet("history/import/status")]
    [ProducesResponseType(typeof(HistoryImportStatus), StatusCodes.Status200OK)]
    public ActionResult<HistoryImportStatus> ImportStatus() => Ok(_jobs.GetStatus());

    [HttpPost("history/import/cancel")]
    [ProducesResponseType(typeof(HistoryImportStatus), StatusCodes.Status200OK)]
    public ActionResult<HistoryImportStatus> CancelImport() => Ok(_jobs.Cancel());

    [HttpPost("history/import/pause")]
    [ProducesResponseType(typeof(HistoryImportStatus), StatusCodes.Status200OK)]
    public ActionResult<HistoryImportStatus> PauseImport() => Ok(_jobs.Pause());

    [HttpPost("history/import/resume")]
    [ProducesResponseType(typeof(HistoryImportStatus), StatusCodes.Status200OK)]
    public ActionResult<HistoryImportStatus> ResumeImport() => Ok(_jobs.Resume());

    [HttpPost("history/import/upload")]
    [RequestSizeLimit(277_872_640)]
    [RequestFormLimits(MultipartBodyLengthLimit = 277_872_640)]
    [ProducesResponseType(typeof(HistoryImportStatus), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<HistoryImportStatus>> ImportUpload(
        IFormFile file,
        CancellationToken cancellationToken)
    {
        if (file.Length == 0)
        {
            return BadRequest(new { message = "Choose a .zip, .json, .jsonl or .csv file to import." });
        }
        var tempFile = Path.Combine(Path.GetTempPath(), $"mb-upload-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var target = new FileStream(
                tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await file.CopyToAsync(target, cancellationToken);
            }
        }
        catch
        {
            try { if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile); } catch (IOException) { }
            throw;
        }

        if (!_jobs.TryStartFileImport(tempFile, file.FileName, out var status, out var statusCode, out var error))
        {
            try { if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile); } catch (IOException) { }
            return statusCode == StatusCodes.Status409Conflict
                ? Conflict(new { message = error, status })
                : BadRequest(new { message = error, status });
        }
        return Accepted(status);
    }
}
