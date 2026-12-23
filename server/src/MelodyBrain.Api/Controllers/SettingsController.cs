using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/settings")]
[Route("api/v1/settings")]
[Produces("application/json")]
public sealed class SettingsController : ControllerBase
{
    private readonly AppConfigStore _config;
    private readonly DownloaderFactory _downloaders;
    private readonly MelodyBridgeAutoDetectService _autoDetect;

    public SettingsController(
        AppConfigStore config,
        DownloaderFactory downloaders,
        MelodyBridgeAutoDetectService autoDetect)
    {
        _config = config;
        _downloaders = downloaders;
        _autoDetect = autoDetect;
    }

    [HttpGet]
    [ProducesResponseType(typeof(SettingsResponse), StatusCodes.Status200OK)]
    public ActionResult<SettingsResponse> Get() =>
        Ok(SettingsResponse.From(_config.GetSettings()));

    [HttpPut]
    [ProducesResponseType(typeof(SettingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<SettingsResponse> Put([FromBody] AppSettings settings)
    {
        settings.DownloaderProvider = NormalizeDownloader(settings.DownloaderProvider);
        settings.DownloadFormat = (settings.DownloadFormat ?? "default").Trim().ToLowerInvariant() switch
        {
            "opus" => "opus",
            "flac" => "flac",
            "mp3" => "mp3",
            _ => "default",
        };
        settings.DownloadTarget = settings.DownloadTarget is "library" ? "library" : "discovery";
        settings.DownloadTargetPlaylist = string.IsNullOrWhiteSpace(settings.DownloadTargetPlaylist)
            ? "downloads"
            : settings.DownloadTargetPlaylist.Trim();
        if (settings.DownloadTargetPlaylist.Length > 200)
        {
            return BadRequest(new { message = "Target playlist name is too long." });
        }
        if (!string.IsNullOrWhiteSpace(settings.DownloaderPublicUrl))
        {
            if (!UrlValidation.TryNormalizeHttpUrl(
                    settings.DownloaderPublicUrl, out var publicUrl, out var publicError))
            {
                return BadRequest(new { message = $"MelodyBridge web URL {publicError}" });
            }
            settings.DownloaderPublicUrl = publicUrl;
        }
        settings.ModelTier = settings.ModelTier is "deep" ? "deep" : "lite";
        settings.UpdateChannel = settings.UpdateChannel is "beta" ? "beta" : "stable";
        settings.EarlySkipSeconds = Math.Clamp(settings.EarlySkipSeconds, 1, 30);
        settings.RerankerPreset = (settings.RerankerPreset ?? "balanced").Trim().ToLowerInvariant() switch
        {
            "discovery" => "discovery",
            "comfort" => "comfort",
            _ => "balanced",
        };
        settings.FamiliarityMix = Math.Clamp(settings.FamiliarityMix, 0, 100);
        settings.AutoPrefetchDailyLimit = Math.Clamp(settings.AutoPrefetchDailyLimit, 0, 200);
        settings.SmartQueueTriggerPercent = Math.Clamp(settings.SmartQueueTriggerPercent, 10, 95);
        settings.SmartQueueBatchSize = Math.Clamp(settings.SmartQueueBatchSize, 1, 15);
        settings.SmartQueueFamiliarityMix = Math.Clamp(settings.SmartQueueFamiliarityMix, 0, 100);
        var insertInterval = settings.SmartShuffleInsertInterval ?? settings.SmartShuffleInsertEvery;
        settings.SmartShuffleInsertEvery = Math.Clamp(insertInterval, 1, 20);
        settings.SmartShuffleInsertInterval = null;
        settings.SmartShuffleFamiliarityMix = Math.Clamp(settings.SmartShuffleFamiliarityMix, 0, 100);
        var existing = _config.GetSettings();
        settings.ListenBrainzUsername = string.IsNullOrWhiteSpace(settings.ListenBrainzUsername)
            ? null
            : settings.ListenBrainzUsername.Trim();
        if (settings.ClearListenBrainzToken)
        {
            settings.ListenBrainzToken = null;
        }
        else if (!string.IsNullOrWhiteSpace(settings.ListenBrainzToken))
        {
            var tok = settings.ListenBrainzToken.Trim();
            if (tok.StartsWith("Token ", StringComparison.OrdinalIgnoreCase))
                tok = tok[6..].Trim();
            settings.ListenBrainzToken = tok.Length > 0 ? tok : null;
        }
        else
        {
            settings.ListenBrainzToken = existing.ListenBrainzToken;
        }
        settings.ClearListenBrainzToken = false;
        settings.ListenBrainzSyncIntervalHours = Math.Clamp(
            settings.ListenBrainzSyncIntervalHours <= 0 ? 24 : settings.ListenBrainzSyncIntervalHours, 1, 168);
        settings.ListenBrainzLastSyncedAt ??= existing.ListenBrainzLastSyncedAt;

        if (settings.DownloaderProvider == "none")
        {
            settings.DownloaderUrl = null;
            settings.DownloaderAutoDetected = false;
            settings.DownloaderUserDisabled = true;
        }
        else
        {
            settings.DownloaderUserDisabled = false;
            if (string.IsNullOrWhiteSpace(settings.DownloaderUrl)
                && settings.DownloaderProvider == "webhook")
            {
                return BadRequest(new { message = "Downloader URL is required for a webhook." });
            }

            if (!string.IsNullOrWhiteSpace(settings.DownloaderUrl))
            {
                if (!UrlValidation.TryNormalizeHttpUrl(
                        settings.DownloaderUrl, out var baseUrl, out var error))
                {
                    return BadRequest(new { message = $"Downloader {error}" });
                }
                settings.DownloaderUrl = baseUrl;
                var urlChanged = !string.Equals(
                    existing.DownloaderUrl?.TrimEnd('/'),
                    baseUrl.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase);
                settings.DownloaderAutoDetected = existing.DownloaderAutoDetected && !urlChanged;
            }
        }

        _config.SaveSettings(settings);
        return Ok(SettingsResponse.From(settings));
    }

    [HttpPost("autodetect/downloader")]
    [ProducesResponseType(typeof(ConnectionTestResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> AutoDetectDownloader(CancellationToken cancellationToken)
    {
        var result = await _autoDetect.TryAutoDetectAsync(force: true, cancellationToken);
        if (result is null)
        {
            return Ok(new
            {
                ok = false,
                url = (string?)null,
                version = (string?)null,
                message = "No MelodyBridge instance found on default Docker or localhost addresses.",
            });
        }
        return Ok(new
        {
            ok = true,
            url = result.Url,
            version = result.Version,
            autoDetected = true,
            message = string.IsNullOrWhiteSpace(result.Version)
                ? $"Detected and connected to MelodyBridge at {result.Url}."
                : $"Detected and connected to MelodyBridge v{result.Version} at {result.Url}.",
        });
    }

    [HttpPost("test/downloader")]
    [ProducesResponseType(typeof(ConnectionTestResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<ConnectionTestResult>> TestDownloader(
        [FromBody] DownloaderTestRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var downloader = _downloaders.Create(new AppSettings
            {
                DownloaderProvider = NormalizeDownloader(request.Provider),
                DownloaderUrl = request.Url,
            });
            if (downloader is null)
            {
                return Ok(new ConnectionTestResult(false, request.Provider, "Provider or URL is missing."));
            }
            return Ok(await downloader.TestConnectionAsync(cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return Ok(new ConnectionTestResult(false, request.Provider, exception.Message));
        }
    }

    private static string NormalizeDownloader(string? provider) =>
        (provider ?? "none").Trim().ToLowerInvariant() switch
        {
            "melodybridge" => "melodybridge",
            "webhook" or "generic" => "webhook",
            _ => "none",
        };
}
