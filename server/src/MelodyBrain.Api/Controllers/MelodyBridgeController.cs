using System.Net;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/settings/melodybridge")]
[Produces("application/json")]
public sealed class MelodyBridgeController : ControllerBase
{
    private const string SecretExportMessage =
        "MelodyBridge did not export the media server credentials. Turn on "
        + "'Allow trusted API clients to read the media connection credentials' in "
        + "MelodyBridge Advanced settings, or set "
        + "MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT=true and restart it.";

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

    [HttpPost("import-connection")]
    [ProducesResponseType(typeof(SettingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SettingsResponse>> ImportConnection(
        CancellationToken cancellationToken)
    {
        try
        {
            var connection = await GetClient().GetDefaultConnectionAsync(
                includeSecrets: true,
                cancellationToken);
            if (connection is null)
            {
                return NotFound(new { message = "MelodyBridge has no default media connection." });
            }
            if ((connection.HasApiKey || connection.HasToken)
                && string.IsNullOrWhiteSpace(connection.ApiKey)
                && string.IsNullOrWhiteSpace(connection.Token))
            {
                return BadRequest(new
                {
                    message = SecretExportMessage,
                });
            }
            var provider = NormalizeProvider(connection.Kind);
            if (provider is null)
            {
                return BadRequest(new
                {
                    message = "MelodyBridge's default connection is not Jellyfin or Navidrome.",
                });
            }
            if (!UrlValidation.TryNormalizeHttpUrl(connection.Url, out var baseUrl, out var error))
            {
                return BadRequest(new { message = $"Imported media server {error}" });
            }

            var settings = _config.GetSettings();
            settings.MusicServerProvider = provider;
            settings.MusicServerUrl = baseUrl;
            settings.MusicServerUsername = connection.Username;
            settings.MusicServerUserId = connection.UserId;
            if (provider == "jellyfin")
            {
                settings.MusicServerApiKey = connection.ApiKey ?? connection.Token;
                settings.MusicServerPassword = null;
            }
            else
            {
                settings.MusicServerPassword = connection.ApiKey ?? connection.Token;
                settings.MusicServerApiKey = null;
            }
            _config.SaveSettings(settings);
            return Ok(SettingsResponse.From(settings));
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Forbidden)
        {
            return BadRequest(new { message = SecretExportMessage });
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpPost("sync-connection")]
    [ProducesResponseType(typeof(MelodyBridgeSyncResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<MelodyBridgeSyncResult>> SyncConnection(
        [FromBody] MelodyBridgeSyncRequest? request,
        CancellationToken cancellationToken)
    {
        var settings = _config.GetSettings();
        if (settings.MusicServerProvider is not ("jellyfin" or "navidrome")
            || string.IsNullOrWhiteSpace(settings.MusicServerUrl))
        {
            return BadRequest(new { message = "Configure a Jellyfin or Navidrome connection first." });
        }
        if (!UrlValidation.TryNormalizeHttpUrl(
                settings.MusicServerUrl, out var baseUrl, out var error))
        {
            return BadRequest(new { message = $"Music server {error}" });
        }

        try
        {
            var saved = await GetClient().SaveDefaultConnectionAsync(
                new MelodyBridgeConnectionRequest
                {
                    Name = $"MelodyBrain {settings.MusicServerProvider}",
                    Kind = settings.MusicServerProvider == "jellyfin" ? "jellyfin" : "subsonic",
                    Url = baseUrl,
                    Username = settings.MusicServerUsername,
                    ApiKey = settings.MusicServerProvider == "jellyfin"
                        ? settings.MusicServerApiKey
                        : settings.MusicServerPassword,
                    UserId = settings.MusicServerUserId,
                    UpdateExisting = request?.UpdateExisting ?? false,
                },
                cancellationToken);
            if (saved is null)
            {
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { message = "MelodyBridge returned no connection." });
            }
            return Ok(new MelodyBridgeSyncResult(
                saved.Id,
                saved.Name,
                saved.Kind ?? settings.MusicServerProvider,
                saved.Url,
                saved.HasManagedLibrary,
                saved.LibraryPath,
                saved.Warning));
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

    private static string? NormalizeProvider(string? kind) =>
        (kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "jellyfin" => "jellyfin",
            "subsonic" or "navidrome" or "opensubsonic" => "navidrome",
            _ => null,
        };

    private static MelodyBridgeDownloadsSettingsDto ToDto(MelodyBridgeDownloadsSettings settings) =>
        new(
            settings.RetentionDays,
            settings.MaxGb,
            settings.MaxBytes,
            settings.Quality,
            settings.QualityName,
            settings.ManagedConnectionId,
            settings.Name);
}

public sealed class MelodyBridgeDownloadsUpdateRequest
{
    public int? RetentionDays { get; set; }
    public double? MaxGb { get; set; }
}

public sealed class MelodyBridgeSyncRequest
{
    public bool UpdateExisting { get; set; }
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
    string? Name);

public sealed record MelodyBridgeSyncResult(
    string? Id,
    string? Name,
    string Kind,
    string? Url,
    bool HasManagedLibrary,
    string? LibraryPath,
    string? Warning);
