using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/playlists")]
[Produces("application/json")]
public sealed class PlaylistsController : ControllerBase
{
    private readonly LibrarySyncService _library;
    private readonly SmartShuffleService _smartShuffle;

    public PlaylistsController(
        LibrarySyncService library,
        SmartShuffleService smartShuffle)
    {
        _library = library;
        _smartShuffle = smartShuffle;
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
        catch (InvalidOperationException)
        {
            return Ok(Array.Empty<PlaylistSummaryDto>());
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

    [HttpPost("smart-shuffle")]
    [ProducesResponseType(typeof(SmartShuffleResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SmartShuffleResult>> SmartShuffle(
        [FromBody] SmartShuffleRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlaylistId))
        {
            return BadRequest(new { message = "A playlist id is required." });
        }
        try
        {
            var result = request.PreviewOnly
                ? await _smartShuffle.PreviewAsync(request, cancellationToken)
                : await _smartShuffle.ApplyAsync(request, cancellationToken);
            return Ok(result);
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
