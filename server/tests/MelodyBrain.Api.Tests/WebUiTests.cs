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
        Assert.Contains("<h2 id=\"settings-title\">Settings</h2>", html);
        Assert.Contains("<h3 id=\"automation-title\">Automation</h3>", html);
        Assert.Contains("MelodyBridge integration", html);
        Assert.Contains("Downloads cleanup", html);
        Assert.Contains("download-target-playlist", html);
        Assert.Contains("downloader-public-url", html);
        Assert.Contains("Taste &amp; activity", html);
        Assert.Contains("Song radio", html);
        Assert.Contains("Search artist or title, then press /", html);
        Assert.Contains("data-radio-link", html);
        Assert.Contains("Smart Shuffle", html);
        Assert.Contains("Live Jellyfin autoplay", html);
        Assert.Contains("Personalization &amp; tracking", html);
        Assert.Contains("css/melody-tokens.css", html);
        Assert.Contains("accept=\".zip,.json,.csv", html);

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
            MusicServerProvider = "none",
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
    public async Task SettingsResponseMasksSecretsAndPreservesThemWhenBlank()
    {
        var saved = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            MusicServerProvider = "jellyfin",
            MusicServerUrl = "http://jellyfin.local",
            MusicServerApiKey = "api-secret",
            MusicServerPassword = "password-secret",
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://melodybridge.local",
            DownloaderApiKey = "bridge-secret",
        });
        saved.EnsureSuccessStatusCode();

        var raw = await _client.GetStringAsync("/api/settings");
        Assert.DoesNotContain("api-secret", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("password-secret", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("bridge-secret", raw, StringComparison.Ordinal);
        using (var document = JsonDocument.Parse(raw))
        {
            Assert.True(document.RootElement.GetProperty("musicServerApiKeyConfigured").GetBoolean());
            Assert.True(document.RootElement.GetProperty("musicServerPasswordConfigured").GetBoolean());
            Assert.True(document.RootElement.GetProperty("downloaderApiKeyConfigured").GetBoolean());
        }

        var updated = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            MusicServerProvider = "jellyfin",
            MusicServerUrl = "http://jellyfin.local",
            MusicServerApiKey = "",
            MusicServerPassword = "",
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://melodybridge.local",
            DownloaderApiKey = "",
        });
        updated.EnsureSuccessStatusCode();

        var stored = _factory.Services.GetRequiredService<AppConfigStore>().GetSettings();
        Assert.Equal("api-secret", stored.MusicServerApiKey);
        Assert.Equal("password-secret", stored.MusicServerPassword);
        Assert.Equal("bridge-secret", stored.DownloaderApiKey);

        var changedServer = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            MusicServerProvider = "jellyfin",
            MusicServerUrl = "http://other-jellyfin.local",
            MusicServerApiKey = "",
            MusicServerPassword = "",
            DownloaderProvider = "melodybridge",
            DownloaderUrl = "http://melodybridge.local",
            DownloaderApiKey = "",
        });
        changedServer.EnsureSuccessStatusCode();
        stored = _factory.Services.GetRequiredService<AppConfigStore>().GetSettings();
        Assert.Null(stored.MusicServerApiKey);
        Assert.Null(stored.MusicServerPassword);
        Assert.Equal("bridge-secret", stored.DownloaderApiKey);

        var cleared = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            MusicServerProvider = "none",
            DownloaderProvider = "none",
        });
        cleared.EnsureSuccessStatusCode();
        stored = _factory.Services.GetRequiredService<AppConfigStore>().GetSettings();
        Assert.Null(stored.MusicServerApiKey);
        Assert.Null(stored.MusicServerPassword);
        Assert.Null(stored.DownloaderApiKey);
    }

    [Theory]
    [InlineData("ftp://example.com")]
    [InlineData("http://user:password@example.com")]
    [InlineData("not-a-url")]
    public async Task SettingsRejectsInvalidServiceUrls(string url)
    {
        var response = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            MusicServerProvider = "jellyfin",
            MusicServerUrl = url,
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
            MusicServerProvider = "none",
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
        Assert.Contains("music server", state.Error, StringComparison.OrdinalIgnoreCase);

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
}
