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
        var clampedLimit = Math.Clamp(limit, 1, 50);
        var fetchLimit = Math.Clamp(clampedLimit * 4, 25, 100);
        var tracks = lease.Snapshot.SearchTracksFts(match, fetchLimit);
        var ranked = RankSearchResults(tracks, q, clampedLimit);
        return Ok(ranked.Select(TrackDetail.From).ToList());
    }

    public static IReadOnlyList<TrackRecord> RankSearchResults(
        IReadOnlyList<TrackRecord> candidates,
        string query,
        int limit)
    {
        if (candidates.Count <= 1)
        {
            return candidates.Take(limit).ToList();
        }

        var normQuery = TextNormalizer.Normalize(query);
        var queryTokens = normQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return candidates
            .Select((track, index) =>
            {
                var normArtist = TextNormalizer.Normalize(track.ArtistName);
                var normTitle = TextNormalizer.Normalize(track.Title);
                var hasTitle = normTitle.Length > 0;
                var fullNorm = TextNormalizer.NormKey(track.ArtistName, track.Title);

                var relevanceTier = 0;
                if (hasTitle && normQuery.Length > 0)
                {
                    if (string.Equals(fullNorm, normQuery, StringComparison.Ordinal))
                    {
                        relevanceTier = 4;
                    }
                    else if (string.Equals(normTitle, normQuery, StringComparison.Ordinal))
                    {
                        relevanceTier = 3;
                    }
                    else if (queryTokens.Length > 0 && queryTokens.All(tok => normTitle.Contains(tok, StringComparison.Ordinal)))
                    {
                        relevanceTier = 2;
                    }
                    else if (string.Equals(normArtist, normQuery, StringComparison.Ordinal)
                             || (queryTokens.Length > 0 && queryTokens.All(tok =>
                                 normArtist.Contains(tok, StringComparison.Ordinal)
                                 || normTitle.Contains(tok, StringComparison.Ordinal))))
                    {
                        relevanceTier = 1;
                    }
                }

                return (track, relevanceTier, hasTitle: hasTitle ? 1 : 0, index);
            })
            .OrderByDescending(x => x.relevanceTier)
            .ThenByDescending(x => x.hasTitle)
            .ThenByDescending(x => x.track.Popularity)
            .ThenBy(x => x.index)
            .Take(limit)
            .Select(x => x.track)
            .ToList();
    }
}
