using System.Net.Http.Json;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.JellyfinPlugin.Tests;

public sealed class LiveHubIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"jf-live-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public LiveHubIntegrationTests()
    {
        var repoRoot = FindRepoRoot();
        Directory.CreateDirectory(_tempRoot);
        var configPath = Path.Combine(_tempRoot, "app_config.sqlite");
        var modelsRoot = Path.Combine(_tempRoot, "models");
        var devBundle = Path.Combine(repoRoot, "trainer", "build", "dev", "export", "bundle");
        var devManifest = Path.Combine(repoRoot, "trainer", "build", "dev", "export", "manifest.json");
        var contentRoot = Path.Combine(repoRoot, "server", "src", "MelodyBrain.Api");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseContentRoot(contentRoot);
            builder.UseSetting("Model:Path", devBundle);
            builder.UseSetting("Updater:ManifestUrl", devManifest);
            builder.UseSetting("Updater:ModelsRoot", modelsRoot);
            builder.UseSetting("Updater:Tier", "lite");
            builder.UseSetting("Config:Path", configPath);
            builder.UseEnvironment("Testing");
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient SQLite handle release on Windows.
        }
    }

    private sealed class SearchTrackRow
    {
        public string? RecordingMbid { get; set; }
        public string ArtistName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class LiveRecordingBridge : IJellyfinBridge
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public List<JellyfinAudioTrack> Tracks { get; } = new();
        public List<JellyfinPlaylistSummary> Playlists { get; } = new();
        public List<(string Name, Guid Id, List<Guid> TrackIds)> Created { get; } = new();
        public List<Guid> Deleted { get; } = new();

        public IReadOnlyList<JellyfinUserRef> GetUsers() => [new(UserId, "live-user")];
        public bool IsUserAdmin(Guid userId) => userId == UserId;
        public IReadOnlyList<JellyfinAudioTrack> GetAllAudioTracks() => Tracks;
        public JellyfinAudioTrack? TryGetAudioTrack(Guid itemId) => Tracks.FirstOrDefault(t => t.Id == itemId);
        public IReadOnlyList<JellyfinPlaylistSummary> GetAllPlaylists() => Playlists;
        public IReadOnlyList<JellyfinPlaylistSummary> GetPlaylistsForUser(Guid userId) =>
            Playlists.Where(p => p.OwnerUserId == userId).ToList();
        public bool CanUserAccessPlaylist(Guid playlistId, Guid userId, bool requireEdit) =>
            Playlists.Any(p => p.Id == playlistId && p.OwnerUserId == userId);
        public JellyfinPlaylistSummary? GetPlaylist(Guid playlistId) => Playlists.FirstOrDefault(p => p.Id == playlistId);
        public IReadOnlyList<JellyfinAudioTrack> GetFavoriteAudioTracks(Guid userId) => Tracks.Take(1).ToList();

        public Task<string?> CreatePlaylistAsync(string name, Guid userId, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken)
        {
            var newId = Guid.NewGuid();
            Created.Add((name, newId, trackIds.ToList()));
            return Task.FromResult<string?>(newId.ToString("N"));
        }

        public Task ReplacePlaylistTracksAsync(Guid playlistId, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public bool DeletePlaylistOnly(Guid playlistId)
        {
            Deleted.Add(playlistId);
            return true;
        }
    }

    [Fact]
    public async Task FullHubFlowRegisterSyncSkipEventSimilarExtendAndUndoWorksAgainstRealApi()
    {
        using var http = _factory.CreateClient();
        var cfg = new PluginConfiguration
        {
            MelodyBrainUrl = http.BaseAddress!.ToString().TrimEnd('/'),
            ServerId = "jellyfin-live-test",
            ServerName = "Jellyfin Live",
        };
        var client = new MelodyBrainClient(http, () => cfg, NullLogger<MelodyBrainClient>.Instance);

        var health = await client.CheckHealthAsync(null, CancellationToken.None);
        Assert.NotNull(health);
        Assert.True(health.ModelReady);

        var search = await http.GetFromJsonAsync<List<SearchTrackRow>>("/api/v1/tracks/search?q=the&limit=8");
        Assert.NotNull(search);
        Assert.True(search.Count >= 4);

        var bridge = new LiveRecordingBridge();
        foreach (var row in search)
        {
            bridge.Tracks.Add(new JellyfinAudioTrack(
                Guid.NewGuid(),
                row.Title,
                row.ArtistName,
                "Dev Album",
                2020,
                210,
                row.RecordingMbid));
        }

        var sourcePlId = Guid.NewGuid();
        bridge.Playlists.Add(new JellyfinPlaylistSummary(
            sourcePlId,
            "Night Drive",
            bridge.UserId,
            bridge.Tracks.Take(3).ToList()));

        var syncCoordinator = new LibrarySyncCoordinator(
            bridge,
            client,
            () => cfg,
            NullLogger<LibrarySyncCoordinator>.Instance);

        var summary = await syncCoordinator.SyncAllAsync(CancellationToken.None);
        Assert.Equal(bridge.Tracks.Count, summary.TracksSynced);
        Assert.Equal(1, summary.PlaylistsSynced);

        // Classify and send an early_skip event followed by a completed event
        var classifier = new PlaybackEventClassifier();
        var snap0 = new TrackSnapshot(
            bridge.Tracks[0].Id.ToString("N"),
            bridge.UserId.ToString("N"),
            bridge.Tracks[0].Artist,
            bridge.Tracks[0].Name,
            bridge.Tracks[0].Mbid,
            210);
        classifier.RecordStart("sess-1", snap0);
        var earlyEvent = classifier.CompleteAndClassify("sess-1", snap0, TimeSpan.FromSeconds(12).Ticks, false, cfg.ServerId);
        Assert.NotNull(earlyEvent);
        Assert.Equal("early_skip", earlyEvent.EventType);
        Assert.True(await client.SendEventAsync(earlyEvent, CancellationToken.None));

        // Recommend similar in-library tracks
        var similar = await client.RecommendSimilarAsync(new HubSimilarRequest
        {
            ServerId = cfg.ServerId,
            UserId = bridge.UserId.ToString("N"),
            Seed = new HubSeedInput
            {
                Mbid = bridge.Tracks[0].Mbid,
                Artist = bridge.Tracks[0].Artist,
                Title = bridge.Tracks[0].Name,
            },
            LibraryOnly = true,
            IncludeMissing = false,
            Limit = 5,
        }, CancellationToken.None);
        Assert.NotNull(similar);
        Assert.NotEmpty(similar.Items);
        Assert.All(similar.Items, item => Assert.True(item.InLibrary));

        // Extend playlist as safe copy + execute pending action
        var ext = await client.ExtendPlaylistAsync(new HubPlaylistActionRequest
        {
            ServerId = cfg.ServerId,
            PlaylistId = sourcePlId.ToString("N"),
            Mode = "create_copy",
            PreviewOnly = false,
            Limit = 3,
        }, CancellationToken.None);
        Assert.NotNull(ext);
        Assert.NotNull(ext.SnapshotId);

        var applier = new PlaylistActionApplier(
            bridge,
            client,
            () => cfg,
            NullLogger<PlaylistActionApplier>.Instance);

        var appliedCopy = await applier.ProcessPendingActionsAsync(CancellationToken.None);
        Assert.Equal(1, appliedCopy);
        Assert.Single(bridge.Created);
        Assert.Equal("Night Drive (Extended)", bridge.Created[0].Name);

        // Trigger Undo + execute delete_playlist action
        var undo = await client.UndoPlaylistActionAsync(ext.SnapshotId!, CancellationToken.None);
        Assert.NotNull(undo);
        Assert.True(undo.Undone);

        var appliedUndo = await applier.ProcessPendingActionsAsync(CancellationToken.None);
        Assert.Equal(1, appliedUndo);
        Assert.Single(bridge.Deleted);
    }

    [Fact]
    public async Task FinampInstantMixAndAudioMuseCompat_WorkEndToEndAgainstRealHubApi()
    {
        using var http = _factory.CreateClient();
        var cfg = new PluginConfiguration
        {
            MelodyBrainUrl = http.BaseAddress!.ToString().TrimEnd('/'),
            ServerId = "jf-finamp-e2e",
            ServerName = "Finamp E2E",
            EnableInstantMix = true,
            EnableAudioMuseCompatApi = true,
        };
        var client = new MelodyBrainClient(http, () => cfg, NullLogger<MelodyBrainClient>.Instance);
        var search = await http.GetFromJsonAsync<List<SearchTrackRow>>("/api/v1/tracks/search?q=the&limit=10");
        Assert.NotNull(search);
        Assert.True(search!.Count >= 5);

        var userId = Guid.NewGuid();
        var tracks = search.Select(row => new JellyfinAudioTrack(
            Guid.NewGuid(),
            row.Title,
            row.ArtistName,
            "E2E Album",
            2020,
            210,
            row.RecordingMbid)).ToList();

        var bridge = new LiveRecordingBridge();
        bridge.Tracks.AddRange(tracks);
        var sync = new LibrarySyncCoordinator(bridge, client, () => cfg, NullLogger<LibrarySyncCoordinator>.Instance);
        await sync.SyncAllAsync(CancellationToken.None);

        var resolver = new LiveMixResolver(tracks);
        var orchestrator = new LiveQueueOrchestrator(
            client,
            new NoopSessionControlBridge(),
            () => cfg,
            NullLogger<LiveQueueOrchestrator>.Instance);

        var middleware = new MelodyBrain.JellyfinPlugin.Api.InstantMixMiddleware(
            _ => Task.CompletedTask,
            NullLogger<MelodyBrain.JellyfinPlugin.Api.InstantMixMiddleware>.Instance);

        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = $"/Items/{tracks[0].Id:N}/InstantMix";
        ctx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString($"?userId={userId:N}&limit=5");
        ctx.Request.Headers["X-Emby-Client"] = "Finamp";
        ctx.Request.Headers["X-Emby-Device-Id"] = "finamp-e2e";
        ctx.User = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("Jellyfin-UserId", userId.ToString("N"))], "Test"));
        ctx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctx, client, resolver, () => cfg, orchestrator);
        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.True(orchestrator.IsExternalQueueClientActive(userId, "finamp-e2e", "Finamp"));

        var controller = new MelodyBrain.JellyfinPlugin.Api.AudioMuseCompatController(client, resolver, () => cfg, orchestrator, bridge)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = ctx },
        };
        var healthRes = await controller.Health(CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkResult>(healthRes);

        var simRes = await controller.SimilarTracks(tracks[0].Id.ToString("N"), 5, true);
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(simRes.Result);

        var searchRes = controller.SearchTracks(tracks[0].Name, null, null, null);
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(searchRes.Result);

        var plRes = controller.GetPlaylists();
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(plRes.Result);
    }

    private sealed class LiveMixResolver(List<JellyfinAudioTrack> tracks) : IInstantMixResolver
    {
        public IReadOnlyList<HubSeedInput> ResolveMixSeeds(Guid itemId, Guid userId)
        {
            var t = tracks.FirstOrDefault(x => x.Id == itemId);
            return t is null ? [] : [new HubSeedInput { ServerItemId = t.Id.ToString("N"), Mbid = t.Mbid, Artist = t.Artist, Title = t.Name }];
        }
        public JellyfinAudioTrack? GetAuthorizedTrack(Guid trackId, Guid userId) => tracks.FirstOrDefault(x => x.Id == trackId);
        public IReadOnlyList<JellyfinAudioTrack> ResolveTracksByIds(IEnumerable<Guid> trackIds, Guid userId)
            => trackIds.Select(id => tracks.FirstOrDefault(t => t.Id == id)).Where(t => t is not null).Cast<JellyfinAudioTrack>().ToList();
        public object? BuildInstantMixResult(IEnumerable<Guid> trackIds, Guid userId)
            => new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(
                ResolveTracksByIds(trackIds, userId).Select(t => new MediaBrowser.Model.Dto.BaseItemDto
                {
                    Id = t.Id,
                    Name = t.Name,
                    Artists = [t.Artist],
                    Type = Jellyfin.Data.Enums.BaseItemKind.Audio,
                }).ToList());
        public IReadOnlyList<JellyfinAudioTrack> SearchAuthorizedTracks(string query, Guid userId, int limit)
            => tracks.Where(t => ($"{t.Artist} {t.Name}").Contains(query, StringComparison.OrdinalIgnoreCase)).Take(limit).ToList();
    }

    private sealed class NoopSessionControlBridge : ISessionControlBridge
    {
        public Task SendPlayCommandAsync(
            string sessionId,
            Guid controllingUserId,
            IReadOnlyList<Guid> itemIds,
            MediaBrowser.Model.Session.PlayCommand command,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "trainer", "build", "dev", "export", "bundle"))
                && File.Exists(Path.Combine(dir.FullName, "server", "MelodyBrain.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate MelodyBrain repository root with dev bundle.");
    }
}
