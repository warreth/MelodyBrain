using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/playlists")]
[Produces("application/json")]
public sealed class PlaylistsController : ControllerBase
{
    private readonly AppConfigStore _config;
    private readonly HubService _hub;

    public PlaylistsController(AppConfigStore config, HubService hub)
    {
        _config = config;
        _hub = hub;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PlaylistSummaryDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<PlaylistSummaryDto>> Get([FromQuery] string? serverId = null) =>
        Ok(_config.ListServerPlaylists(serverId));

    [HttpPost("smart-shuffle")]
    [ProducesResponseType(typeof(HubPlaylistActionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<HubPlaylistActionResponse>> SmartShuffle(
        [FromBody] HubPlaylistActionRequest request,
        CancellationToken cancellationToken = default) =>
        Ok(await _hub.RunPlaylistActionAsync("smart_shuffle", request, cancellationToken));
}
