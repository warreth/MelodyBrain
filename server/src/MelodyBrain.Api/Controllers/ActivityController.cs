using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/v1/activity")]
[Produces("application/json")]
public sealed class ActivityController : ControllerBase
{
    private readonly ActivityService _activity;
    private readonly AppConfigStore _config;

    public ActivityController(ActivityService activity, AppConfigStore config)
    {
        _activity = activity;
        _config = config;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<ActivityEventRecord>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ActivityEventRecord>> List(
        [FromQuery] string? category = null,
        [FromQuery] string? status = null,
        [FromQuery] string? q = null,
        [FromQuery] int limit = 100) =>
        Ok(_activity.List(category, status, q, limit));

    [HttpPost("client-event")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> ClientEvent([FromBody] ClientActivityEventRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.ServerId) && _config.IsServerBlocked(request.ServerId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Server is blocked." });
        }

        var category = string.IsNullOrWhiteSpace(request.Category) ? ActivityCategories.Queue : request.Category;
        _activity.Record(new ActivityEventInput
        {
            Category = category,
            Source = string.IsNullOrWhiteSpace(request.Source) ? "plugin" : request.Source,
            ClientName = request.ClientName,
            ServerId = request.ServerId,
            Status = string.IsNullOrWhiteSpace(request.Status) ? "ok" : request.Status,
            Summary = request.Summary ?? string.Empty,
            Decision = request.Decision,
            Reason = request.Reason,
            Tracks = request.Tracks,
            Raw = request.Raw,
        });

        if (category == ActivityCategories.Queue && !string.IsNullOrWhiteSpace(request.Action))
        {
            try
            {
                _config.AddQueueAction(
                    request.SessionId,
                    request.ClientName,
                    request.Action,
                    (IReadOnlyList<string>?)request.TrackIds ?? Array.Empty<string>(),
                    string.IsNullOrWhiteSpace(request.Status) ? "ok" : request.Status,
                    request.Reason ?? request.Summary);
            }
            catch
            {
                // Best effort audit row.
            }
        }

        return Ok(new { ok = true });
    }
}

public sealed class ClientActivityEventRequest
{
    public string? Category { get; set; }
    public string? Source { get; set; }
    public string? ClientName { get; set; }
    public string? ServerId { get; set; }
    public string? SessionId { get; set; }
    public string? Action { get; set; }
    public List<string>? TrackIds { get; set; }
    public string? Status { get; set; }
    public string? Summary { get; set; }
    public string? Decision { get; set; }
    public string? Reason { get; set; }
    public List<ActivityTrackEntry>? Tracks { get; set; }
    public object? Raw { get; set; }
}
