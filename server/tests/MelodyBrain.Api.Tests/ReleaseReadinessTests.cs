using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MelodyBrain.Api.Tests;

public sealed class ReleaseReadinessTests : IDisposable
{
    private readonly string _root;

    public ReleaseReadinessTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mbrain-rr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void StartupPaths_RunSoftChecks_WarnsOnLowDiskSpace_AndUnwritablePath()
    {
        var dbPath = Path.Combine(_root, "data", "app_config.sqlite");
        var modelsDir = Path.Combine(_root, "models");
        Directory.CreateDirectory(modelsDir);

        var lowDiskWarnings = StartupPaths.RunSoftChecks(
            dbPath, modelsDir, hasModel: false, freeSpaceProvider: _ => 200L * 1024 * 1024);
        Assert.Contains(lowDiskWarnings, w => w.Code == "low_disk_space");

        var blockedModels = Path.Combine(_root, "models-file");
        File.WriteAllText(blockedModels, "occupied");
        var unwritableWarnings = StartupPaths.RunSoftChecks(
            dbPath, blockedModels, hasModel: true, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);
        Assert.Contains(unwritableWarnings, w => w.Code == "models_dir_not_writable");
    }

    [Fact]
    public async Task DownloadQueue_MapsSourcesToPriority_AndDequeuesHighBeforeLow()
    {
        Assert.Equal("high", DownloadQueue.NormalizePriority(null, "user"));
        Assert.Equal("low", DownloadQueue.NormalizePriority(null, "autoplay"));
        Assert.Equal("low", DownloadQueue.NormalizePriority(null, "smart_shuffle"));
        Assert.Equal("low", DownloadQueue.NormalizePriority(null, "automation"));
        Assert.Equal("low", DownloadQueue.NormalizePriority("background", "user"));
        Assert.Equal("automation", DownloadQueue.NormalizeSource("automation"));

        var dbPath = Path.Combine(_root, "queue.sqlite");
        var store = new AppConfigStore(dbPath);
        var queue = new DownloadQueue(
            store,
            new DownloaderFactory(new NullHttpClientFactory()),
            NullLogger<DownloadQueue>.Instance);

        queue.Enqueue(new DownloadRequest { Artist = "A", Title = "Auto" }, source: "autoplay");
        queue.Enqueue(new DownloadRequest { Artist = "B", Title = "Scheduled" }, source: "automation");
        queue.Enqueue(new DownloadRequest { Artist = "C", Title = "Manual" }, source: "user");

        var first = await queue.DequeuePriorityAsync(CancellationToken.None);
        var second = await queue.DequeuePriorityAsync(CancellationToken.None);
        var third = await queue.DequeuePriorityAsync(CancellationToken.None);

        Assert.Equal("Manual", first.Title);
        Assert.Equal("high", first.Priority);
        Assert.Equal("Auto", second.Title);
        Assert.Equal("low", second.Priority);
        Assert.Equal("Scheduled", third.Title);
        Assert.Equal("low", third.Priority);
        Assert.Equal("automation", third.Source);
    }

    [Fact]
    public void DownloadJobRecord_PersistsPriorityInSqlite()
    {
        var dbPath = Path.Combine(_root, "persist.sqlite");
        var store = new AppConfigStore(dbPath);
        var job = new DownloadJobRecord
        {
            Artist = "Artist",
            Title = "Track",
            Source = "automation",
            Priority = "low",
        };
        store.SaveDownloadJob(job);

        var loaded = store.GetDownloadJob(job.Id);
        Assert.NotNull(loaded);
        Assert.Equal("low", loaded!.Priority);
        Assert.Equal("automation", loaded.Source);
    }

    [Fact]
    public async Task MelodyBridgeDownloader_SendsPriority_AndParsesPreflightWarningsAndUsage()
    {
        var handler = new MockHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/tracks/request")
            {
                return MockHandler.Json("{\"job_id\":\"job-prio\",\"status\":\"queued\"}");
            }
            if (path == "/api/v1/health")
            {
                return MockHandler.Json("""
                    {
                      "status":"ok",
                      "version":"2.4.1",
                      "preflight_warnings":[
                        {"code":"hardlink_unavailable","title":"Hardlinks unavailable","message":"Hardlinks do not work between /downloads and /library."}
                      ]
                    }
                    """);
            }
            if (path == "/api/v1/downloads-playlist/settings")
            {
                return MockHandler.Json("""
                    {
                      "playlist_id":"system-downloads",
                      "name":"Downloads",
                      "retention_days":14,
                      "max_gb":10,
                      "max_bytes":10737418240,
                      "used_bytes":2147483648,
                      "track_count":42,
                      "eviction_policy":"fifo_oldest_unliked"
                    }
                    """);
            }
            return MockHandler.Empty(System.Net.HttpStatusCode.NotFound);
        });

        var client = new MelodyBridgeDownloader(new HttpClient(handler), "http://melodybridge:3333");
        await client.RequestAsync(new DownloadRequest
        {
            Artist = "Artist",
            Title = "Song",
            Priority = "low",
        });

        using var sent = System.Text.Json.JsonDocument.Parse(handler.Bodies.Single());
        Assert.Equal("low", sent.RootElement.GetProperty("priority").GetString());

        var health = await client.GetHealthAsync();
        Assert.NotNull(health);
        Assert.Single(health!.PreflightWarnings);
        Assert.Equal("hardlink_unavailable", health.PreflightWarnings[0].Code);

        var dlSettings = await client.GetDownloadsSettingsAsync();
        Assert.NotNull(dlSettings);
        Assert.Equal(2147483648L, dlSettings!.UsedBytes);
        Assert.Equal(42, dlSettings.TrackCount);
        Assert.Equal("fifo_oldest_unliked", dlSettings.EvictionPolicy);
    }

    private sealed class NullHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
