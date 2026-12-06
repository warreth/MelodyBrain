using System.Net;
using System.Net.Http.Json;
using System.Text;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Listening;

namespace MelodyBrain.Api.Tests;

public sealed class ListeningApiTests : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client;

    public ListeningApiTests(ApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task FeedbackRoundTripAndTasteSummaryWork()
    {
        var added = await _client.PostAsJsonAsync("/api/feedback", new FeedbackRequest
        {
            TrackId = 94,
            Action = FeedbackActions.LessLike,
        });
        added.EnsureSuccessStatusCode();
        var feedback = await added.Content.ReadFromJsonAsync<FeedbackResponse>();
        Assert.NotNull(feedback);
        Assert.Equal("One More Time", feedback!.Title);

        var list = await _client.GetFromJsonAsync<List<TrackFeedbackRecord>>("/api/feedback");
        Assert.Contains(list!, item => item.Id == feedback.Id);

        var taste = await _client.GetAsync("/api/taste");
        taste.EnsureSuccessStatusCode();
        var summary = await taste.Content.ReadFromJsonAsync<TasteSummary>();
        Assert.NotNull(summary);
        Assert.Contains(summary!.LessLike, item => item.Id == feedback.Id);

        var removed = await _client.DeleteAsync($"/api/feedback/{feedback.Id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
    }

    [Fact]
    public async Task HistoryImportStatusAndCancelEndpointsWork()
    {
        var status = await _client.GetFromJsonAsync<HistoryImportStatus>("/api/v1/history/import/status");
        Assert.NotNull(status);

        var bad = await _client.PostAsJsonAsync("/api/v1/history/import/listenbrainz", new ListenBrainzImportRequest
        {
            Username = "bad user!",
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var cancelled = await _client.PostAsync("/api/v1/history/import/cancel", null);
        cancelled.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task CsvHistoryUploadAddsAPlayAndDeduplicates()
    {
        var csv = "artist,title,played_at\nDaft Punk,One More Time,2025-01-02T03:04:05Z\n";
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "plays.csv");
        var response = await _client.PostAsync("/api/history/import/upload", form);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<HistoryImportResult>();
        Assert.NotNull(result);
        Assert.True(result!.Ok);
        Assert.Equal(1, result.Imported);

        using var secondForm = new MultipartFormDataContent();
        secondForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "plays.csv");
        var second = await _client.PostAsync("/api/history/import/upload", secondForm);
        second.EnsureSuccessStatusCode();
        var secondResult = await second.Content.ReadFromJsonAsync<HistoryImportResult>();
        Assert.NotNull(secondResult);
        Assert.Equal(0, secondResult!.Imported);
    }

    [Fact]
    public async Task PersonalizationSettingsRoundTrip()
    {
        var saved = await _client.PutAsJsonAsync("/api/settings", new AppSettings
        {
            DownloaderProvider = "none",
            PersonalizationEnabled = false,
            TrackingEnabled = true,
            EarlySkipSeconds = 4,
            TimeOfDayAwareness = false,
            RerankerPreset = "discovery",
            FamiliarityMix = 72,
            AutoPrefetchMissing = true,
            AutoPrefetchDailyLimit = 12,
            SmartShuffleInsertEvery = 4,
            SmartShuffleFamiliarityMix = 55,
        });
        saved.EnsureSuccessStatusCode();
        var settings = await _client.GetFromJsonAsync<SettingsResponse>("/api/settings");
        Assert.NotNull(settings);
        Assert.False(settings!.PersonalizationEnabled);
        Assert.True(settings.TrackingEnabled);
        Assert.Equal(4, settings.EarlySkipSeconds);
        Assert.False(settings.TimeOfDayAwareness);
        Assert.Equal("discovery", settings.RerankerPreset);
        Assert.Equal(72, settings.FamiliarityMix);
        Assert.True(settings.AutoPrefetchMissing);
        Assert.Equal(12, settings.AutoPrefetchDailyLimit);
        Assert.Equal(4, settings.SmartShuffleInsertEvery);
        Assert.Equal(55, settings.SmartShuffleFamiliarityMix);
    }

    [Fact]
    public async Task SmartShuffleRequiresAPlaylist()
    {
        var response = await _client.PostAsJsonAsync("/api/playlists/smart-shuffle", new
        {
            playlistId = "",
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
