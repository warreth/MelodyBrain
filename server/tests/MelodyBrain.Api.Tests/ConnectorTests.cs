using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
    private static ServerConnection JellyfinConnection => new(
        "jellyfin", "http://jellyfin.local", "secret-token", UserId: "user1");

    [Fact]
    public async Task JellyfinConnector_MapsLibraryPlaylistsAndHeaders()
    {
        var handler = new MockHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/System/Info" => MockHandler.Json("{\"Version\":\"10.9.0\"}"),
                "/Items" => MockHandler.Json("""
                    {"Items":[
                      {"Id":"jf1","Name":"One More Time","AlbumArtist":"Daft Punk","Album":"Discovery",
                       "RunTimeTicks":3200000000,"Path":"/music/one.flac",
                       "ProviderIds":{"Isrc":"GBDUW0000059","MusicBrainzTrack":"mbid-1"}},
                      {"Id":"jf2","Name":"Around the World","AlbumArtist":"Daft Punk","Album":"Homework",
                       "RunTimeTicks":2800000000,"Path":"/music/around.flac","ProviderIds":{}}
                    ],"TotalRecordCount":2}
                    """),
                "/Playlists" when request.Method == HttpMethod.Post => MockHandler.Json("{\"Id\":\"p2\"}", HttpStatusCode.OK),
                "/Items" when request.RequestUri!.Query.Contains("IncludeItemTypes=Playlist", StringComparison.Ordinal)
                    => MockHandler.Json("""
                    {"Items":[{"Id":"p1","Name":"Drive","ChildCount":2}]}
                    """),
                "/Playlists/p1/Items" => MockHandler.Json("""
                    {"Items":[
                      {"Id":"jf1","PlaylistItemId":"entry1","Name":"One More Time","AlbumArtist":"Daft Punk"},
                      {"Id":"jf2","PlaylistItemId":"entry2","Name":"Around the World","AlbumArtist":"Daft Punk"}
                    ]}
                    """),
                _ => MockHandler.Empty(HttpStatusCode.OK),
            };
        });
        var connector = new JellyfinConnector(new HttpClient(handler), JellyfinConnection);

        var test = await connector.TestConnectionAsync();
        Assert.True(test.Ok);
        Assert.Equal("10.9.0", test.Version);

        var library = await connector.GetLibraryAsync();
        Assert.Equal(2, library.Count);
        Assert.Equal("mbid-1", library[0].RecordingMbid);
        Assert.Equal("GBDUW0000059", library[0].Isrc);
        Assert.Equal(320000, library[0].DurationMs);

        var playlists = await connector.GetPlaylistsAsync();
        Assert.Single(playlists);
        Assert.Equal("p1", playlists[0].Id);

        var detail = await connector.GetPlaylistAsync("p1");
        Assert.Equal(2, detail.Tracks.Count);

        var created = await connector.CreatePlaylistAsync("New mix", ["jf1", "jf2"]);
        Assert.Equal("p2", created.Id);
        Assert.Contains(handler.Requests, request =>
            request.Headers.TryGetValues("X-Emby-Token", out var values)
            && values.Contains("secret-token"));

        await connector.UpdatePlaylistAsync("p1", ["jf2"]);
        Assert.Contains(handler.Requests, request =>
            request.Method == HttpMethod.Delete && request.RequestUri!.Query.Contains("entryIds=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JellyfinScopesItemsAndSessionsToTheConfiguredUser()
    {
        var sessions = new object[]
        {
            new
            {
                Id = "s1",
                UserId = "user1",
                DeviceName = "Living Room",
                SupportsMediaControl = true,
                NowPlayingItem = new
                {
                    Id = "audio-1",
                    Name = "One More Time",
                    MediaType = "Audio",
                    AlbumArtist = "Daft Punk",
                    RunTimeTicks = 3200000000L,
                },
                PlayState = new { PositionTicks = 1000000000L },
            },
            new
            {
                Id = "s2",
                UserId = "user2",
                DeviceName = "Kitchen",
                SupportsMediaControl = true,
                NowPlayingItem = new
                {
                    Id = "audio-2",
                    Name = "Other user",
                    MediaType = "Audio",
                    AlbumArtist = "Other",
                    RunTimeTicks = 2000000000L,
                },
                PlayState = new { PositionTicks = 500000000L },
            },
            new
            {
                Id = "s3",
                UserId = "user1",
                DeviceName = "TV",
                SupportsMediaControl = true,
                NowPlayingItem = new
                {
                    Id = "video-1",
                    Name = "A video",
                    MediaType = "Video",
                    AlbumArtist = "Studio",
                    RunTimeTicks = 6000000000L,
                },
                PlayState = new { PositionTicks = 100000000L },
            },
        };
        var handler = new MockHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/Items" => MockHandler.Json("""{"Items":[]}"""),
                "/Sessions" => MockHandler.Json(JsonSerializer.Serialize(sessions)),
                _ => MockHandler.Empty(HttpStatusCode.OK),
            };
        });
        var connector = new JellyfinConnector(new HttpClient(handler), JellyfinConnection);

        await connector.GetLibraryAsync();
        await connector.GetFavoriteTracksAsync();
        await connector.GetRecentPlaysAsync();
        var itemRequests = handler.Requests
            .Where(request => request.RequestUri!.AbsolutePath == "/Items")
            .ToList();
        Assert.Equal(3, itemRequests.Count);
        Assert.All(itemRequests, request =>
            Assert.Equal("user1", ParseQuery(request.RequestUri!)["UserId"]));

        var live = await connector.GetLiveSessionsAsync();
        Assert.Single(live);
        Assert.Equal("s1", live[0].SessionId);
    }

    [Fact]
    public async Task Jellyfin12NestedCapabilitiesAndItemIdsAreUsed()
    {
        var handler = new MockHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/Sessions" => MockHandler.Json("""
                    [{
                      "Id":"s1",
                      "UserId":"user1",
                      "DeviceName":"Living Room",
                      "SupportsMediaControl":false,
                      "Capabilities":{"SupportsMediaControl":true},
                      "NowPlayingItem":{
                        "Id":"audio-1","Name":"One More Time","MediaType":"Audio",
                        "AlbumArtist":"Daft Punk","RunTimeTicks":3200000000
                      },
                      "PlayState":{"PositionTicks":1000000000}
                    }]
                    """),
                _ => MockHandler.Empty(HttpStatusCode.OK),
            };
        });
        var connector = new JellyfinConnector(new HttpClient(handler), JellyfinConnection);

        var live = await connector.GetLiveSessionsAsync();
        var session = Assert.Single(live);
        Assert.True(session.SupportsMediaControl);

        Assert.True(await connector.QueueLastAsync("s1", ["audio-2", "audio-3"]));
        var queueRequest = Assert.Single(handler.Requests, request =>
            request.Method == HttpMethod.Post
            && request.RequestUri!.AbsolutePath == "/Sessions/s1/Playing");
        var query = ParseQuery(queueRequest.RequestUri!);
        Assert.Equal("PlayLast", query["playCommand"]);
        Assert.Equal("audio-2,audio-3", query["itemIds"]);
        Assert.False(query.ContainsKey("ids"));
    }

    [Fact]
    public async Task JellyfinPlaylistItemsArePaged()
    {
        var firstPage = Enumerable.Range(0, 1000)
            .Select(index => new
            {
                Id = $"track-{index}",
                PlaylistItemId = $"entry-{index}",
                Name = $"Track {index}",
                MediaType = "Audio",
                AlbumArtist = "Artist",
                RunTimeTicks = 1000000000L,
            })
            .ToArray();
        var handler = new MockHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Items"
                && request.RequestUri.Query.Contains("IncludeItemTypes=Playlist", StringComparison.Ordinal))
            {
                return MockHandler.Json("""
                    {"Items":[{"Id":"p1","Name":"Long list","ChildCount":1001}]}
                    """);
            }
            if (path == "/Playlists/p1/Items")
            {
                var query = ParseQuery(request.RequestUri!);
                var start = int.Parse(query.GetValueOrDefault("StartIndex", "0"));
                object[] items = start == 0
                    ? firstPage.Cast<object>().ToArray()
                    : new object[]
                    {
                        new
                        {
                            Id = "track-1000",
                            PlaylistItemId = "entry-1000",
                            Name = "Track 1000",
                            MediaType = "Audio",
                            AlbumArtist = "Artist",
                            RunTimeTicks = 1000000000L,
                        },
                    };
                return MockHandler.Json(JsonSerializer.Serialize(new { Items = items }));
            }
            return MockHandler.Empty(HttpStatusCode.OK);
        });
        var connector = new JellyfinConnector(new HttpClient(handler), JellyfinConnection);

        var playlist = await connector.GetPlaylistAsync("p1");

        Assert.Equal(1001, playlist.Tracks.Count);
        Assert.Equal("track-1000", playlist.Tracks[^1].ServerId);

        var replacement = Enumerable.Range(0, 1001)
            .Select(index => $"new-{index}")
            .ToList();
        await connector.UpdatePlaylistAsync("p1", replacement);

        Assert.True(handler.Requests.Count(request =>
            request.Method == HttpMethod.Delete
            && request.RequestUri!.AbsolutePath == "/Playlists/p1/Items") > 1);
        Assert.True(handler.Requests.Count(request =>
            request.Method == HttpMethod.Post
            && request.RequestUri!.AbsolutePath == "/Playlists/p1/Items") > 1);
    }

    [Fact]
    public async Task OpenSubsonicConnector_UsesSaltAndMd5Token()
    {
        string? expectedToken = null;
        var handler = new MockHandler(request =>
        {
            var query = ParseQuery(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath.EndsWith("/ping.view", StringComparison.Ordinal))
            {
                return MockHandler.Json("""
                    {"subsonic-response":{"status":"ok","version":"1.16.1"}}
                    """);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/getAlbumList2.view", StringComparison.Ordinal))
            {
                return MockHandler.Json("""
                    {"subsonic-response":{"status":"ok","albumList2":{"album":[{"id":"al1","name":"Discovery"}]}}}
                    """);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/getAlbum.view", StringComparison.Ordinal))
            {
                return MockHandler.Json("""
                    {"subsonic-response":{"status":"ok","album":{"song":[{"id":"s1","title":"One More Time","artist":"Daft Punk","album":"Discovery","isrc":"GBDUW0000059","musicBrainzId":"mbid-1","duration":320,"path":"/music/one.flac"}]}}}
                    """);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/getPlaylists.view", StringComparison.Ordinal))
            {
                return MockHandler.Json("""
                    {"subsonic-response":{"status":"ok","playlists":{"playlist":[{"id":"p1","name":"Drive","songCount":1}]}}}
                    """);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/getPlaylist.view", StringComparison.Ordinal))
            {
                return MockHandler.Json("""
                    {"subsonic-response":{"status":"ok","playlist":{"id":"p1","name":"Drive","songCount":1,"entry":[{"id":"s1","title":"One More Time","artist":"Daft Punk","album":"Discovery"}]}}}
                    """);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/createPlaylist.view", StringComparison.Ordinal))
            {
                return MockHandler.Json("""
                    {"subsonic-response":{"status":"ok","playlist":{"id":"p2","name":"New mix"}}}
                    """);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/updatePlaylist.view", StringComparison.Ordinal))
            {
                return MockHandler.Json("""{"subsonic-response":{"status":"ok"}}""");
            }
            return MockHandler.Json("""{"subsonic-response":{"status":"ok"}}""");
        });
        var connector = new OpenSubsonicConnector(
            new HttpClient(handler),
            new ServerConnection("navidrome", "http://navidrome.local", Username: "user", Password: "secret"));

        var test = await connector.TestConnectionAsync();
        Assert.True(test.Ok);
        Assert.Equal("1.16.1", test.Version);

        var pingRequest = handler.Requests.First(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/ping.view", StringComparison.Ordinal));
        var pingQuery = ParseQuery(pingRequest.RequestUri!);
        expectedToken = Convert.ToHexString(
            MD5.HashData(Encoding.UTF8.GetBytes("secret" + pingQuery["s"]))).ToLowerInvariant();
        Assert.Equal(expectedToken, pingQuery["t"]);

        var library = await connector.GetLibraryAsync();
        Assert.Single(library);
        Assert.Equal("mbid-1", library[0].RecordingMbid);
        Assert.Equal(320000, library[0].DurationMs);

        var playlists = await connector.GetPlaylistsAsync();
        Assert.Equal("Drive", playlists[0].Name);
        var detail = await connector.GetPlaylistAsync("p1");
        Assert.Single(detail.Tracks);
        var created = await connector.CreatePlaylistAsync("New mix", ["s1"]);
        Assert.Equal("p2", created.Id);
    }

    [Fact]
    public async Task MelodyBridgeDownloader_UsesV1ContractAndPolls()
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
            new HttpClient(handler), "http://melodybridge:3333", "key-1");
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
        Assert.Contains(handler.Requests, request =>
            request.Headers.TryGetValues("X-Api-Key", out var values) && values.Contains("key-1"));
        Assert.DoesNotContain(handler.Requests, request =>
            request.Headers.Contains("Authorization"));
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
            new HttpClient(handler), "http://melodybridge:3333", "key-1");

        var result = await downloader.TestConnectionAsync();

        Assert.True(result.Ok);
        Assert.Equal("1.4.0", result.Version);
        Assert.Contains("system-liked", result.Message, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, request =>
            request.RequestUri!.AbsolutePath == "/api/v1/health"
            && request.Headers.TryGetValues("X-Api-Key", out var values)
            && values.Contains("key-1"));
    }

    [Fact]
    public async Task MelodyBridgeDownloader_ReadsAndUpdatesDownloadsAndConnection()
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
                ("GET", "/api/v1/connections/default") => MockHandler.Json("""
                    {"id":"conn-1","name":"Jellyfin","kind":"jellyfin","url":"http://jellyfin.local",
                     "username":"user","api_key":"token","has_managed_library":true,"library_path":"/music"}
                    """),
                ("POST", "/api/v1/connections/default") => MockHandler.Json("""
                    {"id":"conn-1","name":"MelodyBrain jellyfin","kind":"jellyfin",
                     "url":"http://jellyfin.local","has_managed_library":true}
                    """),
                _ => MockHandler.Empty(HttpStatusCode.NotFound),
            };
        });
        var downloader = new MelodyBridgeDownloader(
            new HttpClient(handler), "http://melodybridge:3333", "key-1");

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

        var connection = await downloader.GetDefaultConnectionAsync();
        Assert.NotNull(connection);
        Assert.Equal("jellyfin", connection.Kind);
        Assert.True(connection.HasManagedLibrary);

        var saved = await downloader.SaveDefaultConnectionAsync(new MelodyBridgeConnectionRequest
        {
            Name = "MelodyBrain jellyfin",
            Kind = "jellyfin",
            Url = "http://jellyfin.local",
            Username = "user",
            ApiKey = "token",
        });
        Assert.NotNull(saved);
        Assert.Equal("conn-1", saved.Id);
    }

    [Fact]
    public async Task MelodyBridgeDownloader_RequestsConnectionSecretsWhenAsked()
    {
        string? query = null;
        var handler = new MockHandler(request =>
        {
            query = request.RequestUri!.Query;
            return MockHandler.Json("""
                {"id":"conn-1","name":"Jellyfin","kind":"jellyfin",
                 "url":"http://jellyfin.local","has_api_key":true,"has_token":true,
                 "api_key":"plain-key","token":"plain-key"}
                """);
        });
        var downloader = new MelodyBridgeDownloader(
            new HttpClient(handler), "http://melodybridge:3333", "key-1");

        var connection = await downloader.GetDefaultConnectionAsync(includeSecrets: true);

        Assert.NotNull(connection);
        Assert.Equal("plain-key", connection.ApiKey);
        Assert.Contains("include_secrets=true", query, StringComparison.Ordinal);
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
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
        }
    }

    [Fact]
    public async Task MelodyBridgeController_ExplainsMaskedCredentialExport()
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
                request.RequestUri!.AbsolutePath == "/api/v1/connections/default"
                    ? MockHandler.Json("""
                        {"id":"conn-1","name":"Jellyfin","kind":"jellyfin",
                         "url":"http://jellyfin.local","has_api_key":true,"has_token":true,
                         "api_key":null,"token":null}
                        """)
                    : MockHandler.Empty(HttpStatusCode.NotFound));
            var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
            var controller = new MelodyBridgeController(config, factory);

            var result = await controller.ImportConnection(CancellationToken.None);

            var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
            var message = JsonSerializer.Serialize(bad.Value);
            Assert.Contains("MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT", message, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
        }
    }

    [Fact]
    public async Task MelodyBridgeController_ExplainsForbiddenCredentialExport()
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
            var handler = new MockHandler(_ =>
                MockHandler.Json("""{"error":"credential export is disabled"}""", HttpStatusCode.Forbidden));
            var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
            var controller = new MelodyBridgeController(config, factory);

            var result = await controller.ImportConnection(CancellationToken.None);

            var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
            var message = JsonSerializer.Serialize(bad.Value);
            Assert.Contains("MELODYBRIDGE_API_ALLOW_CREDENTIAL_EXPORT", message, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
        }
    }

    [Fact]
    public async Task MelodyBridgeController_ImportsAndSyncsDefaultConnection()
    {
        var root = Path.Combine(Path.GetTempPath(), $"melodybrain-config-{Guid.NewGuid():N}");
        try
        {
            var config = new AppConfigStore(Path.Combine(root, "app_config.sqlite"));
            config.SaveSettings(new AppSettings
            {
                DownloaderProvider = "melodybridge",
                DownloaderUrl = "http://melodybridge.local",
                MusicServerProvider = "jellyfin",
                MusicServerUrl = "http://jellyfin.local",
                MusicServerApiKey = "jellyfin-key",
                MusicServerUsername = "user",
                MusicServerUserId = "user-id",
            });
            var handler = new MockHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                return (request.Method.Method, path) switch
                {
                    ("GET", "/api/v1/connections/default") => MockHandler.Json("""
                        {"id":"conn-1","name":"Jellyfin","kind":"jellyfin",
                         "url":"http://jellyfin.local","username":"user","api_key":"jellyfin-key",
                         "user_id":"user-id","has_managed_library":true,"library_path":"/music"}
                        """),
                    ("POST", "/api/v1/connections/default") => MockHandler.Json("""
                        {"id":"conn-1","name":"MelodyBrain jellyfin","kind":"jellyfin",
                         "url":"http://jellyfin.local","has_managed_library":true,
                         "library_path":"/music","warning":null}
                        """),
                    _ => MockHandler.Empty(HttpStatusCode.NotFound),
                };
            });
            var factory = new DownloaderFactory(new StubHttpClientFactory(new HttpClient(handler)));
            var controller = new MelodyBridgeController(config, factory);

            var imported = await controller.ImportConnection(CancellationToken.None);
            var importedOk = Assert.IsType<OkObjectResult>(imported.Result);
            var importedSettings = Assert.IsType<SettingsResponse>(importedOk.Value);
            Assert.Equal("jellyfin", importedSettings.MusicServerProvider);
            Assert.Equal("http://jellyfin.local", importedSettings.MusicServerUrl);
            Assert.True(importedSettings.MusicServerApiKeyConfigured);

            var synced = await controller.SyncConnection(
                new MelodyBridgeSyncRequest { UpdateExisting = true },
                CancellationToken.None);
            var syncedOk = Assert.IsType<OkObjectResult>(synced.Result);
            var syncResult = Assert.IsType<MelodyBridgeSyncResult>(syncedOk.Value);
            Assert.Equal("conn-1", syncResult.Id);
            Assert.True(syncResult.HasManagedLibrary);
            Assert.Contains(handler.Bodies, body => body.Contains("\"kind\":\"jellyfin\"", StringComparison.Ordinal));
            Assert.Contains(
                handler.Bodies,
                body => body.Contains("\"update_existing\":true", StringComparison.Ordinal));

            await controller.SyncConnection(
                new MelodyBridgeSyncRequest { UpdateExisting = false },
                CancellationToken.None);
            Assert.Contains(
                handler.Bodies,
                body => body.Contains("\"update_existing\":false", StringComparison.Ordinal));

            await controller.SyncConnection(null, CancellationToken.None);
            Assert.Equal(
                2,
                handler.Bodies.Count(body =>
                    body.Contains("\"update_existing\":false", StringComparison.Ordinal)));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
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
            DownloaderApiKey = "k",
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
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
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
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
        }
    }

    [Fact]
    public async Task ConnectionTests_DoNotEchoRemoteErrorBodies()
    {
        var jellyfin = new JellyfinConnector(
            new HttpClient(new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("secret-token"),
            })),
            JellyfinConnection);
        var jellyfinResult = await jellyfin.TestConnectionAsync();
        Assert.False(jellyfinResult.Ok);
        Assert.DoesNotContain("secret-token", jellyfinResult.Message, StringComparison.Ordinal);

        var subsonic = new OpenSubsonicConnector(
            new HttpClient(new MockHandler(_ => MockHandler.Json("""
                {"subsonic-response":{"status":"failed","error":{"code":40,"message":"secret-token"}}}
                """))),
            new ServerConnection("navidrome", "http://navidrome.local", Username: "user", Password: "secret"));
        var subsonicResult = await subsonic.TestConnectionAsync();
        Assert.False(subsonicResult.Ok);
        Assert.Contains("credentials", subsonicResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-token", subsonicResult.Message, StringComparison.Ordinal);

        var downloader = new MelodyBridgeDownloader(
            new HttpClient(new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("secret-token"),
            })),
            "http://melodybridge.local",
            "key-1");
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
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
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
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
        }
    }

    private static Dictionary<string, string> ParseQuery(Uri uri) =>
        uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(parts => Uri.UnescapeDataString(parts[0]),
                parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty);
}
