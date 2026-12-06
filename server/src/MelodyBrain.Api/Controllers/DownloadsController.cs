using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/downloads")]
[Route("api/v1/downloads")]
[Produces("application/json")]
public sealed class DownloadsController : ControllerBase
{
    private readonly DownloadQueue _queue;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;

    public DownloadsController(DownloadQueue queue, AppConfigStore config, BrainStore store)
    {
        _queue = queue;
        _config = config;
        _store = store;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<DownloadJobRecord>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<DownloadJobRecord>> List([FromQuery] int limit = 50) =>
        Ok(_config.ListDownloadJobs(limit));

    [HttpGet("{jobId}")]
    [ProducesResponseType(typeof(DownloadJobRecord), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<DownloadJobRecord> Get(string jobId)
    {
        var job = _config.GetDownloadJob(jobId);
        return job is null ? NotFound() : Ok(job);
    }

    [HttpPost]
    [ProducesResponseType(typeof(DownloadJobRecord), StatusCodes.Status202Accepted)]
    public ActionResult<DownloadJobRecord> Enqueue([FromBody] DownloadEnqueueRequest request)
    {
        var artist = request.Artist;
        var title = request.Title;
        long? trackId = request.TrackId is >= 0 ? request.TrackId : null;
        if (trackId is not null)
        {
            using var lease = _store.Acquire();
            var track = lease.Snapshot.GetTrack(trackId.Value);
            if (track is not null)
            {
                artist = track.ArtistName;
                title = track.Title;
            }
        }
        var job = _queue.Enqueue(new DownloadRequest
        {
            RecordingMbid = request.Mbid,
            Isrc = request.Isrc,
            Artist = artist,
            Title = title,
            DurationSeconds = request.DurationSeconds,
            Format = request.Format,
            Target = request.Target,
            TargetPlaylist = request.TargetPlaylist,
        }, trackId);
        return AcceptedAtAction(nameof(Get), new { jobId = job.Id }, job);
    }
}
