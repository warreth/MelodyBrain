using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/tracks")]
[Route("api/v1/tracks")]
[Produces("application/json")]
public sealed class TracksController : ControllerBase
{
    private readonly BrainStore _store;
    private readonly TrackResolver _resolver;

    public TracksController(BrainStore store, TrackResolver resolver)
    {
        _store = store;
        _resolver = resolver;
    }

    [HttpGet("{trackId:long}")]
    [ProducesResponseType(typeof(TrackDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<TrackDetail> Get(long trackId)
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(trackId);
        return track is null ? NotFound() : Ok(TrackDetail.From(track));
    }

    /// <summary>
    /// Resolve a messy track name in the same priority order as the engine:
    /// recording MBID -> ISRC -> normalized/FTS -> artist fallback.
    /// </summary>
    [HttpGet("resolve")]
    [ProducesResponseType(typeof(ResolveResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<ResolveResponse> Resolve(
        [FromQuery] string? mbid,
        [FromQuery] string? isrc,
        [FromQuery] string? artist,
        [FromQuery] string? title,
        [FromQuery] string? query)
    {
        using var lease = _store.Acquire();
        var resolved = _resolver.Resolve(lease.Snapshot, new SeedInput
        {
            Mbid = mbid,
            Isrc = isrc,
            Artist = artist,
            Title = title,
            Query = query,
        });
        if (resolved is null)
        {
            return NotFound(new { message = "No matching track or artist." });
        }
        return Ok(new ResolveResponse
        {
            Found = true,
            Method = resolved.Method,
            Track = resolved.Track is null ? null : TrackDetail.From(resolved.Track),
            Artist = resolved.Artist is null ? null : ArtistDetail.From(resolved.Artist),
            Model = ModelInfo.FromSnapshot(lease.Snapshot),
        });
    }

    [HttpGet("search")]
    [ProducesResponseType(typeof(IReadOnlyList<TrackDetail>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<TrackDetail>> Search(
        [FromQuery] string? q,
        [FromQuery] int limit = 10)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return Ok(Array.Empty<TrackDetail>());
        }

        using var lease = _store.Acquire();
        var match = TextNormalizer.BuildFtsMatch(q);
        if (match is null)
        {
            return Ok(Array.Empty<TrackDetail>());
        }
        var tracks = lease.Snapshot.SearchTracksFts(match, Math.Clamp(limit, 1, 50));
        return Ok(tracks.Select(TrackDetail.From).ToList());
    }
}
