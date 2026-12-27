using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;

namespace MelodyBrain.Api.Connectors.Downloaders;

public sealed class DownloadRequest
{
    [JsonPropertyName("isrc")]
    public string? Isrc { get; set; }

    [JsonPropertyName("recording_mbid")]
    public string? RecordingMbid { get; set; }

    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("duration_seconds")]
    public int? DurationSeconds { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; }

    [JsonPropertyName("target")]
    public string? Target { get; set; }

    [JsonPropertyName("target_playlist")]
    public string? TargetPlaylist { get; set; }

    [JsonPropertyName("priority")]
    public string? Priority { get; set; }
}

public sealed class DownloadJobResponse
{
    [JsonPropertyName("job_id")]
    public string? JobId { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("already_exists")]
    public bool AlreadyExists { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("melody_id")]
    public string? MelodyId { get; set; }

    public string GetJobId() => JobId ?? Id
        ?? throw new InvalidDataException("Downloader response did not include a job id.");
}

public sealed class DownloadStatusResult
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = "unknown";

    [JsonPropertyName("already_exists")]
    public bool AlreadyExists { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("melody_id")]
    public string? MelodyId { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public interface IDownloader
{
    string Provider { get; }
    Task<DownloadJobResponse> RequestAsync(DownloadRequest request, CancellationToken cancellationToken = default);
    Task<DownloadStatusResult> GetStatusAsync(string jobId, CancellationToken cancellationToken = default);
    Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default);
}

public abstract class HttpDownloaderBase : IDownloader
{
    protected static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    protected readonly HttpClient Http;
    protected readonly string BaseUrl;

    protected HttpDownloaderBase(HttpClient http, string baseUrl)
    {
        Http = http;
        BaseUrl = baseUrl.TrimEnd('/');
    }

    public abstract string Provider { get; }

    public virtual async Task<DownloadJobResponse> RequestAsync(
        DownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendWithRetryAsync(() =>
        {
            var message = CreateRequest(HttpMethod.Post, "/api/v1/tracks/request");
            message.Content = JsonContent.Create(request, options: JsonOptions);
            return message;
        }, cancellationToken);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync<DownloadJobResponse>(response, cancellationToken)
               ?? throw new InvalidDataException("Downloader returned an empty job response.");
    }

    public async Task<DownloadStatusResult> GetStatusAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendWithRetryAsync(
            () => CreateRequest(
                HttpMethod.Get,
                $"/api/v1/tracks/status/{Uri.EscapeDataString(jobId)}"),
            cancellationToken);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync<DownloadStatusResult>(response, cancellationToken)
               ?? new DownloadStatusResult { Status = "unknown" };
    }

    public virtual async Task<ConnectionTestResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await SendWithRetryAsync(
                () => CreateRequest(HttpMethod.Get, "/"), timeout.Token);
            return new ConnectionTestResult(
                (int)response.StatusCode < 500,
                Provider,
                (int)response.StatusCode < 500
                    ? "Downloader endpoint is reachable."
                    : $"Downloader returned {(int)response.StatusCode}.");
        }
        catch (HttpRequestException exception)
        {
            return new ConnectionTestResult(false, Provider, exception.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, Provider, "Downloader did not respond within 10 seconds.");
        }
    }

    protected async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            using var message = requestFactory();
            try
            {
                var response = await Http.SendAsync(message, cancellationToken);
                if (attempt < maxAttempts && IsTransient(response.StatusCode))
                {
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
                    continue;
                }
                return response;
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                                                     && attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)status >= 500;

    protected HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        return new HttpRequestMessage(method, BaseUrl + path);
    }

    protected static Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return Task.CompletedTask;
        }
        throw new HttpRequestException(
            $"Downloader returned {(int)response.StatusCode}.",
            null,
            response.StatusCode);
    }

    protected static async Task<T?> ReadJsonAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken) =>
        await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);

    protected async Task<T?> GetJsonAsync<T>(
        string path,
        CancellationToken cancellationToken)
    {
        using var response = await SendWithRetryAsync(
            () => CreateRequest(HttpMethod.Get, path), cancellationToken);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync<T>(response, cancellationToken);
    }

    protected async Task<TResponse?> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest body,
        CancellationToken cancellationToken)
    {
        using var response = await SendWithRetryAsync(() =>
        {
            var message = CreateRequest(method, path);
            message.Content = JsonContent.Create(body, options: JsonOptions);
            return message;
        }, cancellationToken);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync<TResponse>(response, cancellationToken);
    }
}

