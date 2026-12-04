using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MelodyFlow.Api.Configuration;
using MelodyFlow.Api.Connectors;

namespace MelodyFlow.Api.Connectors.Downloaders;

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

    [JsonPropertyName("format")]
    public string Format { get; set; } = "opus";

    [JsonPropertyName("target")]
    public string Target { get; set; } = "discovery";
}

public sealed class DownloadJobResponse
{
    [JsonPropertyName("job_id")]
    public string? JobId { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    public string GetJobId() => JobId ?? Id
        ?? throw new InvalidDataException("Downloader response did not include a job id.");
}

public sealed class DownloadStatusResult
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = "unknown";

    [JsonPropertyName("path")]
    public string? Path { get; set; }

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
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    protected readonly HttpClient Http;
    protected readonly string BaseUrl;
    protected readonly string? ApiKey;

    protected HttpDownloaderBase(HttpClient http, string baseUrl, string? apiKey)
    {
        Http = http;
        BaseUrl = baseUrl.TrimEnd('/');
        ApiKey = apiKey;
    }

    public abstract string Provider { get; }

    public async Task<DownloadJobResponse> RequestAsync(
        DownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendWithRetryAsync(() =>
        {
            var message = CreateRequest(HttpMethod.Post, "/api/v1/tracks/request");
            message.Content = JsonContent.Create(request, options: JsonOptions);
            return message;
        }, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<DownloadJobResponse>(JsonOptions, cancellationToken);
        return result ?? throw new InvalidDataException("Downloader returned an empty job response.");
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
        await EnsureSuccessAsync(response, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<DownloadStatusResult>(JsonOptions, cancellationToken);
        return result ?? new DownloadStatusResult { Status = "unknown" };
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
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

    private async Task<HttpResponseMessage> SendWithRetryAsync(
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
        var request = new HttpRequestMessage(method, BaseUrl + path);
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", ApiKey);
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {ApiKey}");
        }
        return request;
    }

    private static Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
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
}

public sealed class MelodyBridgeDownloader : HttpDownloaderBase
{
    public MelodyBridgeDownloader(HttpClient http, string? baseUrl, string? apiKey)
        : base(
            http,
            string.IsNullOrWhiteSpace(baseUrl)
                ? Environment.GetEnvironmentVariable("DOWNLOADER_URL") ?? "http://melodybridge:8080"
                : baseUrl,
            apiKey)
    {
    }

    public override string Provider => "melodybridge";
}

public sealed class GenericWebhookDownloader : HttpDownloaderBase
{
    public GenericWebhookDownloader(HttpClient http, string baseUrl, string? apiKey)
        : base(http, baseUrl, apiKey)
    {
    }

    public override string Provider => "webhook";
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
        if (provider is "none" or "")
        {
            return null;
        }

        var configuredUrl = settings.DownloaderUrl;
        if (provider == "melodybridge" && string.IsNullOrWhiteSpace(configuredUrl))
        {
            configuredUrl = Environment.GetEnvironmentVariable("DOWNLOADER_URL")
                            ?? "http://melodybridge:8080";
        }

        if (!UrlValidation.TryNormalizeHttpUrl(configuredUrl, out var baseUrl, out var error))
        {
            throw new InvalidOperationException($"Downloader {error}");
        }

        var client = _httpClientFactory.CreateClient("Downloader");
        return provider switch
        {
            "melodybridge" => new MelodyBridgeDownloader(client, baseUrl, settings.DownloaderApiKey),
            "webhook" or "generic" => new GenericWebhookDownloader(
                client, baseUrl, settings.DownloaderApiKey),
            _ => null,
        };
    }
}
