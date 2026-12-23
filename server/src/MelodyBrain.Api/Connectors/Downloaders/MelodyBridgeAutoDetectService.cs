using System.Net.Http.Json;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Services;

namespace MelodyBrain.Api.Connectors.Downloaders;

public sealed class MelodyBridgeAutoDetectOptions
{
    public bool Enabled { get; set; } = true;
    public IReadOnlyList<string>? CandidateUrls { get; set; }
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromMilliseconds(1500);
    public TimeSpan NegativeCacheTtl { get; set; } = TimeSpan.FromSeconds(30);
}

public sealed record MelodyBridgeAutoDetectResult(
    string Url,
    string? Version,
    bool AutoDetected);

public sealed class MelodyBridgeAutoDetectService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly AppConfigStore _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MelodyBridgeAutoDetectOptions _options;
    private readonly ActivityService? _activity;
    private readonly ILogger<MelodyBridgeAutoDetectService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _lastMissUtc = DateTimeOffset.MinValue;

    public MelodyBridgeAutoDetectService(
        AppConfigStore config,
        IHttpClientFactory httpClientFactory,
        MelodyBridgeAutoDetectOptions options,
        ILogger<MelodyBridgeAutoDetectService> logger,
        ActivityService? activity = null)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
        _activity = activity;
    }

    public IReadOnlyList<string> GetCandidateUrls()
    {
        if (_options.CandidateUrls is { Count: > 0 })
        {
            return Deduplicate(_options.CandidateUrls);
        }

        var raw = new List<string?>
        {
            Environment.GetEnvironmentVariable("DOWNLOADER_URL"),
            Environment.GetEnvironmentVariable("MELODYBRIDGE_URL"),
            "http://melodybridge:3333",
            "http://melodybridge:80",
            "http://host.docker.internal:3333",
            "http://127.0.0.1:3333",
            "http://localhost:3333",
        };
        return Deduplicate(raw);
    }

    public async Task<MelodyBridgeAutoDetectResult?> TryAutoDetectAsync(
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled && !force)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var settings = _config.GetSettings();
            var provider = (settings.DownloaderProvider ?? "none").Trim().ToLowerInvariant();

            if (!force)
            {
                if (provider is "webhook" or "generic")
                {
                    return null;
                }
                if (settings.DownloaderUserDisabled)
                {
                    return null;
                }
                if (provider == "melodybridge" && !string.IsNullOrWhiteSpace(settings.DownloaderUrl))
                {
                    if (!settings.DownloaderAutoDetected)
                    {
                        return null;
                    }
                    var currentHealth = await ProbeAsync(settings.DownloaderUrl, cancellationToken);
                    if (currentHealth is not null)
                    {
                        return new MelodyBridgeAutoDetectResult(
                            currentHealth.Url, currentHealth.Version, AutoDetected: true);
                    }
                }
                if (_lastMissUtc != DateTimeOffset.MinValue
                    && DateTimeOffset.UtcNow - _lastMissUtc < _options.NegativeCacheTtl)
                {
                    return null;
                }
            }

            var candidates = GetCandidateUrls();
            if (candidates.Count == 0)
            {
                _lastMissUtc = DateTimeOffset.UtcNow;
                return null;
            }

            var probeTasks = candidates.Select(url => ProbeAsync(url, cancellationToken)).ToArray();
            var results = await Task.WhenAll(probeTasks);

            MelodyBridgeAutoDetectResult? best = null;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (results[i] is { } found)
                {
                    best = found;
                    break;
                }
            }

            if (best is null)
            {
                _lastMissUtc = DateTimeOffset.UtcNow;
                return null;
            }

            _lastMissUtc = DateTimeOffset.MinValue;
            var changed = !string.Equals(provider, "melodybridge", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(settings.DownloaderUrl?.TrimEnd('/'), best.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                || !settings.DownloaderAutoDetected
                || settings.DownloaderUserDisabled;

            if (changed)
            {
                settings.DownloaderProvider = "melodybridge";
                settings.DownloaderUrl = best.Url;
                settings.DownloaderAutoDetected = true;
                settings.DownloaderUserDisabled = false;
                _config.SaveSettings(settings);
                _logger.LogInformation(
                    "Auto-detected MelodyBridge at {Url} (version {Version})",
                    best.Url,
                    best.Version ?? "unknown");
                _activity?.Record(new ActivityEventInput
                {
                    Category = "downloads",
                    Source = "melodybridge",
                    ClientName = "MelodyBrain",
                    Status = "ok",
                    Summary = $"MelodyBridge auto-detected at {best.Url}",
                    Decision = "Connected automatically as companion downloader",
                    Reason = string.IsNullOrWhiteSpace(best.Version)
                        ? "Responded healthy on /api/v1/health."
                        : $"Responded healthy on /api/v1/health (v{best.Version}).",
                });
            }

            return best;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<MelodyBridgeAutoDetectResult?> ProbeAsync(
        string candidateUrl,
        CancellationToken cancellationToken)
    {
        if (!UrlValidation.TryNormalizeHttpUrl(candidateUrl, out var baseUrl, out _))
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_options.ProbeTimeout);
        try
        {
            var client = _httpClientFactory.CreateClient("Downloader");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/health");
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await client.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            var health = await resp.Content.ReadFromJsonAsync<MelodyBridgeHealth>(JsonOptions, cts.Token);
            if (health is null || !string.Equals(health.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return new MelodyBridgeAutoDetectResult(baseUrl, health.Version, AutoDetected: true);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> Deduplicate(IEnumerable<string?> values)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }
            if (!UrlValidation.TryNormalizeHttpUrl(value.Trim(), out var normalized, out _))
            {
                continue;
            }
            if (seen.Add(normalized))
            {
                list.Add(normalized);
            }
        }
        return list;
    }
}

public sealed class MelodyBridgeStartupProbe : BackgroundService
{
    private readonly MelodyBridgeAutoDetectService _autoDetect;
    private readonly ILogger<MelodyBridgeStartupProbe> _logger;

    public MelodyBridgeStartupProbe(
        MelodyBridgeAutoDetectService autoDetect,
        ILogger<MelodyBridgeStartupProbe> logger)
    {
        _autoDetect = autoDetect;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400), stoppingToken);
            await _autoDetect.TryAutoDetectAsync(force: false, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Startup MelodyBridge auto-detect probe failed");
        }
    }
}
