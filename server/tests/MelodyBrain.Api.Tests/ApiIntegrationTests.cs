using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBrain.Api.Tests;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public string ModelsRoot { get; } = Path.Combine(Path.GetTempPath(), $"melodybrain-models-{Guid.NewGuid():N}");
    public string ConfigPath { get; } = Path.Combine(Path.GetTempPath(), $"melodybrain-config-{Guid.NewGuid():N}", "app_config.sqlite");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(Path.Combine(TestPaths.RepoRoot, "server", "src", "MelodyBrain.Api"));
        builder.UseSetting("Model:Path", TestPaths.DevBundle);
        builder.UseSetting("Updater:ManifestUrl", TestPaths.DevManifest);
        builder.UseSetting("Updater:ModelsRoot", ModelsRoot);
        builder.UseSetting("Updater:Tier", "lite");
        builder.UseSetting("Config:Path", ConfigPath);
        builder.UseEnvironment("Testing");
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
                // Test cleanup must not mask the actual assertion result.
            }
        }
    }
}

public sealed class ApiIntegrationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public ApiIntegrationTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task FuzzyResolver_HandlesRemasterAndFeaturingSuffixes()
    {
        var uri = "/api/tracks/resolve?artist=Daft%20Punk&title=" +
                  Uri.EscapeDataString("One More Time (Remastered 2014) (feat. Somebody)");
        for (var i = 0; i < 5; i++)
        {
            using var warmup = await _client.GetAsync(uri);
        }

        var stopwatch = Stopwatch.StartNew();
        var response = await _client.GetAsync(uri);
        stopwatch.Stop();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.True(root.GetProperty("found").GetBoolean());
        Assert.Equal("norm_key", root.GetProperty("method").GetString());
        Assert.Equal("One More Time", root.GetProperty("track").GetProperty("title").GetString());
        Assert.Equal("Daft Punk", root.GetProperty("track").GetProperty("artistName").GetString());
        Assert.True(stopwatch.ElapsedMilliseconds < 20,
            $"Warm fuzzy resolve took {stopwatch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task Resolver_HandlesOneCharacterTitleTypo()
    {
        var response = await _client.GetAsync(
            "/api/tracks/resolve?artist=Daft%20Punk&title=One%20More%20Tim");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.True(root.GetProperty("found").GetBoolean());
        Assert.Contains(
            root.GetProperty("method").GetString(),
            new[] { "fts_prefix", "fuzzy" });
        Assert.Equal("One More Time", root.GetProperty("track").GetProperty("title").GetString());
        Assert.Equal("Daft Punk", root.GetProperty("track").GetProperty("artistName").GetString());
    }

    [Fact]
    public async Task Radio_RespectsArtistDiversityAndGenre()
    {
        var response = await _client.PostAsJsonAsync("/api/recommend/radio", new RadioRequest
        {
            Seeds = [new SeedInput { Artist = "Daft Punk", Title = "One More Time" }],
            Limit = 25,
            GenreFilter = "electronic",
            Adventure = 0.3,
            RecentTrackIds = [178],
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<RecommendationResponse>();
        Assert.NotNull(result);
        Assert.Equal("radio", result.Mode);
        Assert.True(result.Items.Count >= 10);
        Assert.All(result.Items, item => Assert.Contains("electronic", item.Tags ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Items, item => item.TrackId == 94);
        Assert.DoesNotContain(result.Items, item => item.TrackId == 178);

        var perArtist = result.Items.GroupBy(item => item.ArtistId).ToDictionary(group => group.Key, group => group.Count());
        Assert.All(perArtist.Values, count => Assert.True(count <= 2));
        for (var i = 1; i < result.Items.Count; i++)
        {
            Assert.NotEqual(result.Items[i - 1].ArtistId, result.Items[i].ArtistId);
        }
    }



    [Fact]
    public async Task Resolver_FallsBackToArtistVector_WhenTrackIsUnknown()
    {
        var response = await _client.GetAsync(
            "/api/tracks/resolve?artist=Daft%20Punk&title=Aerodynamic");
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("artist_fallback", document.RootElement.GetProperty("method").GetString());
        Assert.Equal("Daft Punk", document.RootElement.GetProperty("artist").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("track").ValueKind);
    }

    [Fact]
    public async Task Radio_FillsShortDiversityResultWithRelaxedArtistLimit()
    {
        var response = await _client.PostAsJsonAsync("/api/recommend/radio", new RadioRequest
        {
            Seeds = [new SeedInput { TrackId = 253 }],
            Limit = 30,
            GenreFilter = "trip hop",
            Adventure = 0.5,
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<RecommendationResponse>();

        Assert.NotNull(result);
        Assert.Equal(30, result.Items.Count);
        Assert.Equal(
            result.Items.Count,
            result.Items.Select(item => item.TrackId).Distinct().Count());
    }

    [Fact]
    public async Task AdventureSlider_ShiftsTowardNiche()
    {
        var mainstream = await _client.PostAsJsonAsync("/api/recommend/radio", new RadioRequest
        {
            Seeds = [new SeedInput { Artist = "Daft Punk", Title = "One More Time" }],
            Limit = 20,
            Adventure = 0,
        });
        mainstream.EnsureSuccessStatusCode();
        var niche = await _client.PostAsJsonAsync("/api/recommend/radio", new RadioRequest
        {
            Seeds = [new SeedInput { Artist = "Daft Punk", Title = "One More Time" }],
            Limit = 20,
            Adventure = 1,
        });
        niche.EnsureSuccessStatusCode();
        var mainstreamResult = await mainstream.Content.ReadFromJsonAsync<RecommendationResponse>();
        var nicheResult = await niche.Content.ReadFromJsonAsync<RecommendationResponse>();
        Assert.NotNull(mainstreamResult);
        Assert.NotNull(nicheResult);
        var mainstreamAverage = mainstreamResult.Items.Average(item => item.Popularity);
        var nicheAverage = nicheResult.Items.Average(item => item.Popularity);
        // The dev model has a narrow popularity band, so allow small sampling noise.
        Assert.True(mainstreamAverage >= nicheAverage - 0.01,
            $"mainstream={mainstreamAverage:F4}, niche={nicheAverage:F4}");
    }

    [Fact]
    public async Task PlaylistExtend_UsesUpToThreeClusters()
    {
        var response = await _client.PostAsJsonAsync("/api/recommend/playlist-extend", new PlaylistExtendRequest
        {
            Seeds = [new SeedInput { TrackId = 94 }, new SeedInput { TrackId = 64 }, new SeedInput { TrackId = 3 }],
            Limit = 12,
            Clusters = 3,
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<RecommendationResponse>();
        Assert.NotNull(result);
        Assert.Equal("playlist-extend", result.Mode);
        Assert.Equal(3, result.Clusters);
        Assert.Equal(12, result.Items.Count);
        Assert.Contains(result.Items, item => item.Reason.StartsWith("cluster", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverWeekly_ReturnsUnknownTracksOnly()
    {
        var history = new List<HistoryInput>
        {
            new() { TrackId = 94 },
            new() { TrackId = 64 },
            new() { TrackId = 3 },
            new() { TrackId = 0, PlayedAt = DateTimeOffset.UtcNow.AddDays(-2) },
        };
        var response = await _client.PostAsJsonAsync("/api/recommend/discover-weekly", new DiscoverWeeklyRequest
        {
            History = history,
            Limit = 10,
            LibraryTrackIds = [94, 64, 3, 0],
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<RecommendationResponse>();
        Assert.NotNull(result);
        Assert.Equal("discover-weekly", result.Mode);
        Assert.NotEmpty(result.Items);
        Assert.All(result.Items, item => Assert.False(item.InLibrary));
        Assert.DoesNotContain(result.Items, item => new long[] { 94, 64, 3, 0 }.Contains(item.TrackId));
    }

    [Fact]
    public async Task DailyMixes_ProducesClustersWithKnownAndNewTracks()
    {
        var history = new List<HistoryInput>
        {
            new() { TrackId = 94 }, new() { TrackId = 64 }, new() { TrackId = 3 },
            new() { TrackId = 0 }, new() { TrackId = 42 }, new() { TrackId = 29 },
            new() { TrackId = 14 }, new() { TrackId = 13 },
        };
        var response = await _client.PostAsJsonAsync("/api/recommend/daily-mixes", new DailyMixesRequest
        {
            History = history,
            MixCount = 4,
            TracksPerMix = 8,
            LibraryTrackIds = [94, 64, 3, 0, 42, 29],
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<RecommendationResponse>();
        Assert.NotNull(result);
        Assert.Equal("daily-mixes", result.Mode);
        Assert.InRange(result.Mixes.Count, 3, 5);
        Assert.All(result.Mixes, mix =>
        {
            Assert.Equal(8, mix.Items.Count);
            Assert.True(mix.Items.Count(item => item.Reason == "known") >= mix.Items.Count(item => item.Reason == "new"));
            Assert.All(mix.Items.GroupBy(item => item.ArtistId), group => Assert.True(group.Count() <= 2));
            for (var i = 1; i < mix.Items.Count; i++)
            {
                Assert.NotEqual(mix.Items[i - 1].ArtistId, mix.Items[i].ArtistId);
            }
        });
        Assert.Contains(result.Items, item => item.InLibrary);
        Assert.Contains(result.Items, item => !item.InLibrary);
    }

    [Fact]
    public async Task Updater_LocalManifest_HotSwapsWithoutBreakingOldLease()
    {
        var manifestPath = Path.Combine(Path.GetTempPath(), $"melodybrain-manifest-{Guid.NewGuid():N}.json");
        try
        {
            var manifest = JsonSerializer.Deserialize<ManifestDocument>(File.ReadAllText(TestPaths.DevManifest))!;
            manifest.Models["lite"].Url = TestPaths.DevTar;
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));
            var manifestUrl = new Uri(manifestPath).AbsoluteUri;

            var store = _factory.Services.GetRequiredService<BrainStore>();
            using var oldLease = store.Acquire();
            var oldPath = oldLease.Snapshot.RootPath;

            var check = await _client.GetAsync($"/api/updater/check?manifestUrl={Uri.EscapeDataString(manifestUrl)}");
            check.EnsureSuccessStatusCode();

            var response = await _client.PostAsJsonAsync("/api/updater/apply", new UpdateApplyRequest
            {
                ManifestUrl = manifestUrl,
                Force = true,
            });
            response.EnsureSuccessStatusCode();
            var applied = await response.Content.ReadFromJsonAsync<UpdateApplyResponse>();
            Assert.NotNull(applied);
            Assert.True(applied.Updated);
            Assert.NotNull(applied.Current);
            Assert.NotNull(applied.Sha256);
            Assert.Equal(oldPath, oldLease.Snapshot.RootPath);
            Assert.NotNull(oldLease.Snapshot.GetTrack(94));
            var currentInfo = store.CurrentInfo;
            Assert.StartsWith(_factory.ModelsRoot, currentInfo.Path);
            Assert.NotEqual(oldPath, currentInfo.Path);
            Assert.NotNull(currentInfo.Sha256);

            var after = await _client.GetFromJsonAsync<UpdateCheckResponse>(
                $"/api/updater/check?manifestUrl={Uri.EscapeDataString(manifestUrl)}");
            Assert.NotNull(after);
            Assert.False(after.UpdateAvailable);
        }
        finally
        {
            if (File.Exists(manifestPath))
            {
                File.Delete(manifestPath);
            }
        }
    }

    [Fact]
    public async Task SwaggerAndHealthAreAvailable()
    {
        var health = await _client.GetAsync("/health");
        health.EnsureSuccessStatusCode();
        var healthJson = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        Assert.Equal("ok", healthJson.RootElement.GetProperty("status").GetString());
        Assert.Equal(3701, healthJson.RootElement.GetProperty("model").GetProperty("tracks").GetInt32());
        Assert.False(healthJson.RootElement.GetProperty("model").TryGetProperty("path", out _));

        var swagger = await _client.GetAsync("/swagger/v1/swagger.json");
        swagger.EnsureSuccessStatusCode();
        var swaggerJson = await swagger.Content.ReadAsStringAsync();
        Assert.Contains("/api/recommend/radio", swaggerJson);
        Assert.Contains("/api/tracks/resolve", swaggerJson);
    }
}

public sealed class NoModelApiFactory : WebApplicationFactory<Program>
{
    public string ModelsRoot { get; } = Path.Combine(Path.GetTempPath(), $"melodybrain-empty-models-{Guid.NewGuid():N}");
    public string ConfigPath { get; } = Path.Combine(Path.GetTempPath(), $"melodybrain-empty-config-{Guid.NewGuid():N}", "app_config.sqlite");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(Path.Combine(TestPaths.RepoRoot, "server", "src", "MelodyBrain.Api"));
        builder.UseSetting("Model:Path", Path.Combine(ModelsRoot, "missing"));
        builder.UseSetting("Updater:ManifestUrl", TestPaths.DevManifest);
        builder.UseSetting("Updater:ModelsRoot", ModelsRoot);
        builder.UseSetting("Updater:Tier", "lite");
        builder.UseSetting("Updater:Channel", "stable");
        builder.UseSetting("Config:Path", ConfigPath);
        builder.UseEnvironment("Testing");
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
                // Test cleanup must not mask the actual assertion result.
            }
        }
    }
}

public sealed class ModelBootstrapTests
{
    [Fact]
    public async Task MissingModelStartsAndReportsPlaceholder()
    {
        using var factory = new NoModelApiFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/model");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var model = await response.Content.ReadFromJsonAsync<ModelInfo>();
        Assert.NotNull(model);
        Assert.Equal("not installed", model.Version);
        Assert.Equal(0, model.Tracks);

        var taste = await client.GetAsync("/api/taste");
        Assert.Equal(HttpStatusCode.OK, taste.StatusCode);

        var rec = await client.PostAsJsonAsync("/api/v1/recommend/similar", new { seedTrackId = 1, limit = 5 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rec.StatusCode);
    }

    [Fact]
    public async Task MissingModelCanBeInstalledFromManifest()
    {
        using var factory = new NoModelApiFactory();
        using var client = factory.CreateClient();
        Directory.CreateDirectory(factory.ModelsRoot);
        var manifest = JsonSerializer.Deserialize<ManifestDocument>(
            await File.ReadAllTextAsync(TestPaths.DevManifest));
        Assert.NotNull(manifest);
        var entry = manifest.Models["lite"];
        entry.Url = new Uri(TestPaths.DevTar).AbsoluteUri;
        var manifestPath = Path.Combine(factory.ModelsRoot, "test-manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest));

        var response = await client.PostAsJsonAsync("/api/updater/apply", new UpdateApplyRequest
        {
            ManifestUrl = manifestPath,
            Tier = "lite",
            Channel = "stable",
            Force = true,
        });

        response.EnsureSuccessStatusCode();
        var applied = await response.Content.ReadFromJsonAsync<UpdateApplyResponse>();
        Assert.NotNull(applied);
        Assert.True(applied.Updated);
        var model = await client.GetFromJsonAsync<ModelInfo>("/api/model");
        Assert.NotNull(model);
        Assert.Equal(3701, model.Tracks);

        var resolved = await client.GetAsync(
            "/api/tracks/resolve?artist=Daft%20Punk&title=One%20More%20Time");
        resolved.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await resolved.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.GetProperty("found").GetBoolean());
    }
}
