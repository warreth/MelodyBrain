using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Extensions.Json;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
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

    private static readonly Regex SimilarAlbumsRouteRegex = new(
        @"^(?:/emby)?(?:/Users/(?<userId>[^/]+))?/Albums/(?<itemId>[^/]+)/Similar/?$",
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
        Func<PluginConfiguration> getConfig,
        LiveQueueOrchestrator? queueOrchestrator = null)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var mixMatch = InstantMixRouteRegex.Match(path);
        var isSimilarAlbums = false;
        var match = mixMatch;
        if (!match.Success)
        {
            match = SimilarAlbumsRouteRegex.Match(path);
            isSimilarAlbums = match.Success;
        }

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

            var clientName = ResolveClientName(context);
            var deviceId = ResolveDeviceId(context);
            var dtoRequest = ParseDtoRequest(context.Request.Query);
            var limit = ParseLimit(context.Request.Query["limit"].FirstOrDefault());

            if (isSimilarAlbums)
            {
                var albumRes = await client.RecommendSimilarAsync(new HubSimilarRequest
                {
                    ServerId = cfg.NormalizedServerId(),
                    UserId = userId != Guid.Empty ? userId.ToString("N") : null,
                    Seeds = seeds.ToList(),
                    LibraryOnly = true,
                    IncludeMissing = false,
                    Limit = Math.Min(100, Math.Max(limit * 4, 40)),
                    PrefetchMissingCount = 3,
                    RequestSource = "jellyfin_similar_albums",
                    ClientName = clientName,
                }, context.RequestAborted).ConfigureAwait(false);

                var albumTrackIds = (albumRes?.Items ?? new List<HubRecommendItem>())
                    .Select(i => Guid.TryParse(i.ServerItemId, out var g) ? g : Guid.Empty)
                    .Where(g => g != Guid.Empty)
                    .ToList();
                var excludeArtists = ParseGuidList(context.Request.Query["excludeArtistIds"]);
                var albumPayload = resolver.BuildSimilarAlbumsResult(
                    itemId,
                    albumTrackIds,
                    userId,
                    limit,
                    excludeArtists,
                    dtoRequest);
                if (albumPayload is null)
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/json; charset=utf-8";
                await JsonSerializer.SerializeAsync(
                        context.Response.Body,
                        albumPayload,
                        JsonDefaults.Options,
                        cancellationToken: context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }

            var isFinamp = !string.IsNullOrWhiteSpace(clientName)
                           && clientName.Contains("finamp", StringComparison.OrdinalIgnoreCase);
            var isChainedContinuous = queueOrchestrator?.IsChainedInstantMixSeed(userId, deviceId, clientName, itemId) ?? false;
            var isBurst = !isChainedContinuous
                          && (queueOrchestrator?.RecordInstantMixRequestAndCheckBurst(userId, deviceId, clientName) ?? false);
            var requestSource = isBurst
                ? "finamp_mix_refresh"
                : isChainedContinuous
                    ? "finamp_radio_continuous"
                    : isFinamp
                        ? "finamp_radio_similar"
                        : "jellyfin_instant_mix";
            var excludedSet = new HashSet<Guid> { itemId };
            if (!isBurst)
            {
                queueOrchestrator?.RecordExternalQueueClientActivity(userId, deviceId, clientName, requestSource);
                if (queueOrchestrator is not null)
                {
                    foreach (var excludedId in queueOrchestrator.GetExcludedItemIdsForClient(userId, deviceId, clientName))
                    {
                        excludedSet.Add(excludedId);
                    }
                }
            }

            // Avoid redundant +5 padding when a client (like Finamp) already over-requests >= 20 tracks.
            var hubLimit = Math.Min(100, limit < 20 ? limit + 5 : limit);
            var response = await client.RecommendSimilarAsync(new HubSimilarRequest
            {
                ServerId = cfg.NormalizedServerId(),
                UserId = userId != Guid.Empty ? userId.ToString("N") : null,
                Seeds = seeds.ToList(),
                LibraryOnly = true,
                IncludeMissing = false,
                Limit = hubLimit,
                PrefetchMissingCount = isBurst ? 0 : 2,
                RequestSource = requestSource,
                ClientName = clientName,
                ExcludeServerItemIds = excludedSet.Take(500).Select(g => g.ToString("N")).ToList(),
                ExcludeRecentPlayed = !isBurst,
            }, context.RequestAborted).ConfigureAwait(false);

            var recIds = (response?.Items ?? new List<HubRecommendItem>())
                .Select(i => Guid.TryParse(i.ServerItemId, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty && g != itemId)
                .Distinct()
                .ToList();

            if (recIds.Count == 0)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            var ids = new List<Guid>(limit);
            var isAudioSeed = resolver.IsAudioTrack(itemId, userId);
            if (isAudioSeed)
            {
                // Finamp and Jellyfin Web expect the seed track at index 0 for song InstantMixes.
                ids.Add(itemId);
            }
            var recToInclude = new List<Guid>(Math.Max(0, limit - ids.Count));
            foreach (var recId in recIds)
            {
                if (ids.Count >= limit)
                {
                    break;
                }
                ids.Add(recId);
                recToInclude.Add(recId);
            }

            var payload = resolver.BuildInstantMixResult(ids, userId, dtoRequest);
            if (payload is null)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (!isBurst)
            {
                queueOrchestrator?.RecordExternalRecommendations(userId, deviceId, clientName, recToInclude);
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
            _logger.LogDebug(ex, "MelodyBrain InstantMix/Similar fell back to native Jellyfin for {ItemId}.", itemId);
            if (!context.Response.HasStarted)
            {
                await _next(context).ConfigureAwait(false);
            }
        }
    }

    private static InstantMixDtoRequest ParseDtoRequest(IQueryCollection query)
    {
        var enableImages = !bool.TryParse(query["enableImages"].FirstOrDefault(), out var imgFlag) || imgFlag;
        var enableUserData = !bool.TryParse(query["enableUserData"].FirstOrDefault(), out var udFlag) || udFlag;
        int? imageTypeLimit = int.TryParse(query["imageTypeLimit"].FirstOrDefault(), out var imgLimit) && imgLimit > 0
            ? imgLimit
            : null;
        var fields = ParseEnumList<ItemFields>(query["fields"]);
        var imageTypes = ParseEnumList<ImageType>(query["enableImageTypes"]);
        return new InstantMixDtoRequest(fields, enableImages, imageTypeLimit, imageTypes, enableUserData);
    }

    private static T[]? ParseEnumList<T>(Microsoft.Extensions.Primitives.StringValues values) where T : struct, Enum
    {
        if (values.Count == 0)
        {
            return null;
        }
        var parsed = new List<T>();
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Enum.TryParse<T>(part, ignoreCase: true, out var val))
                {
                    parsed.Add(val);
                }
            }
        }
        return parsed.Count > 0 ? parsed.Distinct().ToArray() : null;
    }

    private static List<Guid>? ParseGuidList(Microsoft.Extensions.Primitives.StringValues values)
    {
        if (values.Count == 0)
        {
            return null;
        }
        var list = new List<Guid>();
        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Guid.TryParse(part, out var g) && g != Guid.Empty)
                {
                    list.Add(g);
                }
            }
        }
        return list.Count > 0 ? list : null;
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

    private static string? ResolveDeviceId(HttpContext context)
    {
        var embyDevice = context.Request.Headers["X-Emby-Device-Id"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(embyDevice)) return embyDevice.Trim();
        var auth = context.Request.Headers["X-Emby-Authorization"].FirstOrDefault()
                   ?? context.Request.Headers["Authorization"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth))
        {
            var idx = auth.IndexOf("DeviceId=\"", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var start = idx + 10;
                var end = auth.IndexOf('"', start);
                if (end > start) return auth[start..end].Trim();
            }
        }
        return null;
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
