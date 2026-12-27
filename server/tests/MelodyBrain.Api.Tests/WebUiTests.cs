using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBrain.Api.Tests;

public sealed class WebUiTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public WebUiTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task StaticAppAndAssetsAreServed()
    {
        var index = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.True(index.Headers.TryGetValues("Content-Security-Policy", out var csp));
        Assert.Contains("default-src 'self'", csp!.Single(), StringComparison.Ordinal);
        Assert.Equal("nosniff", index.Headers.GetValues("X-Content-Type-Options").Single());
        var html = await index.Content.ReadAsStringAsync();
        Assert.Contains("MelodyBrain", html);
        Assert.Contains("Playlist extender", html);
        Assert.Contains("<h1 id=\"overview-heading\">Overview</h1>", html);
        Assert.Contains("<h1 id=\"explore-heading\">Explore</h1>", html);
        Assert.Contains("<h1 id=\"playlists-heading\">Playlists</h1>", html);
        Assert.Contains("<h1 id=\"settings-heading\">Settings</h1>", html);
        Assert.Contains("<h2>Scheduled mixes</h2>", html);
        Assert.Contains("<h2>MelodyBridge downloader</h2>", html);
        Assert.Contains("<summary>Downloads cleanup limits</summary>", html);
        Assert.Contains("<h1 id=\"activity-heading\">Activity</h1>", html);
        Assert.Contains("id=\"act-dev-mode\"", html);
        Assert.Contains("data-accent-swatch=\"teal\"", html);
        Assert.Contains("download-target-playlist", html);
        Assert.Contains("downloader-public-url", html);
        Assert.Contains("Taste &amp; history", html);
        Assert.Contains("Song radio", html);
        Assert.Contains("Search artist or title, then press /", html);
        Assert.Contains("Smart Shuffle", html);
        Assert.Contains("pl-action-running", html);
        Assert.Contains("pl-bpm-panel", html);
        Assert.Contains("pl-music-source", html);
        Assert.Contains("pl-detect-bpm-btn", html);
        Assert.Contains("Personalization &amp; taste rules", html);
        Assert.Contains("onboarding-modal", html);
        Assert.DoesNotContain("Live Jellyfin autoplay", html);
        Assert.DoesNotContain("apiKey", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("css/melody-tokens.css", html);
        Assert.Contains("accept=\".zip,.json,.jsonl,.ndjson,.csv\"", html);

        foreach (var asset in new[]
                 {
                     "/styles.css",
                     "/css/melody-tokens.css",
                     "/js/app.js",
                     "/js/api.js",
                     "/js/theme.js",
                     "/favicon.svg",
                     "/assets/melodybrain-icon.svg",
                     "/assets/melodybridge-icon.svg",
                 })
        {
            var response = await _client.GetAsync(asset);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True((await response.Content.ReadAsStringAsync()).Length > 100);
        }

        var tokens = await _client.GetStringAsync("/css/melody-tokens.css");
        Assert.Contains("--bg-canvas: #F8FAFC", tokens, StringComparison.Ordinal);
        Assert.Contains("--bg-canvas: #0C0E12", tokens, StringComparison.Ordinal);
        Assert.Contains("--accent: #14B8A6", tokens, StringComparison.Ordinal);
        Assert.Contains("--font-sans: system-ui", tokens, StringComparison.Ordinal);
        Assert.Contains("--radius-lg: 12px", tokens, StringComparison.Ordinal);
        Assert.Contains("--shadow-raised", tokens, StringComparison.Ordinal);

        var script = await _client.GetStringAsync("/js/app.js");
        Assert.Contains("function scoreLabel", script, StringComparison.Ordinal);
        Assert.Contains("Math.min(99", script, StringComparison.Ordinal);
        Assert.DoesNotContain("item.score.toFixed(3)", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsRoundTripAndLibraryEmptyState()
    {
        var settingsResponse = await _client.GetAsync("/api/settings");
        Assert.Equal("no-store", settingsResponse.Headers.CacheControl?.ToString());
        var initial = await settingsResponse.Content.ReadFromJsonAsync<SettingsResponse>();
        Assert.NotNull(initial);

        var saved = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "none",
            ModelTier = "deep",
        });
        saved.EnsureSuccessStatusCode();
        var roundTrip = await _client.GetFromJsonAsync<SettingsResponse>("/api/settings");
        Assert.NotNull(roundTrip);
        Assert.Equal("deep", roundTrip.ModelTier);
        Assert.Equal("default", roundTrip.DownloadFormat);
        Assert.Equal("downloads", roundTrip.DownloadTargetPlaylist);
        Assert.Equal("http://localhost:3333", roundTrip.DownloaderPublicUrl);

        var status = await _client.GetAsync("/api/library/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);

        var model = await _client.GetFromJsonAsync<MelodyBrain.Api.Models.ModelInfo>("/api/model");
        Assert.NotNull(model);
        Assert.True(model.BundleBytes > 0);

        var recent = await _client.GetAsync("/api/library/recent?limit=5");
        Assert.Equal(HttpStatusCode.OK, recent.StatusCode);
        using var recentJson = JsonDocument.Parse(await recent.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Array, recentJson.RootElement.GetProperty("items").ValueKind);

        var playlists = await _client.GetAsync("/api/playlists");
        Assert.Equal(HttpStatusCode.OK, playlists.StatusCode);
    }

    [Fact]
    public async Task SettingsResponseNeverContainsSecrets()
    {
        var saved = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://melodybridge.local",
        });
        saved.EnsureSuccessStatusCode();

        var raw = await _client.GetStringAsync("/api/settings");
        using (var document = JsonDocument.Parse(raw))
        {
            Assert.False(document.RootElement.TryGetProperty("musicServerProvider", out _));
            Assert.False(document.RootElement.TryGetProperty("musicServerApiKeyConfigured", out _));
            Assert.False(document.RootElement.TryGetProperty("downloaderApiKeyConfigured", out _));
        }

        var cleared = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "none",
        });
        cleared.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("ftp://example.com")]
    [InlineData("http://user:password@example.com")]
    [InlineData("not-a-url")]
    public async Task SettingsRejectsInvalidDownloaderPublicUrls(string url)
    {
        var response = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "none",
            DownloaderPublicUrl = url,
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SettingsRejectsInvalidDownloaderUrl()
    {
        var response = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "webhook",
            DownloaderUrl = "file:///tmp/downloader",
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AutomationSettingsRoundTripAndRunValidation()
    {
        var reset = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "none",
        });
        reset.EnsureSuccessStatusCode();

        var initial = await _client.GetFromJsonAsync<AutomationResponse>("/api/automation");
        Assert.NotNull(initial);
        Assert.False(initial.Config.DiscoverWeeklyEnabled);
        Assert.Equal(15, initial.Config.MaxDownloadsPerRun);

        var saved = await _client.PutAsJsonAsync("/api/automation", new AutomationConfig
        {
            DiscoverWeeklyEnabled = true,
            DiscoverWeeklyDay = "Friday",
            DiscoverWeeklyTime = "07:30",
            DailyMixesEnabled = true,
            DailyMixesTime = "04:15",
            AutoDownloadMissing = true,
            MaxDownloadsPerRun = 200,
        });
        saved.EnsureSuccessStatusCode();
        var updated = await saved.Content.ReadFromJsonAsync<AutomationResponse>();
        Assert.NotNull(updated);
        Assert.True(updated.Config.DiscoverWeeklyEnabled);
        Assert.Equal("Friday", updated.Config.DiscoverWeeklyDay);
        Assert.Equal("07:30", updated.Config.DiscoverWeeklyTime);
        Assert.Equal(100, updated.Config.MaxDownloadsPerRun);

        var run = await _client.PostAsync("/api/automation/discover-weekly/run", content: null);
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        var state = await run.Content.ReadFromJsonAsync<AutomationRunState>();
        Assert.NotNull(state);
        Assert.Equal("failed", state.Status);
        Assert.Contains("history", state.Error, StringComparison.OrdinalIgnoreCase);

        var reloaded = await _client.GetFromJsonAsync<AutomationResponse>("/api/automation");
        Assert.NotNull(reloaded);
        Assert.Equal("failed", reloaded.DiscoverWeekly.Status);

        var invalid = await _client.PostAsync("/api/automation/unknown/run", content: null);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task UpdaterProgressEndpointIsAvailable()
    {
        var response = await _client.GetAsync("/api/updater/progress");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task WebUiServesExploreModulesAndActivityEndpoint()
    {
        var html = await _client.GetStringAsync("/");
        Assert.Contains("Smart Queue (Autoplay)", html, StringComparison.Ordinal);
        Assert.Contains("Personal mixes", html, StringComparison.Ordinal);
        Assert.Contains("download-target-playlist-select", html, StringComparison.Ordinal);
        Assert.Contains("ob-jf-manifest-url", html, StringComparison.Ordinal);
        Assert.Contains("Recommended companion: MelodyBridge", html, StringComparison.Ordinal);
        Assert.Contains("data-drawer-toggle=\"drawer-smart-queue\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"playlist-rail\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"view-taste\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("style=\"", html, StringComparison.OrdinalIgnoreCase);

        var modJs = await _client.GetStringAsync("/js/explore-modules.js");
        Assert.Contains("EXPLORE_MODULES", modJs, StringComparison.Ordinal);
        Assert.Contains("describeFamiliarityMix", modJs, StringComparison.Ordinal);

        var activityResponse = await _client.GetAsync("/api/v1/activity/downloads");
        activityResponse.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await activityResponse.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("configured").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("warnings").GetArrayLength());
    }

    [Fact]
    public async Task NowPlayingAndOnDemandArtwork_GatesUploadOnActiveUiViewer()
    {
        var serverId = "jf-np-" + Guid.NewGuid().ToString("N")[..6];
        var itemId = "item-" + Guid.NewGuid().ToString("N")[..8];

        // Fresh store check via dedicated HTTP test: stamp viewer via /api/v1/now-playing first.
        var viewerRes = await _client.GetAsync("/api/v1/now-playing");
        viewerRes.EnsureSuccessStatusCode();

        var npRes = await _client.PostAsJsonAsync("/api/v1/events/now-playing", new
        {
            serverId,
            sessionId = "sess-1",
            clientName = "Finamp",
            itemId,
            artist = "Test Artist",
            title = "Test Track",
            album = "Test Album",
            isPlaying = true,
            isPaused = false,
            positionMs = 15000,
            durationMs = 180000,
            clientRadioActive = true,
            clientRadioClientName = "Finamp",
            clientRadioSource = "finamp_radio_continuous",
        });
        npRes.EnsureSuccessStatusCode();
        using var npJson = JsonDocument.Parse(await npRes.Content.ReadAsStringAsync());
        Assert.True(npJson.RootElement.GetProperty("wantsArtwork").GetBoolean());

        var badMime = await _client.PostAsJsonAsync("/api/v1/events/now-playing/artwork", new
        {
            serverId,
            itemId,
            contentType = "image/svg+xml",
            base64 = Convert.ToBase64String("<svg/>"u8.ToArray()),
        });
        Assert.Equal(HttpStatusCode.BadRequest, badMime.StatusCode);

        // 1x1 PNG pixel
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var artRes = await _client.PostAsJsonAsync("/api/v1/events/now-playing/artwork", new
        {
            serverId,
            itemId,
            contentType = "image/png",
            base64 = Convert.ToBase64String(pngBytes),
        });
        artRes.EnsureSuccessStatusCode();

        // Once cached, wantsArtwork must drop to false.
        var npRes2 = await _client.PostAsJsonAsync("/api/v1/events/now-playing", new
        {
            serverId,
            sessionId = "sess-1",
            clientName = "Finamp",
            itemId,
            artist = "Test Artist",
            title = "Test Track",
            isPlaying = true,
            isPaused = false,
        });
        npRes2.EnsureSuccessStatusCode();
        using var npJson2 = JsonDocument.Parse(await npRes2.Content.ReadAsStringAsync());
        Assert.False(npJson2.RootElement.GetProperty("wantsArtwork").GetBoolean());

        var state = await _client.GetFromJsonAsync<JsonElement>("/api/v1/now-playing");
        var artUrl = state.GetProperty("nowPlaying").GetProperty("artworkUrl").GetString();
        Assert.NotNull(artUrl);
        Assert.True(state.GetProperty("clientRadioPause").GetProperty("active").GetBoolean());
        Assert.Contains("Continuous", state.GetProperty("clientRadioPause").GetProperty("label").GetString(), StringComparison.OrdinalIgnoreCase);

        var imgRes = await _client.GetAsync(artUrl);
        Assert.Equal(HttpStatusCode.OK, imgRes.StatusCode);
        Assert.Equal("image/png", imgRes.Content.Headers.ContentType?.MediaType);
        Assert.Equal(pngBytes, await imgRes.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task DiagnosticsExport_RedactsTokensAndUrlCredentials()
    {
        var redacted = MelodyBrain.Api.Controllers.DiagnosticsController.RedactUrlCredentials(
            "http://admin:supersecretpw@downloader.local:8080/hook?api_key=leak123&mode=test");
        Assert.DoesNotContain("supersecretpw", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("leak123", redacted, StringComparison.Ordinal);
        Assert.Contains("redacted", redacted, StringComparison.Ordinal);

        var saved = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "webhook",
            DownloaderUrl = "http://downloader.local:8080/hook",
            ListenBrainzUsername = "diaguser",
            ListenBrainzToken = "lb-very-secret-token-value",
            ListenBrainzAutoSyncEnabled = true,
            ListenBrainzSyncIntervalHours = 24,
        });
        saved.EnsureSuccessStatusCode();

        var diagRes = await _client.GetAsync("/api/v1/diagnostics/export");
        Assert.Equal(HttpStatusCode.OK, diagRes.StatusCode);
        var raw = await diagRes.Content.ReadAsStringAsync();

        Assert.DoesNotContain("lb-very-secret-token-value", raw, StringComparison.Ordinal);
        Assert.Contains("[redacted]", raw, StringComparison.Ordinal);
        Assert.Contains("diaguser", raw, StringComparison.Ordinal);
        Assert.Equal("attachment", diagRes.Content.Headers.ContentDisposition?.DispositionType);
    }

    [Fact]
    public async Task ActivityTracks_PersistMoreThanTenRecommendations()
    {
        var recRes = await _client.PostAsJsonAsync("/api/v1/recommend/similar", new
        {
            seedTrackId = 94,
            limit = 25,
            libraryOnly = false,
            includeMissing = true,
            familiarityMix = 0,
            requestSource = "finamp_radio_similar",
            clientName = "Finamp",
        });
        recRes.EnsureSuccessStatusCode();
        using var recJson = JsonDocument.Parse(await recRes.Content.ReadAsStringAsync());
        var returnedCount = recJson.RootElement.GetProperty("items").GetArrayLength();
        Assert.True(returnedCount > 10, $"Expected >10 recommendations, got {returnedCount}");

        var actRes = await _client.GetFromJsonAsync<JsonElement>("/api/v1/activity?limit=20");
        var entry = actRes.EnumerateArray()
            .FirstOrDefault(e => e.GetProperty("source").GetString() == "finamp_radio_similar");
        Assert.Equal(JsonValueKind.Object, entry.ValueKind);
        var storedTracks = entry.GetProperty("tracks").GetArrayLength();
        Assert.Equal(Math.Min(50, returnedCount), storedTracks);
    }
}
