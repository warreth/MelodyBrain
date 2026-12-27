using System.Net;
using System.Net.Http.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBrain.Api.Tests;

public sealed class Phase2RegressionTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public Phase2RegressionTests(ApiFactory factory)
    {
        _factory = factory;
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

    [Fact]
    public async Task AutoDownloadedTrack_IsMappedAndPrioritizedInLiveQueuesUntilPlayed()
    {
        var serverId = "jf-autodl-" + Guid.NewGuid().ToString("N")[..6];
        var userId = "u-autodl-" + Guid.NewGuid().ToString("N")[..6];

        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "AutoDownload Jellyfin",
            PluginVersion = "0.2.0",
        });

        var store = _factory.Services.GetRequiredService<BrainStore>();
        var config = _factory.Services.GetRequiredService<AppConfigStore>();
        var recService = _factory.Services.GetRequiredService<RecommendationService>();

        // Pick a seed and gather a realistic pool of library tracks so favorites outscore
        // a newly downloaded track, plus one missing discovery track that gets auto-downloaded.
        List<TrackRecord> pool;
        using (var lease = store.Acquire())
        {
            var raw = recService.Radio(new RadioRequest
            {
                SeedTrackIds = [94],
                Limit = 60,
                UsePersonalization = false,
            });
            Assert.True(raw.Items.Count >= 35, "Expected at least 35 neighbors in smoke bundle.");
            pool = raw.Items
                .Select(i => lease.Snapshot.GetTrack(i.TrackId))
                .Where(t => t is not null)
                .Cast<TrackRecord>()
                .ToList();
        }

        // Sync first 25 neighbors as existing library tracks, and hold neighbor #26 as the
        // track that MelodyBrain auto-downloads (similar to the seed, but not the #1 closest).
        var existingLibrary = pool.Take(25).ToList();
        var downloadedTrack = pool[25];

        var syncItems = existingLibrary.Select((t, idx) => new HubLibraryItemInput
        {
            ServerItemId = $"lib-{idx}",
            Mbid = t.RecordingMbid,
            Isrc = t.Isrc,
            Artist = t.ArtistName,
            Title = t.Title,
        }).ToList();

        var initialSync = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items = syncItems,
        });
        initialSync.EnsureSuccessStatusCode();

        // Mark the first 15 existing library tracks as liked/played favorites so personal reranking
        // strongly favors them over any unplayed track.
        var favItems = existingLibrary.Take(15).Select((t, idx) => new HubPlaylistTrackInput
        {
            ServerItemId = $"lib-{idx}",
            TrackId = t.TrackId,
            Artist = t.ArtistName,
            Title = t.Title,
        }).ToList();
        var favRes = await _client.PostAsJsonAsync("/api/v1/favorites/sync", new HubFavoritesSyncRequest
        {
            ServerId = serverId,
            UserId = userId,
            Items = favItems,
        });
        favRes.EnsureSuccessStatusCode();

        // Record a completed auto-download job and request for downloadedTrack.
        var jobId = "dl-" + Guid.NewGuid().ToString("N")[..8];
        var dlTime = DateTimeOffset.UtcNow.AddMinutes(-3);
        config.SaveDownloadJob(new DownloadJobRecord
        {
            Id = jobId,
            TrackId = downloadedTrack.TrackId,
            RecordingMbid = downloadedTrack.RecordingMbid,
            Isrc = downloadedTrack.Isrc,
            Artist = downloadedTrack.ArtistName,
            Title = downloadedTrack.Title,
            Source = "autoplay",
            Status = "completed",
            CreatedAt = dlTime.AddSeconds(-20),
            UpdatedAt = dlTime,
        });
        config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = jobId,
            ServerId = serverId,
            TrackId = downloadedTrack.TrackId,
            TrackMbid = downloadedTrack.RecordingMbid,
            Isrc = downloadedTrack.Isrc,
            Artist = downloadedTrack.ArtistName,
            Title = downloadedTrack.Title,
            TargetPlaylist = "downloads",
            RequestedAt = dlTime.AddSeconds(-20),
            BridgeStatus = "completed",
            ProgressPercent = 100,
            CompletedAt = dlTime,
        });

        // Simulate Jellyfin scanning the downloaded file WITHOUT MBID/ISRC and with a YouTube-style suffix.
        var downloadedItemId = Guid.NewGuid().ToString("N");
        var incSync = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Items =
            [
                new HubLibraryItemInput
                {
                    ServerItemId = downloadedItemId,
                    Mbid = null,
                    Isrc = null,
                    Artist = downloadedTrack.ArtistName,
                    Title = $"{downloadedTrack.Title} (Official Audio)",
                },
            ],
        });
        incSync.EnsureSuccessStatusCode();

        // 1. Smart Queue must include the freshly auto-downloaded track even with FamiliarityMix=70.
        var sqRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 5,
            FamiliarityMix = 70,
            LibraryOnly = true,
            IncludeMissing = false,
            RequestSource = "smart_queue_live",
        });
        sqRes.EnsureSuccessStatusCode();
        var sq = await sqRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(sq);
        var sqHit = sq!.Items.FirstOrDefault(i => i.TrackId == downloadedTrack.TrackId);
        Assert.NotNull(sqHit);
        Assert.Equal(downloadedItemId, sqHit!.ServerItemId);
        Assert.Equal("New auto-downloaded discovery", sqHit.Reason);

        // 2. Smart Shuffle live only injects Items[0], so the auto-downloaded track must be at slot 0.
        var ssRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 5,
            FamiliarityMix = 70,
            LibraryOnly = true,
            IncludeMissing = false,
            RequestSource = "smart_shuffle_live",
        });
        ssRes.EnsureSuccessStatusCode();
        var ss = await ssRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(ss);
        Assert.NotEmpty(ss!.Items);
        Assert.Equal(downloadedTrack.TrackId, ss.Items[0].TrackId);

        // 3. Jellyfin Instant Mix must also surface the freshly auto-downloaded track.
        var imRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 5,
            FamiliarityMix = 70,
            LibraryOnly = true,
            IncludeMissing = false,
            RequestSource = "jellyfin_instant_mix",
        });
        imRes.EnsureSuccessStatusCode();
        var im = await imRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(im);
        Assert.Contains(im!.Items, i => i.TrackId == downloadedTrack.TrackId);

        // 4. FamiliarityMix=100 respects familiar-only preference and does not force unplayed downloads.
        var fam100Res = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 5,
            FamiliarityMix = 100,
            LibraryOnly = true,
            IncludeMissing = false,
            RequestSource = "smart_queue_live",
        });
        fam100Res.EnsureSuccessStatusCode();
        var fam100 = await fam100Res.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(fam100);
        Assert.DoesNotContain(fam100!.Items, i => i.Reason == "New auto-downloaded discovery");

        // 5. Once the user plays the auto-downloaded track, it stops being treated as an unplayed download.
        config.RecordOrUpgradeListeningEvent(new ListeningEventRecord
        {
            ServerUserId = userId,
            TrackId = downloadedTrack.TrackId,
            ServerItemId = downloadedItemId,
            Artist = downloadedTrack.ArtistName,
            Title = downloadedTrack.Title,
            ArtistKey = TextNormalizer.PrimaryArtistKey(downloadedTrack.ArtistName),
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-30),
            DurationSeconds = 200,
            ListenedSeconds = 195,
            CompletionRatio = 0.975,
            EventType = ListeningEventTypes.Completed,
            HourOfDay = DateTimeOffset.UtcNow.Hour,
            DayOfWeek = (int)DateTimeOffset.UtcNow.DayOfWeek,
            Source = $"plugin:{serverId}",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var afterPlayRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 5,
            FamiliarityMix = 70,
            LibraryOnly = true,
            IncludeMissing = false,
            ExcludeRecentPlayed = false,
            RequestSource = "smart_queue_live",
        });
        afterPlayRes.EnsureSuccessStatusCode();
        var afterPlay = await afterPlayRes.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(afterPlay);
        Assert.DoesNotContain(afterPlay!.Items, i => i.TrackId == downloadedTrack.TrackId && i.Reason == "New auto-downloaded discovery");
    }

    [Fact]
    public async Task AutoDownloadedTrack_DroppedByFreshQuotaOrArtistCap_StillSurfacesInLiveQueue()
    {
        var serverId = "jf-autodl-deep-" + Guid.NewGuid().ToString("N")[..6];
        var userId = "u-autodl-deep-" + Guid.NewGuid().ToString("N")[..6];

        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Deep Pool Jellyfin",
            PluginVersion = "0.2.0",
        });

        var store = _factory.Services.GetRequiredService<BrainStore>();
        var config = _factory.Services.GetRequiredService<AppConfigStore>();
        var recService = _factory.Services.GetRequiredService<RecommendationService>();

        // Search raw nearest neighbors of seed 94 (without maxPerArtist=2 or fresh-quota truncation),
        // sync a large library with favorites, and select the highest-similarity track that raw
        // Radio(Limit=100, FamiliarityMix=70) drops from result.Items. HubService.RecommendSimilar
        // must still score and boost that track via ScoreLibraryTracksForSeeds.
        List<TrackRecord> rawNeighbors;
        using (var lease = store.Acquire())
        {
            var seedVec = lease.Snapshot.GetTrackVector(94);
            Assert.NotNull(seedVec);
            rawNeighbors = lease.Snapshot.SearchTracks(seedVec!, 250)
                .Select(h => (long)h.Key)
                .Where(id => id != 94)
                .Select(id => lease.Snapshot.GetTrack(id))
                .Where(t => t is not null)
                .Cast<TrackRecord>()
                .ToList();
        }
        Assert.True(rawNeighbors.Count >= 140, $"Expected >=140 neighbors, got {rawNeighbors.Count}.");

        var libraryTracks = rawNeighbors.Take(220).ToList();
        var syncItems = libraryTracks.Select((t, idx) => new HubLibraryItemInput
        {
            ServerItemId = $"deep-lib-{idx}",
            Mbid = t.RecordingMbid,
            Isrc = t.Isrc,
            Artist = t.ArtistName,
            Title = t.Title,
        }).ToList();

        var initRes = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items = syncItems,
        });
        initRes.EnsureSuccessStatusCode();

        // Keep the top 40 closest neighbors unplayed and mark the remaining 180 as favorites.
        // That way Radio(Limit=100, FamiliarityMix=70) easily fills 70 familiar slots from the 180
        // favorites and fills all 30 fresh slots from indices 0..29, dropping high-similarity
        // unplayed tracks at indices 30..39 from result.Items.
        var favTracks = libraryTracks.Skip(40).ToList();
        var favIds = favTracks.Select(t => t.TrackId).ToHashSet();
        var favRes = await _client.PostAsJsonAsync("/api/v1/favorites/sync", new HubFavoritesSyncRequest
        {
            ServerId = serverId,
            UserId = userId,
            Items = favTracks.Select((t, idx) => new HubPlaylistTrackInput
            {
                ServerItemId = $"deep-lib-{40 + idx}",
                TrackId = t.TrackId,
                Artist = t.ArtistName,
                Title = t.Title,
            }).ToList(),
        });
        favRes.EnsureSuccessStatusCode();

        // Find the closest unplayed library track that Radio(Limit=100, FamiliarityMix=70) drops.
        var allLibIds = libraryTracks.Select(t => t.TrackId).ToList();
        var radioWithoutBoost = recService.Radio(new RadioRequest
        {
            SeedTrackIds = [94],
            Limit = 100,
            LibraryOnly = true,
            LibraryTrackIds = allLibIds,
            FamiliarityMix = 70,
            UsePersonalization = true,
        });
        var returnedByRadio = radioWithoutBoost.Items.Select(i => i.TrackId).ToHashSet();
        var deepDownload = libraryTracks.FirstOrDefault(t => !favIds.Contains(t.TrackId) && !returnedByRadio.Contains(t.TrackId));
        Assert.NotNull(deepDownload);
        var deepItemId = $"deep-lib-{libraryTracks.FindIndex(t => t.TrackId == deepDownload!.TrackId)}";
        var inFlightTrack = rawNeighbors.First(t => !allLibIds.Contains(t.TrackId));

        var jobId = "dl-deep-" + Guid.NewGuid().ToString("N")[..8];
        var dlTime = DateTimeOffset.UtcNow.AddMinutes(-2);
        config.SaveDownloadJob(new DownloadJobRecord
        {
            Id = jobId,
            TrackId = deepDownload!.TrackId,
            RecordingMbid = deepDownload.RecordingMbid,
            Isrc = deepDownload.Isrc,
            Artist = deepDownload.ArtistName,
            Title = deepDownload.Title,
            Source = "autoplay",
            Status = "completed",
            CreatedAt = dlTime.AddSeconds(-15),
            UpdatedAt = dlTime,
        });
        config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = jobId,
            ServerId = serverId,
            TrackId = deepDownload.TrackId,
            TrackMbid = deepDownload.RecordingMbid,
            Isrc = deepDownload.Isrc,
            Artist = deepDownload.ArtistName,
            Title = deepDownload.Title,
            TargetPlaylist = "downloads",
            RequestedAt = dlTime.AddSeconds(-15),
            BridgeStatus = "completed",
            ProgressPercent = 100,
            CompletedAt = dlTime,
        });

        // Also register a second server to test multi-server + in-flight "downloading" binding.
        var otherServerId = "jf-other-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = otherServerId,
            ServerType = "jellyfin",
            ServerName = "Other Server",
            PluginVersion = "0.2.0",
        });

        var inFlightId = "dl-inflight-" + Guid.NewGuid().ToString("N")[..8];
        config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = inFlightId,
            ServerId = serverId,
            TrackId = inFlightTrack.TrackId,
            TrackMbid = inFlightTrack.RecordingMbid,
            Isrc = inFlightTrack.Isrc,
            Artist = inFlightTrack.ArtistName,
            Title = inFlightTrack.Title,
            TargetPlaylist = "downloads",
            RequestedAt = DateTimeOffset.UtcNow.AddSeconds(-20),
            BridgeStatus = "downloading",
            ProgressPercent = 65,
        });

        var inFlightItemId = Guid.NewGuid().ToString("N");
        var incRes = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Items =
            [
                new HubLibraryItemInput
                {
                    ServerItemId = inFlightItemId,
                    Mbid = null,
                    Isrc = null,
                    Artist = inFlightTrack.ArtistName,
                    Title = $"{inFlightTrack.Title} (Official Video)",
                },
            ],
        });
        incRes.EnsureSuccessStatusCode();

        // Confirm the in-flight download bound to the exact requested TrackId despite BridgeStatus="downloading".
        var mappedInFlight = config.FindTrackIdByServerItemId(serverId, inFlightItemId);
        Assert.Equal(inFlightTrack.TrackId, mappedInFlight);

        // Confirm deepDownload was omitted by Radio() alone, yet RecommendSimilar still boosts it.
        Assert.DoesNotContain(radioWithoutBoost.Items, i => i.TrackId == deepDownload.TrackId);

        var res = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new HubSimilarRequest
        {
            ServerId = serverId,
            UserId = userId,
            SeedTrackId = 94,
            Limit = 5,
            FamiliarityMix = 70,
            LibraryOnly = true,
            IncludeMissing = false,
            RequestSource = "smart_queue_live",
        });
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<HubSimilarResponse>();
        Assert.NotNull(body);
        var hit = body!.Items.FirstOrDefault(i => i.TrackId == deepDownload.TrackId);
        Assert.NotNull(hit);
        Assert.Equal(deepItemId, hit!.ServerItemId);
        Assert.Equal("New auto-downloaded discovery", hit.Reason);
    }

    [Fact]
    public async Task SyncLibrary_RecentDownloadMatching_DoesNotHijackExistingOrConflictingTracks()
    {
        var serverId = "jf-nohijack-" + Guid.NewGuid().ToString("N")[..6];
        await _client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "No Hijack Test",
            PluginVersion = "0.2.0",
        });

        var store = _factory.Services.GetRequiredService<BrainStore>();
        var config = _factory.Services.GetRequiredService<AppConfigStore>();

        TrackRecord existingTrack;
        TrackRecord otherTrack;
        TrackRecord cancelledTrack;
        using (var lease = store.Acquire())
        {
            existingTrack = lease.Snapshot.GetTrack(94)!;
            var neighbors = lease.Snapshot.SearchTracks(lease.Snapshot.GetTrackVector(94)!, 10)
                .Select(h => lease.Snapshot.GetTrack((long)h.Key))
                .Where(t => t is not null && t.TrackId != existingTrack.TrackId)
                .Cast<TrackRecord>()
                .Take(2)
                .ToList();
            otherTrack = neighbors[0];
            cancelledTrack = neighbors[1];
        }

        // Seed existingTrack accurately into server_library_map cache.
        var existingItemId = "existing-" + Guid.NewGuid().ToString("N")[..6];
        var seedRes = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items =
            [
                new HubLibraryItemInput
                {
                    ServerItemId = existingItemId,
                    Mbid = existingTrack.RecordingMbid,
                    Isrc = existingTrack.Isrc,
                    Artist = existingTrack.ArtistName,
                    Title = existingTrack.Title,
                },
            ],
        });
        seedRes.EnsureSuccessStatusCode();
        Assert.Equal(existingTrack.TrackId, config.FindTrackIdByServerItemId(serverId, existingItemId));

        // Ensure existingTrack title is >= 4 chars or fall back to checking via prefix logic.
        // Record a recent download with the SAME artist, a prefix-matching title "(Acoustic)", and a DIFFERENT MBID.
        var dlTime = DateTimeOffset.UtcNow.AddMinutes(-1);
        config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = "dl-prefix-" + Guid.NewGuid().ToString("N")[..8],
            ServerId = serverId,
            TrackId = otherTrack.TrackId,
            TrackMbid = "00000000-0000-0000-0000-00000000dead",
            Isrc = null,
            Artist = existingTrack.ArtistName,
            Title = $"{existingTrack.Title} (Acoustic)",
            TargetPlaylist = "downloads",
            RequestedAt = dlTime,
            BridgeStatus = "completed",
            ProgressPercent = 100,
            CompletedAt = dlTime,
        });

        // Also record a fuzzy download without MBID/ISRC to verify existing cached row is NOT hijacked.
        config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = "dl-prefix-nom-" + Guid.NewGuid().ToString("N")[..8],
            ServerId = serverId,
            TrackId = otherTrack.TrackId,
            TrackMbid = null,
            Isrc = null,
            Artist = existingTrack.ArtistName,
            Title = $"{existingTrack.Title} (Remix)",
            TargetPlaylist = "downloads",
            RequestedAt = dlTime.AddSeconds(1),
            BridgeStatus = "completed",
            ProgressPercent = 100,
            CompletedAt = dlTime.AddSeconds(1),
        });

        // Also record a cancelled download request with an unlisted artist/title and confirm
        // MatchRecentDownload ignores it (does NOT bind the unmatched item to cancelledTrack.TrackId).
        const string cancelledArtist = "ZZZ Unlisted Cancelled Artist";
        const string cancelledTitle = "ZZZ Unlisted Cancelled Song";
        config.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = "dl-cancel-" + Guid.NewGuid().ToString("N")[..8],
            ServerId = serverId,
            TrackId = cancelledTrack.TrackId,
            TrackMbid = cancelledTrack.RecordingMbid,
            Isrc = cancelledTrack.Isrc,
            Artist = cancelledArtist,
            Title = cancelledTitle,
            TargetPlaylist = "downloads",
            RequestedAt = dlTime,
            BridgeStatus = "cancelled",
            ProgressPercent = 0,
        });

        var conflictItemId = "conflict-" + Guid.NewGuid().ToString("N")[..6];
        var cancelledItemId = "cancelled-" + Guid.NewGuid().ToString("N")[..6];
        var syncRes = await _client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Items =
            [
                // Existing cached track must remain mapped to existingTrack.TrackId, NOT otherTrack.TrackId.
                new HubLibraryItemInput
                {
                    ServerItemId = existingItemId,
                    Mbid = existingTrack.RecordingMbid,
                    Isrc = existingTrack.Isrc,
                    Artist = existingTrack.ArtistName,
                    Title = existingTrack.Title,
                },
                // Unmatched item with contradicting MBID must NOT fuzzy-bind to otherTrack.TrackId.
                new HubLibraryItemInput
                {
                    ServerItemId = conflictItemId,
                    Mbid = "11111111-1111-1111-1111-11111111beef",
                    Isrc = null,
                    Artist = existingTrack.ArtistName,
                    Title = $"{existingTrack.Title} (Acoustic Live)",
                },
                // Unmatched decorated item whose only download request was cancelled must NOT bind.
                new HubLibraryItemInput
                {
                    ServerItemId = cancelledItemId,
                    Mbid = null,
                    Isrc = null,
                    Artist = cancelledArtist,
                    Title = $"{cancelledTitle} (Official Video)",
                },
            ],
        });
        syncRes.EnsureSuccessStatusCode();

        Assert.Equal(existingTrack.TrackId, config.FindTrackIdByServerItemId(serverId, existingItemId));
        Assert.NotEqual(otherTrack.TrackId, config.FindTrackIdByServerItemId(serverId, conflictItemId));
        Assert.NotEqual(cancelledTrack.TrackId, config.FindTrackIdByServerItemId(serverId, cancelledItemId));
    }
}
