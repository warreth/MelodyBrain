using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using MelodyBrain.JellyfinPlugin.Configuration;
using MelodyBrain.JellyfinPlugin.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.JellyfinPlugin.Tests;

public sealed class LiveQueueOrchestratorTests
{
    private sealed class FakeSessionControl : ISessionControlBridge
    {
        public List<(string SessionId, Guid UserId, List<Guid> ItemIds, PlayCommand Command)> Commands { get; } = new();

        public Task SendPlayCommandAsync(
            string sessionId,
            Guid controllingUserId,
            IReadOnlyList<Guid> itemIds,
            PlayCommand command,
            CancellationToken cancellationToken)
        {
            Commands.Add((sessionId, controllingUserId, itemIds.ToList(), command));
            return Task.CompletedTask;
        }
    }

    private sealed class StubHubClient : IMelodyBrainClient
    {
        public HubPluginConfig? ConfigToReturn { get; set; } = new()
        {
            ServerId = "jellyfin",
            SmartQueueEnabled = true,
            SmartQueueTriggerPercent = 50,
            SmartQueueBatchSize = 3,
            SmartQueueFamiliarityMix = 60,
            SmartShuffleLiveEnabled = true,
            SmartShuffleInsertInterval = 2,
            SmartShuffleFamiliarityMix = 50,
        };
        public List<HubSimilarRequest> SimilarRequests { get; } = new();
        public List<HubClientActivityRequest> ActivityReports { get; } = new();
        public List<HubRecommendItem> ItemsToReturn { get; set; } = new();

