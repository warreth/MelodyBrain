using MelodyBrain.Api.Automation;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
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
    public async Task DailyMixesUpdatesExistingPlaylistsAndRemovesStaleTracks()
    {
        using var harness = new AutomationHarness(
            libraryTrackIds: [94],
            recentTrackIds: [64, 3, 0, 42, 29, 14, 13]);

        var first = await harness.Service.RunNowAsync(AutomationTaskNames.DailyMixes);
        Assert.Equal("ok", first.Status);
        Assert.True(first.TrackCount > 0);
        Assert.Equal(0, first.DownloadsQueued);
        Assert.Equal(4, harness.Server.CreateCalls);
        Assert.Equal(4, harness.Server.Playlists.Count);
        Assert.All(harness.Server.PlaylistTrackIds.Values,
            trackIds => Assert.Contains("srv-94", trackIds));
        var playlistIds = harness.Server.Playlists.Values
            .Select(playlist => playlist.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        harness.Server.PlaylistTrackIds["MelodyBrain Daily Mix 1"] = ["stale"];
        var second = await harness.Service.RunNowAsync(AutomationTaskNames.DailyMixes);
        Assert.Equal("ok", second.Status);
        Assert.Equal(4, harness.Server.CreateCalls);
        Assert.True(harness.Server.UpdateCalls >= 4);
        Assert.DoesNotContain("stale", harness.Server.PlaylistTrackIds["MelodyBrain Daily Mix 1"]);
        Assert.Equal(
            playlistIds,
            harness.Server.Playlists.Values
                .Select(playlist => playlist.Id)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public async Task DiscoverWeeklyUpdatesItsExistingPlaylist()
    {
        using var harness = new AutomationHarness(
            libraryTrackIds: [94],
            recentTrackIds: [64, 3, 0, 42, 29, 14, 13]);

        var first = await harness.Service.RunNowAsync(AutomationTaskNames.DiscoverWeekly);
        Assert.Equal("ok", first.Status);
        Assert.True(harness.Server.Playlists.ContainsKey("MelodyBrain Discover Weekly"));
        Assert.Equal(1, harness.Server.CreateCalls);

        var second = await harness.Service.RunNowAsync(AutomationTaskNames.DiscoverWeekly);
        Assert.Equal("ok", second.Status);
        Assert.Equal(1, harness.Server.CreateCalls);
        Assert.True(harness.Server.UpdateCalls >= 1);
        Assert.Single(harness.Server.Playlists);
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
        Assert.Equal(4, harness.Server.CreateCalls);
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
            Server = new FakeMusicServer();

            using (var lease = _store.Acquire())
            {
                foreach (var trackId in libraryTrackIds)
                {
                    Server.Library.Add(ToMusicTrack(lease.Snapshot, trackId));
                }
                foreach (var trackId in recentTrackIds)
                {
                    Server.Recent.Add(new RecentPlay(
                        ToMusicTrack(lease.Snapshot, trackId),
                        DateTimeOffset.UtcNow.AddDays(-1)));
                }
            }

            var factory = new FakeMusicServerFactory(Server);
            var library = new LibrarySyncService(
                Config, factory, _store, resolver, Queue, NullLogger<LibrarySyncService>.Instance);
            Service = new AutomationService(
                Config, library, recommendations, NullLogger<AutomationService>.Instance);
        }

        public AppConfigStore Config { get; }
        public FakeMusicServer Server { get; }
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

        private static MusicTrack ToMusicTrack(BrainSnapshot snapshot, long trackId)
        {
            var track = snapshot.GetTrack(trackId)
                        ?? throw new InvalidOperationException($"Track {trackId} is missing.");
            return new MusicTrack(
                $"srv-{trackId}",
                track.Title,
                track.ArtistName,
                string.Empty,
                track.Isrc,
                track.RecordingMbid,
                null,
                null,
                track.ArtistName);
        }
    }

    private sealed class FakeMusicServerFactory : IMusicServerFactory
    {
        private readonly IMusicServer _server;

        public FakeMusicServerFactory(IMusicServer server)
        {
            _server = server;
        }

        public IMusicServer? Create() => _server;
        public IMusicServer? Create(AppSettings settings) => _server;
    }

    private sealed class FakeMusicServer : IMusicServer
    {
        public string Provider => "jellyfin";
        public List<MusicTrack> Library { get; } = new();
        public List<RecentPlay> Recent { get; } = new();
        public Dictionary<string, MusicPlaylist> Playlists { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> PlaylistTrackIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int CreateCalls { get; private set; }
        public int UpdateCalls { get; private set; }

        public Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionTestResult(true, Provider, "ok"));

        public Task<IReadOnlyList<MusicTrack>> GetLibraryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MusicTrack>>(Library);

        public Task<IReadOnlyList<RecentPlay>> GetRecentPlaysAsync(
            int limit = 50,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecentPlay>>(Recent.Take(limit).ToList());

        public Task<IReadOnlyList<MusicPlaylist>> GetPlaylistsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MusicPlaylist>>(
                Playlists.Values
                    .Select(playlist => playlist with
                    {
                        TrackCount = PlaylistTrackIds[playlist.Name].Count,
                    })
                    .ToList());

        public Task<PlaylistDetail> GetPlaylistAsync(
            string playlistId,
            CancellationToken cancellationToken = default)
        {
            var playlist = Playlists.Values.First(item => item.Id == playlistId);
            var tracks = PlaylistTrackIds[playlist.Name]
                .Select(trackId => new MusicTrack(
                    trackId, "Track", "Artist", string.Empty, null, null, null, null))
                .ToList();
            return Task.FromResult(new PlaylistDetail(playlist, tracks));
        }

        public Task<MusicPlaylist> CreatePlaylistAsync(
            string name,
            IReadOnlyList<string> trackIds,
            CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            var playlist = new MusicPlaylist($"pl-{CreateCalls}", name, trackIds.Count, Provider);
            Playlists[name] = playlist;
            PlaylistTrackIds[name] = trackIds.ToList();
            return Task.FromResult(playlist);
        }

        public Task UpdatePlaylistAsync(
            string playlistId,
            IReadOnlyList<string> trackIds,
            CancellationToken cancellationToken = default)
        {
            UpdateCalls++;
            var playlist = Playlists.Values.First(item => item.Id == playlistId);
            PlaylistTrackIds[playlist.Name] = trackIds.ToList();
            return Task.CompletedTask;
        }

        public Task<bool> TriggerLibraryScanAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
