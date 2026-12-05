using System.Net;
using System.Text;
using System.Text.Json;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBrain.Api.Tests;

public sealed class ListenBrainzHistoryImporterTests : IDisposable
{
    private readonly string _root;
    private readonly AppConfigStore _config;
    private readonly BrainStore _store;
    private readonly ListeningHistoryService _history;

    public ListenBrainzHistoryImporterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"melodybrain-import-{Guid.NewGuid():N}");
        _config = new AppConfigStore(Path.Combine(_root, "app_config.sqlite"));
        _store = new BrainStore(TestPaths.DevBundle);
        _history = new ListeningHistoryService(
            _config, _store, new TrackResolver(), NullLogger<ListeningHistoryService>.Instance);
    }

    public void Dispose()
    {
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
    public async Task ListenBrainzImportMatchesRecordingsAndDeduplicates()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var payload = JsonSerializer.Serialize(new
        {
            payload = new
            {
                listens = new object[]
                {
                    new
                    {
                        listened_at = 1765000000,
                        track_metadata = new
                        {
                            artist_name = track.ArtistName,
                            track_name = track.Title,
                            additional_info = new { recording_mbid = track.RecordingMbid },
                        },
                    },
                    new
                    {
                        listened_at = 1765000100,
                        track_metadata = new
                        {
                            artist_name = "Nobody",
                            track_name = "Unknown",
                        },
                    },
                },
            },
        });
        var handler = new MockHandler(_ => MockHandler.Json(payload));
        var importer = NewImporter(handler);

        var first = await importer.ImportListenBrainzAsync("listener", 50);
        Assert.True(first.Ok);
        Assert.Equal(1, first.Imported);
        Assert.Equal(1, first.Skipped);
        Assert.Single(_config.ListListeningEvents(10));

        var second = await importer.ImportListenBrainzAsync("listener", 50);
        Assert.True(second.Ok);
        Assert.Equal(0, second.Imported);
        Assert.Contains(handler.Requests, request =>
            request.RequestUri!.Host == "api.listenbrainz.org"
            && request.RequestUri.AbsolutePath.Contains("/listens", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CsvAndSpotifyJsonUploadsMatchTheLocalModel()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        var csv = $"artist,title,played_at\n{track.ArtistName},{track.Title},2025-01-02T03:04:05Z\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv)))
        {
            var result = await importer.ImportFileAsync(stream, "plays.csv");
            Assert.True(result.Ok);
            Assert.Equal(1, result.Imported);
        }

        var json = JsonSerializer.Serialize(new[]
        {
            new
            {
                ts = "2025-01-03T04:05:06Z",
                master_metadata_track_name = track.Title,
                master_metadata_album_artist_name = track.ArtistName,
                ms_played = 210000,
            },
        });
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
        {
            var result = await importer.ImportFileAsync(stream, "spotify.json");
            Assert.True(result.Ok);
            Assert.Equal(1, result.Imported);
        }
        Assert.Equal(2, _config.ListListeningEvents(10).Count);
    }

    [Fact]
    public async Task InvalidUsernameIsRejectedWithoutARequest()
    {
        var handler = new MockHandler(_ => MockHandler.Empty());
        var importer = NewImporter(handler);
        var result = await importer.ImportListenBrainzAsync("bad user!", 50);
        Assert.False(result.Ok);
        Assert.Empty(handler.Requests);
    }

    private ListenBrainzHistoryImporter NewImporter(MockHandler handler) =>
        new(
            new HttpClient(handler),
            _store,
            new TrackResolver(),
            _history,
            NullLogger<ListenBrainzHistoryImporter>.Instance,
            TimeSpan.Zero);
}
