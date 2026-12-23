using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Controllers;
using MelodyBrain.Api.Downloads;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

internal sealed class MockHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

    public MockHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        _handler = handler;
    }

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string> Bodies { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (request.Content is not null)
        {
            Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
        }
        return _handler(request);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    public static HttpResponseMessage Empty(HttpStatusCode status = HttpStatusCode.NoContent) =>
        new(status);
}

internal sealed class StubHttpClientFactory : IHttpClientFactory
{
    private readonly HttpClient _client;
    public StubHttpClientFactory(HttpClient client) => _client = client;
    public HttpClient CreateClient(string name) => _client;
}

public sealed class ConnectorTests
{
    [Fact]
    public async Task MelodyBridgeDownloader_UsesUnauthenticatedV1ContractAndPolls()
    {
        var handler = new MockHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/tracks/request")
            {
                return MockHandler.Json("{\"job_id\":\"job-1\",\"status\":\"queued\"}");
            }
            if (path == "/api/v1/tracks/status/job-1")
            {
                return MockHandler.Json("{\"status\":\"completed\",\"path\":\"/music/one.opus\"}");
            }
            return MockHandler.Empty(HttpStatusCode.NotFound);
        });
        var downloader = new MelodyBridgeDownloader(
            new HttpClient(handler), "http://melodybridge:3333");
        var job = await downloader.RequestAsync(new DownloadRequest
        {
            Isrc = "GBDUW0000059",
            RecordingMbid = "mbid-1",
            Artist = "Daft Punk",
            Title = "One More Time",
            DurationSeconds = 320,
            Format = "default",
            Target = "discovery",
            TargetPlaylist = "downloads",
        });
        Assert.Equal("job-1", job.GetJobId());

        var body = handler.Bodies.Single();
        using var json = JsonDocument.Parse(body);
        Assert.Equal("GBDUW0000059", json.RootElement.GetProperty("isrc").GetString());
        Assert.Equal("mbid-1", json.RootElement.GetProperty("recording_mbid").GetString());
        Assert.Equal("Daft Punk", json.RootElement.GetProperty("artist").GetString());
        Assert.Equal("One More Time", json.RootElement.GetProperty("title").GetString());
        Assert.Equal(320, json.RootElement.GetProperty("duration_seconds").GetInt32());
        Assert.Equal("default", json.RootElement.GetProperty("format").GetString());
        Assert.Equal("downloads", json.RootElement.GetProperty("target_playlist").GetString());
        Assert.False(json.RootElement.TryGetProperty("target", out _));

        var status = await downloader.GetStatusAsync(job.GetJobId());
        Assert.Equal("completed", status.Status);
        Assert.Equal("/music/one.opus", status.Path);
        Assert.DoesNotContain(handler.Requests, request =>
            request.Headers.Contains("X-Api-Key") || request.Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task MelodyBridgeDownloader_HealthCheckReadsV1Status()
    {
        var handler = new MockHandler(request =>
            request.RequestUri!.AbsolutePath == "/api/v1/health"
                ? MockHandler.Json("""
                    {"status":"ok","version":"1.4.0","liked_playlist_id":"system-liked"}
                    """)
                : MockHandler.Empty(HttpStatusCode.NotFound));
        var downloader = new MelodyBridgeDownloader(
            new HttpClient(handler), "http://melodybridge:3333");

        var result = await downloader.TestConnectionAsync();

        Assert.True(result.Ok);
        Assert.Equal("1.4.0", result.Version);
        Assert.Contains("Downloads & Liked Songs ready", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("system-liked", result.Message, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, request =>
            request.RequestUri!.AbsolutePath == "/api/v1/health");
        Assert.DoesNotContain(handler.Requests, request =>
            request.Headers.Contains("X-Api-Key"));
    }

    [Fact]
    public async Task MelodyBridgeDownloader_ReadsAndUpdatesDownloadsSettings()
    {
        var handler = new MockHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return (request.Method.Method, path) switch
            {
                (_, "/api/v1/playlists") => MockHandler.Json("""
                    [{"id":"p1","name":"Discoveries","is_system_downloads":false,"quality":"opus"}]
                    """),
                ("GET", "/api/v1/downloads-playlist/settings") => MockHandler.Json("""
                    {"retention_days":30,"max_gb":25,"max_bytes":26843545600,"quality":"opus"}
                    """),
                ("PUT", "/api/v1/downloads-playlist/settings") => MockHandler.Json("""
                    {"retention_days":14,"max_gb":10,"max_bytes":10737418240,"quality":"flac"}
                    """),
                _ => MockHandler.Empty(HttpStatusCode.NotFound),
            };
        });
        var downloader = new MelodyBridgeDownloader(
            new HttpClient(handler), "http://melodybridge:3333");

        var playlists = await downloader.GetPlaylistsAsync();
        Assert.Single(playlists);
        Assert.Equal("Discoveries", playlists[0].Name);

        var settings = await downloader.GetDownloadsSettingsAsync();
        Assert.NotNull(settings);
        Assert.Equal(30, settings.RetentionDays);
        Assert.Equal(25, settings.MaxGb);

        var updated = await downloader.UpdateDownloadsSettingsAsync(
            new MelodyBridgeDownloadsUpdate { RetentionDays = 14, MaxGb = 10 });
        Assert.NotNull(updated);
        Assert.Equal(14, updated.RetentionDays);
        Assert.Equal(10, updated.MaxGb);
        using (var updateBody = JsonDocument.Parse(handler.Bodies.Last()))
        {
            Assert.Equal(14, updateBody.RootElement.GetProperty("retention_days").GetInt32());
            Assert.Equal(10, updateBody.RootElement.GetProperty("max_gb").GetDouble());
        }
    }

    [Fact]
    public async Task MelodyBridgeController_UsesLikedPlaylistIdFromHealth()
    {
        var root = Path.Combine(Path.GetTempPath(), $"melodybrain-config-{Guid.NewGuid():N}");
        try
        {
            var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
            config.SaveSettings(new AppSettings
            {
                DownloaderProvider = "melodybridge",
                DownloaderUrl = "http://melodybridge.local",
            });
            var handler = new MockHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                return path switch
                {
                    "/api/v1/playlists" => MockHandler.Json("""
                        [{"id":"system-liked","name":"Liked Songs",
                          "is_system_downloads":false,"is_system_liked":false}]
                        """),
                    "/api/v1/health" => MockHandler.Json("""
                        {"status":"ok","liked_playlist_id":"system-liked"}
                        """),
                    _ => MockHandler.Empty(HttpStatusCode.NotFound),
                };
            });
            var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
            var controller = new MelodyBridgeController(config, factory);

            var result = await controller.Playlists(CancellationToken.None);

            var ok = Assert.IsType<OkObjectResult>(result.Result);
            var playlists = Assert.IsAssignableFrom<IEnumerable<MelodyBridgePlaylistDto>>(ok.Value);
            var liked = Assert.Single(playlists);
            Assert.True(liked.IsSystemLiked);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task GenericWebhookDownloader_IsSelectableByFactory()
    {
        var handler = new MockHandler(request => request.Method == HttpMethod.Post
            ? MockHandler.Json("{\"id\":\"generic-1\"}")
            : MockHandler.Json("{\"status\":\"failed\",\"error\":\"nope\"}"));
        var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
        var downloader = factory.Create(new AppSettings
        {
            DownloaderProvider = "webhook",
            DownloaderUrl = "http://webhook.local",
        });
        Assert.NotNull(downloader);
        Assert.Equal("webhook", downloader.Provider);
        var job = await downloader.RequestAsync(new DownloadRequest { Artist = "A", Title = "T" });
        Assert.Equal("generic-1", job.GetJobId());
    }

    [Fact]
    public async Task DownloadQueue_ProcessesJobInBackgroundAndPersistsStatus()
    {
        var root = Path.Combine(Path.GetTempPath(), $"melodybrain-config-{Guid.NewGuid():N}");
        var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
        config.SaveSettings(new AppSettings
        {
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://melodybridge.local",
        });
        var handler = new MockHandler(request => request.Method == HttpMethod.Post
            ? MockHandler.Json("{\"job_id\":\"job-queue\"}")
            : MockHandler.Json("{\"status\":\"completed\",\"path\":\"/music/queued.opus\"}"));
        var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
        var queue = new DownloadQueue(config, factory, NullLogger<DownloadQueue>.Instance);
        await queue.StartAsync(CancellationToken.None);
        try
        {
            var job = queue.Enqueue(new DownloadRequest
            {
                Artist = "Daft Punk",
                Title = "One More Time",
                Format = "opus",
                Target = "discovery",
            });
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            DownloadJobRecord? persisted = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                persisted = config.GetDownloadJob(job.Id);
                if (persisted?.Status == "completed")
                {
                    break;
                }
                await Task.Delay(50);
            }
            Assert.NotNull(persisted);
            Assert.Equal("completed", persisted.Status);
            Assert.Equal("/music/queued.opus", persisted.Path);
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task DownloadQueue_CompletesAlreadyExistingTrackWithoutPolling()
    {
        var root = Path.Combine(Path.GetTempPath(), $"melodybrain-config-{Guid.NewGuid():N}");
        var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
        config.SaveSettings(new AppSettings
        {
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://melodybridge.local",
        });
        var handler = new MockHandler(request => request.Method == HttpMethod.Post
            ? MockHandler.Json(
                "{\"already_exists\":true,\"status\":\"completed\",\"path\":\"/music/one.flac\"}")
            : MockHandler.Json("{\"status\":\"completed\",\"path\":\"/music/polled.flac\"}"));
        var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
        var queue = new DownloadQueue(config, factory, NullLogger<DownloadQueue>.Instance);
        await queue.StartAsync(CancellationToken.None);
        try
        {
            var job = queue.Enqueue(new DownloadRequest
            {
                Artist = "Daft Punk",
                Title = "One More Time",
                Format = "default",
                TargetPlaylist = "downloads",
            });
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            DownloadJobRecord? persisted = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                persisted = config.GetDownloadJob(job.Id);
                if (persisted?.Status == "completed")
                {
                    break;
                }
                await Task.Delay(50);
            }
            Assert.NotNull(persisted);
            Assert.Equal("completed", persisted.Status);
            Assert.Equal("/music/one.flac", persisted.Path);
            Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ConnectionTests_DoNotEchoRemoteErrorBodies()
    {
        var downloader = new MelodyBridgeDownloader(
            new HttpClient(new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("secret-token"),
            })),
            "http://melodybridge.local");
        var downloaderResult = await downloader.TestConnectionAsync();
        Assert.False(downloaderResult.Ok);
        Assert.DoesNotContain("secret-token", downloaderResult.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloaderFactory_RejectsInvalidConfiguredUrls()
    {
        var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(new MockHandler(_ =>
            MockHandler.Empty()))));
        var exception = Assert.Throws<InvalidOperationException>(() => factory.Create(new AppSettings
        {
            DownloaderProvider = "webhook",
            DownloaderUrl = "ftp://webhook.local",
        }));
        Assert.Contains("http or https", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AppConfigStore_SerializesConcurrentWritesAndUsesWal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"melodybrain-config-{Guid.NewGuid():N}");
        try
        {
            var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
            Parallel.For(0, 24, index =>
            {
                config.SaveDownloadJob(new DownloadJobRecord
                {
                    Artist = $"Artist {index}",
                    Title = $"Track {index}",
                    Status = "queued",
                });
            });

            Assert.Equal(24, config.ListDownloadJobs(50).Count);

            await using var connection = new SqliteConnection($"Data Source={config.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", (await command.ExecuteScalarAsync())?.ToString());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task DownloadQueue_RequeuesQueuedJobsOnStartup()
    {
        var root = Path.Combine(Path.GetTempPath(), $"melodybrain-config-{Guid.NewGuid():N}");
        try
        {
            var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
            config.SaveSettings(new AppSettings
            {
                DownloaderProvider = "melodybridge",
                DownloaderUrl = "http://melodybridge.local",
            });
            var pending = new DownloadJobRecord
            {
                Artist = "Daft Punk",
                Title = "One More Time",
                Status = "queued",
            };
            config.SaveDownloadJob(pending);

            var handler = new MockHandler(request => request.Method == HttpMethod.Post
                ? MockHandler.Json("{\"job_id\":\"job-resumed\"}")
                : MockHandler.Json("{\"status\":\"completed\",\"path\":\"/music/resumed.opus\"}"));
            var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
            var queue = new DownloadQueue(config, factory, NullLogger<DownloadQueue>.Instance);
            await queue.StartAsync(CancellationToken.None);
            try
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                DownloadJobRecord? resumed = null;
                while (DateTimeOffset.UtcNow < deadline)
                {
                    resumed = config.GetDownloadJob(pending.Id);
                    if (resumed?.Status == "completed")
                    {
                        break;
                    }
                    await Task.Delay(50);
                }
                Assert.NotNull(resumed);
                Assert.Equal("completed", resumed.Status);
                Assert.Equal("/music/resumed.opus", resumed.Path);
            }
            finally
            {
                await queue.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task StartupRecoveryMarksInterruptedDownloadRequestAsFailed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"melodybrain-dlrec-{Guid.NewGuid():N}");
        try
        {
            var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
            var interrupted = new DownloadJobRecord
            {
                Artist = "Daft Punk",
                Title = "Digital Love",
                Status = "downloading",
            };
            config.SaveDownloadJob(interrupted);
            config.UpsertDownloadRequest(new DownloadRequestRecord
            {
                Id = interrupted.Id,
                Artist = interrupted.Artist,
                Title = interrupted.Title,
                TargetPlaylist = "downloads",
                BridgeStatus = "downloading",
                ProgressPercent = 40,
            });

            var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(new MockHandler(_ => MockHandler.Empty()))));
            var queue = new DownloadQueue(config, factory, NullLogger<DownloadQueue>.Instance);
            await queue.StartAsync(CancellationToken.None);
            try
            {
                await Task.Delay(150);
                var job = config.GetDownloadJob(interrupted.Id);
                Assert.NotNull(job);
                Assert.Equal("failed", job!.Status);

                var req = Assert.Single(config.ListRecentDownloadRequests(limit: 10));
                Assert.Equal("failed", req.BridgeStatus);
                Assert.Equal(0, req.ProgressPercent);
                Assert.False(string.IsNullOrWhiteSpace(req.BridgeError));
            }
            finally
            {
                await queue.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task MelodyBridgeAutoDetect_FindsHealthyEndpointAndIgnoresOtherApps()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-autodetect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var decoy = StartLocalHealthListener(
            """{"service":"something-else","status":"up"}""",
            out var decoyUrl);
        using var real = StartLocalHealthListener(
            """{"status":"ok","version":"1.2.3","liked_playlist_id":"system-liked"}""",
            out var realUrl);
        try
        {
            var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
            var service = new MelodyBridgeAutoDetectService(
                config,
                new StubHttpClientFactory(new HttpClient()),
                new MelodyBridgeAutoDetectOptions
                {
                    Enabled = true,
                    CandidateUrls = new[] { decoyUrl, realUrl },
                    ProbeTimeout = TimeSpan.FromSeconds(2),
                },
                NullLogger<MelodyBridgeAutoDetectService>.Instance);

            var found = await service.TryAutoDetectAsync();
            Assert.NotNull(found);
            Assert.Equal(realUrl.TrimEnd('/'), found!.Url);
            Assert.Equal("1.2.3", found.Version);
            Assert.True(found.AutoDetected);

            var saved = config.GetSettings();
            Assert.Equal("melodybridge", saved.DownloaderProvider);
            Assert.Equal(realUrl.TrimEnd('/'), saved.DownloaderUrl);
            Assert.True(saved.DownloaderAutoDetected);
            Assert.False(saved.DownloaderUserDisabled);
        }
        finally
        {
            decoy.Stop();
            real.Stop();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task MelodyBridgeAutoDetect_RespectsUserDisableUnlessForced()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-autodetect-dis-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var real = StartLocalHealthListener(
            """{"status":"ok","version":"1.5.0"}""",
            out var realUrl);
        try
        {
            var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
            config.SaveSettings(new AppSettings
            {
                DownloaderProvider = "none",
                DownloaderUrl = null,
                DownloaderUserDisabled = true,
            });
            var service = new MelodyBridgeAutoDetectService(
                config,
                new StubHttpClientFactory(new HttpClient()),
                new MelodyBridgeAutoDetectOptions
                {
                    Enabled = true,
                    CandidateUrls = new[] { realUrl },
                    ProbeTimeout = TimeSpan.FromSeconds(2),
                },
                NullLogger<MelodyBridgeAutoDetectService>.Instance);

            Assert.Null(await service.TryAutoDetectAsync(force: false));
            Assert.Equal("none", config.GetSettings().DownloaderProvider);

            var forced = await service.TryAutoDetectAsync(force: true);
            Assert.NotNull(forced);
            Assert.Equal(realUrl.TrimEnd('/'), forced!.Url);
            Assert.False(config.GetSettings().DownloaderUserDisabled);
            Assert.True(config.GetSettings().DownloaderAutoDetected);
        }
        finally
        {
            real.Stop();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static HttpListener StartLocalHealthListener(string jsonBody, out string baseUrl)
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        baseUrl = $"http://127.0.0.1:{port}";
        var listener = new HttpListener();
        listener.Prefixes.Add($"{baseUrl}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    var bytes = Encoding.UTF8.GetBytes(jsonBody);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
                catch
                {
                    break;
                }
            }
        });
        return listener;
    }
}
