using System.Net;
using System.Net.Http.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;

namespace MelodyBrain.Api.Tests;

public sealed class Phase2RegressionTests : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client;

    public Phase2RegressionTests(ApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task ListenBrainzToken_IsMaskedAndPreservedAndClearable()
    {
        var current = await _client.GetFromJsonAsync<AppSettings>("/api/v1/settings");
        Assert.NotNull(current);

        // Save token with leading "Token " prefix; response must strip prefix and never return raw token
        current!.ListenBrainzUsername = "testuser";
        current.ListenBrainzToken = "Token secret-token-1234";
        current.ListenBrainzAutoSyncEnabled = true;
        current.ListenBrainzSyncIntervalHours = 12;

        var savedResp = await _client.PutAsJsonAsync("/api/v1/settings", current);
        savedResp.EnsureSuccessStatusCode();
        var savedJson = await savedResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret-token-1234", savedJson);
        Assert.Contains("\"hasListenBrainzToken\":true", savedJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("...1234", savedJson);

        // Subsequent PUT with null token must keep existing token
        current.ListenBrainzToken = null;
        var keptResp = await _client.PutAsJsonAsync("/api/v1/settings", current);
        keptResp.EnsureSuccessStatusCode();
        var keptJson = await keptResp.Content.ReadAsStringAsync();
        Assert.Contains("\"hasListenBrainzToken\":true", keptJson, StringComparison.OrdinalIgnoreCase);

        // Explicit ClearListenBrainzToken removes it
        current.ClearListenBrainzToken = true;
        var clearedResp = await _client.PutAsJsonAsync("/api/v1/settings", current);
        clearedResp.EnsureSuccessStatusCode();
        var clearedJson = await clearedResp.Content.ReadAsStringAsync();
        Assert.Contains("\"hasListenBrainzToken\":false", clearedJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ListenBrainzNormalizeToken_StripsPrefix()
    {
        Assert.Equal("abc-123", ListenBrainzHistoryImporter.NormalizeToken("Token abc-123"));
        Assert.Equal("abc-123", ListenBrainzHistoryImporter.NormalizeToken("  token   abc-123  "));
        Assert.Null(ListenBrainzHistoryImporter.NormalizeToken("   "));
    }

    [Fact]
    public async Task ServerBlockUnblockAndDelete_Enforces403OnInboundRoutes()
    {
        var serverId = $"jf-block-{Guid.NewGuid():N}";
        var reg = await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Block Test JF",
            PluginVersion = "1.0.0",
        });
        reg.EnsureSuccessStatusCode();

        // Block server
        var block = await _client.PostAsync($"/api/v1/servers/{serverId}/block", null);
        block.EnsureSuccessStatusCode();

        // Inbound heartbeat and register and pending-actions must return 403
        var hb = await _client.PostAsJsonAsync("/api/v1/servers/heartbeat", new ServerHeartbeatRequest { ServerId = serverId });
        Assert.Equal(HttpStatusCode.Forbidden, hb.StatusCode);

        var reReg = await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Block Test JF",
        });
        Assert.Equal(HttpStatusCode.Forbidden, reReg.StatusCode);

        var pending = await _client.GetAsync($"/api/v1/plugins/{serverId}/pending-actions");
        Assert.Equal(HttpStatusCode.Forbidden, pending.StatusCode);

        // Blocked server appears in GET /api/v1/servers with isBlocked = true
        var list = await _client.GetFromJsonAsync<List<RegisteredServerDto>>("/api/v1/servers");
        Assert.Contains(list!, s => s.ServerId == serverId && s.IsBlocked);

        // Unblock restores access
        var unblock = await _client.PostAsync($"/api/v1/servers/{serverId}/unblock", null);
        unblock.EnsureSuccessStatusCode();
        var hbOk = await _client.PostAsJsonAsync("/api/v1/servers/heartbeat", new ServerHeartbeatRequest { ServerId = serverId });
        Assert.Equal(HttpStatusCode.OK, hbOk.StatusCode);

        // Delete removes server
        var del = await _client.DeleteAsync($"/api/v1/servers/{serverId}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
    }

    [Fact]
    public void ListeningEventClassifier_DoesNotMark65SecondsAsEarlySkip()
    {
        // 65s of a 321s track (~20%) must be mid_skip, NOT early_skip
        var kind = ListeningEventClassifier.Classify(65, 321, trackChanged: true, wasPaused: false, minimumSeconds: 5);
        Assert.Equal(ListeningEventTypes.MidSkip, kind);

        // 10s of a 240s track IS early_skip
        var early = ListeningEventClassifier.Classify(10, 240, trackChanged: true, wasPaused: false, minimumSeconds: 5);
        Assert.Equal(ListeningEventTypes.EarlySkip, early);
    }

    [Fact]
    public async Task ActivityEndpoints_RecordAndFilterClientEvents()
    {
        var post = await _client.PostAsJsonAsync("/api/v1/activity/client-event", new
        {
            category = "queue",
            source = "smart_shuffle_live",
            clientName = "Finamp",
            action = "smart_shuffle_live_skipped",
            status = "skipped",
            summary = "Smart Shuffle skipped: client does not support remote queue control.",
            decision = "Skipped",
            reason = "Finamp manages playback locally.",
        });
        post.EnsureSuccessStatusCode();

        var filtered = await _client.GetFromJsonAsync<List<ActivityEventRecord>>("/api/v1/activity?category=queue&q=Finamp");
        Assert.NotNull(filtered);
        Assert.Contains(filtered!, e => e.ClientName == "Finamp" && e.Status == "skipped");
    }

    [Fact]
    public async Task RecommendSimilar_ExcludesExplicitTrackIdsAndServerItemIds()
    {
        var serverId = $"jf-excl-{Guid.NewGuid():N}";
        var initial = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
        });
        initial.EnsureSuccessStatusCode();
        var initialBody = await initial.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(initialBody);
        Assert.True(initialBody!.Items.Count >= 3);

        var first = initialBody.Items[0];
        var second = initialBody.Items[1];
        var secondServerGuid = Guid.NewGuid().ToString("N");

        var sync = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput
                {
                    ServerItemId = secondServerGuid,
                    Artist = second.ArtistName,
                    Title = second.Title,
                    Mbid = second.RecordingMbid,
                    Isrc = second.Isrc,
                },
            ],
        });
        sync.EnsureSuccessStatusCode();

        var filtered = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
            ExcludeTrackIds = [first.TrackId],
            ExcludeServerItemIds = [secondServerGuid],
        });
        filtered.EnsureSuccessStatusCode();
        var filteredBody = await filtered.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(filteredBody);
        Assert.DoesNotContain(filteredBody!.Items, i => i.TrackId == first.TrackId);
        Assert.DoesNotContain(filteredBody.Items, i => i.TrackId == second.TrackId);
    }

    [Fact]
    public async Task RecommendSimilar_ExcludesRecentlyPlayedForSmartShuffleAndQueues()
    {
        var serverId = $"jf-recent-{Guid.NewGuid():N}";
        var userId = $"usr-{Guid.NewGuid():N}";

        var baseline = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
            RequestSource = "smart_shuffle_live",
        });
        baseline.EnsureSuccessStatusCode();
        var baselineBody = await baseline.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(baselineBody);
        Assert.NotEmpty(baselineBody!.Items);

        var playedTrack = baselineBody.Items[0];
        var ev = await _client.PostAsJsonAsync("/api/v1/events", new
        {
            serverId,
            userId,
            trackId = playedTrack.TrackId,
            artist = playedTrack.ArtistName,
            title = playedTrack.Title,
            eventType = "completed",
            durationSeconds = 200,
            listenedSeconds = 195,
            playedAt = DateTimeOffset.UtcNow,
        });
        ev.EnsureSuccessStatusCode();

        var afterPlay = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
            RequestSource = "smart_shuffle_live",
        });
        afterPlay.EnsureSuccessStatusCode();
        var afterBody = await afterPlay.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(afterBody);
        Assert.NotEmpty(afterBody!.Items);
        Assert.DoesNotContain(afterBody.Items, i => i.TrackId == playedTrack.TrackId);
    }

    [Fact]
    public async Task RecommendSimilar_LibraryOnlyZeroFamiliarity_ReturnsLibraryTracksAndRespectsPrefetchToggle()
    {
        var serverId = $"jf-fam0-{Guid.NewGuid():N}";
        var initial = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            SeedTrackId = 94,
            Limit = 10,
            IncludeMissing = true,
        });
        initial.EnsureSuccessStatusCode();
        var initialBody = await initial.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(initialBody);
        Assert.True(initialBody!.Items.Count >= 2);
        var libTrack = initialBody.Items[0];

        var sync = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput
                {
                    ServerItemId = Guid.NewGuid().ToString("N"),
                    Artist = libTrack.ArtistName,
                    Title = libTrack.Title,
                    Mbid = libTrack.RecordingMbid,
                    Isrc = libTrack.Isrc,
                },
            ],
        });
        sync.EnsureSuccessStatusCode();

        // Turn Hub AutoPrefetchMissing OFF; caller passing PrefetchMissingCount must NOT enqueue downloads.
        var settings = await _client.GetFromJsonAsync<AppSettings>("/api/v1/settings");
        settings!.AutoPrefetchMissing = false;
        settings.DownloaderProvider = "melodybridge";
        settings.DownloaderUrl = "http://127.0.0.1:9";
        (await _client.PutAsJsonAsync("/api/v1/settings", settings)).EnsureSuccessStatusCode();

        var libOnly = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            SeedTrackId = 94,
            Limit = 5,
            FamiliarityMix = 0,
            LibraryOnly = true,
            IncludeMissing = false,
            PrefetchMissingCount = 3,
            RequestSource = "smart_queue_live",
        });
        libOnly.EnsureSuccessStatusCode();
        var body = await libOnly.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(body);
        Assert.Contains(body!.Items, i => i.TrackId == libTrack.TrackId && i.InLibrary);
        Assert.Equal(0, body.PrefetchQueued);
    }

    [Fact]
    public void HasPendingPluginAction_DoesNotClaimLease()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mb-pending-{Guid.NewGuid():N}.sqlite");
        try
        {
            var store = new AppConfigStore(dbPath);
            var serverId = "jf-lease-test";
            store.UpsertServer(new ServerRegisterRequest
            {
                ServerId = serverId,
                ServerType = "jellyfin",
                ServerName = "Lease Test",
            });
            var actionId = store.QueuePluginAction(serverId, null, "create_playlist", new { name = "Keep Me" });

            Assert.False(store.HasPendingPluginAction(serverId, "refresh_library"));
            Assert.True(store.HasPendingPluginAction(serverId, "create_playlist"));

            // Real claim-on-read by the plugin must still see the untouched pending action.
            var claimed = store.ListPendingPluginActions(serverId);
            Assert.Single(claimed);
            Assert.Equal(actionId, claimed[0].Id);
            Assert.True(store.HasPendingPluginAction(serverId, "create_playlist"));
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task RecommendSimilar_LibraryOnly_FamiliaritySplitsPlayedVsUnplayedAndLogsQueuedDownloads()
    {
        var serverId = $"jf-famsplit-{Guid.NewGuid():N}";
        var userId = "user-famsplit";
        var initial = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            SeedTrackId = 94,
            Limit = 12,
            IncludeMissing = true,
        });
        initial.EnsureSuccessStatusCode();
        var pool = (await initial.Content.ReadFromJsonAsync<HubSimilarResponse>())!.Items;
        Assert.True(pool.Count >= 6);

        var playedTracks = pool.Take(2).ToList();
        var unplayedTracks = pool.Skip(2).Take(2).ToList();

        var sync = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items = playedTracks.Concat(unplayedTracks).Select(t => new HubLibraryItemInput
            {
                ServerItemId = Guid.NewGuid().ToString("N"),
                Artist = t.ArtistName,
                Title = t.Title,
                Mbid = t.RecordingMbid,
                Isrc = t.Isrc,
            }).ToList(),
        });
        sync.EnsureSuccessStatusCode();

        // Mark playedTracks as favorites so they are strictly "familiar/liked" in the taste profile.
        var fav = await _client.PostAsJsonAsync("/api/v1/favorites/sync", new HubFavoritesSyncRequest
        {
            ServerId = serverId,
            UserId = userId,
            Items = playedTracks.Select(t => new HubPlaylistTrackInput
            {
                ServerItemId = Guid.NewGuid().ToString("N"),
                Artist = t.ArtistName,
                Title = t.Title,
                Mbid = t.RecordingMbid,
                Isrc = t.Isrc,
            }).ToList(),
        });
        fav.EnsureSuccessStatusCode();

        // Enable AutoPrefetchMissing with a local unreachable MelodyBridge so DownloadQueue still enqueues jobs.
        var settings = await _client.GetFromJsonAsync<AppSettings>("/api/v1/settings");
        settings!.AutoPrefetchMissing = true;
        settings.AutoPrefetchDailyLimit = 20;
        settings.DownloaderProvider = "melodybridge";
        settings.DownloaderUrl = "http://127.0.0.1:9";
        (await _client.PutAsJsonAsync("/api/v1/settings", settings)).EnsureSuccessStatusCode();

        // 100% familiarity: prioritizes liked/played library tracks and skips prefetching new tracks.
        var fam100Res = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 2,
            FamiliarityMix = 100,
            LibraryOnly = true,
            IncludeMissing = false,
            PrefetchMissingCount = 3,
            RequestSource = "smart_queue_live",
        });
        fam100Res.EnsureSuccessStatusCode();
        var fam100 = await fam100Res.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(fam100);
        Assert.Equal(0, fam100!.PrefetchQueued);
        Assert.All(fam100.Items, item => Assert.True(item.InLibrary));
        Assert.Contains(fam100.Items, i => playedTracks.Any(p => p.TrackId == i.TrackId));

        // 0% familiarity: prioritizes unplayed library tracks and queues missing discoveries to download.
        var fam0Res = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 2,
            FamiliarityMix = 0,
            LibraryOnly = true,
            IncludeMissing = false,
            PrefetchMissingCount = 2,
            RequestSource = "smart_queue_live",
        });
        fam0Res.EnsureSuccessStatusCode();
        var fam0 = await fam0Res.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(fam0);
        Assert.All(fam0!.Items, item => Assert.True(item.InLibrary));
        Assert.Contains(fam0.Items, i => unplayedTracks.Any(u => u.TrackId == i.TrackId));
        Assert.True(fam0.PrefetchQueued > 0);

        var activity = await _client.GetFromJsonAsync<List<ActivityEventRecord>>("/api/v1/activity?category=queue&limit=10");
        Assert.NotNull(activity);
        Assert.Contains(activity!, e => e.Tracks.Any(t => t.Status == "queued"));
    }

    [Fact]
    public void ListeningEvents_CrossSourceDeduplication_HandlesTimezoneOffsetsLongTracksUnicodeAndUpgrade()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mb-dedup-{Guid.NewGuid():N}.sqlite");
        try
        {
            var store = new AppConfigStore(dbPath);
            var baseUtc = new DateTimeOffset(2026, 12, 22, 19, 0, 0, TimeSpan.Zero);

            // 1) Jellyfin play at 20:00:00+01:00 (= 19:00:00Z), then ListenBrainz play 4m15s later with Unicode dash in title.
            var r1 = store.RecordOrUpgradeListeningEvent(new ListeningEventRecord
            {
                TrackId = 1001,
                Artist = "a\u2010ha",
                Title = "Take On Me",
                ArtistKey = TextNormalizer.PrimaryArtistKey("a\u2010ha"),
                StartedAt = baseUtc.ToOffset(TimeSpan.FromHours(1)),
                DurationSeconds = 225,
                ListenedSeconds = 220,
                CompletionRatio = 0.98,
                EventType = ListeningEventTypes.Completed,
                HourOfDay = 20,
                DayOfWeek = 2,
                Source = "plugin:jellyfin",
                CreatedAt = baseUtc,
            });
            Assert.Equal(AppConfigStore.ListeningEventWriteResult.Inserted, r1);

            var lbDup = store.AddListeningEventsBatch(
            [
                new ListeningEventRecord
                {
                    TrackId = 1001,
                    Artist = "a-ha",
                    Title = "Take On Me",
                    ArtistKey = TextNormalizer.PrimaryArtistKey("a-ha"),
                    StartedAt = baseUtc.AddMinutes(4).AddSeconds(15),
                    DurationSeconds = 225,
                    ListenedSeconds = 225,
                    CompletionRatio = 1.0,
                    EventType = ListeningEventTypes.SyncedPlay,
                    HourOfDay = 19,
                    DayOfWeek = 2,
                    Source = "listenbrainz_sync",
                    CreatedAt = baseUtc,
                },
            ]);
            Assert.Equal(0, lbDup);

            // 2) Reverse order: ListenBrainz synced_play first, then Jellyfin completed upgrades in place.
            var lbTime = baseUtc.AddHours(-2);
            Assert.Equal(1, store.AddListeningEventsBatch(
            [
                new ListeningEventRecord
                {
                    TrackId = 2002,
                    Artist = "David Bowie",
                    Title = "\u201CHeroes\u201D",
                    ArtistKey = TextNormalizer.PrimaryArtistKey("David Bowie"),
                    StartedAt = lbTime,
                    DurationSeconds = 365,
                    ListenedSeconds = 365,
                    CompletionRatio = 1.0,
                    EventType = ListeningEventTypes.SyncedPlay,
                    HourOfDay = 17,
                    DayOfWeek = 2,
                    Source = "listenbrainz_sync",
                    CreatedAt = lbTime,
                },
            ]));

            var upgraded = store.RecordOrUpgradeListeningEvent(new ListeningEventRecord
            {
                TrackId = 2002,
                Artist = "David Bowie",
                Title = "Heroes",
                ArtistKey = TextNormalizer.PrimaryArtistKey("David Bowie"),
                StartedAt = lbTime.AddMinutes(6).AddSeconds(10),
                DurationSeconds = 365,
                ListenedSeconds = 350,
                CompletionRatio = 0.96,
                EventType = ListeningEventTypes.Completed,
                HourOfDay = 18,
                DayOfWeek = 2,
                Source = "plugin:jellyfin",
                CreatedAt = lbTime.AddMinutes(6),
            });
            Assert.Equal(AppConfigStore.ListeningEventWriteResult.Upgraded, upgraded);

            // 3) Same-source replay 3m10s apart stays as 2 separate rows.
            var rReplay = store.RecordOrUpgradeListeningEvent(new ListeningEventRecord
            {
                TrackId = 1001,
                Artist = "a\u2010ha",
                Title = "Take On Me",
                ArtistKey = TextNormalizer.PrimaryArtistKey("a\u2010ha"),
                StartedAt = baseUtc.AddMinutes(3).AddSeconds(10),
                DurationSeconds = 225,
                ListenedSeconds = 225,
                CompletionRatio = 1.0,
                EventType = ListeningEventTypes.Replayed,
                HourOfDay = 20,
                DayOfWeek = 2,
                Source = "plugin:jellyfin",
                CreatedAt = baseUtc.AddMinutes(3),
            });
            Assert.Equal(AppConfigStore.ListeningEventWriteResult.Inserted, rReplay);

            var all = store.ListListeningEvents(20);
            Assert.Equal(3, all.Count);
            var bowie = Assert.Single(all, e => e.TrackId == 2002);
            Assert.Equal("plugin:jellyfin", bowie.Source);
            Assert.Equal(ListeningEventTypes.Completed, bowie.EventType);

            // 4) Startup migration cleans pre-existing duplicate cross-source rows inserted directly.
            store.AddListeningEvent(new ListeningEventRecord
            {
                TrackId = 3003,
                Artist = "Spin Doctors",
                Title = "Two Princes",
                ArtistKey = TextNormalizer.PrimaryArtistKey("Spin Doctors"),
                StartedAt = baseUtc.AddHours(-5),
                DurationSeconds = 256,
                ListenedSeconds = 256,
                CompletionRatio = 1.0,
                EventType = ListeningEventTypes.SyncedPlay,
                HourOfDay = 14,
                DayOfWeek = 2,
                Source = "listenbrainz_sync",
                CreatedAt = baseUtc.AddHours(-5),
            });
            store.AddListeningEvent(new ListeningEventRecord
            {
                TrackId = 3003,
                Artist = "Spin Doctors",
                Title = "Two Princes",
                ArtistKey = TextNormalizer.PrimaryArtistKey("Spin Doctors"),
                StartedAt = baseUtc.AddHours(-5).ToOffset(TimeSpan.FromHours(1)).AddMinutes(3),
                DurationSeconds = 256,
                ListenedSeconds = 250,
                CompletionRatio = 0.98,
                EventType = ListeningEventTypes.Completed,
                HourOfDay = 15,
                DayOfWeek = 2,
                Source = "plugin:jellyfin",
                CreatedAt = baseUtc.AddHours(-5),
            });
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var reset = conn.CreateCommand();
                reset.CommandText = "DELETE FROM settings WHERE key = 'listening_dedup_v1'";
                reset.ExecuteNonQuery();
            }
            var reopened = new AppConfigStore(dbPath);
            var spinRows = reopened.ListListeningEvents(50).Where(e => e.TrackId == 3003).ToList();
            Assert.Single(spinRows);
            Assert.Equal("plugin:jellyfin", spinRows[0].Source);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }
}