public sealed class MelodyBridgeDownloader : HttpDownloaderBase
{
    public MelodyBridgeDownloader(HttpClient http, string? baseUrl)
        : base(
            http,
            string.IsNullOrWhiteSpace(baseUrl)
                ? Environment.GetEnvironmentVariable("DOWNLOADER_URL") ?? "http://melodybridge:3333"
                : baseUrl)
    {
    }

    public override string Provider => "melodybridge";

    public override async Task<DownloadJobResponse> RequestAsync(
        DownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        var body = new MelodyBridgeTrackRequest
        {
            Isrc = request.Isrc,
            RecordingMbid = request.RecordingMbid,
            Artist = request.Artist,
            Title = request.Title,
            DurationSeconds = request.DurationSeconds,
            Format = NormalizeFormat(request.Format),
            TargetPlaylist = string.IsNullOrWhiteSpace(request.TargetPlaylist)
                ? "downloads"
                : request.TargetPlaylist.Trim(),
            Priority = string.IsNullOrWhiteSpace(request.Priority)
                ? "normal"
                : request.Priority.Trim().ToLowerInvariant(),
        };
        return await SendJsonAsync<MelodyBridgeTrackRequest, DownloadJobResponse>(
                   HttpMethod.Post,
                   "/api/v1/tracks/request",
                   body,
                   cancellationToken)
               ?? throw new InvalidDataException("MelodyBridge returned an empty job response.");
    }

    public async Task<bool> TriggerJellyfinSyncAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendWithRetryAsync(
                () => CreateRequest(HttpMethod.Post, "/api/v1/maintenance/jellyfin-sync"),
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return true;
            }
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    return true;
                }
                if (doc.RootElement.TryGetProperty("scan_triggered", out var scanProp))
                {
                    return scanProp.ValueKind == System.Text.Json.JsonValueKind.True;
                }
                if (doc.RootElement.TryGetProperty("status", out var statusProp))
                {
                    return string.Equals(statusProp.GetString(), "completed", StringComparison.OrdinalIgnoreCase);
                }
                return true;
            }
            catch (System.Text.Json.JsonException)
            {
                return true;
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public override async Task<ConnectionTestResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var health = await GetHealthAsync(timeout.Token);
            var healthy = string.Equals(health?.Status, "ok", StringComparison.OrdinalIgnoreCase);
            var liked = string.IsNullOrWhiteSpace(health?.LikedPlaylistId)
                ? string.Empty
                : " (Downloads & Liked Songs ready).";
            return new ConnectionTestResult(
                healthy,
                Provider,
                healthy ? $"MelodyBridge connected{liked}" : "MelodyBridge health check failed.",
                health?.Version);
        }
        catch (HttpRequestException exception)
        {
            return new ConnectionTestResult(false, Provider, exception.Message);
        }
        catch (JsonException)
        {
            return new ConnectionTestResult(false, Provider, "MelodyBridge returned an invalid health response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectionTestResult(false, Provider, "MelodyBridge did not respond within 10 seconds.");
        }
    }

    public Task<MelodyBridgeHealth?> GetHealthAsync(
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<MelodyBridgeHealth>("/api/v1/health", cancellationToken);

    public async Task<IReadOnlyList<MelodyBridgePlaylist>> GetPlaylistsAsync(
        CancellationToken cancellationToken = default)
    {
        return await GetJsonAsync<List<MelodyBridgePlaylist>>(
                   "/api/v1/playlists", cancellationToken)
               ?? new List<MelodyBridgePlaylist>();
    }

    public Task<MelodyBridgeDownloadsSettings?> GetDownloadsSettingsAsync(
        CancellationToken cancellationToken = default) =>
        GetJsonAsync<MelodyBridgeDownloadsSettings>(
            "/api/v1/downloads-playlist/settings", cancellationToken);

    public Task<MelodyBridgeDownloadsSettings?> UpdateDownloadsSettingsAsync(
        MelodyBridgeDownloadsUpdate update,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync<MelodyBridgeDownloadsUpdate, MelodyBridgeDownloadsSettings>(
            HttpMethod.Put,
            "/api/v1/downloads-playlist/settings",
            update,
            cancellationToken);

    public Task<MelodyBridgeDownloadsStatusResponse?> GetDownloadsStatusAsync(
        IReadOnlyList<string>? jobIds = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var query = jobIds is { Count: > 0 }
            ? $"/api/v1/downloads/status?ids={Uri.EscapeDataString(string.Join(",", jobIds))}&limit={Math.Clamp(limit, 1, 200)}"
            : $"/api/v1/downloads/status?limit={Math.Clamp(limit, 1, 200)}";
        return GetJsonAsync<MelodyBridgeDownloadsStatusResponse>(query, cancellationToken);
    }

    private static string NormalizeFormat(string? format)
    {
        var value = (format ?? "default").Trim().ToLowerInvariant();
        return value is "opus" or "flac" or "mp3" ? value : "default";
    }
}

public sealed class GenericWebhookDownloader : HttpDownloaderBase
{
    public GenericWebhookDownloader(HttpClient http, string baseUrl)
        : base(http, baseUrl)
    {
    }

    public override string Provider => "webhook";

    public override Task<DownloadJobResponse> RequestAsync(
        DownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Format)
            || string.Equals(request.Format, "default", StringComparison.OrdinalIgnoreCase))
        {
            request.Format = "opus";
        }
        return base.RequestAsync(request, cancellationToken);
    }
}

