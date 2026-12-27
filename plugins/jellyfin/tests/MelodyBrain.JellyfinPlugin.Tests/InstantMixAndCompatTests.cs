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
        public Dictionary<Guid, string> Artists { get; } = new();
        public HashSet<Guid> DeniedForUser { get; } = new();
        public Guid LastSeedsUserId { get; private set; }
        public Guid LastResultUserId { get; private set; }
        public InstantMixDtoRequest? LastDtoRequest { get; private set; }
        public Guid LastSimilarAlbumSeed { get; private set; }
        public List<Guid> LastSimilarAlbumTrackIds { get; } = new();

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
            => BuildInstantMixResult(trackIds, userId, null);

        public object? BuildInstantMixResult(IEnumerable<Guid> trackIds, Guid userId, InstantMixDtoRequest? dtoRequest)
        {
            LastResultUserId = userId;
            LastDtoRequest = dtoRequest;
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

        public bool IsAudioTrack(Guid itemId, Guid userId) => GetAuthorizedTrack(itemId, userId) is not null;

        public object? BuildSimilarAlbumsResult(
            Guid seedAlbumId,
            IEnumerable<Guid> similarTrackIds,
            Guid userId,
            int limit,
            IReadOnlyCollection<Guid>? excludeArtistIds,
            InstantMixDtoRequest? dtoRequest)
        {
            LastSimilarAlbumSeed = seedAlbumId;
            LastDtoRequest = dtoRequest;
            LastSimilarAlbumTrackIds.Clear();
            LastSimilarAlbumTrackIds.AddRange(similarTrackIds);
            var albumId = Guid.NewGuid();
            return new QueryResult<BaseItemDto>(
            [
                new BaseItemDto
                {
                    Id = albumId,
                    Name = "Similar Album Result",
                    Type = BaseItemKind.MusicAlbum,
                },
            ]);
        }

        public IReadOnlyList<JellyfinAudioTrack> SearchAuthorizedTracks(string query, Guid userId, int limit)
            => Tracks.Values
                .Where(t => !DeniedForUser.Contains(t.Id)
                            && ($"{t.Artist} {t.Name}").Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(limit)
                .ToList();

        public Guid? TryFindArtistIdByName(string artistName, Guid userId)
            => Artists.FirstOrDefault(kv => string.Equals(kv.Value, artistName, StringComparison.OrdinalIgnoreCase)).Key is { } id && id != Guid.Empty
                ? id
                : null;

        public string? TryGetArtistNameById(Guid artistId, Guid userId)
            => Artists.TryGetValue(artistId, out var name) ? name : null;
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
        Assert.Equal(3, doc.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal("Audio", doc.RootElement.GetProperty("Items")[0].GetProperty("Type").GetString());
        Assert.Equal(seedId.ToString("N"), doc.RootElement.GetProperty("Items")[0].GetProperty("Id").GetString());
        Assert.Equal(rec1.ToString("N"), doc.RootElement.GetProperty("Items")[1].GetProperty("Id").GetString());
        Assert.Equal(rec2.ToString("N"), doc.RootElement.GetProperty("Items")[2].GetProperty("Id").GetString());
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
        Assert.Equal(9, info.AvailableEndpoints.Length);
        Assert.Contains("GET /AudioMuseAI/similar_artists", info.AvailableEndpoints);
        Assert.Contains("GET /AudioMuseAI/search_tracks", info.AvailableEndpoints);
        Assert.Contains("GET /AudioMuseAI/max_distance", info.AvailableEndpoints);
        Assert.Contains("GET /AudioMuseAI/playlists", info.AvailableEndpoints);
        Assert.Contains("POST /AudioMuseAI/create_playlist", info.AvailableEndpoints);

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

    [Fact]
    public async Task FinampRadioModes_InstantMixAndSimilarAlbums_ForwardDtoOptionsAndSuppressDoubleQueue()
    {
        var userId = Guid.NewGuid();
        var seedTrack = Guid.NewGuid();
        var seedAlbum = Guid.NewGuid();
        var rec1 = Guid.NewGuid();
        var rec2 = Guid.NewGuid();

        var resolver = new StubInstantMixResolver();
        resolver.Tracks[seedTrack] = new JellyfinAudioTrack(seedTrack, "Two Princes", "Spin Doctors", "Pocket Full of Kryptonite", 1991, 256, null);
        resolver.Tracks[rec1] = new JellyfinAudioTrack(rec1, "Under the Bridge", "Red Hot Chili Peppers", "Blood Sugar Sex Magik", 1991, 264, null);
        resolver.Tracks[rec2] = new JellyfinAudioTrack(rec2, "What's Up", "4 Non Blondes", "Bigger, Better, Faster, More!", 1992, 295, null);
        resolver.ContainerSeeds[seedAlbum] = [new HubSeedInput { ServerItemId = seedTrack.ToString("N"), Artist = "Spin Doctors", Title = "Two Princes" }];

        var client = new StubCompatClient
        {
            SimilarToReturn = new HubSimilarResponse
            {
                Items =
                [
                    new HubRecommendItem { ServerItemId = rec1.ToString("N"), ArtistName = "Red Hot Chili Peppers", Title = "Under the Bridge", Score = 0.90 },
                    new HubRecommendItem { ServerItemId = rec2.ToString("N"), ArtistName = "4 Non Blondes", Title = "What's Up", Score = 0.85 },
                ],
            },
        };
        var orchestrator = new LiveQueueOrchestrator(
            client,
            new NoopSessionControl(),
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);
        var cfg = new PluginConfiguration { EnableInstantMix = true, ServerId = "jf-finamp" };
        var middleware = new InstantMixMiddleware(_ => Task.CompletedTask, NullLogger<InstantMixMiddleware>.Instance);

        // Finamp Similar/Continuous Radio request
        var mixCtx = new DefaultHttpContext();
        mixCtx.Request.Method = "GET";
        mixCtx.Request.Path = $"/Items/{seedTrack:N}/InstantMix";
        mixCtx.Request.QueryString = new QueryString($"?userId={userId:N}&limit=10&enableImages=true&enableImageTypes=Primary,Disc,Thumb,Art");
        mixCtx.Request.Headers["X-Emby-Client"] = "Finamp";
        mixCtx.Request.Headers["X-Emby-Device-Id"] = "finamp-desktop-1";
        mixCtx.User = AuthUser(userId);
        mixCtx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(mixCtx, client, resolver, () => cfg, orchestrator);

        Assert.Equal(200, mixCtx.Response.StatusCode);
        Assert.True(orchestrator.IsExternalQueueClientActive(userId, "finamp-desktop-1", "Finamp"));
        Assert.NotNull(resolver.LastDtoRequest);
        Assert.True(resolver.LastDtoRequest!.EnableImages);
        Assert.Contains(MediaBrowser.Model.Entities.ImageType.Primary, resolver.LastDtoRequest.ImageTypes!);
        Assert.Contains(MediaBrowser.Model.Entities.ImageType.Disc, resolver.LastDtoRequest.ImageTypes!);
        Assert.Equal(2, client.SimilarCalls[0].PrefetchMissingCount);

        mixCtx.Response.Body.Position = 0;
        using var mixDoc = await JsonDocument.ParseAsync(mixCtx.Response.Body);
        Assert.Equal(seedTrack.ToString("N"), mixDoc.RootElement.GetProperty("Items")[0].GetProperty("Id").GetString());
        Assert.Equal(rec1.ToString("N"), mixDoc.RootElement.GetProperty("Items")[1].GetProperty("Id").GetString());

        // Subsequent Continuous Radio call excludes previously recommended tracks.
        var contCtx = new DefaultHttpContext();
        contCtx.Request.Method = "GET";
        contCtx.Request.Path = $"/Items/{rec2:N}/InstantMix";
        contCtx.Request.QueryString = new QueryString($"?userId={userId:N}&limit=10");
        contCtx.Request.Headers["X-Emby-Client"] = "Finamp";
        contCtx.Request.Headers["X-Emby-Device-Id"] = "finamp-desktop-1";
        contCtx.User = AuthUser(userId);
        contCtx.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(contCtx, client, resolver, () => cfg, orchestrator);
        Assert.Contains(rec1.ToString("N"), client.SimilarCalls[1].ExcludeServerItemIds!);

        // Finamp Album Mix: GET /Albums/{albumId}/Similar
        var albCtx = new DefaultHttpContext();
        albCtx.Request.Method = "GET";
        albCtx.Request.Path = $"/Albums/{seedAlbum:N}/Similar";
        albCtx.Request.QueryString = new QueryString($"?userId={userId:N}&limit=5");
        albCtx.User = AuthUser(userId);
        albCtx.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(albCtx, client, resolver, () => cfg, orchestrator);
        Assert.Equal(200, albCtx.Response.StatusCode);
        Assert.Equal(seedAlbum, resolver.LastSimilarAlbumSeed);
        Assert.Contains(rec1, resolver.LastSimilarAlbumTrackIds);
    }

    [Fact]
    public async Task AudioMuseCompat_SupportsTitleArtistArtistIdMaxDistanceAndPlaylists()
    {
        var userId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        var kavinskyId = Guid.NewGuid();
        var plId = Guid.NewGuid();

        var resolver = new StubInstantMixResolver();
        resolver.Tracks[s1] = new JellyfinAudioTrack(s1, "One More Time", "Daft Punk", "Discovery", 2001, 320, null);
        resolver.Tracks[s2] = new JellyfinAudioTrack(s2, "Nightcall", "Kavinsky", "OutRun", 2010, 258, null);
        resolver.Artists[artistId] = "Daft Punk";
        resolver.Artists[kavinskyId] = "Kavinsky";

        var bridge = new StubCompatBridge(userId, plId);
        var client = new StubCompatClient
        {
            SimilarToReturn = new HubSimilarResponse
            {
                Items = [new HubRecommendItem { ServerItemId = s2.ToString("N"), ArtistName = "Kavinsky", Title = "Nightcall", Score = 0.88 }],
            },
        };
        var cfg = new PluginConfiguration { EnableAudioMuseCompatApi = true };
        var controller = new AudioMuseCompatController(client, resolver, () => cfg, null, bridge)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = AuthUser(userId) } },
        };

        // similar_tracks via title + artist fallback
        var simTitleRes = Assert.IsType<OkObjectResult>((await controller.SimilarTracks(null, 5, false, title: "One More Time", artist: "Daft Punk")).Result);
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<AudioMuseCompatController.CompatSimilarTrackDto>>(simTitleRes.Value));

        // similar_artists via artist_id
        var simArtistRes = Assert.IsType<OkObjectResult>((await controller.SimilarArtists(null, artistId.ToString("N"), null, 5)).Result);
        var artistJson = JsonSerializer.Serialize(simArtistRes.Value);
        Assert.Contains("Kavinsky", artistJson);
        Assert.Contains(kavinskyId.ToString("N"), artistJson);

        // search_tracks via title + artist
        var searchRes = Assert.IsType<OkObjectResult>(controller.SearchTracks(null, null, title: "Nightcall", artist: "Kavinsky").Result);
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<AudioMuseCompatController.CompatSimilarTrackDto>>(searchRes.Value));

        // max_distance
        var maxRes = Assert.IsType<OkObjectResult>(controller.MaxDistance(s1.ToString("N")).Result);
        Assert.Contains("\"max_distance\":1", JsonSerializer.Serialize(maxRes.Value));

        // playlists & create_playlist
        var plRes = Assert.IsType<OkObjectResult>(controller.GetPlaylists().Result);
        Assert.Contains("Existing Mix", JsonSerializer.Serialize(plRes.Value));
        Assert.Contains("\"track_count\":4", JsonSerializer.Serialize(plRes.Value));
        Assert.Equal(0, bridge.FullPlaylistCalls);
        Assert.Equal(1, bridge.HeaderPlaylistCalls);

        var createRes = Assert.IsType<OkObjectResult>((await controller.CreatePlaylist(new AudioMuseCompatController.CreatePlaylistRequest
        {
            PlaylistName = "AudioMuse Generated",
            TrackIds = [s1.ToString("N"), s2.ToString("N")],
        })).Result);
        Assert.Contains("AudioMuse Generated", JsonSerializer.Serialize(createRes.Value));
        Assert.Equal("AudioMuse Generated", bridge.LastCreatedName);
        Assert.Equal(2, bridge.LastCreatedTrackCount);
    }

    [Fact]
    public async Task InstantMixMiddleware_DetectsRapidBurst_SkipsPrefetchAndExclusions()
    {
        var userId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var s3 = Guid.NewGuid();
        var rec1 = Guid.NewGuid();
        var resolver = new StubInstantMixResolver();
        resolver.Tracks[s1] = new JellyfinAudioTrack(s1, "Track 1", "Unknown Opener", "Album", 2024, 180, null, null, ["Unknown Opener", "Daft Punk"]);
        resolver.Tracks[s2] = new JellyfinAudioTrack(s2, "Track 2", "Artist 2", "Album", 2024, 180, null);
        resolver.Tracks[s3] = new JellyfinAudioTrack(s3, "Track 3", "Artist 3", "Album", 2024, 180, null);
        resolver.Tracks[rec1] = new JellyfinAudioTrack(rec1, "Rec 1", "Rec Artist", "Album", 2024, 180, null);

        var client = new StubCompatClient
        {
            SimilarToReturn = new HubSimilarResponse
            {
                Items = [new HubRecommendItem { ServerItemId = rec1.ToString("N"), ArtistName = "Rec Artist", Title = "Rec 1", Score = 0.9 }],
            },
        };
        var cfg = new PluginConfiguration { EnableInstantMix = true };
        var orchestrator = new LiveQueueOrchestrator(client, new NoopSessionControl(), () => cfg, NullLogger<LiveQueueOrchestrator>.Instance);
        var middleware = new InstantMixMiddleware(_ => Task.CompletedTask, NullLogger<InstantMixMiddleware>.Instance);

        async Task CallMix(Guid seedId)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";
            ctx.Request.Path = $"/Items/{seedId:N}/InstantMix";
            ctx.Request.QueryString = new QueryString($"?userId={userId:N}&limit=5");
            ctx.Request.Headers["X-Emby-Client"] = "Finamp";
            ctx.Request.Headers["X-Emby-Device-Id"] = "finamp-burst-device";
            ctx.User = AuthUser(userId);
            ctx.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(ctx, client, resolver, () => cfg, orchestrator);
            Assert.Equal(200, ctx.Response.StatusCode);
        }

        await CallMix(s1);
        await CallMix(s2);
        await CallMix(s3);

        Assert.Equal("finamp_radio_similar", client.SimilarCalls[0].RequestSource);
        Assert.Equal(2, client.SimilarCalls[0].PrefetchMissingCount);
        Assert.Equal("finamp_mix_refresh", client.SimilarCalls[2].RequestSource);
        Assert.Equal(0, client.SimilarCalls[2].PrefetchMissingCount);
        Assert.False(client.SimilarCalls[2].ExcludeRecentPlayed);
        Assert.DoesNotContain(rec1.ToString("N"), client.SimilarCalls[2].ExcludeServerItemIds!);
    }

    [Fact]
    public async Task AudioMuseCompat_ForwardsMultiArtistListOnSeed()
    {
        var userId = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var resolver = new StubInstantMixResolver();
        resolver.Tracks[s1] = new JellyfinAudioTrack(
            s1,
            "Woops - Dimitri Vegas & Junkie Kid Remix",
            "Dj Bountyhunter",
            "Woops",
            2025,
            190,
            null,
            null,
            ["Dj Bountyhunter", "Dimitri Vegas", "Junkie Kid"]);
        var client = new StubCompatClient { SimilarToReturn = new HubSimilarResponse { Items = [] } };
        var cfg = new PluginConfiguration { EnableAudioMuseCompatApi = true };
        var controller = new AudioMuseCompatController(client, resolver, () => cfg)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = AuthUser(userId) } },
        };

        await controller.SimilarTracks(s1.ToString("N"), 5);
        var sent = Assert.Single(client.SimilarCalls);
        Assert.NotNull(sent.Seed?.Artists);
        Assert.Contains("Dimitri Vegas", sent.Seed!.Artists!);
        Assert.Contains("Junkie Kid", sent.Seed.Artists!);
    }

    [Fact]
    public async Task FinampContinuousRadio_ChainedSeedsDoNotTriggerBurstSuppression()
    {
        var userId = Guid.NewGuid();
        var sA = Guid.NewGuid();
        var sB = Guid.NewGuid();
        var sC = Guid.NewGuid();
        var sD = Guid.NewGuid();
        var resolver = new StubInstantMixResolver();
        resolver.Tracks[sA] = new JellyfinAudioTrack(sA, "A", "Artist A", "Album", 2024, 180, null);
        resolver.Tracks[sB] = new JellyfinAudioTrack(sB, "B", "Artist B", "Album", 2024, 180, null);
        resolver.Tracks[sC] = new JellyfinAudioTrack(sC, "C", "Artist C", "Album", 2024, 180, null);
        resolver.Tracks[sD] = new JellyfinAudioTrack(sD, "D", "Artist D", "Album", 2024, 180, null);

        var nextMap = new Dictionary<Guid, Guid> { [sA] = sB, [sB] = sC, [sC] = sD };
        var client = new StubCompatClient();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            new NoopSessionControl(),
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);
        var cfg = new PluginConfiguration { EnableInstantMix = true };
        var middleware = new InstantMixMiddleware(
            _ => Task.CompletedTask,
            NullLogger<InstantMixMiddleware>.Instance);

        foreach (var seed in new[] { sA, sB, sC })
        {
            client.SimilarToReturn = new HubSimilarResponse
            {
                Items = [new HubRecommendItem { ServerItemId = nextMap[seed].ToString("N"), ArtistName = "Next", Title = "Next", Score = 0.9 }],
            };
            var ctx = new DefaultHttpContext { User = AuthUser(userId) };
            ctx.Request.Method = "GET";
            ctx.Request.Path = $"/Items/{seed:N}/InstantMix";
            ctx.Request.QueryString = new QueryString("?limit=24");
            ctx.Request.Headers["X-Emby-Client"] = "Finamp";
            ctx.Request.Headers["X-Emby-Device-Id"] = "dev-finamp-cont";
            ctx.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(ctx, client, resolver, () => cfg, orchestrator);
            Assert.Equal(200, ctx.Response.StatusCode);
        }

        Assert.Equal(3, client.SimilarCalls.Count);
        Assert.Equal("finamp_radio_similar", client.SimilarCalls[0].RequestSource);
        Assert.Equal("finamp_radio_continuous", client.SimilarCalls[1].RequestSource);
        Assert.Equal("finamp_radio_continuous", client.SimilarCalls[2].RequestSource);
        Assert.True(client.SimilarCalls[2].ExcludeRecentPlayed);
        Assert.Equal(2, client.SimilarCalls[2].PrefetchMissingCount);
        // No redundant +5 limit padding when client already asks for >= 20 tracks.
        Assert.Equal(24, client.SimilarCalls[0].Limit);
    }

    private sealed class StubCompatBridge(Guid userId, Guid playlistId) : IJellyfinBridge
    {
        public string? LastCreatedName { get; private set; }
        public int LastCreatedTrackCount { get; private set; }
        public int FullPlaylistCalls { get; private set; }
        public int HeaderPlaylistCalls { get; private set; }

        public IReadOnlyList<JellyfinUserRef> GetUsers() => [new(userId, "tester")];
        public bool IsUserAdmin(Guid uid) => uid == userId;
        public IReadOnlyList<JellyfinAudioTrack> GetAllAudioTracks() => [];
        public JellyfinAudioTrack? TryGetAudioTrack(Guid itemId) => null;
        public IReadOnlyList<JellyfinPlaylistSummary> GetAllPlaylists()
        {
            FullPlaylistCalls++;
            return [new(playlistId, "Existing Mix", userId, [])];
        }
        public IReadOnlyList<JellyfinPlaylistSummary> GetPlaylistsForUser(Guid uid) => GetAllPlaylists();
        public IReadOnlyList<JellyfinPlaylistHeader> GetAllPlaylistHeaders()
        {
            HeaderPlaylistCalls++;
            return [new(playlistId, "Existing Mix", userId, 4)];
        }
        public IReadOnlyList<JellyfinPlaylistHeader> GetPlaylistHeadersForUser(Guid uid) => GetAllPlaylistHeaders();
        public bool CanUserAccessPlaylist(Guid pid, Guid uid, bool requireEdit) => true;
        public JellyfinPlaylistSummary? GetPlaylist(Guid pid) => GetAllPlaylists().FirstOrDefault(p => p.Id == pid);
        public IReadOnlyList<JellyfinAudioTrack> GetFavoriteAudioTracks(Guid uid) => [];
        public Task<string?> CreatePlaylistAsync(string name, Guid uid, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken)
        {
            LastCreatedName = name;
            LastCreatedTrackCount = trackIds.Count;
            return Task.FromResult<string?>(Guid.NewGuid().ToString("N"));
        }
        public Task ReplacePlaylistTracksAsync(Guid pid, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken) => Task.CompletedTask;
        public bool DeletePlaylistOnly(Guid pid) => true;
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
