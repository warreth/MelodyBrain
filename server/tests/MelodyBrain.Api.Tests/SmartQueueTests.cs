using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

public sealed class SmartQueueTests : IDisposable
{
    private readonly string _root;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly TestLiveMusicServer _server;
    private readonly DownloadQueue _downloads;
    private readonly ListeningHistoryService _history;
    private readonly SmartQueueService _queue;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public SmartQueueTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"melodybrain-queue-{Guid.NewGuid():N}");
        _config = new AppConfigStore(Path.Combine(_root, "app_config.sqlite"));
        _store = new BrainStore(TestPaths.DevBundle);
        _server = new TestLiveMusicServer();
        _history = new ListeningHistoryService(
            _config, _store, new TrackResolver(), NullLogger<ListeningHistoryService>.Instance);
        var http = new HttpClient(new MockHandler(_ => MockHandler.Empty()));
        var downloaders = new DownloaderFactory(new StubHttpClientFactory(http));
        _downloads = new DownloadQueue(_config, downloaders, NullLogger<DownloadQueue>.Instance);
        var recommendations = new RecommendationService(_store, new TrackResolver());
        _queue = new SmartQueueService(
            _config,
            new TestMusicServerFactory(_server),
            _store,
            new TrackResolver(),
            recommendations,
            _history,
            _downloads,
            NullLogger<SmartQueueService>.Instance,
            () => _now);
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
    public async Task AutoplayQueuesLibraryTracksOnASupportedSession()
    {
        SetupSettings();
        MapPopularTracks(400);
        _server.Sessions.Add(Session(94, 170, true));
        var result = await _queue.MaybeAutoplayAsync(_server.Sessions[0]);

        Assert.NotNull(result);
        Assert.True(result!.Queued);
        Assert.True(result.Added > 0);
        Assert.Single(_server.QueueCalls);
        Assert.All(_server.QueueCalls[0].TrackIds, id => Assert.StartsWith("srv-", id));
        var actions = _history.GetQueueActions(5);
        Assert.Single(actions);
        Assert.Equal("ok", actions[0].Status);
    }

    [Fact]
    public async Task AutoplayDoesNotQueueOnUnsupportedOrPausedSessions()
    {
        SetupSettings();
        MapPopularTracks(400);
        _server.Sessions.Add(Session(94, 170, supportsMediaControl: false));
        _server.Sessions.Add(new LiveSessionSnapshot
        {
            SessionId = "paused",
            DeviceName = "Kitchen",
            SupportsMediaControl = true,
            IsPaused = true,
            NowPlaying = Track(94),
            PositionSeconds = 170,
            DurationSeconds = 300,
        });

        Assert.Null(await _queue.MaybeAutoplayAsync(_server.Sessions[0]));
        Assert.Null(await _queue.MaybeAutoplayAsync(_server.Sessions[1]));
        Assert.Empty(_server.QueueCalls);
    }

    [Fact]
    public async Task AutoplayWaitsUntilHalfwayThroughTheTrack()
    {
        SetupSettings();
        MapPopularTracks(400);
        var session = Session(94, 40, true);
        Assert.Null(await _queue.MaybeAutoplayAsync(session));
        Assert.Empty(_server.QueueCalls);
    }

    [Fact]
    public async Task PrefetchRespectsTheDailyLimit()
    {
        SetupSettings(autoPrefetch: true, dailyLimit: 1);
        MapTrack(94);
        var first = Session(94, 170, true, "session-1");
        var result = await _queue.MaybeAutoplayAsync(first);
        Assert.NotNull(result);
        Assert.False(result!.Queued);
        Assert.Equal(1, result.PrefetchQueued);
        Assert.Single(_config.ListDownloadJobs(10));

        var second = Session(64, 170, true, "session-2");
        var again = await _queue.MaybeAutoplayAsync(second);
        Assert.NotNull(again);
        Assert.Equal(0, again!.PrefetchQueued);
        Assert.Single(_config.ListDownloadJobs(10));
    }

    [Fact]
    public async Task FailedQueueIsRetriedOnTheNextPass()
    {
        SetupSettings();
        MapPopularTracks(400);
        _server.QueueResult = false;
        var session = Session(94, 170, true);

        var first = await _queue.MaybeAutoplayAsync(session);
        Assert.NotNull(first);
        Assert.False(first!.Queued);
        Assert.Single(_server.QueueCalls);

        _server.QueueResult = true;
        _now = _now.AddSeconds(121);
        var second = await _queue.MaybeAutoplayAsync(session);
        Assert.NotNull(second);
        Assert.True(second!.Queued);
        Assert.Equal(2, _server.QueueCalls.Count);
    }

    [Fact]
    public async Task PrefetchedTrackCanBeQueuedOnTheNextPass()
    {
        SetupSettings(autoPrefetch: true, dailyLimit: 20);
        MapTrack(94);
        var session = Session(94, 170, true);

        var first = await _queue.MaybeAutoplayAsync(session);
        Assert.NotNull(first);
        Assert.False(first!.Queued);
        var job = _config.ListDownloadJobs(20)
            .First(item => item.Source == "autoplay" && item.TrackId is not null);
        var prefetchedId = job.TrackId!.Value;
        Assert.DoesNotContain(
            _server.QueueCalls.SelectMany(call => call.TrackIds),
            id => id == $"srv-{prefetchedId}");

        MapTracks([94, prefetchedId]);
        _now = _now.AddSeconds(121);
        var second = await _queue.MaybeAutoplayAsync(session);
        Assert.NotNull(second);
        Assert.True(second!.Queued);
        Assert.Contains(
            _server.QueueCalls.SelectMany(call => call.TrackIds),
            id => id == $"srv-{prefetchedId}");
    }

    [Fact]
    public async Task DeviceFilterBlocksOtherDevices()
    {
        SetupSettings(deviceFilter: "Living Room");
        MapPopularTracks(400);
        var session = Session(94, 170, true);
        session = new LiveSessionSnapshot
        {
            SessionId = session.SessionId,
            DeviceName = "Kitchen",
            SupportsMediaControl = true,
            NowPlaying = session.NowPlaying,
            PositionSeconds = session.PositionSeconds,
            DurationSeconds = session.DurationSeconds,
        };
        Assert.Null(await _queue.MaybeAutoplayAsync(session));
        Assert.Empty(_server.QueueCalls);
    }

    private void SetupSettings(
        bool autoPrefetch = false,
        int dailyLimit = 20,
        string? deviceFilter = null)
    {
        var settings = _config.GetSettings();
        settings.MusicServerProvider = "jellyfin";
        settings.MusicServerUrl = "http://jellyfin.local";
        settings.MusicServerUserId = "user";
        settings.AutoplayEnabled = true;
        settings.AutoPrefetchMissing = autoPrefetch;
        settings.AutoPrefetchDailyLimit = dailyLimit;
        settings.AutoplayDeviceFilter = deviceFilter;
        settings.FamiliarityMix = 60;
        _config.SaveSettings(settings);
    }

    private void MapPopularTracks(int count)
    {
        using var lease = _store.Acquire();
        var matches = lease.Snapshot.GetPopularTracks(count)
            .Select(track => Match(track, $"srv-{track.TrackId}"))
            .ToList();
        _config.ReplaceLibrary("jellyfin", matches);
    }

    private void MapTrack(long trackId) => MapTracks([trackId]);

    private void MapTracks(IReadOnlyList<long> trackIds)
    {
        using var lease = _store.Acquire();
        var matches = trackIds
            .Select(id => Match(lease.Snapshot.GetTrack(id)!, $"srv-{id}"))
            .ToList();
        _config.ReplaceLibrary("jellyfin", matches);
    }

    private static LibraryMatch Match(TrackRecord track, string serverId) =>
        new(
            "jellyfin",
            serverId,
            track.TrackId,
            track.RecordingMbid,
            track.Isrc,
            track.ArtistName,
            track.Title,
            null,
            null,
            DateTimeOffset.UtcNow);

    private LiveSessionSnapshot Session(
        long trackId,
        double position,
        bool supportsMediaControl,
        string sessionId = "session-1") =>
        new()
        {
            SessionId = sessionId,
            DeviceName = "Living Room",
            Client = "Jellyfin Web",
            SupportsMediaControl = supportsMediaControl,
            IsPaused = false,
            NowPlaying = Track(trackId),
            PositionSeconds = position,
            DurationSeconds = 300,
        };

    private MusicTrack Track(long trackId)
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(trackId)!;
        return new MusicTrack(
            $"srv-{trackId}",
            track.Title,
            track.ArtistName,
            string.Empty,
            track.Isrc,
            track.RecordingMbid,
            null,
            300000,
            track.ArtistName);
    }
}
