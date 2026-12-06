using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/playlists")]
[Produces("application/json")]
public sealed class PlaylistsController : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PlaylistSummaryDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<PlaylistSummaryDto>> Get() =>
        Ok(Array.Empty<PlaylistSummaryDto>());

    [HttpPost("smart-shuffle")]
    [ProducesResponseType(typeof(SmartShuffleResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<SmartShuffleResult> SmartShuffle([FromBody] SmartShuffleRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PlaylistId))
        {
            return BadRequest(new { message = "A playlist id is required." });
        }
        return BadRequest(new { message = "Playlist sync from a connected plugin is required." });
    }
}
