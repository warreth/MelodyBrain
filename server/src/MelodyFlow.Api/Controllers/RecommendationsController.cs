using MelodyFlow.Api.Engine;
using MelodyFlow.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyFlow.Api.Controllers;

[ApiController]
[Route("api/recommend")]
[Produces("application/json")]
public sealed class RecommendationsController : ControllerBase
{
    private readonly RecommendationService _recommendations;

    public RecommendationsController(RecommendationService recommendations)
    {
        _recommendations = recommendations;
    }

    /// <summary>Generate a radio from one or more seed tracks or artists.</summary>
    [HttpPost("radio")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<RecommendationResponse> Radio([FromBody] RadioRequest request) =>
        Ok(_recommendations.Radio(request));

    /// <summary>Extend a playlist using one to three K-Means taste clusters.</summary>
    [HttpPost("playlist-extend")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<RecommendationResponse> PlaylistExtend([FromBody] PlaylistExtendRequest request) =>
        Ok(_recommendations.PlaylistExtend(request));

    /// <summary>Find unknown tracks outside the library based on recent listening history.</summary>
    [HttpPost("discover-weekly")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<RecommendationResponse> DiscoverWeekly([FromBody] DiscoverWeeklyRequest request) =>
        Ok(_recommendations.DiscoverWeekly(request));

    /// <summary>Build three to five taste-clustered daily mixes (60% known / 40% new).</summary>
    [HttpPost("daily-mixes")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<RecommendationResponse> DailyMixes([FromBody] DailyMixesRequest request) =>
        Ok(_recommendations.DailyMixes(request));
}