public sealed class DownloaderFactory
{
    private readonly IHttpClientFactory _httpClientFactory;

    public DownloaderFactory(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public IDownloader? Create() => Create(new AppSettings());

    public IDownloader? Create(AppSettings settings)
    {
        var provider = (settings.DownloaderProvider ?? "none").Trim().ToLowerInvariant();
        return provider switch
        {
            "melodybridge" => CreateMelodyBridge(settings),
            "webhook" or "generic" => CreateGeneric(settings),
            _ => null,
        };
    }

    public MelodyBridgeDownloader? CreateMelodyBridge(AppSettings settings)
    {
        var provider = (settings.DownloaderProvider ?? "none").Trim().ToLowerInvariant();
        if (provider != "melodybridge")
        {
            return null;
        }

        var configuredUrl = settings.DownloaderUrl;
        if (string.IsNullOrWhiteSpace(configuredUrl))
        {
            configuredUrl = Environment.GetEnvironmentVariable("DOWNLOADER_URL")
                            ?? "http://melodybridge:3333";
        }

        if (!UrlValidation.TryNormalizeHttpUrl(configuredUrl, out var baseUrl, out var error))
        {
            throw new InvalidOperationException($"Downloader {error}");
        }

        var client = _httpClientFactory.CreateClient("Downloader");
        return new MelodyBridgeDownloader(client, baseUrl);
    }

    public GenericWebhookDownloader? CreateGeneric(AppSettings settings)
    {
        var provider = (settings.DownloaderProvider ?? "none").Trim().ToLowerInvariant();
        if (provider is not ("webhook" or "generic"))
        {
            return null;
        }
        if (!UrlValidation.TryNormalizeHttpUrl(
                settings.DownloaderUrl, out var baseUrl, out var error))
        {
            throw new InvalidOperationException($"Downloader {error}");
        }

        var client = _httpClientFactory.CreateClient("Downloader");
        return new GenericWebhookDownloader(client, baseUrl);
    }
}
