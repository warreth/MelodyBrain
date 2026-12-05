using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/settings")]
[Produces("application/json")]
public sealed class SettingsController : ControllerBase
{
    private readonly AppConfigStore _config;
    private readonly IMusicServerFactory _servers;
    private readonly DownloaderFactory _downloaders;

    public SettingsController(
        AppConfigStore config,
        IMusicServerFactory servers,
        DownloaderFactory downloaders)
    {
        _config = config;
        _servers = servers;
        _downloaders = downloaders;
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
        var existing = _config.GetSettings();
        settings.MusicServerProvider = NormalizeProvider(settings.MusicServerProvider);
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
        settings.TrackingPollSeconds = Math.Clamp(settings.TrackingPollSeconds, 5, 120);
        settings.EarlySkipSeconds = Math.Clamp(settings.EarlySkipSeconds, 1, 30);
        settings.RerankerPreset = (settings.RerankerPreset ?? "balanced").Trim().ToLowerInvariant() switch
        {
            "discovery" => "discovery",
            "comfort" => "comfort",
            _ => "balanced",
        };
        settings.FamiliarityMix = Math.Clamp(settings.FamiliarityMix, 0, 100);
        settings.AutoplayDeviceFilter = string.IsNullOrWhiteSpace(settings.AutoplayDeviceFilter)
            ? null
            : settings.AutoplayDeviceFilter.Trim()[..Math.Min(120, settings.AutoplayDeviceFilter.Trim().Length)];
        settings.AutoPrefetchDailyLimit = Math.Clamp(settings.AutoPrefetchDailyLimit, 0, 200);
        settings.SmartShuffleInsertEvery = Math.Clamp(settings.SmartShuffleInsertEvery, 1, 20);
        settings.SmartShuffleFamiliarityMix = Math.Clamp(settings.SmartShuffleFamiliarityMix, 0, 100);

        if (settings.MusicServerProvider == "none")
        {
            settings.MusicServerUrl = null;
            settings.MusicServerApiKey = null;
            settings.MusicServerUsername = null;
            settings.MusicServerPassword = null;
            settings.MusicServerUserId = null;
        }
        else
        {
            if (!UrlValidation.TryNormalizeHttpUrl(
                    settings.MusicServerUrl, out var baseUrl, out var error))
            {
                return BadRequest(new { message = $"Music server {error}" });
            }
            var sameServer = settings.MusicServerProvider == existing.MusicServerProvider
                             && string.Equals(
                                 baseUrl.TrimEnd('/'),
                                 existing.MusicServerUrl?.TrimEnd('/'),
                                 StringComparison.OrdinalIgnoreCase);
            settings.MusicServerUrl = baseUrl;
            settings.MusicServerApiKey = PreserveSecret(
                settings.MusicServerApiKey,
                sameServer ? existing.MusicServerApiKey : null);
            settings.MusicServerPassword = PreserveSecret(
                settings.MusicServerPassword,
                sameServer ? existing.MusicServerPassword : null);
        }

        if (settings.DownloaderProvider == "none")
        {
            settings.DownloaderUrl = null;
            settings.DownloaderApiKey = null;
        }
        else
        {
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
            }

            var sameDownloader = settings.DownloaderProvider == existing.DownloaderProvider
                                 && string.Equals(
                                     settings.DownloaderUrl?.TrimEnd('/'),
                                     existing.DownloaderUrl?.TrimEnd('/'),
                                     StringComparison.OrdinalIgnoreCase);
            settings.DownloaderApiKey = PreserveSecret(
                settings.DownloaderApiKey,
                sameDownloader ? existing.DownloaderApiKey : null);
        }

        _config.SaveSettings(settings);
        return Ok(SettingsResponse.From(settings));
    }

    [HttpPost("test/music")]
    [ProducesResponseType(typeof(ConnectionTestResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<ConnectionTestResult>> TestMusic(
        [FromBody] MusicServerTestRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var saved = _config.GetSettings();
            var sameServer = string.Equals(
                NormalizeProvider(request.Provider), saved.MusicServerProvider, StringComparison.Ordinal)
                && string.Equals(
                    request.Url?.Trim().TrimEnd('/'), saved.MusicServerUrl?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
            var server = _servers.Create(new AppSettings
            {
                MusicServerProvider = request.Provider,
                MusicServerUrl = request.Url,
                MusicServerApiKey = string.IsNullOrWhiteSpace(request.ApiKey) && sameServer
                    ? saved.MusicServerApiKey
                    : request.ApiKey,
                MusicServerUsername = request.Username,
                MusicServerPassword = string.IsNullOrWhiteSpace(request.Password) && sameServer
                    ? saved.MusicServerPassword
                    : request.Password,
                MusicServerUserId = request.UserId,
            });
            if (server is null)
            {
                return Ok(new ConnectionTestResult(false, request.Provider, "Provider or URL is missing."));
            }
            return Ok(await server.TestConnectionAsync(cancellationToken));
        }
        catch (InvalidOperationException exception)
        {
            return Ok(new ConnectionTestResult(false, request.Provider, exception.Message));
        }
    }

    [HttpPost("test/downloader")]
    [ProducesResponseType(typeof(ConnectionTestResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<ConnectionTestResult>> TestDownloader(
        [FromBody] DownloaderTestRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var saved = _config.GetSettings();
            var sameDownloader = string.Equals(
                NormalizeDownloader(request.Provider), saved.DownloaderProvider, StringComparison.Ordinal)
                && string.Equals(
                    request.Url?.Trim().TrimEnd('/'), saved.DownloaderUrl?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
            var downloader = _downloaders.Create(new AppSettings
            {
                DownloaderProvider = request.Provider,
                DownloaderUrl = request.Url,
                DownloaderApiKey = string.IsNullOrWhiteSpace(request.ApiKey) && sameDownloader
                    ? saved.DownloaderApiKey
                    : request.ApiKey,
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

    private static string? PreserveSecret(string? incoming, string? existing) =>
        string.IsNullOrWhiteSpace(incoming) ? existing : incoming;

    private static string NormalizeProvider(string? provider) =>
        (provider ?? "none").Trim().ToLowerInvariant() switch
        {
            "jellyfin" => "jellyfin",
            "navidrome" or "opensubsonic" or "subsonic" => "navidrome",
            _ => "none",
        };

    private static string NormalizeDownloader(string? provider) =>
        (provider ?? "none").Trim().ToLowerInvariant() switch
        {
            "melodybridge" => "melodybridge",
            "webhook" or "generic" => "webhook",
            _ => "none",
        };
}
