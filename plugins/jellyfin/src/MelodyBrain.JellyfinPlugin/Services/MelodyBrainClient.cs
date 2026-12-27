using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MelodyBrain.JellyfinPlugin.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Services;

/// <summary>
/// Defensive HTTP client for MelodyBrain's unauthenticated /api/v1/* Hub API.
/// Uses bounded timeouts and fails open so playback in Jellyfin is never interrupted.
/// </summary>
public sealed class MelodyBrainClient : IMelodyBrainClient
{
    public const string FastClientName = "MelodyBrainFast";
    public const string SyncClientName = "MelodyBrainSync";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IHttpClientFactory? _httpFactory;
    private readonly HttpClient? _directHttp;
    private readonly TimeSpan _fastTimeout;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<MelodyBrainClient> _logger;

    public MelodyBrainClient(
        IHttpClientFactory httpFactory,
        Func<PluginConfiguration> getConfig,
        ILogger<MelodyBrainClient> logger)
    {
        _httpFactory = httpFactory;
        _fastTimeout = TimeSpan.FromSeconds(4);
        _getConfig = getConfig;
        _logger = logger;
    }

    public MelodyBrainClient(
        HttpClient http,
        Func<PluginConfiguration> getConfig,
        ILogger<MelodyBrainClient> logger)
    {
        _directHttp = http;
        if (_directHttp.Timeout > TimeSpan.FromSeconds(5) || _directHttp.Timeout == Timeout.InfiniteTimeSpan)
        {
            _directHttp.Timeout = TimeSpan.FromSeconds(4);
        }
        _fastTimeout = _directHttp.Timeout;
        _getConfig = getConfig;
        _logger = logger;
    }

    private (HttpClient Client, TimeSpan Timeout) ResolveClient(bool isSync)
    {
        if (_httpFactory is not null)
        {
            var client = _httpFactory.CreateClient(isSync ? SyncClientName : FastClientName);
            var fallback = isSync ? TimeSpan.FromSeconds(120) : TimeSpan.FromSeconds(4);
            var timeout = client.Timeout == Timeout.InfiniteTimeSpan ? fallback : client.Timeout;
            return (client, timeout);
        }
        return (_directHttp!, _fastTimeout);
    }

    private string ResolveBaseUrl(string? overrideBaseUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideBaseUrl))
        {
            return overrideBaseUrl.Trim().TrimEnd('/');
        }
        return _getConfig().NormalizedHubUrl();
    }

    public async Task<HubHealthResponse?> CheckHealthAsync(string? overrideBaseUrl, CancellationToken cancellationToken)
    {
        return await SendAsync<HubHealthResponse>(
            HttpMethod.Get,
            ResolveBaseUrl(overrideBaseUrl),
            "/api/v1/health",
            body: null,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RegisterServerAsync(HubServerRegisterRequest request, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/servers/register",
            request,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SendHeartbeatAsync(HubServerRegisterRequest request, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/servers/heartbeat",
            request,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubPluginConfig?> GetPluginConfigAsync(string serverId, CancellationToken cancellationToken)
    {
        return await SendAsync<HubPluginConfig>(
            HttpMethod.Get,
            ResolveBaseUrl(),
            $"/api/v1/plugins/{Uri.EscapeDataString(serverId)}/config",
            body: null,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubLibrarySyncResponse?> SyncLibraryAsync(HubLibrarySyncRequest request, CancellationToken cancellationToken)
    {
        var route = request.ReplaceAll ? "/api/v1/library/sync" : "/api/v1/library/items";
        return await SendAsync<HubLibrarySyncResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            route,
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteLibraryItemsAsync(HubLibraryDeleteRequest request, CancellationToken cancellationToken)
    {
        if (request.ServerItemIds.Count == 0)
        {
            return true;
        }
        return await SendNoBodyResultAsync(
            HttpMethod.Delete,
            ResolveBaseUrl(),
            "/api/v1/library/items",
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SyncPlaylistsAsync(HubPlaylistsSyncRequest request, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/playlists/sync",
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SyncFavoritesAsync(HubFavoritesSyncRequest request, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/favorites/sync",
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SendEventAsync(HubEventInput input, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/events",
            input,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubSimilarResponse?> RecommendSimilarAsync(HubSimilarRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubSimilarResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/recommend/similar",
            request,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubPathResponse?> RecommendPathAsync(HubPathRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubPathResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/recommend/path",
            request,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubMixResponse?> RecommendMixAsync(HubMixRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubMixResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/recommend/mix",
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubPlaylistActionResponse?> ExtendPlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubPlaylistActionResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/playlists/extend",
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubPlaylistActionResponse?> SmartShufflePlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubPlaylistActionResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/playlists/smart-shuffle",
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubUndoResponse?> UndoPlaylistActionAsync(string snapshotId, CancellationToken cancellationToken)
    {
        return await SendAsync<HubUndoResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            $"/api/v1/playlists/actions/{Uri.EscapeDataString(snapshotId)}/undo",
            new { },
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HubPendingAction>> GetPendingActionsAsync(string serverId, CancellationToken cancellationToken)
    {
        var items = await SendAsync<List<HubPendingAction>>(
            HttpMethod.Get,
            ResolveBaseUrl(),
            $"/api/v1/plugins/{Uri.EscapeDataString(serverId)}/pending-actions",
            body: null,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
        return items ?? (IReadOnlyList<HubPendingAction>)Array.Empty<HubPendingAction>();
    }

    public async Task<bool> CompleteActionAsync(
        string serverId,
        string actionId,
        HubActionCompleteRequest request,
        CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            $"/api/v1/plugins/{Uri.EscapeDataString(serverId)}/actions/{Uri.EscapeDataString(actionId)}/complete",
            request,
            isSync: true,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ReportClientActivityAsync(
        HubClientActivityRequest request,
        CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/activity/client-event",
            request,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubNowPlayingResponse?> SendNowPlayingAsync(
        HubNowPlayingRequest request,
        CancellationToken cancellationToken)
    {
        return await SendAsync<HubNowPlayingResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/events/now-playing",
            request,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SendNowPlayingArtworkAsync(
        HubNowPlayingArtworkRequest request,
        CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/events/now-playing/artwork",
            request,
            isSync: false,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string baseUrl,
        string route,
        object? body,
        bool isSync,
        CancellationToken cancellationToken)
    {
        var (client, timeout) = ResolveClient(isSync);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            using var msg = new HttpRequestMessage(method, baseUrl + route);
            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                msg.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            using var resp = await client.SendAsync(msg, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("MelodyBrain {Method} {Route} returned {StatusCode}", method.Method, route, (int)resp.StatusCode);
                return default;
            }
            return await resp.Content.ReadFromJsonAsync<T>(JsonOptions, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("MelodyBrain {Method} {Route} timed out", method.Method, route);
            return default;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "MelodyBrain {Method} {Route} failed (non-fatal)", method.Method, route);
            return default;
        }
    }

    private async Task<bool> SendNoBodyResultAsync(
        HttpMethod method,
        string baseUrl,
        string route,
        object? body,
        bool isSync,
        CancellationToken cancellationToken)
    {
        var (client, timeout) = ResolveClient(isSync);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            using var msg = new HttpRequestMessage(method, baseUrl + route);
            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                msg.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            using var resp = await client.SendAsync(msg, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("MelodyBrain {Method} {Route} returned {StatusCode}", method.Method, route, (int)resp.StatusCode);
                return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("MelodyBrain {Method} {Route} timed out", method.Method, route);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "MelodyBrain {Method} {Route} failed (non-fatal)", method.Method, route);
            return false;
        }
    }
}
