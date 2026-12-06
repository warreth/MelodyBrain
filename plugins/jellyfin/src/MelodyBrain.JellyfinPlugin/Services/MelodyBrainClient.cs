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
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly ILogger<MelodyBrainClient> _logger;

    public MelodyBrainClient(
        HttpClient http,
        Func<PluginConfiguration> getConfig,
        ILogger<MelodyBrainClient> logger)
    {
        _http = http;
        if (_http.Timeout > TimeSpan.FromSeconds(5) || _http.Timeout == Timeout.InfiniteTimeSpan)
        {
            _http.Timeout = TimeSpan.FromSeconds(4);
        }
        _getConfig = getConfig;
        _logger = logger;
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
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RegisterServerAsync(HubServerRegisterRequest request, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/servers/register",
            request,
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
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SyncPlaylistsAsync(HubPlaylistsSyncRequest request, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/playlists/sync",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SyncFavoritesAsync(HubFavoritesSyncRequest request, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/favorites/sync",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SendEventAsync(HubEventInput input, CancellationToken cancellationToken)
    {
        return await SendNoBodyResultAsync(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/events",
            input,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubSimilarResponse?> RecommendSimilarAsync(HubSimilarRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubSimilarResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/recommend/similar",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubMixResponse?> RecommendMixAsync(HubMixRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubMixResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/recommend/mix",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubPlaylistActionResponse?> ExtendPlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubPlaylistActionResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/playlists/extend",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubPlaylistActionResponse?> SmartShufflePlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken)
    {
        return await SendAsync<HubPlaylistActionResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            "/api/v1/playlists/smart-shuffle",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<HubUndoResponse?> UndoPlaylistActionAsync(string snapshotId, CancellationToken cancellationToken)
    {
        return await SendAsync<HubUndoResponse>(
            HttpMethod.Post,
            ResolveBaseUrl(),
            $"/api/v1/playlists/actions/{Uri.EscapeDataString(snapshotId)}/undo",
            new { },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HubPendingAction>> GetPendingActionsAsync(string serverId, CancellationToken cancellationToken)
    {
        var items = await SendAsync<List<HubPendingAction>>(
            HttpMethod.Get,
            ResolveBaseUrl(),
            $"/api/v1/plugins/{Uri.EscapeDataString(serverId)}/pending-actions",
            body: null,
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
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string baseUrl,
        string route,
        object? body,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_http.Timeout);
        try
        {
            using var msg = new HttpRequestMessage(method, baseUrl + route);
            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                msg.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            using var resp = await _http.SendAsync(msg, cts.Token).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_http.Timeout);
        try
        {
            using var msg = new HttpRequestMessage(method, baseUrl + route);
            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                msg.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            using var resp = await _http.SendAsync(msg, cts.Token).ConfigureAwait(false);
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
