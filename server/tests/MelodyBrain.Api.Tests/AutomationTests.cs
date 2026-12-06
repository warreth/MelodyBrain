using MelodyBrain.Api.Automation;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

public sealed class AutomationScheduleTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void DailyNextRunUsesTheNextDayWhenTimeHasPassed()
    {
        var config = new AutomationConfig { DailyMixesEnabled = true, DailyMixesTime = "05:00" };
        var state = new AutomationRunState
        {
            FinishedAt = new DateTimeOffset(2026, 1, 1, 6, 0, 0, TimeSpan.Zero),
        };

        var next = AutomationSchedule.NextRun(
            config,
            AutomationTaskNames.DailyMixes,
            state,
            new DateTimeOffset(2026, 1, 1, 6, 0, 0, TimeSpan.Zero),
            Utc);

        Assert.Equal(new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void WeeklyNextRunFindsTheNextMonday()
    {
        var config = new AutomationConfig
        {
            DiscoverWeeklyEnabled = true,
            DiscoverWeeklyDay = "Monday",
            DiscoverWeeklyTime = "06:00",
        };
        var state = new AutomationRunState
        {
            FinishedAt = new DateTimeOffset(2026, 1, 7, 7, 0, 0, TimeSpan.Zero),
        };

        var next = AutomationSchedule.NextRun(
            config,
            AutomationTaskNames.DiscoverWeekly,
            state,
            new DateTimeOffset(2026, 1, 7, 7, 0, 0, TimeSpan.Zero),
            Utc);

        Assert.Equal(new DateTimeOffset(2026, 1, 12, 6, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void NextRunUsesTheConfiguredTimeZone()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels");
        var config = new AutomationConfig
        {
            DailyMixesEnabled = true,
            DailyMixesTime = "05:00",
        };
        var state = new AutomationRunState
        {
            FinishedAt = new DateTimeOffset(2026, 1, 1, 6, 0, 0, TimeSpan.Zero),
        };

        var next = AutomationSchedule.NextRun(
            config,
            AutomationTaskNames.DailyMixes,
            state,
            new DateTimeOffset(2026, 1, 1, 6, 0, 0, TimeSpan.Zero),
            zone);

        Assert.Equal(new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void NeverRunTaskDoesNotFireImmediately()
    {
        var config = new AutomationConfig
        {
            DiscoverWeeklyEnabled = true,
            DiscoverWeeklyDay = "Monday",
            DiscoverWeeklyTime = "06:00",
        };
        var now = new DateTimeOffset(2026, 1, 5, 7, 0, 0, TimeSpan.Zero);
        var state = new AutomationRunState();

        Assert.False(AutomationSchedule.IsDue(
            config, AutomationTaskNames.DiscoverWeekly, state, now, Utc));
        Assert.Equal(
            new DateTimeOffset(2026, 1, 12, 6, 0, 0, TimeSpan.Zero),
            AutomationSchedule.NextRun(
                config, AutomationTaskNames.DiscoverWeekly, state, now, Utc));
    }

    [Fact]
    public void OldRunIsDue()
    {
        var config = new AutomationConfig { DailyMixesEnabled = true, DailyMixesTime = "05:00" };
        var state = new AutomationRunState
        {
            FinishedAt = new DateTimeOffset(2026, 1, 1, 6, 0, 0, TimeSpan.Zero),
        };

        Assert.True(AutomationSchedule.IsDue(
            config,
            AutomationTaskNames.DailyMixes,
            state,
            new DateTimeOffset(2026, 1, 2, 6, 0, 0, TimeSpan.Zero),
            Utc));
    }

    [Fact]
    public void DisabledTaskHasNoNextRun()
    {
        var config = new AutomationConfig { DailyMixesEnabled = false };
        var state = new AutomationRunState();

        Assert.Null(AutomationSchedule.NextRun(
            config,
            AutomationTaskNames.DailyMixes,
            state,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Utc));
    }
}

public sealed class AutomationServiceTests
{
    [Fact]
    public async Task DailyMixesGeneratesTracksWithoutOutboundServerCalls()
    {
        using var harness = new AutomationHarness(
            libraryTrackIds: [94],
            recentTrackIds: [64, 3, 0, 42, 29, 14, 13]);

        var first = await harness.Service.RunNowAsync(AutomationTaskNames.DailyMixes);
        Assert.Equal("ok", first.Status);
        Assert.True(first.TrackCount > 0);
        Assert.Equal(0, first.DownloadsQueued);
    }

    [Fact]
    public async Task DiscoverWeeklyGeneratesTracksFromLocalHistory()
    {
        using var harness = new AutomationHarness(
            libraryTrackIds: [94],
            recentTrackIds: [64, 3, 0, 42, 29, 14, 13]);

        var first = await harness.Service.RunNowAsync(AutomationTaskNames.DiscoverWeekly);
        Assert.Equal("ok", first.Status);
        Assert.True(first.TrackCount > 0);
    }

    [Fact]
    public void InterruptedRunIsMarkedFailed()
    {
        using var harness = new AutomationHarness(
            libraryTrackIds: [94],
            recentTrackIds: [64, 3, 0, 42, 29, 14, 13]);
        harness.Config.SaveAutomationRun(AutomationTaskNames.DiscoverWeekly, new AutomationRunState
        {
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
            Status = "running",
        });

        harness.Service.RecoverInterruptedRuns();

        var state = harness.Config.GetAutomationRun(AutomationTaskNames.DiscoverWeekly);
        Assert.Equal("failed", state.Status);
        Assert.Contains("interrupted", state.Error, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(state.FinishedAt);
    }

    [Fact]
    public async Task DownloadLimitIsSharedAcrossAllDailyMixes()
    {
        using var harness = new AutomationHarness(
            libraryTrackIds: [94],
            recentTrackIds: [64, 3, 0, 42, 29, 14, 13]);
        var config = harness.Config.GetAutomationConfig();
        config.AutoDownloadMissing = true;
        config.MaxDownloadsPerRun = 2;
        harness.Config.SaveAutomationConfig(config);

        var state = await harness.Service.RunNowAsync(AutomationTaskNames.DailyMixes);

        Assert.Equal("ok", state.Status);
        Assert.Equal(2, state.DownloadsQueued);
        Assert.Equal(2, harness.Config.ListDownloadJobs(50).Count);
    }

    private sealed class AutomationHarness : IDisposable
    {
        private readonly string _root;
        private readonly HttpClient _httpClient;
        private readonly BrainStore _store;

        public AutomationHarness(
            IReadOnlyList<long> libraryTrackIds,
            IReadOnlyList<long> recentTrackIds)
        {
            _root = Path.Combine(Path.GetTempPath(), $"melodybrain-automation-{Guid.NewGuid():N}");
            Config = new AppConfigStore(Path.Combine(_root, "app_config.sqlite"));
            Config.SaveSettings(new AppSettings
            {
                DownloaderProvider = "melodybridge",
                DownloaderUrl = "http://melodybridge.local",
            });

            _store = new BrainStore(TestPaths.DevBundle);
            var resolver = new TrackResolver();
            var recommendations = new RecommendationService(_store, resolver);
            _httpClient = new HttpClient(new MockHandler(_ => MockHandler.Empty()));
            var downloaders = new DownloaderFactory(new StubHttpClientFactory(_httpClient));
            Queue = new DownloadQueue(Config, downloaders, NullLogger<DownloadQueue>.Instance);

            using (var lease = _store.Acquire())
            {
                var matches = libraryTrackIds.Select(trackId =>
                {
                    var track = lease.Snapshot.GetTrack(trackId)!;
                    return new LibraryMatch(
                        "hub", $"srv-{trackId}", trackId, track.RecordingMbid, track.Isrc,
                        track.ArtistName, track.Title, null, null, DateTimeOffset.UtcNow);
                }).ToList();
                Config.ReplaceLibrary("hub", matches);

                foreach (var trackId in recentTrackIds)
                {
                    var track = lease.Snapshot.GetTrack(trackId)!;
                    Config.AddListeningEvent(new ListeningEventRecord
                    {
                        TrackId = trackId,
                        TrackMbid = track.RecordingMbid,
                        Artist = track.ArtistName,
                        Title = track.Title,
                        StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
                        EventType = ListeningEventTypes.Completed,
                        HourOfDay = 12,
                        DayOfWeek = 1,
                        Source = "plugin",
                    });
                }
            }

            Service = new AutomationService(
                Config, _store, recommendations, Queue, NullLogger<AutomationService>.Instance);
        }

        public AppConfigStore Config { get; }
        public DownloadQueue Queue { get; }
        public AutomationService Service { get; }

        public void Dispose()
        {
            Queue.Dispose();
            _httpClient.Dispose();
            _store.Dispose();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // A pooled SQLite handle may outlive the test briefly.
            }
        }
    }
}
