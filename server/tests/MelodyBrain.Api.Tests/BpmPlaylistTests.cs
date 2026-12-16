using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBrain.Api.Tests;

public sealed class BpmPlaylistTests
{
    [Fact]
    public void BpmMatcher_ValidatesRangeToleranceAndHalfDoubleTime()
    {
        var exactSpec = BpmFilterSpec.Create(170, null, includeHalfDoubleTime: false)!;
        Assert.True(exactSpec.IsExact);
        Assert.Equal("170 BPM", exactSpec.RangeLabel);
        Assert.True(BpmMatcher.Match(170.0, exactSpec).IsMatch);
        Assert.True(BpmMatcher.Match(169.6, exactSpec).IsMatch);
        Assert.True(BpmMatcher.Match(170.5, exactSpec).IsMatch);
        Assert.False(BpmMatcher.Match(169.4, exactSpec).IsMatch);
        Assert.False(BpmMatcher.Match(85.0, exactSpec).IsMatch);

        var rangeSpec = BpmFilterSpec.Create(170, 175, includeHalfDoubleTime: false)!;
        Assert.False(rangeSpec.IsExact);
        Assert.Equal("170-175 BPM", rangeSpec.RangeLabel);
        Assert.True(BpmMatcher.Match(173.7, rangeSpec).IsMatch);
        Assert.False(BpmMatcher.Match(168.0, rangeSpec).IsMatch);
        Assert.False(BpmMatcher.Match(86.5, rangeSpec).IsMatch);
        Assert.True(BpmMatcher.IsHalfTimeOctaveCandidate(86.5, rangeSpec));
        Assert.False(BpmMatcher.IsHalfTimeOctaveCandidate(128.0, rangeSpec));

        var halfDoubleSpec = BpmFilterSpec.Create(170, 175, includeHalfDoubleTime: true)!;
        var halfMatch = BpmMatcher.Match(86.0, halfDoubleSpec);
        Assert.True(halfMatch.IsMatch);
        Assert.Equal("half_time", halfMatch.MatchKind);
        Assert.Equal(172.0, halfMatch.EffectiveBpm);

        Assert.Throws<RecommendationException>(() => BpmFilterSpec.Create(180, 170, false));
        Assert.Throws<RecommendationException>(() => BpmFilterSpec.Create(25, 170, false));
        Assert.Throws<RecommendationException>(() => BpmFilterSpec.Create(170, 260, false));
    }

    [Fact]
    public void AppConfigStore_PersistsBpmCacheAndLibraryBpm_WithNegativeTtl()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mb-bpm-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new AppConfigStore(Path.Combine(dir, "app_config.sqlite"));
            store.ReplaceServerLibrary("srv-1",
            [
                (new HubLibraryItemInput { ServerItemId = "item-1", Artist = "Pendulum", Title = "Propane Nightmares", Bpm = 173.7 }, 10L, null, null),
                (new HubLibraryItemInput { ServerItemId = "item-2", Artist = "Invalid", Title = "Bad Bpm", Bpm = 0 }, 11L, null, null),
            ]);

            var libBpms = store.GetServerLibraryBpms("srv-1");
            Assert.Single(libBpms);
            Assert.Equal(173.7, libBpms[10L], 2);
            var itemBpms = store.GetServerLibraryBpmsByItemId("srv-1");
            Assert.Single(itemBpms);
            Assert.Equal(173.7, itemBpms["item-1"], 2);

            var now = DateTimeOffset.UtcNow;
            store.UpsertCachedBpms(
            [
                new BpmCacheEntry("tid:1", 1, "mbid-1", null, 172.5, "deezer", 0.9, now.AddDays(-30)),
                new BpmCacheEntry("tid:2", 2, null, null, null, "not_found", null, now.AddDays(-2)),
                new BpmCacheEntry("tid:3", 3, null, null, null, "not_found", null, now.AddDays(-10)),
            ]);

