using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MelodyBrain.JellyfinPlugin.Api;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.JellyfinPlugin.Tests;

public sealed class InstantMixAndCompatTests
{
    private sealed class StubInstantMixResolver : IInstantMixResolver
    {
        public Dictionary<Guid, JellyfinAudioTrack> Tracks { get; } = new();
        public Dictionary<Guid, IReadOnlyList<HubSeedInput>> ContainerSeeds { get; } = new();
        public HashSet<Guid> DeniedForUser { get; } = new();
        public Guid LastSeedsUserId { get; private set; }
        public Guid LastResultUserId { get; private set; }

        public IReadOnlyList<HubSeedInput> ResolveMixSeeds(Guid itemId, Guid userId)
        {
            LastSeedsUserId = userId;
            if (DeniedForUser.Contains(itemId)) return Array.Empty<HubSeedInput>();
            if (ContainerSeeds.TryGetValue(itemId, out var seeds)) return seeds;
            var track = GetAuthorizedTrack(itemId, userId);
            return track is null
                ? Array.Empty<HubSeedInput>()
                : [new HubSeedInput { ServerItemId = track.Id.ToString("N"), Artist = track.Artist, Title = track.Name }];
        }

        public JellyfinAudioTrack? GetAuthorizedTrack(Guid trackId, Guid userId)
        {
            if (DeniedForUser.Contains(trackId)) return null;
            return Tracks.TryGetValue(trackId, out var tr) ? tr : null;
        }

        public IReadOnlyList<JellyfinAudioTrack> ResolveTracksByIds(IEnumerable<Guid> trackIds, Guid userId)
        {
            var list = new List<JellyfinAudioTrack>();
            foreach (var id in trackIds.Distinct())
            {
                if (!DeniedForUser.Contains(id) && Tracks.TryGetValue(id, out var tr))
                {
                    list.Add(tr);
                }
            }
            return list;
        }

        public object? BuildInstantMixResult(IEnumerable<Guid> trackIds, Guid userId)
        {
            LastResultUserId = userId;
            var items = ResolveTracksByIds(trackIds, userId)
                .Select(t => new BaseItemDto
                {
                    Id = t.Id,
                    Name = t.Name,
                    Artists = [t.Artist],
                    Type = BaseItemKind.Audio,
                })
                .ToList();
            return items.Count == 0
                ? null
                : new QueryResult<BaseItemDto>(items);
        }
    }

    private sealed class StubCompatClient : IMelodyBrainClient
    {
        public bool HealthOk { get; set; } = true;
        public bool ThrowOnSimilar { get; set; }
        public HubSimilarResponse? SimilarToReturn { get; set; } = new();
        public HubPathResponse? PathToReturn { get; set; } = new();
        public List<HubSimilarRequest> SimilarCalls { get; } = new();

