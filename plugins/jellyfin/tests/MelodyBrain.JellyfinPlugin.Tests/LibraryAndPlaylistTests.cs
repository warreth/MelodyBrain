using System.Security.Claims;
using System.Text.Json;
using MediaBrowser.Common.Api;
using MelodyBrain.JellyfinPlugin.Api;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.JellyfinPlugin.Tests;

public sealed class LibraryAndPlaylistTests
{
    private sealed class FakeJellyfinBridge : IJellyfinBridge
    {
        public List<JellyfinAudioTrack> Tracks { get; } = new();
        public List<JellyfinPlaylistSummary> Playlists { get; } = new();
        public List<(string Name, Guid UserId, List<Guid> TrackIds)> CreatedPlaylists { get; } = new();
        public List<(Guid PlaylistId, List<Guid> TrackIds)> ReplacedPlaylists { get; } = new();
        public List<Guid> DeletedPlaylistContainers { get; } = new();
        public int FullPlaylistCalls { get; private set; }
        public int HeaderPlaylistCalls { get; private set; }
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid OtherUserId { get; } = Guid.NewGuid();
        public HashSet<Guid> AdminUsers { get; } = new();
        public HashSet<Guid> EditablePlaylistIds { get; } = new();

        public IReadOnlyList<JellyfinUserRef> GetUsers() => [new(UserId, "alice")];
        public bool IsUserAdmin(Guid userId) => AdminUsers.Contains(userId);
        public IReadOnlyList<JellyfinAudioTrack> GetAllAudioTracks() => Tracks;
        public JellyfinAudioTrack? TryGetAudioTrack(Guid itemId) => Tracks.FirstOrDefault(t => t.Id == itemId);
        public IReadOnlyList<JellyfinPlaylistSummary> GetAllPlaylists()
        {
            FullPlaylistCalls++;
            return Playlists;
        }
        public IReadOnlyList<JellyfinPlaylistSummary> GetPlaylistsForUser(Guid userId)
        {
            FullPlaylistCalls++;
            return Playlists.Where(p => p.OwnerUserId == userId || EditablePlaylistIds.Contains(p.Id)).ToList();
        }
        public IReadOnlyList<JellyfinPlaylistHeader> GetAllPlaylistHeaders()
        {
            HeaderPlaylistCalls++;
            return Playlists.Select(p => new JellyfinPlaylistHeader(p.Id, p.Name, p.OwnerUserId, p.Tracks.Count)).ToList();
        }
        public IReadOnlyList<JellyfinPlaylistHeader> GetPlaylistHeadersForUser(Guid userId)
        {
            HeaderPlaylistCalls++;
            return Playlists
                .Where(p => p.OwnerUserId == userId || EditablePlaylistIds.Contains(p.Id))
                .Select(p => new JellyfinPlaylistHeader(p.Id, p.Name, p.OwnerUserId, p.Tracks.Count))
                .ToList();
        }
        public bool CanUserAccessPlaylist(Guid playlistId, Guid userId, bool requireEdit)
        {
            var pl = GetPlaylist(playlistId);
            if (pl is null || userId == Guid.Empty) return false;
            if (pl.OwnerUserId == userId) return true;
            return !requireEdit && EditablePlaylistIds.Contains(playlistId);
        }
        public JellyfinPlaylistSummary? GetPlaylist(Guid playlistId) => Playlists.FirstOrDefault(p => p.Id == playlistId);
        public IReadOnlyList<JellyfinAudioTrack> GetFavoriteAudioTracks(Guid userId) => Tracks.Take(1).ToList();

        public Task<string?> CreatePlaylistAsync(string name, Guid userId, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken)
        {
            CreatedPlaylists.Add((name, userId, trackIds.ToList()));
            return Task.FromResult<string?>(Guid.NewGuid().ToString("N"));
        }

        public Task ReplacePlaylistTracksAsync(Guid playlistId, IReadOnlyList<Guid> trackIds, CancellationToken cancellationToken)
        {
            ReplacedPlaylists.Add((playlistId, trackIds.ToList()));
            return Task.CompletedTask;
        }

        public bool DeletePlaylistOnly(Guid playlistId)
        {
            DeletedPlaylistContainers.Add(playlistId);
            return true;
        }
    }