        public Task<HubHealthResponse?> CheckHealthAsync(string? overrideBaseUrl, CancellationToken cancellationToken)
            => Task.FromResult<HubHealthResponse?>(new HubHealthResponse { Status = "ok", ModelReady = true });
        public Task<bool> RegisterServerAsync(HubServerRegisterRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SendHeartbeatAsync(HubServerRegisterRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<HubPluginConfig?> GetPluginConfigAsync(string serverId, CancellationToken cancellationToken) => Task.FromResult(ConfigToReturn);
        public Task<HubLibrarySyncResponse?> SyncLibraryAsync(HubLibrarySyncRequest request, CancellationToken cancellationToken) => Task.FromResult<HubLibrarySyncResponse?>(null);
        public Task<bool> DeleteLibraryItemsAsync(HubLibraryDeleteRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SyncPlaylistsAsync(HubPlaylistsSyncRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SyncFavoritesAsync(HubFavoritesSyncRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> SendEventAsync(HubEventInput input, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<HubSimilarResponse?> RecommendSimilarAsync(HubSimilarRequest request, CancellationToken cancellationToken)
        {
            SimilarRequests.Add(request);
            return Task.FromResult<HubSimilarResponse?>(new HubSimilarResponse { Items = ItemsToReturn });
        }
        public Task<HubPathResponse?> RecommendPathAsync(HubPathRequest request, CancellationToken cancellationToken) => Task.FromResult<HubPathResponse?>(null);
        public Task<HubMixResponse?> RecommendMixAsync(HubMixRequest request, CancellationToken cancellationToken) => Task.FromResult<HubMixResponse?>(null);
        public Task<HubPlaylistActionResponse?> ExtendPlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken) => Task.FromResult<HubPlaylistActionResponse?>(null);
        public Task<HubPlaylistActionResponse?> SmartShufflePlaylistAsync(HubPlaylistActionRequest request, CancellationToken cancellationToken) => Task.FromResult<HubPlaylistActionResponse?>(null);
        public Task<HubUndoResponse?> UndoPlaylistActionAsync(string snapshotId, CancellationToken cancellationToken) => Task.FromResult<HubUndoResponse?>(null);
        public Task<IReadOnlyList<HubPendingAction>> GetPendingActionsAsync(string serverId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<HubPendingAction>>(Array.Empty<HubPendingAction>());
        public Task<bool> CompleteActionAsync(string serverId, string actionId, HubActionCompleteRequest request, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> ReportClientActivityAsync(HubClientActivityRequest request, CancellationToken cancellationToken)
        {
            ActivityReports.Add(request);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task SmartQueue_AppendsViaPlayLast_Deduplicates_AndRespectsManualStop()
    {
        var userId = Guid.NewGuid();
        var currentId = Guid.NewGuid();
        var rec1 = Guid.NewGuid();
        var rec2 = Guid.NewGuid();
        var rec3 = Guid.NewGuid();

        var client = new StubHubClient
        {
            ItemsToReturn =
            [
                new HubRecommendItem { ServerItemId = currentId.ToString("N"), ArtistName = "Seed", Title = "Same" },
                new HubRecommendItem { ServerItemId = rec1.ToString("N"), ArtistName = "A", Title = "R1" },
                new HubRecommendItem { ServerItemId = rec2.ToString("N"), ArtistName = "B", Title = "R2" },
                new HubRecommendItem { ServerItemId = rec3.ToString("N"), ArtistName = "C", Title = "R3" },
            ],
        };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        // Below 50% threshold: does not trigger.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-1", userId, currentId, null, "Seed", "Track", 30, 100, false, true, false, [currentId], 0),
            CancellationToken.None,
            t0);
        Assert.Empty(control.Commands);

        // Past 50% threshold on controllable session: queues rec1..rec3 with PlayLast.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-1", userId, currentId, null, "Seed", "Track", 60, 100, false, true, false, [currentId], 0),
            CancellationToken.None,
            t0.AddSeconds(2));
        Assert.Single(control.Commands);
        Assert.Equal(PlayCommand.PlayLast, control.Commands[0].Command);
        Assert.Equal([rec1, rec2, rec3], control.Commands[0].ItemIds);

        // Repeat progress on same seed: deduplicated.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-1", userId, currentId, null, "Seed", "Track", 80, 100, false, true, false, [currentId], 0),
            CancellationToken.None,
            t0.AddSeconds(40));
        Assert.Single(control.Commands);

        // Uncontrollable session: ignored.
        var otherId = Guid.NewGuid();
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-nocontrol", userId, otherId, null, "Seed", "Track", 80, 100, false, false, false, [otherId], 0),
            CancellationToken.None,
            t0.AddSeconds(50));
        Assert.Single(control.Commands);

        // Manual stop sets 30s cooldown.
        orchestrator.OnPlaybackStopped("sess-1", playedToCompletion: false, t0.AddSeconds(60));
        var nextId = Guid.NewGuid();
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-1", userId, nextId, null, "Seed", "Next", 80, 100, false, true, false, [nextId], 0),
            CancellationToken.None,
            t0.AddSeconds(70));
        Assert.Single(control.Commands);
    }

    [Fact]
    public async Task SmartShuffle_InjectsEveryNTracks_AndEmbeddedIconIsValidPng()
    {
        var userId = Guid.NewGuid();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        var t3 = Guid.NewGuid();
        var injected = Guid.NewGuid();

        var client = new StubHubClient
        {
            ItemsToReturn = [new HubRecommendItem { ServerItemId = injected.ToString("N"), ArtistName = "X", Title = "Y" }],
        };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        var queue = new[] { t1, t2, t3 };
        // Track 1: counter=1 (< 2) -> no injection yet.
        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("sess-shuf", userId, t1, null, "A", "T1", 0, 100, false, true, true, queue, 0),
            CancellationToken.None,
            t0);
        Assert.Empty(control.Commands);

        // Track 2: counter=2 -> injects via PlayNext.
        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("sess-shuf", userId, t2, null, "B", "T2", 0, 100, false, true, true, queue, 1),
            CancellationToken.None,
            t0.AddSeconds(10));
        Assert.Single(control.Commands);
        Assert.Equal(PlayCommand.PlayNext, control.Commands[0].Command);
        Assert.Equal([injected], control.Commands[0].ItemIds);

        // Embedded icon resource in plugin assembly starts with PNG magic bytes.
        var asm = typeof(Plugin).Assembly;
        using var stream = asm.GetManifestResourceStream("MelodyBrain.JellyfinPlugin.assets.melodybrain-icon.png");
        Assert.NotNull(stream);
        var header = new byte[8];
        var read = stream!.Read(header, 0, header.Length);
        Assert.Equal(8, read);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header);
    }