        public Task<HubHealthResponse?> CheckHealthAsync(string? overrideBaseUrl, CancellationToken cancellationToken)
            => Task.FromResult(HealthOk ? new HubHealthResponse { Status = "ok", ModelReady = true } : null);
        public Task<bool> RegisterServerAsync(HubServerRegisterRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SendHeartbeatAsync(HubServerRegisterRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<HubPluginConfig?> GetPluginConfigAsync(string serverId, CancellationToken cancellationToken) => Task.FromResult<HubPluginConfig?>(null);
        public Task<HubLibrarySyncResponse?> SyncLibraryAsync(HubLibrarySyncRequest request, CancellationToken cancellationToken) => Task.FromResult<HubLibrarySyncResponse?>(null);
        public Task<bool> DeleteLibraryItemsAsync(HubLibraryDeleteRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SyncPlaylistsAsync(HubPlaylistsSyncRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SyncFavoritesAsync(HubFavoritesSyncRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SendEventAsync(HubEventInput input, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<HubSimilarResponse?> RecommendSimilarAsync(HubSimilarRequest request, CancellationToken cancellationToken)
        {
            SimilarCalls.Add(request);
            if (ThrowOnSimilar) throw new HttpRequestException("hub offline");
            return Task.FromResult(SimilarToReturn);
        }
        public Task<HubPathResponse?> RecommendPathAsync(HubPathRequest request, CancellationToken cancellationToken)
            => Task.FromResult(PathToReturn);
        public Task<HubMixResponse?> RecommendMixAsync(HubMixRequest request, CancellationToken cancellationToken) => Task.FromResult<HubMixResponse?>(null);
        public Task<HubPlaylistActionResponse?> ExtendPlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken) => Task.FromResult<HubPlaylistActionResponse?>(null);
        public Task<HubPlaylistActionResponse?> SmartShufflePlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken) => Task.FromResult<HubPlaylistActionResponse?>(null);
        public Task<HubUndoResponse?> UndoPlaylistActionAsync(string snapshotId, CancellationToken cancellationToken) => Task.FromResult<HubUndoResponse?>(null);
        public Task<IReadOnlyList<HubPendingAction>> GetPendingActionsAsync(string serverId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<HubPendingAction>>(Array.Empty<HubPendingAction>());
        public Task<bool> CompleteActionAsync(string serverId, string actionId, HubActionCompleteRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private static ClaimsPrincipal AuthUser(Guid userId) =>
        new(new ClaimsIdentity([new Claim("Jellyfin-UserId", userId.ToString("N"))], "TestAuth"));

    [Fact]
    public async Task InstantMixMiddleware_InterceptsWhenEnabled_AndFallsBackSafely()
    {
        var userId = Guid.NewGuid();
        var seedId = Guid.NewGuid();
        var rec1 = Guid.NewGuid();
        var rec2 = Guid.NewGuid();

        var resolver = new StubInstantMixResolver();
        resolver.Tracks[seedId] = new JellyfinAudioTrack(seedId, "One More Time", "Daft Punk", "Discovery", 2001, 320, null);
        resolver.Tracks[rec1] = new JellyfinAudioTrack(rec1, "Nightcall", "Kavinsky", "OutRun", 2010, 258, null);
        resolver.Tracks[rec2] = new JellyfinAudioTrack(rec2, "D.A.N.C.E.", "Justice", "Cross", 2007, 242, null);

        var client = new StubCompatClient
        {
            SimilarToReturn = new HubSimilarResponse
            {
                Items =
                [
                    new HubRecommendItem { ServerItemId = rec1.ToString("N"), ArtistName = "Kavinsky", Title = "Nightcall", Score = 0.91 },
                    new HubRecommendItem { ServerItemId = rec2.ToString("N"), ArtistName = "Justice", Title = "D.A.N.C.E.", Score = 0.85 },
                ],
            },
        };

        var cfg = new PluginConfiguration { EnableInstantMix = true, ServerId = "jf-test" };
        var nextCalled = false;
        var middleware = new InstantMixMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, NullLogger<InstantMixMiddleware>.Instance);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = $"/Songs/{seedId:N}/InstantMix";
        ctx.Request.QueryString = new QueryString("?limit=12");
        ctx.User = AuthUser(userId);
        ctx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctx, client, resolver, () => cfg);

        Assert.False(nextCalled);
        Assert.Equal(200, ctx.Response.StatusCode);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        Assert.Equal(2, doc.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal("Audio", doc.RootElement.GetProperty("Items")[0].GetProperty("Type").GetString());
        Assert.Equal(rec1.ToString("N"), doc.RootElement.GetProperty("Items")[0].GetProperty("Id").GetString());
        Assert.True(client.SimilarCalls[0].LibraryOnly);

        // Legacy /Users/{userId}/Items/{itemId}/InstantMix route is also intercepted.
        nextCalled = false;
        var ctxLegacy = new DefaultHttpContext();
        ctxLegacy.Request.Method = "GET";
        ctxLegacy.Request.Path = $"/Users/{userId:N}/Items/{seedId:N}/InstantMix";
        ctxLegacy.User = AuthUser(userId);
        ctxLegacy.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(ctxLegacy, client, resolver, () => cfg);
        Assert.False(nextCalled);
        Assert.Equal(200, ctxLegacy.Response.StatusCode);

        // Disabled toggle falls back to native Jellyfin
        cfg.EnableInstantMix = false;
        nextCalled = false;
        var ctxDisabled = new DefaultHttpContext();
        ctxDisabled.Request.Method = "GET";
        ctxDisabled.Request.Path = $"/Items/{seedId:N}/InstantMix";
        ctxDisabled.User = AuthUser(userId);
        await middleware.InvokeAsync(ctxDisabled, client, resolver, () => cfg);
        Assert.True(nextCalled);

        // Offline/error falls back cleanly without throwing
        cfg.EnableInstantMix = true;
        client.ThrowOnSimilar = true;
        nextCalled = false;
        var ctxError = new DefaultHttpContext();
        ctxError.Request.Method = "GET";
        ctxError.Request.Path = $"/Artists/{seedId:N}/InstantMix";
        ctxError.User = AuthUser(userId);
        await middleware.InvokeAsync(ctxError, client, resolver, () => cfg);
        Assert.True(nextCalled);
    }

    [Fact]
    public async Task AudioMuseCompatController_ServesInfoHealthSimilarAndPath_AndRespectsToggle()
    {
        var userId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var s3 = Guid.NewGuid();
        var s4 = Guid.NewGuid();

        var resolver = new StubInstantMixResolver();
        resolver.Tracks[s1] = new JellyfinAudioTrack(s1, "One More Time", "Daft Punk", "Discovery", 2001, 320, null);
        resolver.Tracks[s2] = new JellyfinAudioTrack(s2, "Digital Love", "Daft Punk", "Discovery", 2001, 300, null);
        resolver.Tracks[s3] = new JellyfinAudioTrack(s3, "Nightcall", "Kavinsky", "OutRun", 2010, 258, null);
        resolver.Tracks[s4] = new JellyfinAudioTrack(s4, "Teardrop", "Massive Attack", "Mezzanine", 1998, 330, null);

        var client = new StubCompatClient
        {
            SimilarToReturn = new HubSimilarResponse
            {
                Items =
                [
                    new HubRecommendItem { ServerItemId = s2.ToString("N"), ArtistName = "Daft Punk", Title = "Digital Love", Score = 0.93 },
                    new HubRecommendItem { ServerItemId = s1.ToString("N"), ArtistName = "Daft Punk", Title = "One More Time", Score = 0.91 },
                    new HubRecommendItem { ServerItemId = s3.ToString("N"), ArtistName = "Kavinsky", Title = "Nightcall", Score = 0.87 },
                ],
            },
            PathToReturn = new HubPathResponse
            {
                TotalDistance = 0.34,
                Path =
                [
                    new HubPathStep { ServerItemId = s1.ToString("N"), Artist = "Daft Punk", Title = "One More Time", Distance = 0.0 },
                    new HubPathStep { ServerItemId = s3.ToString("N"), Artist = "Kavinsky", Title = "Nightcall", Distance = 0.16 },
                    new HubPathStep { ServerItemId = s4.ToString("N"), Artist = "Massive Attack", Title = "Teardrop", Distance = 0.18 },
                ],
            },
        };

        var cfg = new PluginConfiguration { EnableAudioMuseCompatApi = true };
        var controller = new AudioMuseCompatController(client, resolver, () => cfg)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = AuthUser(userId) } },
        };

        // /AudioMuseAI/info
        var infoOk = Assert.IsType<OkObjectResult>(controller.Info().Result);
        var info = Assert.IsType<AudioMuseCompatController.CompatInfoResponse>(infoOk.Value);
        Assert.Equal(6, info.AvailableEndpoints.Length);
        Assert.Contains("GET /AudioMuseAI/similar_artists", info.AvailableEndpoints);
        Assert.Contains("GET /AudioMuseAI/search_tracks", info.AvailableEndpoints);

        // /AudioMuseAI/health
        Assert.IsType<OkResult>(await controller.Health(CancellationToken.None));

        // /AudioMuseAI/similar_tracks without vs with duplicate artist filter
        var s5 = Guid.NewGuid();
        resolver.Tracks[s5] = new JellyfinAudioTrack(s5, "Face to Face", "Daft Punk", "Discovery", 2001, 240, null);
        client.SimilarToReturn!.Items.Add(new HubRecommendItem { ServerItemId = s5.ToString("N"), ArtistName = "Daft Punk", Title = "Face to Face", Score = 0.89 });

        var simOk = Assert.IsType<OkObjectResult>((await controller.SimilarTracks(s1.ToString("N"), 10, eliminateDuplicates: false)).Result);
        var simAll = Assert.IsAssignableFrom<IReadOnlyList<AudioMuseCompatController.CompatSimilarTrackDto>>(simOk.Value);
        Assert.Equal(3, simAll.Count);

        var simDedupOk = Assert.IsType<OkObjectResult>((await controller.SimilarTracks(s1.ToString("N"), 10, eliminateDuplicates: true)).Result);
        var simDedup = Assert.IsAssignableFrom<IReadOnlyList<AudioMuseCompatController.CompatSimilarTrackDto>>(simDedupOk.Value);
        Assert.Equal(2, simDedup.Count);
        Assert.Single(simDedup, x => x.Author == "Daft Punk");

        // Missing item_id -> 400
        Assert.IsType<BadRequestObjectResult>((await controller.SimilarTracks("", 10, true)).Result);

        // /AudioMuseAI/find_path
        var pathOk = Assert.IsType<OkObjectResult>((await controller.FindPath(s1.ToString("N"), s4.ToString("N"), 15)).Result);
        var pathPayload = Assert.IsType<AudioMuseCompatController.CompatPathResponse>(pathOk.Value);
        Assert.Equal(3, pathPayload.Path.Count);
        Assert.Equal(0.34, pathPayload.TotalDistance);

        // Disabled toggle disables compatibility endpoints cleanly
        cfg.EnableAudioMuseCompatApi = false;
        var infoOff = Assert.IsType<OkObjectResult>(controller.Info().Result);
        Assert.Empty(Assert.IsType<AudioMuseCompatController.CompatInfoResponse>(infoOff.Value).AvailableEndpoints);
        Assert.IsType<NotFoundResult>(await controller.Health(CancellationToken.None));
        Assert.IsType<NotFoundResult>((await controller.SimilarTracks(s1.ToString("N"), 10, true)).Result);
        Assert.IsType<NotFoundResult>((await controller.FindPath(s1.ToString("N"), s4.ToString("N"), 15)).Result);
    }

    [Fact]
    public async Task InstantMix_LegacyUsersRoute_ResolvesRouteUserId_WithoutUserClaim()
    {
        var userId = Guid.NewGuid();
        var seedId = Guid.NewGuid();
        var rec1 = Guid.NewGuid();

        var resolver = new StubInstantMixResolver();
        resolver.Tracks[seedId] = new JellyfinAudioTrack(seedId, "One More Time", "Daft Punk", "Discovery", 2001, 320, null);
        resolver.Tracks[rec1] = new JellyfinAudioTrack(rec1, "Nightcall", "Kavinsky", "OutRun", 2010, 258, null);

        var client = new StubCompatClient
        {
            SimilarToReturn = new HubSimilarResponse
            {
                Items =
                [
                    new HubRecommendItem { ServerItemId = rec1.ToString("N"), ArtistName = "Kavinsky", Title = "Nightcall", Score = 0.91 },
                ],
            },
        };

        var cfg = new PluginConfiguration { EnableInstantMix = true, ServerId = "jf-test" };
        var nextCalled = false;
        var middleware = new InstantMixMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<InstantMixMiddleware>.Instance);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = $"/Users/{userId:N}/Items/{seedId:N}/InstantMix";
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-IsApiKey", "true")], "CustomAuthentication"));
        ctx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctx, client, resolver, () => cfg);

        Assert.False(nextCalled);
        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal(userId, resolver.LastSeedsUserId);
        Assert.Equal(userId, resolver.LastResultUserId);
        Assert.Single(client.SimilarCalls);
        Assert.Equal(userId.ToString("N"), client.SimilarCalls[0].UserId);
    }

