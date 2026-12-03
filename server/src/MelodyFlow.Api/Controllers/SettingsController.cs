using MelodyFlow.Api.Configuration;
using MelodyFlow.Api.Connectors;
using MelodyFlow.Api.Connectors.Downloaders;
using MelodyFlow.Api.Models;
using Microsoft.AspNetCore.Mvc;

namespace MelodyFlow.Api.Controllers;

[ApiController]
[Route("api/settings")]
[Produces("application/json")]
public sealed class SettingsController : ControllerBase
{
    private readonly AppConfigStore _config;
    private readonly MusicServerFactory _servers;
    private readonly DownloaderFactory _downloaders;

    public SettingsController(
        AppConfigStore config,
        MusicServerFactory servers,
        DownloaderFactory downloaders)
    {
        _config = config;
        _servers = servers;
        _downloaders = downloaders;
    }

    [HttpGet]
    public ActionResult<AppSettings> Get() => Ok(_config.GetSettings());

    [HttpPut]
    public ActionResult<AppSettings> Put([FromBody] AppSettings settings)
    {
        settings.MusicServerProvider = NormalizeProvider(settings.MusicServerProvider);
        settings.DownloaderProvider = NormalizeDownloader(settings.DownloaderProvider);
        settings.DownloadFormat = settings.DownloadFormat is "flac" ? "flac" : "opus";
        settings.DownloadTarget = settings.DownloadTarget is "library" ? "library" : "discovery";
        settings.ModelTier = settings.ModelTier is "deep" ? "deep" : "lite";
        settings.UpdateChannel = settings.UpdateChannel is "beta" ? "beta" : "stable";
        _config.SaveSettings(settings);
        return Ok(settings);
    }

    [HttpPost("test/music")]
    public async Task<ActionResult<ConnectionTestResult>> TestMusic(
        [FromBody] MusicServerTestRequest request,
        CancellationToken cancellationToken)
    {
        var server = _servers.Create(new AppSettings
        {
            MusicServerProvider = request.Provider,
            MusicServerUrl = request.Url,
            MusicServerApiKey = request.ApiKey,
            MusicServerUsername = request.Username,
            MusicServerPassword = request.Password,
            MusicServerUserId = request.UserId,
        });
        if (server is null)
        {
            return Ok(new ConnectionTestResult(false, request.Provider, "Provider or URL is missing."));
        }
        return Ok(await server.TestConnectionAsync(cancellationToken));
    }

    [HttpPost("test/downloader")]
    public async Task<ActionResult<ConnectionTestResult>> TestDownloader(
        [FromBody] DownloaderTestRequest request,
        CancellationToken cancellationToken)
    {
        var downloader = _downloaders.Create(new AppSettings
        {
            DownloaderProvider = request.Provider,
            DownloaderUrl = request.Url,
            DownloaderApiKey = request.ApiKey,
        });
        if (downloader is null)
        {
            return Ok(new ConnectionTestResult(false, request.Provider, "Provider or URL is missing."));
        }
        return Ok(await downloader.TestConnectionAsync(cancellationToken));
    }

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
