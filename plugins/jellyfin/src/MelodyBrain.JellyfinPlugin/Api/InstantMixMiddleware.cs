using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Extensions.Json;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MelodyBrain.JellyfinPlugin.Api;

public sealed class InstantMixMiddleware
{
    private static readonly Regex InstantMixRouteRegex = new(
        @"^(?:/emby)?(?:/Users/(?<userId>[^/]+))?/(?:Items|Songs|Audio|Artists|Albums|Playlists)/(?<itemId>[^/]+)/InstantMix/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly RequestDelegate _next;
    private readonly ILogger<InstantMixMiddleware> _logger;

    public InstantMixMiddleware(RequestDelegate next, ILogger<InstantMixMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        IMelodyBrainClient client,
        IInstantMixResolver resolver,
        Func<PluginConfiguration> getConfig)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var match = InstantMixRouteRegex.Match(path);
        if (!match.Success || !Guid.TryParse(match.Groups["itemId"].Value, out var itemId) || itemId == Guid.Empty)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }
        var routeUserId = match.Groups["userId"].Value;

        var cfg = getConfig();
        if (!cfg.EnableInstantMix)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var principal = context.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            var authService = context.RequestServices?.GetService<IAuthenticationService>();
            if (authService is not null)
            {
                var authResult = await authService.AuthenticateAsync(context, scheme: null).ConfigureAwait(false);
                if (!authResult.Succeeded)
                {
                    try
                    {
                        authResult = await authService.AuthenticateAsync(context, "CustomAuthentication").ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                        // Scheme not registered in host; allow native Jellyfin middleware fallback.
                    }
                }
                if (authResult.Succeeded && authResult.Principal is not null)
                {
                    principal = authResult.Principal;
                    context.User = principal;
                }
            }
        }

        if (principal?.Identity?.IsAuthenticated != true)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        try
        {
            var userId = ResolveUserId(context, principal, routeUserId);
            var seeds = resolver.ResolveMixSeeds(itemId, userId);
            if (seeds.Count == 0)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            var limit = ParseLimit(context.Request.Query["limit"].FirstOrDefault());
            var response = await client.RecommendSimilarAsync(new HubSimilarRequest
            {
                ServerId = cfg.NormalizedServerId(),
                UserId = userId != Guid.Empty ? userId.ToString("N") : null,
                Seeds = seeds.ToList(),
                LibraryOnly = true,
                IncludeMissing = false,
                Limit = limit,
                PrefetchMissingCount = cfg.AutoPrefetchMissing ? 3 : 0,
                RequestSource = "jellyfin_instant_mix",
                ClientName = ResolveClientName(context),
            }, context.RequestAborted).ConfigureAwait(false);

            var ids = (response?.Items ?? new List<HubRecommendItem>())
                .Select(i => Guid.TryParse(i.ServerItemId, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty && g != itemId)
                .Take(limit)
                .ToList();

            if (ids.Count == 0)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            var payload = resolver.BuildInstantMixResult(ids, userId);
            if (payload is null)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(
                    context.Response.Body,
                    payload,
                    JsonDefaults.Options,
                    cancellationToken: context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MelodyBrain InstantMix fell back to native Jellyfin for {ItemId}.", itemId);
            if (!context.Response.HasStarted)
            {
                await _next(context).ConfigureAwait(false);
            }
        }
    }

    private static int ParseLimit(string? raw)
    {
        if (int.TryParse(raw, out var parsed) && parsed > 0)
        {
            return Math.Clamp(parsed, 1, 100);
        }
        return 50;
    }

    private static string? ResolveClientName(HttpContext context)
    {
        var embyClient = context.Request.Headers["X-Emby-Client"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(embyClient)) return embyClient.Trim();
        var auth = context.Request.Headers["X-Emby-Authorization"].FirstOrDefault()
                   ?? context.Request.Headers["Authorization"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth))
        {
            var idx = auth.IndexOf("Client=\"", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var start = idx + 8;
                var end = auth.IndexOf('"', start);
                if (end > start) return auth[start..end].Trim();
            }
        }
        var ua = context.Request.Headers["User-Agent"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(ua) ? null : ua.Split(' ')[0].Trim();
    }

    private static Guid ResolveUserId(HttpContext context, ClaimsPrincipal principal, string? routeUserId = null)
    {
        var queryUser = context.Request.Query["userId"].FirstOrDefault();
        if (Guid.TryParse(queryUser, out var qid) && qid != Guid.Empty)
        {
            return qid;
        }
        if (Guid.TryParse(routeUserId, out var rid) && rid != Guid.Empty)
        {
            return rid;
        }
        var rawClaim = principal.FindFirst("Jellyfin-UserId")?.Value
                       ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(rawClaim, out var cid) ? cid : Guid.Empty;
    }
}
