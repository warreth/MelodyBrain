using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

public sealed class SessionWatcherTests : IDisposable
{
    private readonly string _root;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly TestLiveMusicServer _server;
    private readonly ListeningHistoryService _history;
    private readonly SessionWatcherService _watcher;
    private readonly DownloadQueue _downloads;

    public SessionWatcherTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"melodybrain-watch-{Guid.NewGuid():N}");
        _config = new AppConfigStore(Path.Combine(_root, "app_config.sqlite"));
        _store = new BrainStore(TestPaths.DevBundle);
        _server = new TestLiveMusicServer();
        _history = new ListeningHistoryService(
            _config, _store, new TrackResolver(), NullLogger<ListeningHistoryService>.Instance);
        var http = new HttpClient(new MockHandler(_ => MockHandler.Empty()));
        _downloads = new DownloadQueue(
            _config,
            new DownloaderFactory(new StubHttpClientFactory(http)),
            NullLogger<DownloadQueue>.Instance);
        var recommendations = new RecommendationService(_store, new TrackResolver());
        var queue = new SmartQueueService(
            _config,
            new TestMusicServerFactory(_server),
            _store,
            new TrackResolver(),
            recommendations,
            _history,
            _downloads,
            NullLogger<SmartQueueService>.Instance);
        _watcher = new SessionWatcherService(
            _config,
            new TestMusicServerFactory(_server),
            _store,
            new TrackResolver(),
            _history,
            queue,
            NullLogger<SessionWatcherService>.Instance);
        var settings = _config.GetSettings();
        settings.MusicServerProvider = "jellyfin";
        settings.MusicServerUrl = "http://jellyfin.local";
        settings.TrackingEnabled = true;
        _config.SaveSettings(settings);
        MapTracks([94, 64, 3, 0]);
    }

    public void Dispose()
    {
        _downloads.Dispose();
        _store.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task TrackChangeAfterTenSecondsIsAnEarlySkip()
    {
        await Poll(94, 20);
        await Poll(64, 0);
        var events = _config.ListListeningEvents(10);
        Assert.Contains(events, item =>
            item.TrackId == 94 && item.EventType == ListeningEventTypes.EarlySkip);
    }

    [Fact]
    public async Task TrackChangeAtHalfwayIsAMidSkip()
    {
        await Poll(94, 150);
        await Poll(64, 0);
        Assert.Contains(
            _config.ListListeningEvents(10),
            item => item.TrackId == 94 && item.EventType == ListeningEventTypes.MidSkip);
    }

    [Fact]
    public async Task TrackChangeNearTheEndIsCompleted()
    {
        await Poll(94, 290);
        await Poll(64, 0);
        Assert.Contains(
            _config.ListListeningEvents(10),
            item => item.TrackId == 94 && item.EventType == ListeningEventTypes.Completed);
    }

    [Fact]
    public async Task ReturningToTheSameTrackMarksAReplay()
    {
        await Poll(94, 20);
        await Poll(64, 0);
        await Poll(94, 20);
        await Poll(64, 0);
        Assert.Contains(
            _config.ListListeningEvents(20),
            item => item.TrackId == 94
                    && item.EventType == ListeningEventTypes.Replayed);
    }

    [Fact]
    public async Task SessionStoppedAfterFifteenSecondsIsAnEarlySkip()
    {
        await Poll(94, 15);
        _server.Sessions.Clear();

        await _watcher.PollOnceAsync();

        Assert.Contains(
            _config.ListListeningEvents(10),
            item => item.TrackId == 94
                    && item.EventType == ListeningEventTypes.EarlySkip);
    }

    [Fact]
    public async Task MicroTapIsRemovedInsteadOfStored()
    {
        await Poll(94, 1);
        await Poll(64, 0);
        Assert.DoesNotContain(
            _config.ListListeningEvents(10),
            item => item.TrackId == 94);
    }

    [Fact]
    public async Task FinishOpenEventsKeepsAPartialPlay()
    {
        await Poll(94, 20);

        _watcher.FinishOpenEvents();

        var saved = Assert.Single(
            _config.ListListeningEvents(10),
            item => item.TrackId == 94);
        Assert.Equal(ListeningEventTypes.SyncedPlay, saved.EventType);
        Assert.NotNull(saved.EndedAt);
    }

    [Fact]
    public async Task PlayCountSyncSkipsTracksThatHaveALiveEvent()
    {
        await Poll(94, 20);
        var live = Assert.Single(
            _config.ListListeningEvents(10),
            item => item.TrackId == 94);
        using (var lease = _store.Acquire())
        {
            var track = lease.Snapshot.GetTrack(94)!;
            _server.Recent.Add(new RecentPlay(
                new MusicTrack(
                    "srv-94", track.Title, track.ArtistName, string.Empty,
                    track.Isrc, track.RecordingMbid, null, 300000, track.ArtistName),
                live.StartedAt.AddMinutes(1),
                2));
        }
        var added = await _history.SyncRecentPlaysAsync(_server);
        Assert.Equal(0, added);
        Assert.Single(_config.ListListeningEvents(10), item => item.TrackId == 94);
    }

    [Fact]
    public async Task EmptyLibraryResponseKeepsTheExistingMap()
    {
        var library = new LibrarySyncService(
            _config,
            new TestMusicServerFactory(_server),
            _store,
            new TrackResolver(),
            _downloads,
            NullLogger<LibrarySyncService>.Instance,
            _history);
        var before = _config.GetLibraryStatus("jellyfin");

        var result = await library.SyncAsync();

        Assert.Equal(before.Total, result.Total);
        Assert.Equal(before.Total, _config.GetLibraryStatus("jellyfin").Total);
    }

    [Fact]
    public async Task JellyfinFavoritesBecomeLikedFeedbackOnce()
    {
        _server.Favorites.Add(Track(94));
        Assert.Equal(1, await _history.SyncFavoritesAsync(_server));
        Assert.Equal(0, await _history.SyncFavoritesAsync(_server));
        var feedback = Assert.Single(
            _config.ListFeedback(10),
            item => item.TrackId == 94 && item.Action == FeedbackActions.Liked);
        Assert.Equal(FeedbackSources.Favorite, feedback.Source);
    }

    [Fact]
    public async Task UnresolvedFavoritesDoNotClearExistingFavoriteFeedback()
    {
        _server.Favorites.Add(Track(94));
        Assert.Equal(1, await _history.SyncFavoritesAsync(_server));

        _server.Favorites.Clear();
        _server.Favorites.Add(new MusicTrack(
            "missing",
            "No Such Track",
            "Unknown Artist",
            string.Empty,
            null,
            null,
            null,
            100000));

        Assert.Equal(0, await _history.SyncFavoritesAsync(_server));
        Assert.Single(
            _config.ListFeedback(1000),
            item => item.TrackId == 94 && item.Action == FeedbackActions.Liked);
    }

    [Fact]
    public async Task FavoriteFeedbackIsReconciledBeyondTheOldWindow()
    {
        _server.Favorites.Add(Track(94));
        Assert.Equal(1, await _history.SyncFavoritesAsync(_server));
        for (var index = 0; index < 501; index++)
        {
            _config.AddFeedback(new TrackFeedbackRecord
            {
                Action = FeedbackActions.LessLike,
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(index),
            });
        }

        Assert.Equal(0, await _history.SyncFavoritesAsync(_server));
        var rows = _config.ListFeedback(1000)
            .Where(item => item.TrackId == 94 && item.Action == FeedbackActions.Liked)
            .ToList();
        Assert.Single(rows);
        Assert.Equal(FeedbackSources.Favorite, rows[0].Source);

        _server.Favorites.Clear();
        Assert.Equal(0, await _history.SyncFavoritesAsync(_server));
        Assert.DoesNotContain(
            _config.ListFeedback(1000),
            item => item.TrackId == 94 && item.Action == FeedbackActions.Liked);
    }

    private MusicTrack Track(long trackId)
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(trackId)!;
        return new MusicTrack(
            $"srv-{trackId}", track.Title, track.ArtistName, string.Empty,
            track.Isrc, track.RecordingMbid, null, 300000, track.ArtistName);
    }

    private async Task Poll(long trackId, double position)
    {
        _server.Sessions.Clear();
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(trackId)!;
        _server.Sessions.Add(new LiveSessionSnapshot
        {
            SessionId = "living-room",
            DeviceName = "Living Room",
            SupportsMediaControl = false,
            NowPlaying = new MusicTrack(
                $"srv-{trackId}", track.Title, track.ArtistName, string.Empty,
                track.Isrc, track.RecordingMbid, null, 300000, track.ArtistName),
            PositionSeconds = position,
            DurationSeconds = 300,
        });
        await _watcher.PollOnceAsync();
    }

    private void MapTracks(IReadOnlyList<long> ids)
    {
        using var lease = _store.Acquire();
        var matches = ids.Select(id =>
        {
            var track = lease.Snapshot.GetTrack(id)!;
            return new LibraryMatch(
                "jellyfin", $"srv-{id}", id, track.RecordingMbid, track.Isrc,
                track.ArtistName, track.Title, null, null, DateTimeOffset.UtcNow);
        }).ToList();
        _config.ReplaceLibrary("jellyfin", matches);
    }
}
