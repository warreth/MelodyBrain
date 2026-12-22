using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBrain.Api.Tests;

public sealed class HubApiTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public HubApiTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task HealthStatusAndServerRegistration_WorkWithoutApiKeys()
    {
        var health = await _client.GetAsync("/api/v1/health");
        health.EnsureSuccessStatusCode();
        using (var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.True(doc.RootElement.GetProperty("modelReady").GetBoolean());
        }

        var reg = await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = "jf-main",
            ServerType = "jellyfin",
            ServerName = "Home Jellyfin",
            PluginVersion = "1.0.0",
            Capabilities = ["library_sync", "playlist_write", "playback_events"],
        });
        reg.EnsureSuccessStatusCode();

        var regNav = await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = "nd-main",
            ServerType = "navidrome",
            ServerName = "Home Navidrome",
            PluginVersion = "1.0.0",
            Capabilities = ["library_sync"],
        });
        regNav.EnsureSuccessStatusCode();

        var status = await _client.GetFromJsonAsync<HubStatusResponse>("/api/v1/status");
        Assert.NotNull(status);
        Assert.True(status!.ModelReady);
        Assert.Equal("lite", status.ActiveTier);
        Assert.Contains(status.Servers, s => s.ServerId == "jf-main" && s.ServerType == "jellyfin");
        Assert.Contains(status.Servers, s => s.ServerId == "nd-main" && s.ServerType == "navidrome");
    }

    [Fact]
    public async Task LibrarySyncAndIncrementalItemUpsertAndDelete_Work()
    {
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = "nd-lib",
            ServerType = "navidrome",
            ServerName = "Library Test Navidrome",
        });

        var syncRes = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = "nd-lib",
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "nd-94", Artist = "Daft Punk", Title = "One More Time" },
                new HubLibraryItemInput { ServerItemId = "nd-missing", Artist = "Unknown Artist XYZ", Title = "Missing Track 999" },
            ],
        });
        syncRes.EnsureSuccessStatusCode();
        var sync = await syncRes.Content.ReadFromJsonAsync<HubLibrarySyncResponse>();
        Assert.NotNull(sync);
        Assert.Equal(2, sync!.Total);
        Assert.Equal(1, sync.Matched);
        Assert.Equal(1, sync.Unmatched);

        var addRes = await _client.PostAsJsonAsync("/api/v1/library/items", new HubLibrarySyncRequest
        {
            ServerId = "nd-lib",
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "nd-64", Artist = "Daft Punk", Title = "Harder, Better, Faster, Stronger" },
            ],
        });
        addRes.EnsureSuccessStatusCode();

        var config = _factory.Services.GetRequiredService<AppConfigStore>();
        Assert.Contains(94, config.GetServerLibraryTrackIds("nd-lib"));

        var delReq = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/library/items")
        {
            Content = JsonContent.Create(new HubLibraryDeleteRequest
            {
                ServerId = "nd-lib",
                ServerItemIds = ["nd-missing"],
            }),
        };
        var delRes = await _client.SendAsync(delReq);
        delRes.EnsureSuccessStatusCode();
        using var delJson = JsonDocument.Parse(await delRes.Content.ReadAsStringAsync());
        Assert.Equal(1, delJson.RootElement.GetProperty("removed").GetInt32());
    }

    [Fact]
    public async Task SimilarRecommendations_HaveNonClampedScores_HumanReasons_LibraryFilter_AndPrefetch()
    {
        var serverId = "jf-rec-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Rec Server",
        });

        await _client.PutAsJsonAsync("/api/v1/settings", new AppSettings
        {
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://melodybridge.local",
            AutoPrefetchDailyLimit = 20,
            PersonalizationEnabled = true,
            TrackingEnabled = true,
        });

        var store = _factory.Services.GetRequiredService<MelodyBrain.Api.Engine.BrainStore>();
        List<HubLibraryItemInput> libItems;
        using (var lease = store.Acquire())
        {
            libItems = lease.Snapshot.GetPopularTracks(40)
                .Select(t => new HubLibraryItemInput
                {
                    ServerItemId = $"lib-{t.TrackId}",
                    Artist = t.ArtistName,
                    Title = t.Title,
                    Mbid = t.RecordingMbid,
                    Isrc = t.Isrc,
                })
                .ToList();
        }
        await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items = libItems,
        });

        // Push events + favorites so personalization boosts taste heavily
        var eventRes = await _client.PostAsJsonAsync("/api/v1/events", new HubEventInput
        {
            ServerId = serverId,
            UserId = "u1",
            Events =
            [
                new HubEventInput { TrackId = 94, EventType = "replayed", DurationSeconds = 320, ListenedSeconds = 320, PlayedAt = DateTimeOffset.UtcNow.AddMinutes(-10) },
                new HubEventInput { TrackId = 94, EventType = "completed", DurationSeconds = 320, ListenedSeconds = 320, PlayedAt = DateTimeOffset.UtcNow.AddMinutes(-10) }, // should deduplicate!
            ],
        });
        eventRes.EnsureSuccessStatusCode();
        var evBody = await eventRes.Content.ReadFromJsonAsync<HubEventsResponse>();
        Assert.NotNull(evBody);
        Assert.Equal(1, evBody!.Accepted);
        Assert.Equal(1, evBody.Deduplicated);

        var favRes = await _client.PostAsJsonAsync("/api/v1/favorites/sync", new HubFavoritesSyncRequest
        {
            ServerId = serverId,
            UserId = "u1",
            Items = [new HubPlaylistTrackInput { ServerItemId = "lib-64", TrackId = 64, Artist = "Daft Punk", Title = "One" }],
        });
        favRes.EnsureSuccessStatusCode();

        // 1. Mixed discovery with prefetchMissingCount
        var simRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = "u1",
            SeedTrackId = 94,
            LibraryOnly = false,
            IncludeMissing = true,
            FamiliarityMix = 40,
            Limit = 12,
            PrefetchMissingCount = 2,
        });
        simRes.EnsureSuccessStatusCode();
        var sim = await simRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(sim);
        Assert.NotEmpty(sim!.Items);
        Assert.All(sim.Items, item =>
        {
            Assert.InRange(item.Score, 0.05, 0.98);
            Assert.InRange(item.MatchPercent, 5, 98);
            Assert.NotEqual("radio", item.Reason);
            Assert.False(string.IsNullOrWhiteSpace(item.Reason));
        });
        Assert.True(sim.Items.Select(i => i.MatchPercent).Distinct().Count() >= 2,
            "Match scores should vary across results instead of clamping.");
        Assert.InRange(sim.PrefetchQueued, 0, 2);

        // 2. Library-only mode
        var libOnlyRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = "u1",
            SeedTrackId = 94,
            LibraryOnly = true,
            IncludeMissing = false,
            Limit = 5,
        });
        libOnlyRes.EnsureSuccessStatusCode();
        var libOnly = await libOnlyRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(libOnly);
        Assert.All(libOnly!.Items, item => Assert.True(item.InLibrary));
    }

    [Fact]
    public async Task SimilarRecommendations_KeepRecentlyPlayedLibraryTracksInTheFamiliarPool()
    {
        var serverId = "jf-recent-" + Guid.NewGuid().ToString("N")[..6];
        var registered = await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Recent Library Server",
        });
        registered.EnsureSuccessStatusCode();

        var previewRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            SeedTrackId = 94,
            Limit = 12,
            IncludeMissing = true,
            UsePersonalization = false,
        });
        previewRes.EnsureSuccessStatusCode();
        var preview = await previewRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        var picks = preview!.Items.Where(item => item.TrackId != 94).Take(2).ToList();
        Assert.Equal(2, picks.Count);

        var syncRes = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items = picks.Select(item => new HubLibraryItemInput
            {
                ServerItemId = $"recent-{item.TrackId}",
                Artist = item.ArtistName,
                Title = item.Title,
                Mbid = item.RecordingMbid,
                Isrc = item.Isrc,
            }).ToList(),
        });
        syncRes.EnsureSuccessStatusCode();

        var playedAt = DateTimeOffset.UtcNow;
        var eventRes = await _client.PostAsJsonAsync("/api/v1/events", new HubEventInput
        {
            ServerId = serverId,
            UserId = "recent-user",
            Events = picks.Select(item => new HubEventInput
            {
                TrackId = item.TrackId,
                EventType = "completed",
                DurationSeconds = 220,
                ListenedSeconds = 220,
                PlayedAt = playedAt,
            }).ToList(),
        });
        eventRes.EnsureSuccessStatusCode();

        var similarRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = "recent-user",
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
            FamiliarityMix = 50,
        });
        similarRes.EnsureSuccessStatusCode();
        var similar = await similarRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(similar);
        Assert.True(similar!.InLibraryCount >= 1,
            "A recently played library track was dropped from the familiar pool.");
        Assert.Contains(similar.Items, item =>
            item.InLibrary && picks.Any(pick => pick.TrackId == item.TrackId));
    }

    [Fact]
    public async Task RecommendMix_GeneratesDiscoverWeeklyAndDailyMix()
    {
        var serverId = "jf-mix-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/events", new HubEventInput
        {
            ServerId = serverId,
            UserId = "mix-user",
            Events = new long[] { 94, 64, 3, 0, 42, 29, 14, 13 }
                .Select((id, i) => new HubEventInput
                {
                    TrackId = id,
                    EventType = "completed",
                    PlayedAt = DateTimeOffset.UtcNow.AddHours(-i - 1),
                })
                .ToList(),
        });

        var weeklyRes = await _client.PostAsJsonAsync("/api/v1/recommend/mix", new HubMixRequest
        {
            ServerId = serverId,
            UserId = "mix-user",
            Type = "discover_weekly",
            Limit = 10,
        });
        weeklyRes.EnsureSuccessStatusCode();
        var weekly = await weeklyRes.Content.ReadFromJsonAsync<HubMixResponse>();
        Assert.NotNull(weekly);
        Assert.Equal("discover_weekly", weekly!.Type);
        Assert.NotEmpty(weekly.Items);

        var dailyRes = await _client.PostAsJsonAsync("/api/v1/recommend/mix", new HubMixRequest
        {
            ServerId = serverId,
            UserId = "mix-user",
            Type = "daily_mix",
            MixCount = 3,
            TracksPerMix = 6,
        });
        dailyRes.EnsureSuccessStatusCode();
        var daily = await dailyRes.Content.ReadFromJsonAsync<HubMixResponse>();
        Assert.NotNull(daily);
        Assert.Equal("daily_mix", daily!.Type);
        Assert.NotEmpty(daily.Mixes);
    }

    [Fact]
    public async Task PlaylistExtendAndSmartShuffle_SupportCreateCopyUpdateExisting_PluginLifecycleAndUndo()
    {
        var serverId = "jf-pl-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Playlist Server",
        });

        var store = _factory.Services.GetRequiredService<MelodyBrain.Api.Engine.BrainStore>();
        List<HubLibraryItemInput> libItems;
        using (var lease = store.Acquire())
        {
            libItems = lease.Snapshot.GetPopularTracks(120)
                .Concat([lease.Snapshot.GetTrack(94)!, lease.Snapshot.GetTrack(64)!, lease.Snapshot.GetTrack(3)!])
                .GroupBy(t => t.TrackId)
                .Select(g => g.First())
                .Select(t => new HubLibraryItemInput
                {
                    ServerItemId = $"srv-{t.TrackId}",
                    Artist = t.ArtistName,
                    Title = t.Title,
                    Mbid = t.RecordingMbid,
                    Isrc = t.Isrc,
                })
                .ToList();
        }
        await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items = libItems,
        });

        var syncPl = await _client.PostAsJsonAsync("/api/v1/playlists/sync", new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = "pl-drive",
                    Name = "Night Drive",
                    Tracks =
                    [
                        new HubPlaylistTrackInput { ServerItemId = "srv-94", TrackId = 94, Artist = "Daft Punk", Title = "One More Time" },
                        new HubPlaylistTrackInput { ServerItemId = "srv-64", TrackId = 64, Artist = "Daft Punk", Title = "Track 64" },
                        new HubPlaylistTrackInput { ServerItemId = "srv-3", TrackId = 3, Artist = "Artist 3", Title = "Track 3" },
                    ],
                },
            ],
        });
        syncPl.EnsureSuccessStatusCode();

        // 1. Default mode = create_copy on Extend
        var extRes = await _client.PostAsJsonAsync("/api/v1/playlists/extend", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-drive",
            Limit = 5,
            PreviewOnly = false,
        });
        extRes.EnsureSuccessStatusCode();
        var ext = await extRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.NotNull(ext);
        Assert.Equal("create_copy", ext!.Mode);
        Assert.Equal("Night Drive (Extended)", ext.TargetPlaylistName);
        Assert.NotNull(ext.SnapshotId);
        Assert.NotNull(ext.PendingActionId);

        // Pending action delivered to plugin & completed with real plugin playlist id
        var pending = await _client.GetFromJsonAsync<List<PluginPendingActionDto>>(
            $"/api/v1/plugins/{serverId}/pending-actions");
        Assert.NotNull(pending);
        var createAction = Assert.Single(pending!, a => a.Id == ext.PendingActionId);
        Assert.Equal("create_playlist", createAction.ActionType);

        var complete = await _client.PostAsJsonAsync(
            $"/api/v1/plugins/{serverId}/actions/{createAction.Id}/complete",
            new PluginActionCompleteRequest { Ok = true, TargetPlaylistId = "real-jf-copy-id" });
        complete.EnsureSuccessStatusCode();

        // Undo create_copy queues delete_playlist using real-jf-copy-id
        var undoRes = await _client.PostAsync($"/api/v1/playlists/actions/{ext.SnapshotId}/undo", null);
        undoRes.EnsureSuccessStatusCode();
        var undo = await undoRes.Content.ReadFromJsonAsync<HubUndoResponse>();
        Assert.True(undo!.Undone);

        var pendingAfterUndo = await _client.GetFromJsonAsync<List<PluginPendingActionDto>>(
            $"/api/v1/plugins/{serverId}/pending-actions");
        var deleteAction = Assert.Single(pendingAfterUndo!, a => a.Id == undo.PendingActionId);
        Assert.Equal("delete_playlist", deleteAction.ActionType);

        // Second undo returns 409 Conflict
        var secondUndo = await _client.PostAsync($"/api/v1/playlists/actions/{ext.SnapshotId}/undo", null);
        Assert.Equal(HttpStatusCode.Conflict, secondUndo.StatusCode);

        // Complete delete so pending queue is clean
        await _client.PostAsJsonAsync(
            $"/api/v1/plugins/{serverId}/actions/{deleteAction.Id}/complete",
            new PluginActionCompleteRequest { Ok = true });

        // 2. Smart Shuffle in update_existing mode + undo restores previous tracks
        var shuffleRes = await _client.PostAsJsonAsync("/api/v1/playlists/smart-shuffle", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-drive",
            Mode = "update_existing",
            InsertEvery = 2,
            PreviewOnly = false,
        });
        shuffleRes.EnsureSuccessStatusCode();
        var shuffled = await shuffleRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.NotNull(shuffled);
        Assert.Equal("update_existing", shuffled!.Mode);
        Assert.Equal("Night Drive", shuffled.TargetPlaylistName);
        Assert.True(shuffled.ResultTracks.Count >= 3);

        var undoShuffle = await _client.PostAsync($"/api/v1/playlists/actions/{shuffled.SnapshotId}/undo", null);
        undoShuffle.EnsureSuccessStatusCode();

        var detailAfterUndo = await _client.GetFromJsonAsync<PlaylistDetailDto>(
            $"/api/v1/playlists/pl-drive?serverId={serverId}");
        Assert.NotNull(detailAfterUndo);
        Assert.Equal(3, detailAfterUndo!.Tracks.Count);
        Assert.Equal(["srv-94", "srv-64", "srv-3"], detailAfterUndo.Tracks.Select(t => t.ServerId).ToArray());

        // Recent actions list shows both snapshots as undone
        var history = await _client.GetFromJsonAsync<List<PlaylistSnapshotSummaryDto>>("/api/v1/playlists/actions");
        Assert.NotNull(history);
        Assert.Contains(history!, h => h.SnapshotId == ext.SnapshotId && h.Undone);
        Assert.Contains(history!, h => h.SnapshotId == shuffled.SnapshotId && h.Undone);
    }

    [Fact]
    public async Task FeedbackAndUndo_ImmediatelyAffectSimilarReranking()
    {
        var initial = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
        });
        initial.EnsureSuccessStatusCode();
        var initialBody = await initial.Content.ReadFromJsonAsync<HubSimilarResponse>();
        var firstRec = initialBody!.Items.First();

        var fbRes = await _client.PostAsJsonAsync("/api/v1/feedback", new FeedbackRequest
        {
            TrackId = firstRec.TrackId,
            Action = FeedbackActions.LessLike,
        });
        fbRes.EnsureSuccessStatusCode();
        var fb = await fbRes.Content.ReadFromJsonAsync<FeedbackResponse>();

        var suppressed = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
        });
        suppressed.EnsureSuccessStatusCode();
        var suppressedBody = await suppressed.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.DoesNotContain(suppressedBody!.Items.Take(3), item => item.TrackId == firstRec.TrackId);

        var undo = await _client.DeleteAsync($"/api/v1/feedback/{fb!.Id}");
        Assert.Equal(HttpStatusCode.NoContent, undo.StatusCode);

        var restored = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
        });
        restored.EnsureSuccessStatusCode();
        var restoredBody = await restored.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.Contains(restoredBody!.Items, item => item.TrackId == firstRec.TrackId);
    }

    [Fact]
    public async Task UndoBeforePoll_CancelsPendingCreate_AndLeasingPreventsDuplicates()
    {
        var serverId = "jf-lease-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Lease Server",
        });

        await _client.PostAsJsonAsync("/api/v1/playlists/sync", new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = "pl-lease",
                    Name = "Lease Mix",
                    Tracks =
                    [
                        new HubPlaylistTrackInput { ServerItemId = "srv-94", TrackId = 94, Artist = "Daft Punk", Title = "One More Time" },
                    ],
                },
            ],
        });

        // 1. Create copy, undo BEFORE plugin polls -> cancels pending action with no phantom mb-... delete
        var ext1Res = await _client.PostAsJsonAsync("/api/v1/playlists/extend", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-lease",
            Limit = 3,
            PreviewOnly = false,
        });
        ext1Res.EnsureSuccessStatusCode();
        var ext1 = await ext1Res.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.StartsWith("mb-", ext1!.TargetPlaylistId);

        var undoBeforePollRes = await _client.PostAsync($"/api/v1/playlists/actions/{ext1.SnapshotId}/undo", null);
        undoBeforePollRes.EnsureSuccessStatusCode();
        var undoBeforePoll = await undoBeforePollRes.Content.ReadFromJsonAsync<HubUndoResponse>();
        Assert.True(undoBeforePoll!.Undone);
        Assert.True(string.IsNullOrEmpty(undoBeforePoll.PendingActionId));

        var pendingNone = await _client.GetFromJsonAsync<List<PluginPendingActionDto>>(
            $"/api/v1/plugins/{serverId}/pending-actions");
        Assert.Empty(pendingNone!);

        // 2. Second copy polled twice in a row -> leased only once; completing rekeys placeholder mb-... ID
        var ext2Res = await _client.PostAsJsonAsync("/api/v1/playlists/extend", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-lease",
            Limit = 3,
            PreviewOnly = false,
        });
        ext2Res.EnsureSuccessStatusCode();
        var ext2 = await ext2Res.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();

        var firstPoll = await _client.GetFromJsonAsync<List<PluginPendingActionDto>>(
            $"/api/v1/plugins/{serverId}/pending-actions");
        Assert.Single(firstPoll!);
        Assert.Equal(ext2!.PendingActionId, firstPoll![0].Id);

        var secondImmediatePoll = await _client.GetFromJsonAsync<List<PluginPendingActionDto>>(
            $"/api/v1/plugins/{serverId}/pending-actions");
        Assert.Empty(secondImmediatePoll!);

        // Also test lease expiry directly through AppConfigStore
        var config = _factory.Services.GetRequiredService<AppConfigStore>();
        Assert.Single(config.ListPendingPluginActions(serverId, TimeSpan.FromSeconds(-1)));

        var complete = await _client.PostAsJsonAsync(
            $"/api/v1/plugins/{serverId}/actions/{ext2.PendingActionId}/complete",
            new PluginActionCompleteRequest { Ok = true, TargetPlaylistId = "real-pl-99" });
        complete.EnsureSuccessStatusCode();

        var rekeyed = config.GetServerPlaylist("real-pl-99", serverId);
        Assert.NotNull(rekeyed);
        Assert.Null(config.GetServerPlaylist(ext2.TargetPlaylistId, serverId));
    }

    [Fact]
    public async Task PlaylistAction_ZeroSeeds_Returns400_AndLibraryAndEventCountsWork()
    {
        var serverId = "nd-status-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "navidrome",
            ServerName = "Status Navidrome",
        });

        await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "nd-1", Artist = "Daft Punk", Title = "One More Time" },
            ],
        });

        var libStatus = await _client.GetAsync("/api/library/status");
        libStatus.EnsureSuccessStatusCode();
        using var libDoc = JsonDocument.Parse(await libStatus.Content.ReadAsStringAsync());
        Assert.True(libDoc.RootElement.GetProperty("total").GetInt32() >= 1);

        await _client.PostAsJsonAsync("/api/v1/events", new HubEventInput
        {
            ServerId = serverId,
            Artist = "Daft Punk",
            Title = "One More Time",
            EventType = "completed",
            DurationSeconds = 320,
            ListenedSeconds = 300,
        });
        var taste = await _client.GetFromJsonAsync<TasteSummary>("/api/v1/taste");
        Assert.True(taste!.LivePlays >= 1);

        await _client.PostAsJsonAsync("/api/v1/playlists/sync", new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = "pl-unmatched",
                    Name = "Unknown Tracks Only",
                    Tracks =
                    [
                        new HubPlaylistTrackInput { ServerItemId = "u-1", Artist = "Unknown Artist 999", Title = "Unknown Song 999" },
                    ],
                },
            ],
        });

        var extZeroSeeds = await _client.PostAsJsonAsync("/api/v1/playlists/extend", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-unmatched",
            Limit = 5,
            PreviewOnly = false,
        });
        Assert.Equal(HttpStatusCode.BadRequest, extZeroSeeds.StatusCode);
    }

    [Fact]
    public async Task FeatureConfig_Heartbeat_DownloadDiagnostic_AndFullPlaylistPreview_Work()
    {
        var serverId = "jf-diag-" + Guid.NewGuid().ToString("N")[..6];
        var hbRes = await _client.PostAsJsonAsync("/api/v1/servers/heartbeat", new ServerHeartbeatRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Living Room Jellyfin",
            PluginVersion = "0.2.0",
        });
        hbRes.EnsureSuccessStatusCode();

        var status = await _client.GetFromJsonAsync<HubStatusResponse>("/api/v1/status");
        var srv = Assert.Single(status!.Servers, s => s.ServerId == serverId);
        Assert.True(srv.IsConnected);
        Assert.Equal("Living Room Jellyfin", srv.ServerName);

        // Unconfigured MelodyBridge returns configured=false with zero warnings.
        await _client.PutAsJsonAsync("/api/v1/settings", new AppSettings
        {
            DownloaderProvider = "none",
            SmartQueueEnabled = true,
            SmartQueueTriggerPercent = 55,
            SmartQueueBatchSize = 5,
            SmartQueueFamiliarityMix = 40,
            SmartShuffleLiveEnabled = true,
            SmartShuffleInsertInterval = 4,
            SmartShuffleFamiliarityMix = 30,
            ListenBrainzUsername = "listener_one",
        });

        var actUnconfigured = await _client.GetFromJsonAsync<HubDownloadActivityResponse>("/api/v1/activity/downloads");
        Assert.False(actUnconfigured!.Configured);
        Assert.Empty(actUnconfigured.Warnings);

        var pluginCfg = await _client.GetFromJsonAsync<HubPluginConfigResponse>($"/api/v1/plugins/{serverId}/config");
        Assert.True(pluginCfg!.SmartQueueEnabled);
        Assert.Equal(55, pluginCfg.SmartQueueTriggerPercent);
        Assert.Equal(5, pluginCfg.SmartQueueBatchSize);
        Assert.Equal(40, pluginCfg.SmartQueueFamiliarityMix);
        Assert.True(pluginCfg.SmartShuffleLiveEnabled);
        Assert.Equal(4, pluginCfg.SmartShuffleInsertInterval);
        Assert.Equal(30, pluginCfg.SmartShuffleFamiliarityMix);

        // Configure MelodyBridge and seed a >3-minute-old completed download not in library.
        await _client.PutAsJsonAsync("/api/v1/settings", new AppSettings
        {
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://127.0.0.1:1",
            SmartQueueEnabled = true,
            AutoPrefetchMissing = true,
        });

        var config = _factory.Services.GetRequiredService<AppConfigStore>();
        config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = "dl-missing-1",
            ServerId = serverId,
            TrackId = 94,
            Artist = "Daft Punk",
            Title = "One More Time",
            TargetPlaylist = "downloads",
            RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            BridgeStatus = "completed",
            ProgressPercent = 100,
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        });

        var actMissing = await _client.GetFromJsonAsync<HubDownloadActivityResponse>("/api/v1/activity/downloads");
        Assert.True(actMissing!.Configured);
        Assert.Equal(1, actMissing.MissingInLibraryCount);
        Assert.Contains(actMissing.Warnings, w => w.Code == "missing_in_library");

        // Syncing that track clears the missing-in-library warning.
        await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "jf-94", Artist = "Daft Punk", Title = "One More Time" },
            ],
        });

        var actSynced = await _client.GetFromJsonAsync<HubDownloadActivityResponse>("/api/v1/activity/downloads");
        Assert.Equal(0, actSynced!.MissingInLibraryCount);
        Assert.DoesNotContain(actSynced.Warnings, w => w.Code == "missing_in_library");

        // Playlist Extend & Smart Shuffle preview returns COMPLETE proposedNewTracks.
        await _client.PostAsJsonAsync("/api/v1/playlists/sync", new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = "pl-full",
                    Name = "Full Preview List",
                    Tracks =
                    [
                        new HubPlaylistTrackInput { ServerItemId = "jf-94", TrackId = 94, Artist = "Daft Punk", Title = "One More Time" },
                    ],
                },
            ],
        });

        var previewRes = await _client.PostAsJsonAsync("/api/v1/playlists/extend", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-full",
            Limit = 15,
            PreviewOnly = true,
        });
        previewRes.EnsureSuccessStatusCode();
        var preview = await previewRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.True(preview!.PreviewOnly);
        Assert.Equal(1, preview.OriginalCount);
        Assert.Equal(preview.NewCount, preview.ProposedNewTracks.Count);
        Assert.True(preview.ProposedNewTracks.Count >= 10);
        Assert.All(preview.ProposedNewTracks, t =>
        {
            Assert.True(t.IsNew);
            Assert.NotNull(t.MatchScore);
            Assert.False(string.IsNullOrWhiteSpace(t.Reason));
        });
    }

    [Fact]
    public async Task RecommendPath_MatchScoreSpread_AndSmartShufflePreviewResultCount_Work()
    {
        var serverId = "path-srv-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "navidrome",
            ServerName = "Path Test Navidrome",
        });

        await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "nd-94", Artist = "Daft Punk", Title = "One More Time" },
                new HubLibraryItemInput { ServerItemId = "nd-95", Artist = "Daft Punk", Title = "Digital Love" },
                new HubLibraryItemInput { ServerItemId = "nd-96", Artist = "Kavinsky", Title = "Nightcall" },
                new HubLibraryItemInput { ServerItemId = "nd-97", Artist = "Justice", Title = "D.A.N.C.E." },
                new HubLibraryItemInput { ServerItemId = "nd-98", Artist = "Parcels", Title = "Tieduprightnow" },
                new HubLibraryItemInput { ServerItemId = "nd-100", Artist = "Massive Attack", Title = "Teardrop" },
            ],
        });

        // 1. Score spread across distinct similarities (not flat plateau)
        var simRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            SeedTrackId = 94,
            LibraryOnly = false,
            IncludeMissing = true,
            Limit = 10,
        });
        simRes.EnsureSuccessStatusCode();
        var sim = await simRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(sim);
        Assert.True(sim!.Items.Count >= 5);
        Assert.True(
            sim.Items.Select(i => i.MatchPercent).Distinct().Count() >= 4,
            $"Expected varied match percentages, got: {string.Join(", ", sim.Items.Select(i => i.MatchPercent))}");

        // 2. Vector song path constrained to synced library
        var pathRes = await _client.PostAsJsonAsync("/api/v1/recommend/path", new HubPathRequest
        {
            ServerId = serverId,
            StartTrack = new HubPathTrackInput { ServerItemId = "nd-94" },
            EndTrack = new HubPathTrackInput { ServerItemId = "nd-100" },
            MaxSteps = 5,
            LibraryOnly = true,
        });
        pathRes.EnsureSuccessStatusCode();
        var pathPayload = await pathRes.Content.ReadFromJsonAsync<HubPathResponse>();
        Assert.NotNull(pathPayload);
        Assert.Equal("nd-94", pathPayload!.Path[0].ServerItemId);
        Assert.Equal("One More Time", pathPayload.Path[0].Title);
        Assert.Equal("nd-100", pathPayload.Path[^1].ServerItemId);
        Assert.Equal("Teardrop", pathPayload.Path[^1].Title);
        Assert.InRange(pathPayload.Path.Count, 3, 5);
        Assert.Equal(pathPayload.Path.Count, pathPayload.Path.Select(p => p.TrackId).Distinct().Count());
        Assert.All(pathPayload.Path, step => Assert.False(string.IsNullOrWhiteSpace(step.ServerItemId)));
        Assert.True(pathPayload.TotalDistance > 0);

        // 3. Smart Shuffle preview includes all original + proposed new tracks in ResultTracks
        await _client.PostAsJsonAsync("/api/v1/playlists/sync", new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = "pl-ss-full",
                    Name = "Weekend Mix",
                    Tracks =
                    [
                        new HubPlaylistTrackInput { ServerItemId = "nd-94", TrackId = 94, Artist = "Daft Punk", Title = "One More Time" },
                        new HubPlaylistTrackInput { ServerItemId = "nd-96", TrackId = 96, Artist = "Kavinsky", Title = "Nightcall" },
                    ],
                },
            ],
        });

        var shufflePreviewRes = await _client.PostAsJsonAsync("/api/v1/playlists/smart-shuffle", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-ss-full",
            Limit = 6,
            InsertEvery = 1,
            PreviewOnly = true,
        });
        shufflePreviewRes.EnsureSuccessStatusCode();
        var shufflePreview = await shufflePreviewRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.NotNull(shufflePreview);
        Assert.True(shufflePreview!.PreviewOnly);
        Assert.Equal(shufflePreview.OriginalCount + shufflePreview.NewCount, shufflePreview.ResultTracks.Count);
        Assert.Equal(shufflePreview.NewCount, shufflePreview.ResultTracks.Count(t => t.IsNew));
    }

    [Fact]
    public async Task SimilarZeroFamiliarity_ExcludesLibrary_AndDailyMixHonorsLibraryOnly_AndMixesAvoidWarningFlood()
    {
        var serverId = "mix-reg-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Mix Regression Server",
        });

        await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "jf-94", Artist = "Daft Punk", Title = "One More Time" },
                new HubLibraryItemInput { ServerItemId = "jf-95", Artist = "Daft Punk", Title = "Digital Love" },
                new HubLibraryItemInput { ServerItemId = "jf-96", Artist = "Kavinsky", Title = "Nightcall" },
                new HubLibraryItemInput { ServerItemId = "jf-97", Artist = "Justice", Title = "D.A.N.C.E." },
                new HubLibraryItemInput { ServerItemId = "jf-98", Artist = "Parcels", Title = "Tieduprightnow" },
                new HubLibraryItemInput { ServerItemId = "jf-100", Artist = "Massive Attack", Title = "Teardrop" },
            ],
        });

        // 1. FamiliarityMix = 0 should exclude library items when LibraryOnly = false
        var zeroFamRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            SeedTrackId = 94,
            LibraryOnly = false,
            IncludeMissing = true,
            FamiliarityMix = 0,
            Limit = 10,
        });
        zeroFamRes.EnsureSuccessStatusCode();
        var zeroFam = await zeroFamRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(zeroFam);
        Assert.Equal(0, zeroFam!.InLibraryCount);
        Assert.All(zeroFam.Items, item => Assert.False(item.InLibrary));

        // 1b. LibraryOnly = true that fulfills requested Limit must not leak oversampled MixNote
        var extraLib = zeroFam.Items.Take(5).Select(item => new HubLibraryItemInput
        {
            ServerItemId = $"jf-extra-{item.TrackId}",
            Artist = item.ArtistName,
            Title = item.Title,
            Mbid = item.RecordingMbid,
        }).ToList();
        await _client.PostAsJsonAsync("/api/v1/library/items", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            Items = extraLib,
        });

        var libOnlyRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            SeedTrackId = 94,
            LibraryOnly = true,
            IncludeMissing = false,
            Limit = 3,
        });
        libOnlyRes.EnsureSuccessStatusCode();
        var libOnly = await libOnlyRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(libOnly);
        Assert.Equal(3, libOnly!.Items.Count);
        Assert.Equal(3, libOnly.InLibraryCount);
        Assert.Equal(0, libOnly.DiscoveryCount);
        Assert.Null(libOnly.MixNote);

        // 2. Mix unresolved + resolved history: should not emit 30+ individual unresolved warnings
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 30; i++)
        {
            await _client.PostAsJsonAsync("/api/v1/events", new HubEventInput
            {
                ServerId = serverId,
                UserId = "qa-user",
                Artist = $"Obscure Unmatched Artist {i}",
                Title = $"Nonexistent Track {i}",
                EventType = "completed",
                DurationSeconds = 200,
                ListenedSeconds = 190,
                PlayedAt = now.AddMinutes(-i - 10),
            });
        }
        foreach (var known in new[]
                 {
                     ("Daft Punk", "One More Time", "jf-94"),
                     ("Kavinsky", "Nightcall", "jf-96"),
                     ("Justice", "D.A.N.C.E.", "jf-97"),
                 })
        {
            await _client.PostAsJsonAsync("/api/v1/events", new HubEventInput
            {
                ServerId = serverId,
                UserId = "qa-user",
                ServerItemId = known.Item3,
                Artist = known.Item1,
                Title = known.Item2,
                EventType = "completed",
                DurationSeconds = 210,
                ListenedSeconds = 200,
                PlayedAt = now.AddMinutes(-1),
            });
        }

        // 3. Daily Mixes with LibraryOnly = true must only return library tracks and no warning spam
        var dailyLibRes = await _client.PostAsJsonAsync("/api/v1/recommend/mix", new HubMixRequest
        {
            ServerId = serverId,
            UserId = "qa-user",
            Type = "daily_mix",
            MixCount = 2,
            TracksPerMix = 5,
            LibraryOnly = true,
        });
        dailyLibRes.EnsureSuccessStatusCode();
        var dailyLib = await dailyLibRes.Content.ReadFromJsonAsync<HubMixResponse>();
        Assert.NotNull(dailyLib);
        Assert.Equal(100, dailyLib!.FamiliarityMix);
        Assert.All(dailyLib.Items, item => Assert.True(item.InLibrary));
        Assert.DoesNotContain(dailyLib.Warnings, w => w.StartsWith("Could not resolve history item:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecommendPath_PreservesRequestedStartAndEndServerItemIds()
    {
        var serverId = $"jf-path-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Path QA",
            PluginVersion = "1.0.0",
            Capabilities = ["library_sync"],
        });

        await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "jf-start-alt", Artist = "Daft Punk", Title = "One More Time" },
                new HubLibraryItemInput { ServerItemId = "jf-end-edition", Artist = "Massive Attack", Title = "Teardrop" },
            ],
        });

        var res = await _client.PostAsJsonAsync("/api/v1/recommend/path", new HubPathRequest
        {
            ServerId = serverId,
            StartTrack = new HubPathTrackInput { ServerItemId = "jf-start-requested", Artist = "Daft Punk", Title = "One More Time" },
            EndTrack = new HubPathTrackInput { ServerItemId = "jf-end-requested", Artist = "Massive Attack", Title = "Teardrop" },
            MaxSteps = 10,
            LibraryOnly = false,
        });
        res.EnsureSuccessStatusCode();
        var path = await res.Content.ReadFromJsonAsync<HubPathResponse>();
        Assert.NotNull(path);
        Assert.True(path!.Path.Count >= 2);
        Assert.Equal("jf-start-requested", path.Path[0].ServerItemId);
        Assert.Equal("jf-end-requested", path.Path[^1].ServerItemId);
    }

    [Fact]
    public async Task DirectDiscoverWeeklyAndDailyMixes_AutoFillStoredHistoryWhenOmitted()
    {
        var serverId = $"jf-mix-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Mix QA",
            PluginVersion = "1.0.0",
            Capabilities = ["events"],
        });

        await _client.PostAsJsonAsync("/api/v1/events", new HubEventInput
        {
            ServerId = serverId,
            UserId = "qa-user",
            Artist = "Daft Punk",
            Title = "One More Time",
            EventType = "completed",
            DurationSeconds = 320,
            ListenedSeconds = 310,
            PlayedAt = DateTimeOffset.UtcNow,
        });

        var dwRes = await _client.PostAsJsonAsync("/api/v1/recommend/discover-weekly", new
        {
            limit = 5,
            familiarityMix = 50,
        });
        dwRes.EnsureSuccessStatusCode();

        var dmRes = await _client.PostAsJsonAsync("/api/v1/recommend/daily-mixes", new
        {
            mixCount = 2,
            tracksPerMix = 5,
            familiarityMix = 50,
        });
        dmRes.EnsureSuccessStatusCode();
    }

    [Fact]
    public void ConfigStore_MarkAppearedDownloadRequests_MatchesSoundtrackSuffixes_AndItemMapIncludesUnmatched()
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<AppConfigStore>();
        var serverId = $"jf-map-{Guid.NewGuid():N}";

        store.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = $"dl-{Guid.NewGuid():N}",
            ServerId = serverId,
            TrackId = null,
            TrackMbid = null,
            Isrc = null,
            Artist = "Nothing But Thieves",
            Title = "Life’s Coming in Slow",
            TargetPlaylist = "downloads",
            RemoteJobId = "job-1",
            BridgeStatus = "completed",
            BridgeError = null,
            ProgressPercent = 100,
            RequestedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            AppearedInLibraryAt = null,
        });

        store.ReplaceServerLibrary(serverId,
        [
            (new HubLibraryItemInput
            {
                ServerItemId = "jf-soundtrack-1",
                Artist = "Nothing But Thieves",
                Title = "Life's Coming in Slow - from GRAN TURISMO 7",
            }, null, null, null),
        ]);

        var updated = store.MarkAppearedDownloadRequests(DateTimeOffset.UtcNow);
        Assert.True(updated >= 1);

        var itemMap = store.GetServerLibraryItemMap(serverId);
        Assert.True(itemMap.TryGetValue("jf-soundtrack-1", out var mappedId));
        Assert.Null(mappedId);
    }

    [Fact]
    public async Task RecommendSimilar_ArtistOnlySeed_ActivitySummaryHasNoTrailingDash()
    {
        var serverId = $"jf-seed-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Seed Label Test",
        });

        var res = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            Seed = new SeedInput { Artist = "Daft Punk", Title = null, Query = "Daft Punk" },
            IncludeMissing = true,
            Limit = 5,
            RequestSource = "audiomuse_similar_artists",
        });
        res.EnsureSuccessStatusCode();

        var activity = await _client.GetFromJsonAsync<List<ActivityEventRecord>>("/api/v1/activity?limit=20");
        Assert.NotNull(activity);
        var entry = activity!.FirstOrDefault(a =>
            string.Equals(a.ServerId, serverId, StringComparison.Ordinal)
            && string.Equals(a.Source, "audiomuse_similar_artists", StringComparison.Ordinal));
        Assert.NotNull(entry);
        Assert.EndsWith("like Daft Punk", entry!.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Daft Punk -", entry.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigStore_ServerLibrarySnapshot_CachesAndInvalidatesOnMutations()
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<AppConfigStore>();
        var serverId = $"jf-cache-{Guid.NewGuid():N}";
        var guid1 = Guid.NewGuid();
        var guid2 = Guid.NewGuid();

        store.UpsertServer(new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Cache Server",
        });

        store.ReplaceServerLibrary(serverId,
        [
            (new HubLibraryItemInput { ServerItemId = guid1.ToString("N"), Artist = "A1", Title = "T1" }, 101, null, null),
        ]);

        var snap1 = store.GetServerLibrarySnapshot(serverId);
        var snap1Cached = store.GetServerLibrarySnapshot(serverId);
        Assert.Same(snap1, snap1Cached);
        Assert.Single(snap1.TrackIds);
        Assert.Equal(101, snap1.TrackIdsByServerItemId[guid1.ToString("D")]);
        Assert.Equal(101, snap1.TrackIdsByServerItemId[guid1.ToString("N")]);

        store.UpsertServerLibraryItems(serverId,
        [
            (new HubLibraryItemInput { ServerItemId = guid2.ToString("N"), Artist = "A2", Title = "T2" }, 202, null, null),
        ]);
        var snap2 = store.GetServerLibrarySnapshot(serverId);
        Assert.NotSame(snap1, snap2);
        Assert.Equal(2, snap2.TrackIds.Count);
        Assert.Contains(202L, snap2.TrackIdSet);

        store.DeleteServerLibraryItems(serverId, [guid1.ToString("N")]);
        var snap3 = store.GetServerLibrarySnapshot(serverId);
        Assert.Single(snap3.TrackIds);
        Assert.DoesNotContain(101L, snap3.TrackIdSet);

        Assert.True(store.DeleteServer(serverId));
        var snap4 = store.GetServerLibrarySnapshot(serverId);
        Assert.Empty(snap4.TrackIds);
    }

    [Fact]
    public void KMeans_CosineWithPrecomputedLeftNorm_MatchesCosine()
    {
        var rng = new Random(12345);
        for (var i = 0; i < 20; i++)
        {
            var left = new sbyte[64];
            var right = new sbyte[64];
            for (var d = 0; d < 64; d++)
            {
                left[d] = (sbyte)rng.Next(-128, 128);
                right[d] = (sbyte)rng.Next(-128, 128);
            }
            var expected = KMeans.Cosine(left, right);
            var actual = KMeans.CosineWithPrecomputedLeftNorm(left, KMeans.Norm(left), right);
            Assert.True(Math.Abs(expected - actual) < 1e-12, $"Mismatch: expected={expected}, actual={actual}");
        }

        var zeros = new sbyte[16];
        var extreme = Enumerable.Repeat((sbyte)-128, 16).ToArray();
        Assert.Equal(0.0, KMeans.CosineWithPrecomputedLeftNorm(zeros, KMeans.Norm(zeros), extreme));
        Assert.Equal(0.0, KMeans.CosineWithPrecomputedLeftNorm(extreme, KMeans.Norm(extreme), zeros));
        Assert.True(Math.Abs(1.0 - KMeans.CosineWithPrecomputedLeftNorm(extreme, KMeans.Norm(extreme), extreme)) < 1e-12);
    }

    [Fact]
    public async Task SyncLibrary_ReusesResolvedMappingForUnchangedItems_AndResolvesNewAndUnmatched()
    {
        var serverId = $"jf-reuse-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Reuse Test",
        });

        var firstSync = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "item-94", Artist = "Daft Punk", Title = "One More Time" },
                new HubLibraryItemInput { ServerItemId = "item-miss", Artist = "Unknown Artist XYZ", Title = "No Such Track XYZ" },
            ],
        });
        firstSync.EnsureSuccessStatusCode();
        var firstBody = await firstSync.Content.ReadFromJsonAsync<HubLibrarySyncResponse>();
        Assert.Equal(1, firstBody!.Matched);
        Assert.Equal(1, firstBody.Unmatched);

        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<AppConfigStore>();
            var cache = store.GetServerLibraryResolutionCache(serverId);
            Assert.True(cache.ContainsKey("item-94"));
            Assert.Equal(94, cache["item-94"].TrackId);
            Assert.False(cache.ContainsKey("item-miss"));
        }

        var secondSync = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Items =
            [
                new HubLibraryItemInput { ServerItemId = "item-94", Artist = "Daft Punk", Title = "One More Time" },
                new HubLibraryItemInput { ServerItemId = "item-miss", Artist = "Unknown Artist XYZ", Title = "No Such Track XYZ" },
                new HubLibraryItemInput { ServerItemId = "item-new", Artist = "Daft Punk", Title = "Harder Better Faster Stronger" },
            ],
        });
        secondSync.EnsureSuccessStatusCode();
        var secondBody = await secondSync.Content.ReadFromJsonAsync<HubLibrarySyncResponse>();
        Assert.Equal(3, secondBody!.Total);
        Assert.True(secondBody.Matched >= 1);
    }

    [Fact]
    public void TrackResolver_ResolvesSecondaryArtistFromArtistsListAndRemixTitle()
    {
        var store = _factory.Services.GetRequiredService<BrainStore>();
        var resolver = new TrackResolver();
        using var lease = store.Acquire();

        var fromArtistsList = resolver.Resolve(lease.Snapshot, new SeedInput
        {
            Artist = "Totally Unknown Primary Opener XYZ",
            Artists = ["Totally Unknown Primary Opener XYZ", "Daft Punk"],
            Title = "Completely Fictional Club Edit XYZ",
        }, allowArtistFallback: true);
        Assert.NotNull(fromArtistsList);
        Assert.Equal("artist_fallback", fromArtistsList!.Method);
        Assert.Contains("Daft Punk", fromArtistsList.Artist!.Name, StringComparison.OrdinalIgnoreCase);

        var fromRemixTitle = resolver.Resolve(lease.Snapshot, new SeedInput
        {
            Artist = "Totally Unknown Primary Opener XYZ",
            Title = "Some Unlisted Track - Daft Punk Remix",
        }, allowArtistFallback: true);
        Assert.NotNull(fromRemixTitle);
        Assert.Equal("artist_fallback", fromRemixTitle!.Method);
        Assert.Contains("Daft Punk", fromRemixTitle.Artist!.Name, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecommendSimilar_UnresolvedSeed_LogsWarningActivity_AndBurstRefreshCoalesces()
    {
        var serverId = $"jf-actlog-{Guid.NewGuid():N}";
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Activity Log Test",
        });

        var unresolved = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            Seed = new SeedInput { Artist = "NoSuchArtist999XYZ", Title = "NoSuchSong999XYZ" },
            LibraryOnly = true,
            IncludeMissing = false,
            Limit = 5,
            RequestSource = "jellyfin_instant_mix",
            ClientName = "Finamp",
        });
        Assert.Equal(HttpStatusCode.BadRequest, unresolved.StatusCode);

        // Two rapid finamp_mix_refresh calls should coalesce into a single Activity entry.
        for (var i = 0; i < 2; i++)
        {
            var burst = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
            {
                ServerId = serverId,
                Seed = new SeedInput { Artist = "Daft Punk", Title = "One More Time" },
                IncludeMissing = true,
                Limit = 5,
                RequestSource = "finamp_mix_refresh",
                ClientName = "Finamp",
            });
            burst.EnsureSuccessStatusCode();
        }

        var activity = await _client.GetFromJsonAsync<List<ActivityEventRecord>>("/api/v1/activity?limit=50");
        Assert.NotNull(activity);
        var warnEntry = activity!.FirstOrDefault(a =>
            string.Equals(a.ServerId, serverId, StringComparison.Ordinal)
            && string.Equals(a.Status, "warn", StringComparison.Ordinal)
            && a.Summary.Contains("NoSuchArtist999XYZ", StringComparison.Ordinal));
        Assert.NotNull(warnEntry);

        var burstEntries = activity.Where(a =>
            string.Equals(a.ServerId, serverId, StringComparison.Ordinal)
            && string.Equals(a.Source, "finamp_mix_refresh", StringComparison.Ordinal)).ToList();
        Assert.Single(burstEntries);
    }
}
