using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/v1/diagnostics")]
[Produces("application/json")]
public sealed class DiagnosticsController : ControllerBase
{
    private static readonly Regex SecretKeyPattern = new(
        "token|apikey|api_key|password|secret|authorization|cookie",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BearerOrTokenPattern = new(
        @"(Bearer|Token)\s+[A-Za-z0-9\-_\.=]{8,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly BrainStore _store;
    private readonly AppConfigStore _config;
    private readonly ActivityService _activity;
    private readonly HistoryImportJobService _importJobs;
    private readonly NowPlayingStore _nowPlaying;

    public DiagnosticsController(
        BrainStore store,
        AppConfigStore config,
        ActivityService activity,
        HistoryImportJobService importJobs,
        NowPlayingStore nowPlaying)
    {
        _store = store;
        _config = config;
        _activity = activity;
        _importJobs = importJobs;
        _nowPlaying = nowPlaying;
    }

    [HttpGet("export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Export()
    {
        var settings = _config.GetSettings();
        var model = _store.CurrentInfo;
        var servers = _config.ListRegisteredServers().Select(s => new
        {
            s.ServerId,
            s.ServerType,
            s.ServerName,
            s.PluginVersion,
            s.IsConnected,
            s.IsBlocked,
            s.LastSeenAt,
            s.SyncedTrackCount,
            s.MatchedTrackCount,
            s.PlaylistCount,
            s.Capabilities,
        }).ToList();

        var nowPlaying = _nowPlaying.GetCurrent(touchUiViewer: false);
        var downloadRecords = _config.ListRecentDownloadRequests(40);
        var recentActivity = _activity.List(limit: 40).Select(a => new
        {
            a.Id,
            a.Category,
            a.Source,
            a.ClientName,
            a.ServerId,
            a.Status,
            Summary = RedactInlineSecrets(a.Summary),
            Decision = RedactInlineSecrets(a.Decision),
            Reason = RedactInlineSecrets(a.Reason),
            TrackCount = a.Tracks?.Count ?? 0,
            a.CreatedAt,
        }).ToList();

        var importStatus = _importJobs.GetStatus();
        var appVersion = Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
            ?? "unknown";

        var bundle = new
        {
            generatedAt = DateTimeOffset.UtcNow,
            appVersion,
            runtime = new
            {
                framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            },
            model = new
            {
                ready = _store.HasModel,
                model.Tier,
                model.Version,
                model.Tracks,
                model.Artists,
                model.Dims,
            },
            settings = new
            {
                settings.ModelTier,
                settings.UpdateChannel,
                settings.PersonalizationEnabled,
                settings.TrackingEnabled,
                settings.TimeOfDayAwareness,
                settings.RerankerPreset,
                settings.EarlySkipSeconds,
                settings.FamiliarityMix,
                settings.SmartQueueEnabled,
                settings.SmartQueueTriggerPercent,
                settings.SmartQueueBatchSize,
                settings.SmartQueueFamiliarityMix,
                settings.SmartShuffleLiveEnabled,
                settings.SmartShuffleInsertEvery,
                settings.SmartShuffleFamiliarityMix,
                settings.AutoPrefetchMissing,
                settings.AutoPrefetchDailyLimit,
                settings.AutoRefreshAfterDownload,
                settings.DownloaderProvider,
                downloaderUrl = RedactUrlCredentials(settings.DownloaderUrl),
                downloaderPublicUrl = RedactUrlCredentials(settings.DownloaderPublicUrl),
                downloaderAutoDetected = settings.DownloaderAutoDetected,
                listenBrainzUsername = settings.ListenBrainzUsername,
                hasListenBrainzToken = !string.IsNullOrWhiteSpace(settings.ListenBrainzToken),
                listenBrainzToken = "[redacted]",
                settings.ListenBrainzIncremental,
                settings.ListenBrainzAutoSyncEnabled,
                settings.ListenBrainzSyncIntervalHours,
                settings.ListenBrainzLastSyncedAt,
            },
            servers,
            nowPlaying = nowPlaying.NowPlaying is null
                ? null
                : new
                {
                    nowPlaying.NowPlaying.ServerId,
                    nowPlaying.NowPlaying.ClientName,
                    nowPlaying.NowPlaying.Artist,
                    nowPlaying.NowPlaying.Title,
                    nowPlaying.NowPlaying.IsPaused,
                    nowPlaying.NowPlaying.HasArtwork,
                    nowPlaying.NowPlaying.UpdatedAtUtc,
                },
            clientRadioPause = nowPlaying.ClientRadioPause,
            importStatus = new
            {
                importStatus.State,
                importStatus.Source,
                importStatus.Imported,
                importStatus.AlreadyImported,
                importStatus.Matched,
                importStatus.Skipped,
                importStatus.PagesFetched,
                importStatus.TotalListens,
                importStatus.ProgressPercent,
                Message = RedactInlineSecrets(importStatus.Message),
                importStatus.StartedAt,
                importStatus.FinishedAt,
            },
            downloads = new
            {
                totalRecent = downloadRecords.Count,
                queued = downloadRecords.Count(d => d.BridgeStatus == "queued"),
                downloading = downloadRecords.Count(d => d.BridgeStatus == "downloading"),
                completed = downloadRecords.Count(d => d.BridgeStatus == "completed"),
                failed = downloadRecords.Count(d => d.BridgeStatus == "failed"),
                recentErrors = downloadRecords
                    .Where(d => !string.IsNullOrWhiteSpace(d.BridgeError))
                    .Take(10)
                    .Select(d => new
                    {
                        d.Artist,
                        d.Title,
                        d.BridgeStatus,
                        Error = RedactInlineSecrets(d.BridgeError),
                        d.RequestedAt,
                    })
                    .ToList(),
            },
            recentActivity,
        };

        var json = JsonSerializer.Serialize(bundle, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
        });
        var fileName = $"melodybrain-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmm}.json";
        return File(Encoding.UTF8.GetBytes(json), "application/json", fileName);
    }

    public static string? RedactUrlCredentials(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            return RedactInlineSecrets(raw);
        }
        if (string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query))
        {
            return uri.ToString();
        }
        var builder = new UriBuilder(uri)
        {
            UserName = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : "redacted",
            Password = string.Empty,
        };
        if (!string.IsNullOrEmpty(uri.Query))
        {
            var pairs = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            var safe = new List<string>(pairs.Length);
            foreach (var pair in pairs)
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0)
                {
                    safe.Add(pair);
                    continue;
                }
                var k = pair[..eq];
                safe.Add(SecretKeyPattern.IsMatch(k) ? $"{k}=[redacted]" : pair);
            }
            builder.Query = string.Join('&', safe);
        }
        return builder.Uri.ToString();
    }

    private static string? RedactInlineSecrets(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        return BearerOrTokenPattern.Replace(value, "$1 [redacted]");
    }
}
