using System.IO.Compression;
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
    public async Task ZipUploadImportsJsonAndCsvAndSkipsOtherFiles()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var json = JsonSerializer.Serialize(new[]
        {
            new
            {
                ts = "2025-02-01T10:00:00Z",
                master_metadata_track_name = track.Title,
                master_metadata_album_artist_name = track.ArtistName,
                ms_played = 190000,
            },
        });
        var csv = $"artist,title,played_at\n{track.ArtistName},{track.Title},2025-02-02T10:00:00Z\n";
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        using var zip = CreateZip(
            ("Spotify/Streaming_History_Audio_2025.json", json),
            ("extra/plays.csv", csv),
            ("README.txt", "not a history file"));
        var result = await importer.ImportFileAsync(zip, "spotify-history.zip");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, result.Imported);
        Assert.Contains("2 plays", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZipUploadSkipsUnsafeEntryNames()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var json = JsonSerializer.Serialize(new[]
        {
            new
            {
                ts = "2025-02-03T10:00:00Z",
                master_metadata_track_name = track.Title,
                master_metadata_album_artist_name = track.ArtistName,
            },
        });
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        using var zip = CreateZip(
            ("../escape.json", json),
            ("safe/play.json", json));
        var result = await importer.ImportFileAsync(zip, "history.zip");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, result.Imported);
    }

    [Fact]
    public async Task ZipUploadRejectsTooManyEntries()
    {
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        using var zip = CreateZip(
            ("one.json", "[]"),
            ("two.json", "[]"),
            ("three.json", "[]"));
        var result = await importer.ImportFileAsync(
            zip,
            "history.zip",
            limits: new HistoryImportLimits { MaxEntries = 2 });

        Assert.False(result.Ok);
        Assert.Contains("more than 2 entries", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZipUploadRejectsAnEntryThatExpandsPastTheLimit()
    {
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        var bomb = "[" + new string(' ', 64 * 1024) + "]";
        using var zip = CreateZip(("bomb.json", bomb));
        var result = await importer.ImportFileAsync(
            zip,
            "history.zip",
            limits: new HistoryImportLimits
            {
                MaxEntryUncompressedBytes = 1024,
                MaxTotalUncompressedBytes = 2048,
            });

        Assert.False(result.Ok);
        Assert.Contains("larger than", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZipUploadRejectsATotalThatExpandsPastTheLimit()
    {
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        var row = new string(' ', 800);
        using var zip = CreateZip(
            ("one.json", "[" + row + "]"),
            ("two.json", "[" + row + "]"));
        var result = await importer.ImportFileAsync(
            zip,
            "history.zip",
            limits: new HistoryImportLimits
            {
                MaxEntryUncompressedBytes = 1024,
                MaxTotalUncompressedBytes = 1024,
            });

        Assert.False(result.Ok);
        Assert.Contains("safety limit", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZipUploadWithoutHistoryFilesIsRejected()
    {
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        using var zip = CreateZip(("README.txt", "nothing to import"));
        var result = await importer.ImportFileAsync(zip, "history.zip");

        Assert.False(result.Ok);
        Assert.Contains("no .json or .csv", result.Message, StringComparison.Ordinal);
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

    private static MemoryStream CreateZip(params (string Name, string Text)[] entries)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.SmallestSize);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(text);
            }
        }
        stream.Position = 0;
        return stream;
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
