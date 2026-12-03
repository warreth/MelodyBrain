using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MelodyFlow.Api.Configuration;

namespace MelodyFlow.Api.Tests;

public sealed class WebUiTests : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client;

    public WebUiTests(ApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task StaticAppAndAssetsAreServed()
    {
        var index = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        var html = await index.Content.ReadAsStringAsync();
        Assert.Contains("MelodyFlow", html);
        Assert.Contains("Playlist extender", html);
        Assert.Contains("Settings and model manager", html);

        foreach (var asset in new[] { "/styles.css", "/js/app.js", "/js/api.js" })
        {
            var response = await _client.GetAsync(asset);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True((await response.Content.ReadAsStringAsync()).Length > 100);
        }
    }

    [Fact]
    public async Task SettingsRoundTripAndLibraryEmptyState()
    {
        var initial = await _client.GetFromJsonAsync<AppSettings>("/api/settings");
        Assert.NotNull(initial);

        var saved = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            MusicServerProvider = "none",
            DownloaderProvider = "none",
            ModelTier = "deep",
        });
        saved.EnsureSuccessStatusCode();
        var roundTrip = await _client.GetFromJsonAsync<AppSettings>("/api/settings");
        Assert.NotNull(roundTrip);
        Assert.Equal("deep", roundTrip.ModelTier);

        var status = await _client.GetAsync("/api/library/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);

        var model = await _client.GetFromJsonAsync<MelodyFlow.Api.Models.ModelInfo>("/api/model");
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
    public async Task UpdaterProgressEndpointIsAvailable()
    {
        var response = await _client.GetAsync("/api/updater/progress");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("running").GetBoolean());
    }
}