            var cached = store.GetCachedBpms(["tid:1", "tid:2", "tid:3"], now);
            Assert.True(cached.ContainsKey("tid:1")); // positive cache never expires after 30 days
            Assert.Equal(172.5, cached["tid:1"].Bpm!.Value, 2);
            Assert.True(cached.ContainsKey("tid:2")); // negative cache within 7 days
            Assert.Null(cached["tid:2"].Bpm);
            Assert.False(cached.ContainsKey("tid:3")); // expired negative cache after 7 days
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    [Fact]
    public void BrainSnapshot_ReadsV1WithoutBpm_AndV2WithBpmColumn()
    {
        // v1 dev bundle does not have bpm/bpm_conf columns
        using (var v1 = BrainSnapshot.Load(TestPaths.DevBundle))
        {
            var t = v1.GetTrack(94);
            Assert.NotNull(t);
            Assert.Null(t!.Bpm);
            Assert.Null(t.BpmConf);
        }

        // Copy dev bundle and add bpm + bpm_conf columns to verify forward-compatible read
        var tempDir = Path.Combine(Path.GetTempPath(), $"mb-v2-bpm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (var file in Directory.GetFiles(TestPaths.DevBundle))
            {
                File.Copy(file, Path.Combine(tempDir, Path.GetFileName(file)));
            }
            var dbPath = Path.Combine(tempDir, "brain.sqlite");
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE tracks ADD COLUMN bpm REAL;
                    ALTER TABLE tracks ADD COLUMN bpm_conf REAL;
                    UPDATE tracks SET bpm = 123.4, bpm_conf = 0.91 WHERE track_id = 94;
                    """;
                cmd.ExecuteNonQuery();
            }

            using var v2 = BrainSnapshot.Load(tempDir);
            var t = v2.GetTrack(94);
            Assert.NotNull(t);
            Assert.Equal(123.4, t!.Bpm!.Value, 2);
            Assert.Equal(0.91, t.BpmConf!.Value, 2);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task BpmLookupService_WaterfallBatchCrossVerificationAndCache_OverRealHttpServer()
    {
        var abRequests = 0;
        var dzRequests = 0;
        var returnRateLimitForTransient = true;

        await using var mockOrigin = await TestBpmOriginServer.StartAsync(app =>
        {
            app.MapGet("/api/v1/low-level", (HttpRequest req) =>
            {
                Interlocked.Increment(ref abRequests);
                var ids = (req.Query["recording_ids"].ToString() ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries);
                var payload = new Dictionary<string, object>();
                foreach (var id in ids)
                {
                    if (id == "mbid-ab-exact")
                    {
                        payload[id] = new { _0 = new { rhythm = new { bpm = 171.2, beats_count = 400 } } };
                    }
                    else if (id == "mbid-ab-halftime-dnb")
                    {
                        // Essentia tagged a 173 BPM DnB track at half-time 86.5
                        payload[id] = new { _0 = new { rhythm = new { bpm = 86.5, beats_count = 200 } } };
                    }
                    else if (id == "mbid-ab-true-slow")
                    {
                        // Genuine 86.0 BPM slow track
                        payload[id] = new { _0 = new { rhythm = new { bpm = 86.0, beats_count = 180 } } };
                    }
                }
                // Rename "_0" -> "0" via explicit JSON dictionary
                var normalized = payload.ToDictionary(
                    kv => kv.Key,
                    kv => new Dictionary<string, object> { ["0"] = ((dynamic)kv.Value)._0 });
                return Results.Json(normalized);
            });

            app.MapGet("/track/isrc:{isrc}", (string isrc) =>
            {
                Interlocked.Increment(ref dzRequests);
                if (isrc == "ISRC174")
                {
                    return Results.Json(new { id = 1001, bpm = 174.0 });
                }
                return Results.Json(new { error = new { type = "DataException", code = 800, message = "no data" } });
            });

            app.MapGet("/search", (HttpRequest req) =>
            {
                Interlocked.Increment(ref dzRequests);
                var q = req.Query["q"].ToString();
                if (q.Contains("Transient", StringComparison.OrdinalIgnoreCase) && returnRateLimitForTransient)
                {
                    return Results.StatusCode(429);
                }
                if (q.Contains("Netsky", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new
                    {
                        data = new object[]
                        {
                            // Must be rejected because of "(Slowed + Reverb)" and "(Remix)"
                            new { id = 9001, title = "Rio (Slowed + Reverb)", artist = new { name = "Netsky" } },
                            new { id = 9002, title = "Rio (Someone Remix)", artist = new { name = "Netsky" } },
                            // Valid original match
                            new { id = 9003, title = "Rio", artist = new { name = "Netsky" } },
                        },
                    });
                }
                if (q.Contains("HalfTimeDnb", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new
                    {
                        data = new object[] { new { id = 9004, title = "HalfTimeDnb", artist = new { name = "ArtistX" } } },
                    });
                }
                if (q.Contains("TrueSlow", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new
                    {
                        data = new object[] { new { id = 9005, title = "TrueSlow", artist = new { name = "ArtistY" } } },
                    });
                }
                return Results.Json(new { data = Array.Empty<object>() });
            });

            app.MapGet("/track/{id:long}", (long id) =>
            {
                Interlocked.Increment(ref dzRequests);
                return id switch
                {
                    9001 => Results.Json(new { id, bpm = 135.0 }),
                    9002 => Results.Json(new { id, bpm = 128.0 }),
                    9003 => Results.Json(new { id, bpm = 173.0 }),
                    9004 => Results.Json(new { id, bpm = 173.0 }),
                    9005 => Results.Json(new { id, bpm = 86.0 }),
                    _ => Results.NotFound(),
                };
            });
        });

        var dir = Path.Combine(Path.GetTempPath(), $"mb-lookup-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var config = new AppConfigStore(Path.Combine(dir, "app_config.sqlite"));
            var services = new ServiceCollection();
            services.AddHttpClient("BpmLookup");
            using var sp = services.BuildServiceProvider();
            var options = new BpmLookupOptions
            {
                AcousticBrainzBaseUrl = mockOrigin.BaseUrl,
                DeezerBaseUrl = mockOrigin.BaseUrl,
                MaxDeezerConcurrency = 2,
                LookupBudgetSeconds = 10,
            };
            var lookup = new BpmLookupService(sp.GetRequiredService<IHttpClientFactory>(), config, options);

            var filter = BpmFilterSpec.Create(170, 175, includeHalfDoubleTime: false)!;
            var probes = new List<BpmTrackProbe>
            {
                new("p-bundle", 1, null, null, null, "Bundle", "Track", BundleBpm: 171.5),
                new("p-lib", 2, null, null, null, "Lib", "Track"),
                new("p-ab", 3, null, "mbid-ab-exact", null, "AB", "Exact"),
                new("p-halftime", 4, null, "mbid-ab-halftime-dnb", null, "ArtistX", "HalfTimeDnb"),
                new("p-trueslow", 5, null, "mbid-ab-true-slow", null, "ArtistY", "TrueSlow"),
                new("p-isrc", 6, null, null, "ISRC174", "IsrcArtist", "IsrcTrack"),
                new("p-search", 7, null, null, null, "Netsky", "Rio"),
                new("p-transient", 8, null, null, null, "Transient", "Song"),
            };

            var res1 = await lookup.ResolveBatchAsync(
                probes,
                filter,
                serverLibraryBpms: new Dictionary<long, double> { [2] = 172.0 });

            Assert.Equal(171.5, res1.Outcomes["p-bundle"].Bpm);
            Assert.Equal("bundle", res1.Outcomes["p-bundle"].Source);
            Assert.Equal(172.0, res1.Outcomes["p-lib"].Bpm);
            Assert.Equal("library", res1.Outcomes["p-lib"].Source);
            Assert.Equal(171.2, res1.Outcomes["p-ab"].Bpm);
            Assert.Equal("acousticbrainz", res1.Outcomes["p-ab"].Source);
            // Half-time AB track was cross-checked against Deezer and corrected to 173.0
            Assert.Equal(173.0, res1.Outcomes["p-halftime"].Bpm);
            Assert.Equal("deezer", res1.Outcomes["p-halftime"].Source);
            // Genuine 86.0 BPM slow ballad stayed at 86.0 (not doubled!)
            Assert.Equal(86.0, res1.Outcomes["p-trueslow"].Bpm);
            Assert.Equal("acousticbrainz", res1.Outcomes["p-trueslow"].Source);
            Assert.Equal(174.0, res1.Outcomes["p-isrc"].Bpm);
            Assert.Equal("deezer_isrc", res1.Outcomes["p-isrc"].Source);
            // Strict search skipped slowed/remix (135/128) and picked original Rio (173.0)
            Assert.Equal(173.0, res1.Outcomes["p-search"].Bpm);
            Assert.Equal("deezer", res1.Outcomes["p-search"].Source);
            // Transient 429 was NOT cached as not_found
            Assert.False(res1.Outcomes.ContainsKey("p-transient"));
            var cachedTransient = config.GetCachedBpms(["tid:8"]);
            Assert.Empty(cachedTransient);

            var abBefore = abRequests;
            var dzBefore = dzRequests;
            returnRateLimitForTransient = false;

            // Second call for cached items uses SQLite cache with zero extra HTTP calls!
            var res2 = await lookup.ResolveBatchAsync(
                probes.Where(p => p.ProbeKey is "p-ab" or "p-halftime" or "p-isrc" or "p-search").ToList(),
                filter);
            Assert.Equal(4, res2.CacheHits);
            Assert.Equal(abBefore, abRequests);
            Assert.Equal(dzBefore, dzRequests);
            Assert.Equal(173.0, res2.Outcomes["p-search"].Bpm);
            Assert.True(res2.Outcomes["p-search"].FromCache);
        }
        finally
        {
            CleanupTempDir(dir);
        }
    }

    private static void CleanupTempDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Ignore Windows SQLite file lock races in temp cleanup.
        }
    }

    [Fact]
    public async Task RunningPlaylistAndBpmExtend_EnforcesStrictBpm_MusicSource_AndUndo_OverRealHttp()
    {
        // Build BPM truth table using real neighbor tracks around seed track 94 (Daft Punk - One More Time)
        var targetInRange170 = new HashSet<long>();
        var targetInRange170To175 = new HashSet<long>();
        var trackBpmByMbid = new ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        using (var snap = BrainSnapshot.Load(TestPaths.DevBundle))
        {
            var seedVec = snap.GetTrackVector(94)!;
            var neighbors = snap.SearchTracks(seedVec, 200)
                .Select(h => snap.GetTrack((long)h.Key))
                .Where(t => t is not null && t.TrackId != 94 && !string.IsNullOrWhiteSpace(t.RecordingMbid))
                .Take(90)
                .ToList();

            for (var i = 0; i < neighbors.Count; i++)
            {
                var tr = neighbors[i]!;
                // Assign deterministic BPMs across the candidate pool:
                // every 5th -> 170.0 (exact 170 & 170-175)
                // every 5th + 1 -> 173.5 (170-175 only)
                // others -> 122.0 or 140.0 (must NEVER leak into 170 or 170-175!)
                double bpm;
                if (i % 5 == 0)
                {
                    bpm = 170.0;
                    targetInRange170.Add(tr.TrackId);
                    targetInRange170To175.Add(tr.TrackId);
                }
                else if (i % 5 == 1)
                {
                    bpm = 173.5;
                    targetInRange170To175.Add(tr.TrackId);
                }
                else
                {
                    bpm = i % 2 == 0 ? 122.0 : 140.0;
                }
                trackBpmByMbid[tr.RecordingMbid!] = bpm;
            }
        }

        await using var origin = await TestBpmOriginServer.StartAsync(app =>
        {
            app.MapGet("/api/v1/low-level", (HttpRequest req) =>
            {
                var ids = (req.Query["recording_ids"].ToString() ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries);
                var result = new Dictionary<string, object>();
                foreach (var id in ids)
                {
                    if (trackBpmByMbid.TryGetValue(id, out var bpm))
                    {
                        result[id] = new Dictionary<string, object>
                        {
                            ["0"] = new { rhythm = new { bpm, beats_count = 300 } },
                        };
                    }
                }
                return Results.Json(result);
            });
            app.MapGet("/search", () => Results.Json(new { data = Array.Empty<object>() }));
        });

        using var factory = new BpmApiFactory(origin.BaseUrl);
        using var client = factory.CreateClient();

        var serverId = "run-srv-" + Guid.NewGuid().ToString("N")[..6];
        await client.PostAsJsonAsync("/api/v1/servers/register", new ServerRegisterRequest
        {
            ServerId = serverId,
            ServerType = "jellyfin",
            ServerName = "Running Server",
        });

        // Sync half of the 170-175 neighbors into the user's library (plus seed 94)
        var libraryIds = targetInRange170To175
            .Where((_, idx) => idx % 2 == 0)
            .Append(94L)
            .Distinct()
            .ToHashSet();

        List<HubLibraryItemInput> libItems;
        using (var lease = factory.Services.GetRequiredService<BrainStore>().Acquire())
        {
            libItems = lease.Snapshot.GetTracksByIds(libraryIds).Values
                .Select(t => new HubLibraryItemInput
                {
                    ServerItemId = $"srv-{t.TrackId}",
                    Mbid = t.RecordingMbid,
                    Artist = t.ArtistName,
                    Title = t.Title,
                })
                .ToList();
        }
        var libSync = await client.PostAsJsonAsync("/api/v1/library/sync", new HubLibrarySyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Items = libItems,
        });
        libSync.EnsureSuccessStatusCode();

        var plSync = await client.PostAsJsonAsync("/api/v1/playlists/sync", new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = true,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = "pl-run",
                    Name = "5K Tempo",
                    Tracks =
                    [
                        new HubPlaylistTrackInput { ServerItemId = "srv-94", TrackId = 94, Artist = "Daft Punk", Title = "One More Time" },
                    ],
                },
            ],
        });
        plSync.EnsureSuccessStatusCode();

        // 1. Range 170-175 with musicSource=new_only
        var newOnlyRes = await client.PostAsJsonAsync("/api/v1/playlists/running", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-run",
            PreviewOnly = true,
            Limit = 6,
            MusicSource = "new_only",
            BpmMin = 170,
            BpmMax = 175,
        });
        newOnlyRes.EnsureSuccessStatusCode();
        var newOnly = await newOnlyRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.NotNull(newOnly);
        Assert.NotNull(newOnly!.BpmFilter);
        Assert.Equal(170, newOnly.BpmFilter!.MinBpm);
        Assert.Equal(175, newOnly.BpmFilter.MaxBpm);
        Assert.InRange(newOnly.ProposedNewTracks.Count, 1, 6);
        Assert.All(newOnly.ProposedNewTracks, tr =>
        {
            Assert.False(tr.InLibrary);
            Assert.NotNull(tr.Bpm);
            Assert.InRange(tr.Bpm!.Value, 169.5, 175.5);
        });

        // 2. Range 170-175 with musicSource=library_only
        var libOnlyRes = await client.PostAsJsonAsync("/api/v1/playlists/running", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-run",
            PreviewOnly = true,
            Limit = 5,
            MusicSource = "library_only",
            BpmMin = 170,
            BpmMax = 175,
        });
        libOnlyRes.EnsureSuccessStatusCode();
        var libOnly = await libOnlyRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.NotNull(libOnly);
        Assert.NotEmpty(libOnly!.ProposedNewTracks);
        Assert.True(libOnly.ProposedNewTracks.Count <= 5);
        Assert.All(libOnly.ProposedNewTracks, tr =>
        {
            Assert.True(tr.InLibrary);
            Assert.False(tr.WillDownload);
            Assert.NotNull(tr.Bpm);
            Assert.InRange(tr.Bpm!.Value, 169.5, 175.5);
        });

        // 3. Exact 170 BPM (only bpmMin set -> exact 170)
        var exactRes = await client.PostAsJsonAsync("/api/v1/playlists/running", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-run",
            PreviewOnly = true,
            Limit = 5,
            MusicSource = "mix",
            BpmMin = 170,
            BpmMax = null,
        });
        exactRes.EnsureSuccessStatusCode();
        var exact = await exactRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.NotNull(exact);
        Assert.NotEmpty(exact!.ProposedNewTracks);
        Assert.All(exact.ProposedNewTracks, tr =>
        {
            Assert.NotNull(tr.Bpm);
            Assert.InRange(tr.Bpm!.Value, 169.5, 170.5);
        });

        // 4. Detect playlist BPM on a playlist with known BPMs
        var firstTwo = targetInRange170To175.Take(2).ToList();
        await client.PostAsJsonAsync("/api/v1/playlists/sync", new HubPlaylistsSyncRequest
        {
            ServerId = serverId,
            ReplaceAll = false,
            Playlists =
            [
                new HubPlaylistSyncItem
                {
                    PlaylistId = "pl-detect",
                    Name = "Detect Me",
                    Tracks =
                    [
                        new HubPlaylistTrackInput { ServerItemId = $"srv-{firstTwo[0]}", TrackId = firstTwo[0], Artist = "A", Title = "T1" },
                        new HubPlaylistTrackInput { ServerItemId = $"srv-{firstTwo[1]}", TrackId = firstTwo[1], Artist = "B", Title = "T2" },
                    ],
                },
            ],
        });
        var detect = await client.GetFromJsonAsync<HubPlaylistBpmResponse>($"/api/v1/playlists/pl-detect/bpm?serverId={serverId}");
        Assert.NotNull(detect);
        Assert.Equal(2, detect!.ResolvedCount);
        Assert.NotNull(detect.MedianBpm);
        Assert.InRange(detect.MedianBpm!.Value, 170.0, 174.0);
        Assert.NotNull(detect.SuggestedMinBpm);
        Assert.NotNull(detect.SuggestedMaxBpm);

        // 5. Apply create_copy on running playlist + Undo
        var applyRes = await client.PostAsJsonAsync("/api/v1/playlists/running", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-run",
            Mode = "create_copy",
            PreviewOnly = false,
            Limit = 4,
            MusicSource = "library_only",
            BpmMin = 170,
            BpmMax = 175,
        });
        applyRes.EnsureSuccessStatusCode();
        var applied = await applyRes.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.NotNull(applied);
        Assert.Equal("5K Tempo (170-175 BPM)", applied!.TargetPlaylistName);
        Assert.NotNull(applied.SnapshotId);
        Assert.NotNull(applied.PendingActionId);

        var undoRes = await client.PostAsync($"/api/v1/playlists/actions/{applied.SnapshotId}/undo", null);
        undoRes.EnsureSuccessStatusCode();
        var undo = await undoRes.Content.ReadFromJsonAsync<HubUndoResponse>();
        Assert.True(undo!.Undone);

        // 6. Backward compatibility: extend without BPM still works normally
        var plainExtend = await client.PostAsJsonAsync("/api/v1/playlists/extend", new HubPlaylistActionRequest
        {
            ServerId = serverId,
            PlaylistId = "pl-run",
            PreviewOnly = true,
            Limit = 4,
        });
        plainExtend.EnsureSuccessStatusCode();
        var plain = await plainExtend.Content.ReadFromJsonAsync<HubPlaylistActionResponse>();
        Assert.Equal("5K Tempo (Extended)", plain!.TargetPlaylistName);
        Assert.Null(plain.BpmFilter);
        Assert.Equal(4, plain.ProposedNewTracks.Count);
    }

    private sealed class BpmApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _originUrl;
        public string ModelsRoot { get; } = Path.Combine(Path.GetTempPath(), $"mb-bpm-models-{Guid.NewGuid():N}");
        public string ConfigPath { get; } = Path.Combine(Path.GetTempPath(), $"mb-bpm-cfg-{Guid.NewGuid():N}", "app_config.sqlite");

        public BpmApiFactory(string originUrl)
        {
            _originUrl = originUrl;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseContentRoot(Path.Combine(TestPaths.RepoRoot, "server", "src", "MelodyBrain.Api"));
            builder.UseSetting("Model:Path", TestPaths.DevBundle);
            builder.UseSetting("Updater:ManifestUrl", TestPaths.DevManifest);
            builder.UseSetting("Updater:ModelsRoot", ModelsRoot);
            builder.UseSetting("Updater:Tier", "lite");
            builder.UseSetting("Config:Path", ConfigPath);
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new BpmLookupOptions
                {
                    AcousticBrainzBaseUrl = _originUrl,
                    DeezerBaseUrl = _originUrl,
                    MaxScanCandidates = 200,
                    LookupBudgetSeconds = 15,
                    MaxDeezerConcurrency = 4,
                });
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            foreach (var path in new[] { ModelsRoot, Path.GetDirectoryName(ConfigPath) })
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                {
                    continue;
                }
                try
                {
                    Directory.Delete(path, recursive: true);
                }
                catch (IOException)
                {
                    // Ignore cleanup lock races.
                }
            }
        }
    }

    private sealed class TestBpmOriginServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }

        private TestBpmOriginServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<TestBpmOriginServer> StartAsync(Action<WebApplication> configureRoutes)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            configureRoutes(app);
            await app.StartAsync();
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            var baseUrl = addresses.Addresses.First();
            return new TestBpmOriginServer(app, baseUrl);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
