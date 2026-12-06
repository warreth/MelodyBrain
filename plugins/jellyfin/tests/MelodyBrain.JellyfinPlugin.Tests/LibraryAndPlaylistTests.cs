using System.Text.Json;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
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
        public Guid UserId { get; } = Guid.NewGuid();

        public IReadOnlyList<JellyfinUserRef> GetUsers() => [new(UserId, "alice")];
        public IReadOnlyList<JellyfinAudioTrack> GetAllAudioTracks() => Tracks;
        public JellyfinAudioTrack? TryGetAudioTrack(Guid itemId) => Tracks.FirstOrDefault(t => t.Id == itemId);
        public IReadOnlyList<JellyfinPlaylistSummary> GetAllPlaylists() => Playlists;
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
        public List<HubLibrarySyncRequest> LibraryBatches { get; } = new();
        public List<HubPendingAction> ActionsToReturn { get; } = new();
        public List<(string ActionId, HubActionCompleteRequest Req)> Completions { get; } = new();

        public Task<HubHealthResponse?> CheckHealthAsync(string? overrideBaseUrl, CancellationToken cancellationToken)
            => Task.FromResult<HubHealthResponse?>(new HubHealthResponse { Status = "ok", ModelReady = true });

        public Task<bool> RegisterServerAsync(HubServerRegisterRequest request, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<HubLibrarySyncResponse?> SyncLibraryAsync(HubLibrarySyncRequest request, CancellationToken cancellationToken)
        {
            LibraryBatches.Add(request);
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
            => Task.FromResult<HubSimilarResponse?>(new HubSimilarResponse());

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
        bridge.Playlists.Add(new JellyfinPlaylistSummary(existingDailyId, "MelodyBrain - Daily Mix 1", bridge.UserId, Array.Empty<JellyfinAudioTrack>()));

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
        Assert.Equal("MelodyBrain - Discover Weekly", bridge.CreatedPlaylists[0].Name);
        Assert.Equal([t1], bridge.CreatedPlaylists[0].TrackIds);
        Assert.Single(bridge.ReplacedPlaylists);
        Assert.Equal(existingDailyId, bridge.ReplacedPlaylists[0].PlaylistId);
        Assert.Equal([t2], bridge.ReplacedPlaylists[0].TrackIds);
    }
}
