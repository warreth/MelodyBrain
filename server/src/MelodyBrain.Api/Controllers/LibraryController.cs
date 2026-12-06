using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/library")]
[Produces("application/json")]
public sealed class LibraryController : ControllerBase
{
    private readonly AppConfigStore _config;

    public LibraryController(AppConfigStore config)
    {
        _config = config;
    }

    [HttpGet("status")]
    [ProducesResponseType(typeof(LibraryStatus), StatusCodes.Status200OK)]
    public ActionResult<LibraryStatus> Status() =>
        Ok(_config.GetLibraryStatus("hub"));

    [HttpGet("recent")]
    [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
    public ActionResult<object> Recent([FromQuery] int limit = 50)
    {
        var items = _config.ListListeningEvents(Math.Clamp(limit, 1, 200))
            .Select(item => new HistoryInput
            {
                TrackId = item.TrackId,
                Mbid = item.TrackMbid,
                Artist = item.Artist,
                Title = item.Title,
                PlayedAt = item.StartedAt,
            })
            .ToList();
        return Ok(new { provider = "hub", items });
    }
}