    [Fact]
    public async Task FinampUpcomingOnlyQueue_UsesPlayNext_AndSendsServerItemId()
    {
        var userId = Guid.NewGuid();
        var currentShuffle = Guid.NewGuid();
        var currentQueue = Guid.NewGuid();
        var upcoming1 = Guid.NewGuid();
        var upcoming2 = Guid.NewGuid();
        var injected = Guid.NewGuid();
        var queued = Guid.NewGuid();

        var client = new StubHubClient
        {
            ConfigToReturn = new HubPluginConfig
            {
                ServerId = "jellyfin",
                SmartQueueEnabled = true,
                SmartQueueTriggerPercent = 10,
                SmartQueueBatchSize = 2,
                SmartQueueFamiliarityMix = 50,
                SmartShuffleLiveEnabled = true,
                SmartShuffleInsertInterval = 1,
                SmartShuffleFamiliarityMix = 50,
            },
            ItemsToReturn =
            [
                new HubRecommendItem { ServerItemId = injected.ToString("N"), ArtistName = "A", Title = "Injected" },
                new HubRecommendItem { ServerItemId = queued.ToString("N"), ArtistName = "B", Title = "Queued" },
            ],
        };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        // Finamp omits the current track from NowPlayingQueue, so QueueIndex is -1 while upcoming items remain.
        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("finamp-1", userId, currentShuffle, null, "Artist", "Track", 0, 100, false, true, true, [upcoming1, upcoming2], -1),
            CancellationToken.None,
            t0);

        Assert.Single(control.Commands);
        Assert.Equal(PlayCommand.PlayNext, control.Commands[0].Command);
        Assert.Equal(currentShuffle.ToString("N"), client.SimilarRequests[0].Seed!.ServerItemId);

        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("finamp-2", userId, currentQueue, null, "Artist", "FinalTrack", 50, 100, false, true, false, Array.Empty<Guid>(), -1),
            CancellationToken.None,
            t0.AddSeconds(30));