    private sealed class FakeHubClient : IMelodyBrainClient
    {
        public List<HubServerRegisterRequest> RegisteredServers { get; } = new();
        public List<HubLibrarySyncRequest> LibraryBatches { get; } = new();
        public List<HubPendingAction> ActionsToReturn { get; } = new();
        public List<(string ActionId, HubActionCompleteRequest Req)> Completions { get; } = new();
        public List<HubSimilarRequest> SimilarRequests { get; } = new();
        public bool FailFirstLibraryBatch { get; set; }

        public Task<HubHealthResponse?> CheckHealthAsync(string? overrideBaseUrl, CancellationToken cancellationToken)
            => Task.FromResult<HubHealthResponse?>(new HubHealthResponse { Status = "ok", ModelReady = true });

        public Task<bool> RegisterServerAsync(HubServerRegisterRequest request, CancellationToken cancellationToken)
        {
            RegisteredServers.Add(request);
            return Task.FromResult(true);
        }

        public Task<bool> SendHeartbeatAsync(HubServerRegisterRequest request, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<HubPluginConfig?> GetPluginConfigAsync(string serverId, CancellationToken cancellationToken)
            => Task.FromResult<HubPluginConfig?>(new HubPluginConfig { ServerId = serverId });

        public Task<HubLibrarySyncResponse?> SyncLibraryAsync(HubLibrarySyncRequest request, CancellationToken cancellationToken)
        {
            LibraryBatches.Add(request);
            if (FailFirstLibraryBatch && request.ReplaceAll)
            {
                return Task.FromResult<HubLibrarySyncResponse?>(null);
            }
            return Task.FromResult<HubLibrarySyncResponse?>(new HubLibrarySyncResponse
            {
                ServerId = request.ServerId,
                Total = request.Items.Count,
                Matched = request.Items.Count,
            });
        }

        public Task<bool> DeleteLibraryItemsAsync(HubLibraryDeleteRequest request, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<bool> SyncPlaylistsAsync(HubPlaylistsSyncRequest request, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<bool> SyncFavoritesAsync(HubFavoritesSyncRequest request, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<bool> SendEventAsync(HubEventInput input, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<HubSimilarResponse?> RecommendSimilarAsync(HubSimilarRequest request, CancellationToken cancellationToken)
        {
            SimilarRequests.Add(request);
            return Task.FromResult<HubSimilarResponse?>(new HubSimilarResponse());
        }

        public Task<HubPathResponse?> RecommendPathAsync(HubPathRequest request, CancellationToken cancellationToken)
            => Task.FromResult<HubPathResponse?>(new HubPathResponse());

        public Task<HubMixResponse?> RecommendMixAsync(HubMixRequest request, CancellationToken cancellationToken)
            => Task.FromResult(MixResponseToReturn);

        public HubMixResponse? MixResponseToReturn { get; set; } = new HubMixResponse();

        public Task<HubPlaylistActionResponse?> ExtendPlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken)
            => Task.FromResult<HubPlaylistActionResponse?>(null);

        public Task<HubPlaylistActionResponse?> SmartShufflePlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken)
            => Task.FromResult<HubPlaylistActionResponse?>(null);

        public Task<HubUndoResponse?> UndoPlaylistActionAsync(string snapshotId, CancellationToken cancellationToken)
            => Task.FromResult<HubUndoResponse?>(null);

        public Task<IReadOnlyList<HubPendingAction>> GetPendingActionsAsync(string serverId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<HubPendingAction>>(ActionsToReturn);

        public Task<bool> CompleteActionAsync(string serverId, string actionId, HubActionCompleteRequest request, CancellationToken cancellationToken)
        {
            Completions.Add((actionId, request));
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task SyncAllBatchesTracksWithoutAnyFilesystemOrRefreshSideEffects()
    {
        var bridge = new FakeJellyfinBridge();
        for (var i = 0; i < 65; i++)
        {
            bridge.Tracks.Add(new JellyfinAudioTrack(Guid.NewGuid(), $"Track {i}", "Artist", "Album", 2020, 210, null));
        }

        var client = new FakeHubClient();
        var coordinator = new LibrarySyncCoordinator(
            bridge,
            client,
            () => new PluginConfiguration { SyncBatchSize = 50 },
            NullLogger<LibrarySyncCoordinator>.Instance);

        var summary = await coordinator.SyncAllAsync(CancellationToken.None);
        Assert.Equal(65, summary.TracksSynced);
        Assert.Equal(2, client.LibraryBatches.Count);
        Assert.True(client.LibraryBatches[0].ReplaceAll);
        Assert.False(client.LibraryBatches[1].ReplaceAll);
        var registered = Assert.Single(client.RegisteredServers);
        Assert.Contains("smart_queue", registered.Capabilities);
        Assert.Contains("smart_shuffle_live", registered.Capabilities);
    }

    [Fact]
    public async Task PendingActionApplierHandlesCreateReplaceAndDeleteSafely()
    {
        var bridge = new FakeJellyfinBridge();
        var existingPlId = Guid.NewGuid();
        var copyDelId = Guid.NewGuid();
        var track1 = Guid.NewGuid();
        var track2 = Guid.NewGuid();

        bridge.Playlists.Add(new JellyfinPlaylistSummary(existingPlId, "Evening Mix", bridge.UserId, Array.Empty<JellyfinAudioTrack>()));

        var client = new FakeHubClient();
        client.ActionsToReturn.AddRange(
        [
            new HubPendingAction
            {
                Id = "a1",
                ActionType = "create_playlist",
                Payload = JsonDocument.Parse($$"""{"sourcePlaylistId":"{{existingPlId:N}}","name":"Evening Mix (Extended)","trackIds":["{{track1:N}}","{{track2:N}}"]}""").RootElement,
            },
            new HubPendingAction
            {
                Id = "a2",
                ActionType = "replace_playlist_tracks",
                Payload = JsonDocument.Parse($$"""{"playlistId":"{{existingPlId:N}}","trackIds":["{{track2:N}}"]}""").RootElement,
            },
            new HubPendingAction
            {
                Id = "a3",
                ActionType = "delete_playlist",
                Payload = JsonDocument.Parse($$"""{"playlistId":"{{copyDelId:N}}"}""").RootElement,
            },
        ]);

        var applier = new PlaylistActionApplier(
            bridge,
            client,
            () => new PluginConfiguration(),
            NullLogger<PlaylistActionApplier>.Instance);

        var applied = await applier.ProcessPendingActionsAsync(CancellationToken.None);
        Assert.Equal(3, applied);
        Assert.Single(bridge.CreatedPlaylists);
        Assert.Equal("Evening Mix (Extended)", bridge.CreatedPlaylists[0].Name);
        Assert.Single(bridge.ReplacedPlaylists);
        Assert.Equal(existingPlId, bridge.ReplacedPlaylists[0].PlaylistId);
        Assert.Single(bridge.DeletedPlaylistContainers);
        Assert.Equal(copyDelId, bridge.DeletedPlaylistContainers[0]);
        Assert.Equal(3, client.Completions.Count);
        Assert.All(client.Completions, c => Assert.True(c.Req.Ok));
    }

    [Fact]
    public async Task RefreshScheduledMixesCreatesAndUpdatesPlaylistsSafely()
    {
        var bridge = new FakeJellyfinBridge();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        var existingDailyId = Guid.NewGuid();
        bridge.Playlists.Add(new JellyfinPlaylistSummary(existingDailyId, "MelodyBrain Daily Mix 1", bridge.UserId, Array.Empty<JellyfinAudioTrack>()));

        var client = new FakeHubClient
        {
            MixResponseToReturn = new HubMixResponse
            {
                Items =
                [
                    new HubRecommendItem { InLibrary = true, ServerItemId = t1.ToString("N"), Title = "Track 1" },
                    new HubRecommendItem { InLibrary = false, ServerItemId = null, Title = "Missing Track" },
                ],
                Mixes =
                [
                    new HubDailyMixDto
                    {
                        Name = "Daily Mix 1",
                        Cluster = 0,
                        Items = [new HubRecommendItem { InLibrary = true, ServerItemId = t2.ToString("N"), Title = "Track 2" }],
                    },
                ],
            },
        };

        var applier = new PlaylistActionApplier(
            bridge,
            client,
            () => new PluginConfiguration { AutoSyncScheduledMixes = true },
            NullLogger<PlaylistActionApplier>.Instance);

        var updated = await applier.RefreshScheduledMixesAsync(CancellationToken.None);
        Assert.Equal(2, updated);
        Assert.Single(bridge.CreatedPlaylists);
        Assert.Equal("MelodyBrain Discover Weekly", bridge.CreatedPlaylists[0].Name);
        Assert.Equal([t1], bridge.CreatedPlaylists[0].TrackIds);
        Assert.Single(bridge.ReplacedPlaylists);
        Assert.Equal(existingDailyId, bridge.ReplacedPlaylists[0].PlaylistId);
        Assert.Equal([t2], bridge.ReplacedPlaylists[0].TrackIds);
    }

    [Fact]
    public async Task UpsertPlaylistActionCreatesNewOrUpdatesExistingPlaylist()
    {
        var bridge = new FakeJellyfinBridge();
        var existingId = Guid.NewGuid();
        var track1 = Guid.NewGuid();
        var track2 = Guid.NewGuid();
        bridge.Playlists.Add(new JellyfinPlaylistSummary(existingId, "MelodyBrain Discover Weekly", bridge.UserId, Array.Empty<JellyfinAudioTrack>()));

        var client = new FakeHubClient();
        client.ActionsToReturn.AddRange(
        [
            new HubPendingAction
            {
                Id = "u1",
                ActionType = "upsert_playlist",
                Payload = JsonDocument.Parse($$"""{"name":"MelodyBrain Discover Weekly","trackIds":["{{track1:N}}"]}""").RootElement,
            },
            new HubPendingAction
            {
                Id = "u2",
                ActionType = "upsert_playlist",
                Payload = JsonDocument.Parse($$"""{"name":"MelodyBrain Daily Mix 1","trackIds":["{{track2:N}}"]}""").RootElement,
            },
        ]);

        var applier = new PlaylistActionApplier(
            bridge,
            client,
            () => new PluginConfiguration(),
            NullLogger<PlaylistActionApplier>.Instance);

        var applied = await applier.ProcessPendingActionsAsync(CancellationToken.None);
        Assert.Equal(2, applied);
        Assert.Single(bridge.ReplacedPlaylists);
        Assert.Equal(existingId, bridge.ReplacedPlaylists[0].PlaylistId);
        Assert.Equal([track1], bridge.ReplacedPlaylists[0].TrackIds);
        Assert.Single(bridge.CreatedPlaylists);
        Assert.Equal("MelodyBrain Daily Mix 1", bridge.CreatedPlaylists[0].Name);
        Assert.Equal([track2], bridge.CreatedPlaylists[0].TrackIds);
    }

    [Fact]
    public async Task SyncAllAbortsWhenInitialReplaceAllBatchFails()
    {
        var bridge = new FakeJellyfinBridge();
        for (var i = 0; i < 65; i++)
        {
            bridge.Tracks.Add(new JellyfinAudioTrack(Guid.NewGuid(), $"Track {i}", "Artist", "Album", 2020, 210, null));
        }

        var client = new FakeHubClient { FailFirstLibraryBatch = true };
        var coordinator = new LibrarySyncCoordinator(
            bridge,
            client,
            () => new PluginConfiguration { SyncBatchSize = 50 },
            NullLogger<LibrarySyncCoordinator>.Instance);

        var summary = await coordinator.SyncAllAsync(CancellationToken.None);
        Assert.Equal(0, summary.TracksSynced);
        Assert.Single(client.LibraryBatches);
    }

    [Fact]
    public async Task ControllerEnforcesElevationAndPerUserIsolation()
    {
        var bridge = new FakeJellyfinBridge();
        var otherPlaylistId = Guid.NewGuid();
        var ownPlaylistId = Guid.NewGuid();
        var trackId = Guid.NewGuid();
        bridge.Tracks.Add(new JellyfinAudioTrack(trackId, "Song", "Artist", "Album", 2024, 180, null));
        bridge.Playlists.Add(new JellyfinPlaylistSummary(ownPlaylistId, "Alice Mix", bridge.UserId, Array.Empty<JellyfinAudioTrack>()));
        bridge.Playlists.Add(new JellyfinPlaylistSummary(otherPlaylistId, "Bob Mix", bridge.OtherUserId, Array.Empty<JellyfinAudioTrack>()));

        var client = new FakeHubClient();
        var sync = new LibrarySyncCoordinator(bridge, client, () => new PluginConfiguration(), NullLogger<LibrarySyncCoordinator>.Instance);
        var applier = new PlaylistActionApplier(bridge, client, () => new PluginConfiguration(), NullLogger<PlaylistActionApplier>.Instance);
        var controller = new MelodyBrainPluginController(client, bridge, sync, applier, () => new PluginConfiguration());

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("Jellyfin-UserId", bridge.UserId.ToString("N")),
                ], "TestAuth")),
            },
        };

        // Elevation policies declared on admin routes
        foreach (var methodName in new[] { "GetStatus", "TestConnection", "SyncNow", "GetSyncStatus" })
        {
            var attr = typeof(MelodyBrainPluginController).GetMethod(methodName)!
                .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
                .Cast<AuthorizeAttribute>()
                .FirstOrDefault();
            Assert.NotNull(attr);
            Assert.Equal(Policies.RequiresElevation, attr!.Policy);
        }

        // SSRF scheme validation on TestConnection
        var badScheme = await controller.TestConnection(
            new MelodyBrainPluginController.TestConnectionRequest { MelodyBrainUrl = "file:///etc/passwd" },
            CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badScheme.Result);

        // Non-admin ListPlaylists only sees Alice's playlist and uses header-only bridge path
        var listRes = Assert.IsType<OkObjectResult>(controller.ListPlaylists().Result);
        var serialized = JsonSerializer.Serialize(listRes.Value);
        Assert.Contains("Alice Mix", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Bob Mix", serialized, StringComparison.Ordinal);
        Assert.Equal(0, bridge.FullPlaylistCalls);
        Assert.Equal(1, bridge.HeaderPlaylistCalls);

        // Non-admin ExtendPlaylist and UndoPlaylist on Bob's playlist return Forbid
        var extendForbidden = await controller.ExtendPlaylist(
            otherPlaylistId.ToString("N"),
            new MelodyBrainPluginController.PlaylistActionInput { Mode = "update_existing" },
            CancellationToken.None);
        Assert.IsType<ForbidResult>(extendForbidden.Result);

        var undoForbidden = await controller.UndoPlaylist(otherPlaylistId.ToString("N"), "snap-1", CancellationToken.None);
        Assert.IsType<ForbidResult>(undoForbidden.Result);

        // Non-admin GetSimilar ignores spoofed userId and uses callerId
        await controller.GetSimilar(trackId, bridge.OtherUserId, 10, CancellationToken.None);
        var simReq = Assert.Single(client.SimilarRequests);
        Assert.Equal(bridge.UserId.ToString("N"), simReq.UserId);
    }

    [Fact]
    public async Task SyncNow_BackgroundMode_ReturnsAcceptedAndRecordsSyncStatus()
    {
        var bridge = new FakeJellyfinBridge();
        bridge.Tracks.Add(new JellyfinAudioTrack(Guid.NewGuid(), "Track A", "Artist A", "Album A", 2024, 180, null));
        var client = new FakeHubClient();
        var sync = new LibrarySyncCoordinator(bridge, client, () => new PluginConfiguration(), NullLogger<LibrarySyncCoordinator>.Instance);
        var applier = new PlaylistActionApplier(bridge, client, () => new PluginConfiguration(), NullLogger<PlaylistActionApplier>.Instance);
        var controller = new MelodyBrainPluginController(client, bridge, sync, applier, () => new PluginConfiguration());

        var res = await controller.SyncNow(CancellationToken.None, background: true);
        Assert.IsType<AcceptedResult>(res.Result);

        SyncStatusSnapshot snap = sync.GetStatus();
        for (var i = 0; i < 40 && snap.IsRunning; i++)
        {
            await Task.Delay(25);
            snap = sync.GetStatus();
        }
        Assert.False(snap.IsRunning);
        Assert.NotNull(snap.LastSummary);
        Assert.Equal(1, snap.LastSummary!.TracksSynced);
        Assert.Null(snap.LastError);

        var statusResult = Assert.IsType<OkObjectResult>(controller.GetSyncStatus().Result);
        var returnedStatus = Assert.IsType<SyncStatusSnapshot>(statusResult.Value);
        Assert.Equal(1, returnedStatus.LastSummary!.TracksSynced);
    }
}
