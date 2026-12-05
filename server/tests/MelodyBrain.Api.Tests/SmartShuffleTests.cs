using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

public sealed class SmartShuffleTests : IDisposable
{
    private readonly string _root;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly TestLiveMusicServer _server;
    private readonly SmartShuffleService _shuffle;
    private readonly DownloadQueue _downloads;

    public SmartShuffleTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"melodybrain-shuffle-{Guid.NewGuid():N}");
        _config = new AppConfigStore(Path.Combine(_root, "app_config.sqlite"));
        _store = new BrainStore(TestPaths.DevBundle);
        _server = new TestLiveMusicServer();
        var history = new ListeningHistoryService(
            _config, _store, new TrackResolver(), NullLogger<ListeningHistoryService>.Instance);
        var http = new HttpClient(new MockHandler(_ => MockHandler.Empty()));
        _downloads = new DownloadQueue(
            _config,
            new DownloaderFactory(new StubHttpClientFactory(http)),
            NullLogger<DownloadQueue>.Instance);
        var library = new LibrarySyncService(
            _config,
            new TestMusicServerFactory(_server),
            _store,
            new TrackResolver(),
            _downloads,
            NullLogger<LibrarySyncService>.Instance,
            history);
        _shuffle = new SmartShuffleService(
            _config,
            library,
            new RecommendationService(_store, new TrackResolver()),
            new TestMusicServerFactory(_server),
            _downloads,
            NullLogger<SmartShuffleService>.Instance);
        ConfigurePlaylist();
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
    public static void ShuffleAndInterleaveKeepArtistsApartAndAvoidDuplicates()
    {
        var original = new List<SmartShuffleTrack>
        {
            Track("a1", "A"), Track("a2", "A"), Track("a3", "A"),
            Track("b1", "B"), Track("c1", "C"), Track("d1", "D"),
        };
        var shuffled = SmartShuffleService.Shuffle(original, new Random(4));
        Assert.Equal(original.Count, shuffled.Count);
        for (var index = 1; index < shuffled.Count; index++)
        {
            Assert.NotEqual(
                TextNormalizer.PrimaryArtistKey(shuffled[index - 1].Artist),
                TextNormalizer.PrimaryArtistKey(shuffled[index].Artist));
        }

        var recommendations = new List<SmartShuffleTrack>
        {
            Track("r1", "R", "recommendation"),
            Track("r2", "S", "recommendation"),
            Track("r3", "T", "recommendation"),
        };
        var mixed = SmartShuffleService.Interleave(shuffled, recommendations, 3);
        Assert.Equal(shuffled.Count + recommendations.Count, mixed.Count);
        Assert.Equal(mixed.Count, mixed.Select(item => item.ServerId).Distinct().Count());
        Assert.Contains(mixed, item => item.Source == "recommendation");
        Assert.Equal(mixed.Count - 3, mixed.Count(item => item.Source == "original"));
    }

    [Fact]
    public static void InterleavePreservesReplacedTracks()
    {
        var original = new List<SmartShuffleTrack>
        {
            Track("a1", "A"),
            Track("a2", "A"),
            Track("b1", "B"),
        };

        var mixed = SmartShuffleService.Interleave(original, [], 3);

        Assert.Equal(3, mixed.Count);
        Assert.Equal(
            new[] { "a1", "b1", "a2" },
            mixed.Select(item => item.ServerId).ToArray());
    }

    [Fact]
    public async Task ApplyDoesNotOverwriteAUserPlaylistWithTheSameName()
    {
        _server.Playlists["user"] = new MusicPlaylist(
            "user", "Drive (Smart Shuffle)", 1, "jellyfin");
        _server.PlaylistTrackIds["user"] = ["srv-94"];

        var result = await _shuffle.ApplyAsync(new SmartShuffleRequest
        {
            PlaylistId = "p1",
            InsertEvery = 3,
            FamiliarityMix = 40,
        });

        Assert.True(result.Created);
        Assert.NotEqual("user", result.PlaylistId);
        Assert.Equal(new[] { "srv-94" }, _server.PlaylistTrackIds["user"]);
    }

    [Fact]
    public async Task PreviewDoesNotWriteAndApplyCreatesASeparatePlaylist()
    {
        var preview = await _shuffle.PreviewAsync(new SmartShuffleRequest
        {
            PlaylistId = "p1",
            InsertEvery = 3,
            FamiliarityMix = 40,
            PreviewOnly = true,
        });
        Assert.True(preview.PreviewOnly);
        Assert.True(preview.Tracks.Count > preview.OriginalCount);
        Assert.Equal(0, _server.CreateCalls);
        Assert.Equal(0, _server.UpdateCalls);

        var applied = await _shuffle.ApplyAsync(new SmartShuffleRequest
        {
            PlaylistId = "p1",
            InsertEvery = 3,
            FamiliarityMix = 40,
            PreviewOnly = false,
        });
        Assert.False(applied.PreviewOnly);
        Assert.True(applied.Created);
        Assert.Equal(1, _server.CreateCalls);
        Assert.Equal(2, _server.Playlists.Count);
        Assert.NotEqual("p1", applied.PlaylistId);
        Assert.Equal("Drive (Smart Shuffle)", applied.PlaylistName);
        Assert.Equal(
            new[] { "srv-94", "srv-64", "srv-3", "srv-0", "srv-42", "srv-29", "srv-14", "srv-13" },
            _server.PlaylistTrackIds["p1"]);
        Assert.True(_server.PlaylistTrackIds[applied.PlaylistId].Count >= 8);

        var second = await _shuffle.ApplyAsync(new SmartShuffleRequest
        {
            PlaylistId = "p1",
            InsertEvery = 3,
            FamiliarityMix = 40,
            PreviewOnly = false,
        });
        Assert.False(second.Created);
        Assert.Equal(1, _server.CreateCalls);
        Assert.Equal(1, _server.UpdateCalls);
    }

    [Fact]
    public async Task PrefetchMissingHonorsTheDailyLimit()
    {
        MapOnlyPlaylist();
        var settings = _config.GetSettings();
        settings.AutoPrefetchDailyLimit = 2;
        _config.SaveSettings(settings);

        var result = await _shuffle.ApplyAsync(new SmartShuffleRequest
        {
            PlaylistId = "p1",
            InsertEvery = 2,
            FamiliarityMix = 10,
            PrefetchMissing = true,
        });
        Assert.True(result.MissingCount > 0);
        Assert.InRange(result.DownloadQueued, 0, 2);
        Assert.All(
            _config.ListDownloadJobs(10),
            job => Assert.Equal("smart_shuffle", job.Source));
    }

    private readonly List<LibraryMatch> _playlistMatches = new();
    private readonly List<string> _playlistServerIds = new();

    private void ConfigurePlaylist()
    {
        var ids = new long[] { 94, 64, 3, 0, 42, 29, 14, 13 };
        using var lease = _store.Acquire();
        var snapshot = lease.Snapshot;
        foreach (var track in snapshot.GetPopularTracks(400))
        {
            var serverId = $"srv-{track.TrackId}";
            var match = new LibraryMatch(
                "jellyfin", serverId, track.TrackId, track.RecordingMbid, track.Isrc,
                track.ArtistName, track.Title, null, null, DateTimeOffset.UtcNow);
            _server.Library.Add(new MusicTrack(
                serverId, track.Title, track.ArtistName, string.Empty,
                track.Isrc, track.RecordingMbid, null, 300000, track.ArtistName));
            if (ids.Contains(track.TrackId))
            {
                _playlistMatches.Add(match);
                _playlistServerIds.Add(serverId);
            }
        }
        foreach (var id in ids)
        {
            if (_playlistServerIds.Contains($"srv-{id}"))
            {
                continue;
            }
            var track = snapshot.GetTrack(id)!;
            _server.Library.Add(new MusicTrack(
                $"srv-{id}", track.Title, track.ArtistName, string.Empty,
                track.Isrc, track.RecordingMbid, null, 300000, track.ArtistName));
            _playlistMatches.Add(new LibraryMatch(
                "jellyfin", $"srv-{id}", id, track.RecordingMbid, track.Isrc,
                track.ArtistName, track.Title, null, null, DateTimeOffset.UtcNow));
            _playlistServerIds.Add($"srv-{id}");
        }
        var allMatches = snapshot.GetPopularTracks(400)
            .Select(track => new LibraryMatch(
                "jellyfin", $"srv-{track.TrackId}", track.TrackId, track.RecordingMbid,
                track.Isrc, track.ArtistName, track.Title, null, null, DateTimeOffset.UtcNow))
            .Concat(_playlistMatches)
            .GroupBy(match => match.ServerTrackId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        _config.ReplaceLibrary("jellyfin", allMatches);
        _server.Playlists["p1"] = new MusicPlaylist("p1", "Drive", ids.Length, "jellyfin");
        _server.PlaylistTrackIds["p1"] = ids.Select(id => $"srv-{id}").ToList();
    }

    private void MapOnlyPlaylist() => _config.ReplaceLibrary("jellyfin", _playlistMatches);

    private static SmartShuffleTrack Track(
        string serverId,
        string artist,
        string source = "original") => new()
    {
        ServerId = serverId,
        Title = serverId,
        Artist = artist,
        Source = source,
        InLibrary = true,
    };
}
