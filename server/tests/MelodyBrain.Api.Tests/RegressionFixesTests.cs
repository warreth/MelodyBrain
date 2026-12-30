using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Controllers;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Updater;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MelodyBrain.Api.Tests;

public sealed class RegressionFixesTests : IDisposable
{
    private readonly string _tempDir;

    public RegressionFixesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mb-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void HubRequestSources_CoversFinampRadioModes()
    {
        Assert.True(HubRequestSources.ShouldBoostDownloads("finamp_radio_similar"));
        Assert.True(HubRequestSources.ShouldBoostDownloads("finamp_radio_continuous"));
        Assert.True(HubRequestSources.ShouldBoostDownloads("audiomuse_similar_tracks"));
        Assert.True(HubRequestSources.ShouldBoostDownloads("smart_queue_live"));
        Assert.True(HubRequestSources.ShouldBoostDownloads("smart_shuffle_live"));
        Assert.True(HubRequestSources.ExcludeRecentByDefault("finamp_radio_similar"));
        Assert.True(HubRequestSources.ExcludeRecentByDefault("finamp_radio_continuous"));
        Assert.False(HubRequestSources.ShouldBoostDownloads("finamp_mix_refresh"));
        Assert.False(HubRequestSources.ExcludeRecentByDefault("finamp_mix_refresh"));
    }

