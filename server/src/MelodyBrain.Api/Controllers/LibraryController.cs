using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/library")]
[Produces("application/json")]
public sealed class LibraryController : ControllerBase
{
    private readonly LibrarySyncService _library;

    public LibraryController(LibrarySyncService library)
    {
        _library = library;
    }

    [HttpPost("sync")]
    [ProducesResponseType(typeof(LibrarySyncResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<LibrarySyncResult>> Sync(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _library.SyncAsync(cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpGet("status")]
    [ProducesResponseType(typeof(MelodyBrain.Api.Configuration.LibraryStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<MelodyBrain.Api.Configuration.LibraryStatus>> Status() =>
        Ok(await _library.GetStatusAsync());

    [HttpGet("recent")]
    [ProducesResponseType(typeof(HistoryResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<HistoryResponse>> Recent(
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _library.GetRecentHistoryAsync(limit, cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return Ok(new HistoryResponse("none", Array.Empty<HistoryInput>(), exception.Message));
        }
    }

    [HttpPost("scan")]
    public async Task<ActionResult<object>> Scan(CancellationToken cancellationToken)
    {
        var triggered = await _library.TriggerScanAsync(cancellationToken);
        return Ok(new { triggered });
    }
}
