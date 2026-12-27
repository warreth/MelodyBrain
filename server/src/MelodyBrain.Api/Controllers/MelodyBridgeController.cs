using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors.Downloaders;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/settings/melodybridge")]
[Route("api/v1/settings/melodybridge")]
[Produces("application/json")]
public sealed class MelodyBridgeController : ControllerBase
{
    private readonly AppConfigStore _config;
    private readonly DownloaderFactory _downloaders;

    public MelodyBridgeController(
        AppConfigStore config,
        DownloaderFactory downloaders)
    {
        _config = config;
        _downloaders = downloaders;
    }

    [HttpGet("playlists")]
    [ProducesResponseType(typeof(IReadOnlyList<MelodyBridgePlaylistDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<MelodyBridgePlaylistDto>>> Playlists(
        CancellationToken cancellationToken)
    {
        try
        {
            var client = GetClient();
            var playlists = await client.GetPlaylistsAsync(cancellationToken);
            string? likedPlaylistId = null;
            try
            {
                likedPlaylistId = (await client.GetHealthAsync(cancellationToken))?.LikedPlaylistId;
            }
            catch (HttpRequestException)
            {
                // Older MelodyBridge versions do not expose the liked id.
            }
            catch (System.Text.Json.JsonException)
            {
                // Older MelodyBridge versions do not expose the liked id.
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Health is optional for the target picker.
            }
            return Ok(playlists.Select(playlist => new MelodyBridgePlaylistDto(
                playlist.Id,
                playlist.Name,
                playlist.IsSystemDownloads,
                playlist.IsSystemLiked
                    || string.Equals(playlist.Id, likedPlaylistId, StringComparison.Ordinal),
                playlist.Quality)).ToList());
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpGet("downloads-settings")]
    [ProducesResponseType(typeof(MelodyBridgeDownloadsSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<MelodyBridgeDownloadsSettingsDto>> DownloadsSettings(
        CancellationToken cancellationToken)
    {
        try
        {
            var settings = await GetClient().GetDownloadsSettingsAsync(cancellationToken);
            return settings is null
                ? StatusCode(StatusCodes.Status502BadGateway,
                    new { message = "MelodyBridge returned no Downloads settings." })
                : Ok(ToDto(settings));
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpPut("downloads-settings")]
    [ProducesResponseType(typeof(MelodyBridgeDownloadsSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<MelodyBridgeDownloadsSettingsDto>> UpdateDownloadsSettings(
        [FromBody] MelodyBridgeDownloadsUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (request.RetentionDays is < 0 or > 3650)
        {
            return BadRequest(new { message = "Retention days must be between 0 and 3650." });
        }
        if (request.MaxGb is < 0 or > 100000)
        {
            return BadRequest(new { message = "Max GB must be between 0 and 100000." });
        }

        try
        {
            var updated = await GetClient().UpdateDownloadsSettingsAsync(
                new MelodyBridgeDownloadsUpdate
                {
                    RetentionDays = request.RetentionDays,
                    MaxGb = request.MaxGb,
                },
                cancellationToken);
            return updated is null
                ? StatusCode(StatusCodes.Status502BadGateway,
                    new { message = "MelodyBridge returned no Downloads settings." })
                : Ok(ToDto(updated));
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    private MelodyBridgeDownloader GetClient()
    {
        var client = _downloaders.CreateMelodyBridge(_config.GetSettings());
        if (client is null)
        {
            throw new InvalidOperationException("Configure MelodyBridge as the downloader first.");
        }
        return client;
    }

    private static MelodyBridgeDownloadsSettingsDto ToDto(MelodyBridgeDownloadsSettings settings) =>
        new(
            settings.RetentionDays,
            settings.MaxGb,
            settings.MaxBytes,
            settings.Quality,
            settings.QualityName,
            settings.ManagedConnectionId,
            settings.Name,
            settings.UsedBytes,
            settings.TrackCount,
            settings.EvictionPolicy);
}

public sealed class MelodyBridgeDownloadsUpdateRequest
{
    public int? RetentionDays { get; set; }
    public double? MaxGb { get; set; }
}

public sealed record MelodyBridgePlaylistDto(
    string Id,
    string Name,
    bool IsSystemDownloads,
    bool IsSystemLiked,
    string? Quality);

public sealed record MelodyBridgeDownloadsSettingsDto(
    int RetentionDays,
    double MaxGb,
    long MaxBytes,
    string? Quality,
    string? QualityName,
    string? ManagedConnectionId,
    string? Name,
    long? UsedBytes = null,
    int? TrackCount = null,
    string? EvictionPolicy = null);
