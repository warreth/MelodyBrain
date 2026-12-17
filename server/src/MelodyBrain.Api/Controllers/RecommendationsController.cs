using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/recommend")]
[Route("api/v1/recommend")]
[Produces("application/json")]
public sealed class RecommendationsController : ControllerBase
{
    private readonly RecommendationService _recommendations;
    private readonly AppConfigStore _config;
    private readonly BpmLookupService _bpmLookup;

    public RecommendationsController(
        RecommendationService recommendations,
        AppConfigStore config,
        BpmLookupService bpmLookup)
    {
        _recommendations = recommendations;
        _config = config;
        _bpmLookup = bpmLookup;
    }

    /// <summary>Generate a radio from one or more seed tracks or artists.</summary>
    [HttpPost("radio")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<RecommendationResponse> Radio([FromBody] RadioRequest request)
    {
        FillLibrary(request);
        return Ok(_recommendations.Radio(request));
    }

    /// <summary>Extend a playlist using one to three K-Means taste clusters.</summary>
    [HttpPost("playlist-extend")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<RecommendationResponse>> PlaylistExtend(
        [FromBody] PlaylistExtendRequest request,
        CancellationToken cancellationToken = default)
    {
        FillLibrary(request);
        if (request.BpmMin is not null || request.BpmMax is not null)
        {
            return Ok(await _recommendations.PlaylistExtendWithBpmAsync(
                request,
                _bpmLookup,
                _config.GetServerLibraryBpms(),
                null,
                cancellationToken));
        }
        return Ok(_recommendations.PlaylistExtend(request));
    }

    /// <summary>Find unknown tracks outside the library based on recent listening history.</summary>
    [HttpPost("discover-weekly")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<RecommendationResponse> DiscoverWeekly([FromBody] DiscoverWeeklyRequest request)
    {
        if (request.LibraryTrackIds.Count == 0)
        {
            request.LibraryTrackIds = _config.GetLibraryTrackIds().ToList();
        }
        if (request.History.Count == 0)
        {
            request.History = LoadDefaultHistory(request.LibraryTrackIds, 80);
        }
        return Ok(_recommendations.DiscoverWeekly(request));
    }

    /// <summary>Build three to five taste-clustered daily mixes (60% known / 40% new).</summary>
    [HttpPost("daily-mixes")]
    [ProducesResponseType(typeof(RecommendationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<RecommendationResponse> DailyMixes([FromBody] DailyMixesRequest request)
    {
        if (request.LibraryTrackIds.Count == 0)
        {
            request.LibraryTrackIds = _config.GetLibraryTrackIds().ToList();
        }
        if (request.History.Count == 0)
        {
            request.History = LoadDefaultHistory(request.LibraryTrackIds, 80);
        }
        return Ok(_recommendations.DailyMixes(request));
    }

    private void FillLibrary(RecommendationRequestBase request)
    {
        if (request.LibraryTrackIds.Count == 0)
        {
            request.LibraryTrackIds = _config.GetLibraryTrackIds().ToList();
        }
    }

    private List<HistoryInput> LoadDefaultHistory(IReadOnlyList<long> libraryTrackIds, int limit)
    {
        var eligible = _config.ListListeningEvents(limit * 4)
            .Where(item => item.EventType is not ListeningEventTypes.EarlySkip)
            .ToList();
        var history = eligible
            .Where(item => item.TrackId is not null)
            .Concat(eligible.Where(item => item.TrackId is null))
            .Take(limit)
            .Select(item => new HistoryInput
            {
                TrackId = item.TrackId,
                Mbid = item.TrackMbid,
                Artist = item.Artist,
                Title = item.Title,
                PlayedAt = item.StartedAt,
            })
            .ToList();

        if (history.Count == 0)
        {
            foreach (var favId in _config.GetFavoriteTrackIds().Take(limit))
            {
                history.Add(new HistoryInput { TrackId = favId });
            }
        }
        if (history.Count == 0 && libraryTrackIds.Count > 0)
        {
            foreach (var libId in libraryTrackIds.Take(12))
            {
                history.Add(new HistoryInput { TrackId = libId });
            }
        }
        return history;
    }
}