    [Fact]
    public async Task AudioMuseSimilarTracks_MarksClientActiveAndExcludesPreviousAndQueuedTracks()
    {
        var userId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var s3 = Guid.NewGuid();
        var queued = Guid.NewGuid();

        var resolver = new StubInstantMixResolver();
        resolver.Tracks[s1] = new JellyfinAudioTrack(s1, "One More Time", "Daft Punk", "Discovery", 2001, 320, null);
        resolver.Tracks[s2] = new JellyfinAudioTrack(s2, "Nightcall", "Kavinsky", "OutRun", 2010, 258, null);
        resolver.Tracks[s3] = new JellyfinAudioTrack(s3, "Teardrop", "Massive Attack", "Mezzanine", 1998, 330, null);
        resolver.Tracks[queued] = new JellyfinAudioTrack(queued, "Windowlicker", "Aphex Twin", "EP", 1999, 360, null);

        var client = new StubCompatClient
        {
            SimilarToReturn = new HubSimilarResponse
            {
                Items =
                [
                    new HubRecommendItem { ServerItemId = s2.ToString("N"), ArtistName = "Kavinsky", Title = "Nightcall", Score = 0.90 },
                    new HubRecommendItem { ServerItemId = s3.ToString("N"), ArtistName = "Massive Attack", Title = "Teardrop", Score = 0.85 },
                ],
            },
        };
        var orchestrator = new LiveQueueOrchestrator(
            client,
            new NoopSessionControl(),
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("finamp-s", userId, s1, null, "Daft Punk", "One More Time", 0, 100, false, true, false, [s1, queued], 0, "Finamp", "dev-finamp"));

        var http = new DefaultHttpContext { User = AuthUser(userId) };
        http.Request.Headers["X-Emby-Client"] = "Finamp";
        http.Request.Headers["X-Emby-Device-Id"] = "dev-finamp";
        var cfg = new PluginConfiguration { EnableAudioMuseCompatApi = true };
        var controller = new AudioMuseCompatController(client, resolver, () => cfg, orchestrator)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var first = Assert.IsType<OkObjectResult>((await controller.SimilarTracks(s1.ToString("N"), 5, eliminateDuplicates: false)).Result);
        var firstList = Assert.IsAssignableFrom<IReadOnlyList<AudioMuseCompatController.CompatSimilarTrackDto>>(first.Value);
        Assert.Equal(2, firstList.Count);
        Assert.True(orchestrator.IsExternalQueueClientActive(userId, "dev-finamp", "Finamp"));
        Assert.Contains(queued.ToString("N"), client.SimilarCalls[0].ExcludeServerItemIds!);
        Assert.True(client.SimilarCalls[0].ExcludeRecentPlayed);

        var second = Assert.IsType<OkObjectResult>((await controller.SimilarTracks(s1.ToString("N"), 5, eliminateDuplicates: false)).Result);
        Assert.NotNull(second.Value);
        Assert.Contains(s2.ToString("N"), client.SimilarCalls[1].ExcludeServerItemIds!);
        Assert.Contains(s3.ToString("N"), client.SimilarCalls[1].ExcludeServerItemIds!);
    }

    private sealed class NoopSessionControl : ISessionControlBridge
    {
        public Task SendPlayCommandAsync(
            string sessionId,
            Guid controllingUserId,
            IReadOnlyList<Guid> itemIds,
            MediaBrowser.Model.Session.PlayCommand command,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
