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
    private readonly BrainStore _store;
    private readonly AppConfigStore _config;

    public ListeningController(
        ListeningHistoryService history,
        ListenBrainzHistoryImporter importer,
        BrainStore store,
        AppConfigStore config)
    {
        _history = history;
        _importer = importer;
        _store = store;
        _config = config;
    }

    [HttpGet("taste")]
    [ProducesResponseType(typeof(TasteSummary), StatusCodes.Status200OK)]
    public ActionResult<TasteSummary> Taste()
    {
        using var lease = _store.Acquire();
        return Ok(_history.GetTasteSummary(lease.Snapshot));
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

    [HttpPost("history/import/listenbrainz")]
    [ProducesResponseType(typeof(HistoryImportResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<HistoryImportResult>> ImportListenBrainz(
        [FromBody] ListenBrainzImportRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _importer.ImportListenBrainzAsync(
            request.Username, request.MaxListens, cancellationToken);
        return result.Ok ? Ok(result) : BadRequest(result);
    }

    [HttpPost("history/import/upload")]
    [RequestSizeLimit(50 * 1024 * 1024)]
    [ProducesResponseType(typeof(HistoryImportResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<HistoryImportResult>> ImportUpload(
        IFormFile file,
        CancellationToken cancellationToken)
    {
        if (file.Length == 0)
        {
            return BadRequest(new HistoryImportResult
            {
                Ok = false,
                Message = "Choose a .zip, .json or .csv file to import.",
            });
        }
        await using var stream = file.OpenReadStream();
        var result = await _importer.ImportFileAsync(stream, file.FileName, cancellationToken);
        return result.Ok ? Ok(result) : BadRequest(result);
    }
}
