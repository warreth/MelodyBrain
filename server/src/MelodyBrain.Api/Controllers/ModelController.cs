using System.Text.Json;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;
using MelodyBrain.Api.Updater;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api")]
[Route("api/v1")]
[Produces("application/json")]
public sealed class ModelController : ControllerBase
{
    private readonly BrainStore _store;
    private readonly ModelUpdater _updater;
    private readonly UpdaterOptions _updaterOptions;

    public ModelController(
        BrainStore store,
        ModelUpdater updater,
        IOptions<UpdaterOptions> updaterOptions)
    {
        _store = store;
        _updater = updater;
        _updaterOptions = updaterOptions.Value;
    }

    [HttpGet("model")]
    [ProducesResponseType(typeof(ModelInfo), StatusCodes.Status200OK)]
    public ActionResult<ModelInfo> GetModel() => Ok(_store.CurrentInfo);

    [HttpGet("updater/status")]
    [ProducesResponseType(typeof(ModelStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<ModelStatusResponse> Status()
    {
        return Ok(new ModelStatusResponse
        {
            Model = _store.CurrentInfo,
            ManifestUrl = _updaterOptions.ManifestUrl,
            ModelsRoot = _updaterOptions.ModelsRoot,
            Tier = _updaterOptions.Tier,
            Channel = _updaterOptions.Channel,
        });
    }

    [HttpGet("updater/check")]
    [ProducesResponseType(typeof(UpdateCheckResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<UpdateCheckResponse>> Check(
        [FromQuery] string? manifestUrl,
        [FromQuery] string? tier,
        [FromQuery] string? channel,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _updater.CheckAsync(manifestUrl, tier, channel, cancellationToken));
        }
        catch (HttpRequestException)
        {
            return StatusCode(
                StatusCodes.Status502BadGateway,
                new { message = "The manifest could not be downloaded." });
        }
        catch (JsonException)
        {
            return StatusCode(
                StatusCodes.Status502BadGateway,
                new { message = "The manifest is not valid JSON." });
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpGet("updater/progress")]
    [ProducesResponseType(typeof(UpdateProgressResponse), StatusCodes.Status200OK)]
    public ActionResult<UpdateProgressResponse> Progress() => Ok(_updater.Progress);

    [HttpPost("updater/start")]
    [ProducesResponseType(typeof(UpdateProgressResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<UpdateProgressResponse> Start([FromBody] UpdateApplyRequest? request)
    {
        var (started, progress, error) = _updater.StartApply(request);
        if (!started)
        {
            return Conflict(new { message = error ?? "A model download is already running.", progress });
        }
        return Accepted(progress);
    }

    [HttpPost("updater/pause")]
    [ProducesResponseType(typeof(UpdateProgressResponse), StatusCodes.Status200OK)]
    public ActionResult<UpdateProgressResponse> Pause() => Ok(_updater.Pause());

    [HttpPost("updater/resume")]
    [ProducesResponseType(typeof(UpdateProgressResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<UpdateProgressResponse> Resume()
    {
        var (started, progress, error) = _updater.Resume();
        if (!started)
        {
            return Conflict(new { message = error ?? "No paused model download to resume.", progress });
        }
        return Accepted(progress);
    }

    [HttpPost("updater/cancel")]
    [ProducesResponseType(typeof(UpdateProgressResponse), StatusCodes.Status200OK)]
    public ActionResult<UpdateProgressResponse> Cancel() => Ok(_updater.Cancel());

    [HttpPost("updater/apply")]
    [ProducesResponseType(typeof(UpdateApplyResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<UpdateApplyResponse>> Apply(
        [FromBody] UpdateApplyRequest? request,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _updater.ApplyAsync(request, cancellationToken));
        }
        catch (HttpRequestException)
        {
            return StatusCode(
                StatusCodes.Status502BadGateway,
                new { message = "The model bundle could not be downloaded." });
        }
        catch (JsonException)
        {
            return StatusCode(
                StatusCodes.Status502BadGateway,
                new { message = "The manifest or bundle metadata is not valid JSON." });
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or IOException or InvalidDataException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }
}
