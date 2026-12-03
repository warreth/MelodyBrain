using MelodyFlow.Api.Connectors;
using MelodyFlow.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyFlow.Api.Controllers;

[ApiController]
[Route("api/playlists")]
[Produces("application/json")]
public sealed class PlaylistsController : ControllerBase
{
    private readonly LibrarySyncService _library;

    public PlaylistsController(LibrarySyncService library)
    {
        _library = library;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PlaylistSummaryDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PlaylistSummaryDto>>> Get(
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _library.GetPlaylistsAsync(cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpGet("{playlistId}")]
    [ProducesResponseType(typeof(PlaylistDetailDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<PlaylistDetailDto>> GetOne(
        string playlistId,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _library.GetPlaylistAsync(playlistId, cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpPost("{playlistId}/extend")]
    [ProducesResponseType(typeof(PlaylistActionResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<PlaylistActionResult>> Extend(
        string playlistId,
        [FromBody] PlaylistActionRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _library.AddToPlaylistAsync(playlistId, request, cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpPost]
    [ProducesResponseType(typeof(PlaylistActionResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<PlaylistActionResult>> Create(
        [FromBody] PlaylistCreateRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _library.CreatePlaylistAsync(
                request.Name,
                new PlaylistActionRequest
                {
                    TrackIds = request.TrackIds,
                    Format = request.Format,
                    Target = request.Target,
                },
                cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }
}