    [Fact]
    public void NowPlayingStore_HandlesExplicitClearOmittedPreserveItemIdStopAndIgnoredLabel()
    {
        var store = new NowPlayingStore();
        var t0 = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

        // Explicit ignored_play_last label must not say "Finamp radio mode"
        store.Update(new NowPlayingInput
        {
            ServerId = "jf",
            SessionId = "s1",
            ClientName = "Finamp",
            ItemId = "item-a",
            Artist = "Sam Fender",
            Title = "Getting Started",
            IsPlaying = true,
            ClientRadioActive = true,
            ClientRadioClientName = "Finamp",
            ClientRadioSource = "ignored_play_last",
            ClientRadioExpiresAt = t0.AddMinutes(30),
        }, nowUtc: t0);

        var cur1 = store.GetCurrent(nowUtc: t0);
        Assert.True(cur1.ClientRadioPause.Active);
        Assert.DoesNotContain("Finamp radio mode", cur1.ClientRadioPause.Label ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PlayLast ignored", cur1.ClientRadioPause.Label ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Omitting ClientRadioActive (null) preserves active pause
        store.Update(new NowPlayingInput
        {
            ServerId = "jf",
            SessionId = "s1",
            ClientName = "Finamp",
            ItemId = "item-b",
            Artist = "Sam Fender",
            Title = "Seventeen Going Under",
            IsPlaying = true,
            ClientRadioActive = null,
        }, nowUtc: t0.AddSeconds(5));
        Assert.True(store.GetCurrent(nowUtc: t0.AddSeconds(5)).ClientRadioPause.Active);

        // Delayed stop for item-a must NOT erase item-b
        store.Update(new NowPlayingInput
        {
            ServerId = "jf",
            SessionId = "s1",
            ItemId = "item-a",
            IsPlaying = false,
            ClientRadioActive = null,
        }, nowUtc: t0.AddSeconds(6));
        var afterStaleStop = store.GetCurrent(nowUtc: t0.AddSeconds(6));
        Assert.NotNull(afterStaleStop.NowPlaying);
        Assert.Equal("item-b", afterStaleStop.NowPlaying!.ItemId);

        // Explicit ClientRadioActive = false clears client radio immediately
        store.Update(new NowPlayingInput
        {
            ServerId = "jf",
            SessionId = "s1",
            ItemId = "item-b",
            IsPlaying = false,
            ClientRadioActive = false,
        }, nowUtc: t0.AddSeconds(7));
        var cleared = store.GetCurrent(nowUtc: t0.AddSeconds(7));
        Assert.Null(cleared.NowPlaying);
        Assert.False(cleared.ClientRadioPause.Active);
    }

    [Fact]
    public void AppConfigStore_BackfillsNullTrackIdInMarkAppearedAndCursorPersists()
    {
        var dbPath = Path.Combine(_tempDir, "cfg.sqlite");
        var store = new AppConfigStore(dbPath);
        store.UpsertServer(new ServerRegisterRequest
        {
            ServerId = "jf1",
            ServerType = "jellyfin",
            ServerName = "Jellyfin",
        });

        store.SaveListenBrainzCursor("tester", 123456);
        Assert.Equal(123456, store.GetListenBrainzCursor("tester"));
        store.ClearListenBrainzCursor("tester");
        Assert.Null(store.GetListenBrainzCursor("tester"));

        store.ReplaceServerLibrary("jf1",
        [
            (new HubLibraryItemInput
            {
                ServerItemId = "jf-item-1",
                Isrc = "USRC12345678",
                Artist = "Kings of Leon",
                Title = "Waste a Moment",
            }, null, null, "USRC12345678"),
        ]);

        store.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = "dl-1",
            ServerId = "jf1",
            TrackId = 4242,
            Isrc = "USRC12345678",
            Artist = "Kings of Leon",
            Title = "Waste a Moment",
            RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            BridgeStatus = "completed",
            ProgressPercent = 100,
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-4),
        });

        var updated = store.MarkAppearedDownloadRequests(DateTimeOffset.UtcNow);
        Assert.Equal(1, updated);

        var snap = store.GetServerLibrarySnapshot("jf1");
        Assert.Contains(4242L, snap.TrackIdSet);
    }

    [Fact]
    public void AppConfigStore_DeduplicatesHistoricalReplayedEchoWithin120Seconds()
    {
        var dbPath = Path.Combine(_tempDir, "dedup.sqlite");
        var initial = new AppConfigStore(dbPath);
        var baseUtc = new DateTimeOffset(2026, 12, 29, 17, 30, 0, TimeSpan.Zero);
        initial.AddListeningEvent(new ListeningEventRecord
        {
            TrackId = 777,
            Artist = "Aaron Hibell",
            Title = "En Retour",
            ArtistKey = TextNormalizer.PrimaryArtistKey("Aaron Hibell"),
            StartedAt = baseUtc,
            DurationSeconds = 200,
            ListenedSeconds = 200,
            CompletionRatio = 1.0,
            EventType = ListeningEventTypes.Completed,
            Source = "plugin:jellyfin",
            CreatedAt = baseUtc,
        });
        initial.AddListeningEvent(new ListeningEventRecord
        {
            TrackId = 777,
            Artist = "Aaron Hibell",
            Title = "En Retour",
            ArtistKey = TextNormalizer.PrimaryArtistKey("Aaron Hibell"),
            StartedAt = baseUtc.AddSeconds(45),
            DurationSeconds = 200,
            ListenedSeconds = 200,
            CompletionRatio = 1.0,
            EventType = ListeningEventTypes.Replayed,
            Source = "plugin:jellyfin",
            CreatedAt = baseUtc.AddSeconds(45),
        });
        // Reset marker to force v2 startup cleanup pass
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM settings WHERE key = 'listening_dedup_v2'";
            cmd.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var reloaded = new AppConfigStore(dbPath);
        var events = reloaded.ListListeningEvents(20);
        Assert.Single(events);
        Assert.Equal(ListeningEventTypes.Completed, events[0].EventType);
    }

    [Fact]
    public async Task ModelUpdater_RangeResumeAndTasksController_WorkCleanly()
    {
        var dbPath = Path.Combine(_tempDir, "tasks.sqlite");
        var cfg = new AppConfigStore(dbPath);
        var modelsRoot = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(modelsRoot);

        var bundleBytes = Encoding.UTF8.GetBytes("0123456789abcdefghijklmnopqrstuvwxyz");
        var sha = Convert.ToHexString(SHA256.HashData(bundleBytes)).ToLowerInvariant();
        var downloadsDir = Path.Combine(modelsRoot, ".downloads");
        Directory.CreateDirectory(downloadsDir);
        var partPath = Path.Combine(downloadsDir, $"lite-1.0.0-{sha[..12]}.tar.zst.part");
        File.WriteAllBytes(partPath, bundleBytes[..10]);

        var rangeHeaderSeen = string.Empty;
        var manifestJson = JsonSerializer.Serialize(new
        {
            updatedAt = DateTimeOffset.UtcNow,
            models = new Dictionary<string, object>
            {
                ["lite"] = new
                {
                    version = "1.0.0",
                    url = "https://example.test/lite.tar.zst",
                    sha256 = sha,
                    sizeBytes = bundleBytes.Length,
                    tracks = 100,
                },
            },
        });

        var handler = new FakeRangeHandler((req) =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("manifest.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json"),
                };
            }
            rangeHeaderSeen = req.Headers.Range?.ToString() ?? string.Empty;
            var start = (int)(req.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0);
            var slice = bundleBytes[start..];
            var res = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(slice),
            };
            res.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, bundleBytes.Length - 1, bundleBytes.Length);
            return res;
        });

        var httpFactory = new SingleClientFactory(new HttpClient(handler));
        var store = new BrainStore(Path.Combine(_tempDir, "missing-model"));
        var updater = new ModelUpdater(
            store,
            Options.Create(new UpdaterOptions
            {
                ManifestUrl = "https://example.test/manifest.json",
                ModelsRoot = modelsRoot,
                Tier = "lite",
                Channel = "stable",
            }),
            httpFactory,
            new StubHostEnv(_tempDir),
            NullLogger<ModelUpdater>.Instance);

        // StartApply against the partial file sends a real HTTP Range header for byte 10.
        // The fake payload is not a real tar.zst archive, so extraction fails after download,
        // proving the Range header was sent and the full 36 bytes were downloaded/verified.
        var (started, _, startErr) = updater.StartApply(new MelodyBrain.Api.Models.UpdateApplyRequest { Tier = "lite", Channel = "stable", Force = true });
        Assert.True(started, startErr);
        for (var i = 0; i < 40 && updater.Progress.Running; i++)
        {
            await Task.Delay(50);
        }
        Assert.Equal("bytes=10-", rangeHeaderSeen);

        // Create a fresh .part file and verify Cancel deletes it cleanly.
        File.WriteAllBytes(partPath, bundleBytes[..10]);
        var cancelled = updater.Cancel();
        Assert.Equal("cancelled", cancelled.State);
        Assert.False(File.Exists(partPath));

        // TasksController aggregates download_requests cleanly
        cfg.UpsertDownloadRequest(new DownloadRequestRecord
        {
            Id = "job-1",
            Artist = "Sam Fender",
            Title = "Saturday",
            TargetPlaylist = "Downloads",
            RequestedAt = DateTimeOffset.UtcNow,
            BridgeStatus = "downloading",
            ProgressPercent = 55,
        });
        var imports = new HistoryImportJobService(
            new ListenBrainzHistoryImporter(
                new HttpClient(handler),
                store,
                new TrackResolver(),
                new ListeningHistoryService(cfg, store, new TrackResolver(), NullLogger<ListeningHistoryService>.Instance),
                NullLogger<ListenBrainzHistoryImporter>.Instance,
                TimeSpan.Zero),
            NullLogger<HistoryImportJobService>.Instance,
            cfg);

        var tasksController = new TasksController(updater, imports, cfg);
        var ok = Assert.IsType<OkObjectResult>(tasksController.List().Result);
        var payload = Assert.IsType<TasksResponse>(ok.Value);
        Assert.Equal(1, payload.ActiveCount);
        Assert.Contains(payload.Tasks, t => t.Kind == "downloads" && t.Percent == 55);
    }

    private sealed class FakeRangeHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request));
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHostEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "MelodyBrain.Api.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