        Assert.Equal(2, control.Commands.Count);
        Assert.Equal(PlayCommand.PlayLast, control.Commands[1].Command);
        Assert.Equal(currentQueue.ToString("N"), client.SimilarRequests[1].Seed!.ServerItemId);
    }

    [Fact]
    public void ResolveQueueIndex_IgnoresSharedPlaylistItemId_AndPrefersExactDuplicateMatch()
    {
        var trackA = Guid.NewGuid();
        var trackB = Guid.NewGuid();
        var playingNow = Guid.NewGuid();

        // Finamp omits the active track from NowPlayingQueue and labels queued items "queue".
        IReadOnlyList<QueueItem> sharedQueue =
        [
            new QueueItem { Id = trackA, PlaylistItemId = "queue" },
            new QueueItem { Id = trackB, PlaylistItemId = "queue" },
        ];
        Assert.Equal(-1, MelodyBrainEventHostedService.ResolveQueueIndex(sharedQueue, playingNow, "queue"));

        // Duplicate tracks with distinct PlaylistItemIds select the active entry.
        IReadOnlyList<QueueItem> duplicatedQueue =
        [
            new QueueItem { Id = trackA, PlaylistItemId = "entry-1" },
            new QueueItem { Id = trackB, PlaylistItemId = "entry-2" },
            new QueueItem { Id = trackA, PlaylistItemId = "entry-3" },
        ];
        Assert.Equal(2, MelodyBrainEventHostedService.ResolveQueueIndex(duplicatedQueue, trackA, "entry-3"));

        // Falls back to matching Audio.Id when PlaylistItemId differs from queued entries.
        Assert.Equal(0, MelodyBrainEventHostedService.ResolveQueueIndex(duplicatedQueue, trackA, "unmatched"));
    }

    [Fact]
    public async Task SmartShuffleAndQueue_SendExcludedQueueAndRecentIds()
    {
        var userId = Guid.NewGuid();
        var played1 = Guid.NewGuid();
        var current = Guid.NewGuid();
        var queued = Guid.NewGuid();
        var fresh = Guid.NewGuid();

        var client = new StubHubClient
        {
            ConfigToReturn = new HubPluginConfig
            {
                ServerId = "jellyfin",
                SmartQueueEnabled = true,
                SmartQueueTriggerPercent = 50,
                SmartQueueBatchSize = 2,
                SmartShuffleLiveEnabled = true,
                SmartShuffleInsertInterval = 2,
            },
            ItemsToReturn =
            [
                new HubRecommendItem { ServerItemId = played1.ToString("N"), ArtistName = "A", Title = "Played" },
                new HubRecommendItem { ServerItemId = queued.ToString("N"), ArtistName = "B", Title = "Queued" },
                new HubRecommendItem { ServerItemId = fresh.ToString("N"), ArtistName = "C", Title = "Fresh" },
            ],
        };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        var queue = new[] { played1, current, queued };

        // Start track 1 (records played1 as recent, counter=1).
        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("sess-ex", userId, played1, null, "A", "Played", 0, 100, false, true, true, queue, 0, "Jellyfin Web", "dev-web"),
            CancellationToken.None,
            t0);
        // Start track 2 (counter=2 -> triggers Smart Shuffle).
        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("sess-ex", userId, current, null, "B", "Current", 0, 100, false, true, true, queue, 1, "Jellyfin Web", "dev-web"),
            CancellationToken.None,
            t0.AddSeconds(5));

        Assert.Single(client.SimilarRequests);
        Assert.True(client.SimilarRequests[0].ExcludeRecentPlayed);
        Assert.Contains(played1.ToString("N"), client.SimilarRequests[0].ExcludeServerItemIds!);
        Assert.Contains(current.ToString("N"), client.SimilarRequests[0].ExcludeServerItemIds!);
        Assert.Contains(queued.ToString("N"), client.SimilarRequests[0].ExcludeServerItemIds!);
        Assert.Single(control.Commands);
        Assert.Equal([fresh], control.Commands[0].ItemIds);
    }

    [Fact]
    public async Task ExternalAudioMuseActivity_SuppressesServerSmartQueueForThatDeviceOnly()
    {
        var userId = Guid.NewGuid();
        var finampSeed = Guid.NewGuid();
        var webSeed = Guid.NewGuid();
        var rec = Guid.NewGuid();

        var client = new StubHubClient
        {
            ItemsToReturn = [new HubRecommendItem { ServerItemId = rec.ToString("N"), ArtistName = "A", Title = "Rec" }],
        };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        orchestrator.RecordExternalQueueClientActivity(userId, "dev-finamp", "Finamp", "audiomuse_similar_tracks", t0);

        Assert.True(orchestrator.IsExternalQueueClientActive(userId, "dev-finamp", "Finamp", t0.AddMinutes(10)));
        Assert.False(orchestrator.IsExternalQueueClientActive(userId, "dev-web", "Jellyfin Web", t0.AddMinutes(10)));

        // Finamp session must be suppressed to avoid double Smart Queue.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-finamp", userId, finampSeed, null, "A", "T", 80, 100, false, true, false, [finampSeed], 0, "Finamp", "dev-finamp"),
            CancellationToken.None,
            t0.AddMinutes(5));
        Assert.Empty(control.Commands);
        Assert.Empty(client.SimilarRequests);

        // Jellyfin Web session still gets server-side Smart Queue.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-web", userId, webSeed, null, "A", "T2", 80, 100, false, true, false, [webSeed], 0, "Jellyfin Web", "dev-web"),
            CancellationToken.None,
            t0.AddMinutes(6));
        Assert.Single(control.Commands);
        Assert.Equal([rec], control.Commands[0].ItemIds);
    }

    [Fact]
    public async Task SmartQueue_ClearsSeedOnEmptyResponse_AndPausesWhenClientIgnoresPlayLast()
    {
        var userId = Guid.NewGuid();
        var seed1 = Guid.NewGuid();
        var seed2 = Guid.NewGuid();
        var rec1 = Guid.NewGuid();

        var client = new StubHubClient { ItemsToReturn = [] };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        // Empty response must NOT latch seed1 permanently.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-ign", userId, seed1, null, "A", "S1", 80, 100, false, true, false, [seed1], 0, "Finamp", "dev-ign"),
            CancellationToken.None,
            t0);
        Assert.Empty(control.Commands);

        // Retry with real item succeeds now.
        client.ItemsToReturn = [new HubRecommendItem { ServerItemId = rec1.ToString("N"), ArtistName = "R", Title = "1" }];
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-ign", userId, seed1, null, "A", "S1", 85, 100, false, true, false, [seed1], 0, "Finamp", "dev-ign"),
            CancellationToken.None,
            t0.AddSeconds(25));
        Assert.Single(control.Commands);
        Assert.Equal(PlayCommand.PlayLast, control.Commands[0].Command);

        // First track change still reporting 0 remaining counts as 1 ignore (does not pause yet).
        var rec2 = Guid.NewGuid();
        var seed3 = Guid.NewGuid();
        client.ItemsToReturn = [new HubRecommendItem { ServerItemId = rec2.ToString("N"), ArtistName = "R", Title = "2" }];
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-ign", userId, seed2, null, "B", "S2", 80, 100, false, true, false, [seed2], 0, "Finamp", "dev-ign"),
            CancellationToken.None,
            t0.AddSeconds(60));
        Assert.Equal(2, control.Commands.Count);
        Assert.False(orchestrator.TryGetIgnoredPlayLastDevice(userId, "dev-ign", "Finamp", out _, t0.AddSeconds(65)));
        Assert.False(orchestrator.IsExternalQueueClientActive(userId, "dev-ign", "Finamp", t0.AddSeconds(65)));

        // Second consecutive ignored PlayLast pauses Smart Queue without marking client radio active.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-ign", userId, seed3, null, "C", "S3", 80, 100, false, true, false, [seed3], 0, "Finamp", "dev-ign"),
            CancellationToken.None,
            t0.AddSeconds(95));
        Assert.Equal(2, control.Commands.Count);
        Assert.True(orchestrator.TryGetIgnoredPlayLastDevice(userId, "dev-ign", "Finamp", out var ignoredRec, t0.AddSeconds(100)));
        Assert.Equal("ignored_play_last", ignoredRec.Source);
        Assert.False(orchestrator.IsExternalQueueClientActive(userId, "dev-ign", "Finamp", t0.AddSeconds(100)));
    }

    [Fact]
    public async Task ExternalClientRadio_PausesLiveSmartShuffle_AndLabelsRealSource()
    {
        var userId = Guid.NewGuid();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        var t3 = Guid.NewGuid();
        var rec = Guid.NewGuid();

        var client = new StubHubClient
        {
            ConfigToReturn = new HubPluginConfig
            {
                ServerId = "jellyfin",
                SmartQueueEnabled = true,
                SmartQueueTriggerPercent = 50,
                SmartQueueBatchSize = 2,
                SmartShuffleLiveEnabled = true,
                SmartShuffleInsertInterval = 1,
            },
            ItemsToReturn = [new HubRecommendItem { ServerItemId = rec.ToString("N"), ArtistName = "A", Title = "Rec" }],
        };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        orchestrator.RecordExternalQueueClientActivity(userId, "dev-finamp", "Finamp", "finamp_radio_similar", t0);

        // Live Smart Shuffle must pause when Finamp Radio (Similar) is active.
        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("sess-shuf", userId, t1, null, "A", "T1", 0, 100, false, true, true, [t1, t2, t3], 0, "Finamp", "dev-finamp"),
            CancellationToken.None,
            t0.AddMinutes(2));
        Assert.Empty(control.Commands);
        Assert.Empty(client.SimilarRequests);
        Assert.Contains(client.ActivityReports, r => r.Summary.Contains("Finamp Radio (Similar)", StringComparison.Ordinal));

        // Smart Queue deferred message must also reflect the real source rather than hardcoded AudioMuseAI.
        await orchestrator.OnPlaybackProgressAsync(
            new SessionPlaybackSnapshot("sess-shuf", userId, t1, null, "A", "T1", 80, 100, false, true, false, [t1], 0, "Finamp", "dev-finamp"),
            CancellationToken.None,
            t0.AddMinutes(5));
        Assert.Empty(control.Commands);
        Assert.Contains(client.ActivityReports, r => r.Source == "smart_queue_live" && r.Summary.Contains("Finamp Radio (Similar)", StringComparison.Ordinal));
    }

    [Fact]
    public void ContinuousInstantMixChain_RecognizesChainedSeedOnlyWithinWindow()
    {
        var userId = Guid.NewGuid();
        var seedA = Guid.NewGuid();
        var seedB = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        var client = new StubHubClient();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            new FakeSessionControl(),
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        orchestrator.RecordExternalRecommendations(userId, "dev-finamp", "Finamp", [seedB], t0);

        Assert.True(orchestrator.IsChainedInstantMixSeed(userId, "dev-finamp", "Finamp", seedB, t0.AddMinutes(5)));
        Assert.False(orchestrator.IsChainedInstantMixSeed(userId, "dev-finamp", "Finamp", seedA, t0.AddSeconds(5)));
        Assert.False(orchestrator.IsChainedInstantMixSeed(userId, "dev-finamp", "Finamp", unrelated, t0.AddSeconds(5)));
        Assert.False(orchestrator.IsChainedInstantMixSeed(userId, "dev-finamp", "Finamp", seedB, t0.AddMinutes(16)));
    }

    [Fact]
    public async Task IgnoredPlayLast_NeverPausesLiveSmartShuffle_AndRequiresTwoConsecutiveIgnores()
    {
        var userId = Guid.NewGuid();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        var t3 = Guid.NewGuid();
        var rec = Guid.NewGuid();

        var client = new StubHubClient
        {
            ConfigToReturn = new HubPluginConfig
            {
                ServerId = "jellyfin",
                SmartQueueEnabled = true,
                SmartQueueTriggerPercent = 50,
                SmartQueueBatchSize = 2,
                SmartShuffleLiveEnabled = true,
                SmartShuffleInsertInterval = 1,
            },
            ItemsToReturn = [new HubRecommendItem { ServerItemId = rec.ToString("N"), ArtistName = "A", Title = "Rec" }],
        };
        var control = new FakeSessionControl();
        var orchestrator = new LiveQueueOrchestrator(
            client,
            control,
            () => new PluginConfiguration(),
            NullLogger<LiveQueueOrchestrator>.Instance);

        var t0 = DateTimeOffset.UtcNow;
        orchestrator.RecordExternalQueueClientActivity(userId, "dev-1", "Finamp", "ignored_play_last", t0);

        // Live Smart Shuffle must NOT be paused by ignored_play_last.
        Assert.False(orchestrator.IsExternalQueueClientActive(userId, "dev-1", "Finamp", t0.AddMinutes(1)));
        Assert.True(orchestrator.TryGetIgnoredPlayLastDevice(userId, "dev-1", "Finamp", out _, t0.AddMinutes(1)));

        await orchestrator.OnPlaybackStartAsync(
            new SessionPlaybackSnapshot("sess-1", userId, t1, null, "A", "T1", 0, 100, false, true, true, [t1, t2, t3], 0, "Finamp", "dev-1"),
            CancellationToken.None,
            t0.AddMinutes(1));
        Assert.Single(control.Commands);
    }
}
