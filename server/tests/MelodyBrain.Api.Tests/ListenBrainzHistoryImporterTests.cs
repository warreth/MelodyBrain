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

    [Fact]
    public async Task ListenBrainzExportZip_StreamsJsonlAndNdjsonFiles()
    {
        using var lease = _store.Acquire();
        var t1 = lease.Snapshot.GetTrack(94)!;
        var t2 = lease.Snapshot.GetTrack(64)!;
        var jsonl = string.Join('\n',
            JsonSerializer.Serialize(new
            {
                listened_at = 1704067200,
                track_metadata = new
                {
                    artist_name = t1.ArtistName,
                    track_name = t1.Title,
                    additional_info = new { recording_mbid = t1.RecordingMbid },
                },
            }),
            JsonSerializer.Serialize(new
            {
                listened_at = 1704067900,
                track_metadata = new
                {
                    artist_name = "Unknown",
                    track_name = "Track",
                },
            }));
        var ndjson = JsonSerializer.Serialize(new
        {
            listened_at = 1706745600,
            track_metadata = new
            {
                artist_name = t2.ArtistName,
                track_name = t2.Title,
                additional_info = new { recording_mbid = t2.RecordingMbid },
            },
        });
        using var zip = CreateZip(
            ("listens/2024/01.jsonl", jsonl),
            ("listens/2024/02.ndjson", ndjson),
            ("feedback.json", "[]"));
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));

        var result = await importer.ImportFileAsync(zip, "listenbrainz-export.zip");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, result.Imported);
        Assert.Equal(2, result.Matched);
        Assert.NotNull(result.OldestDate);
        Assert.NotNull(result.NewestDate);
    }

    [Fact]
    public async Task ListenBrainzSync_PaginatesPast5000ListensWithTokenAndRateLimits()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        const int totalListens = 5150;
        var baseTs = 1770000000L;
        var pageCall = 0;

        var listenRequests = 0;
        var handler = new MockHandler(request =>
        {
            Assert.True(request.Headers.TryGetValues("Authorization", out var authValues));
            Assert.Contains("Token lb-secret-token", authValues);

            if (request.RequestUri!.AbsolutePath.EndsWith("/listen-count", StringComparison.OrdinalIgnoreCase))
            {
                return MockHandler.Json(JsonSerializer.Serialize(new { payload = new { count = totalListens } }));
            }
            if (!request.RequestUri!.AbsolutePath.EndsWith("/listens", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            }
            listenRequests++;

            var query = request.RequestUri!.Query;
            var maxTsMatch = System.Text.RegularExpressions.Regex.Match(query, @"max_ts=(\d+)");
            var cursor = maxTsMatch.Success ? long.Parse(maxTsMatch.Groups[1].Value) : baseTs + totalListens * 180L;

            var startOffset = (int)((baseTs + totalListens * 180L - cursor) / 180L);
            if (startOffset < 0) startOffset = 0;
            var remaining = Math.Max(0, totalListens - startOffset);
            var pageItems = Math.Min(100, remaining);

            var listens = Enumerable.Range(0, pageItems).Select(i =>
            {
                var idx = startOffset + i;
                return new
                {
                    listened_at = baseTs + (totalListens - idx) * 180L - 180L,
                    track_metadata = new
                    {
                        artist_name = track.ArtistName,
                        track_name = track.Title,
                        additional_info = new { recording_mbid = track.RecordingMbid },
                    },
                };
            }).ToArray();

            var response = MockHandler.Json(JsonSerializer.Serialize(new { payload = new { listens } }));
            pageCall++;
            if (pageCall == 1)
            {
                response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
                response.Headers.TryAddWithoutValidation("X-RateLimit-Reset-In", "1");
            }
            return response;
        });

        var importer = NewImporter(handler);
        var result = await importer.ImportListenBrainzAsync(
            "fullhistoryuser",
            maxListens: 0,
            userToken: "lb-secret-token",
            incremental: false);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(52, result.PagesFetched);
        Assert.Equal(totalListens, result.Matched);
        Assert.Equal(totalListens, result.Imported);
        Assert.Equal(52, listenRequests);
    }

    [Fact]
    public async Task BackgroundImportJobService_ReportsProgressAndSupportsCancellation()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var page = 0;
        var handler = new MockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/listen-count", StringComparison.OrdinalIgnoreCase))
            {
                return MockHandler.Json("""{"payload":{"count":200}}""");
            }
            page++;
            if (page == 1)
            {
                return MockHandler.Json(JsonSerializer.Serialize(new
                {
                    payload = new
                    {
                        listens = Enumerable.Range(0, 100).Select(i => new
                        {
                            listened_at = 1765000000L - i * 200L,
                            track_metadata = new
                            {
                                artist_name = track.ArtistName,
                                track_name = track.Title,
                                additional_info = new { recording_mbid = track.RecordingMbid },
                            },
                        }),
                    },
                }));
            }
            Thread.Sleep(3000);
            return MockHandler.Json("""{"payload":{"listens":[]}}""");
        });

        var importer = NewImporter(handler);
        using var jobService = new HistoryImportJobService(importer, NullLogger<HistoryImportJobService>.Instance);

        var started = jobService.TryStartListenBrainzImport(
            "alice", null, false, 0, out var status, out var code, out var err);
        Assert.True(started, err);
        Assert.Equal(202, code);
        Assert.Equal("running", status.State);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && jobService.GetStatus().PagesFetched == 0)
        {
            await Task.Delay(20);
        }
        Assert.True(jobService.GetStatus().PagesFetched >= 1);

        var cancelled = jobService.Cancel();
        Assert.Equal("cancelled", cancelled.State);
    }

    [Fact]
    public async Task ListenBrainzIncrementalSync_FetchesMultiplePagesAboveWatermark()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        const long oldWatermark = 1765000000L;
        _config.SaveListenBrainzWatermark("incuser", oldWatermark);

        // 150 newer listens across 2 pages (desc timestamps spaced 5m apart: page1=100 newest, page2=50 remaining)
        var allListens = Enumerable.Range(1, 150)
            .Select(i => new
            {
                listened_at = oldWatermark + (151 - i) * 300L,
                track_metadata = new
                {
                    artist_name = track.ArtistName,
                    track_name = track.Title,
                    additional_info = new { recording_mbid = track.RecordingMbid },
                },
            })
            .ToList();

        var handler = new MockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/listen-count", StringComparison.OrdinalIgnoreCase))
            {
                return MockHandler.Json("""{"payload":{"count":150}}""");
            }
            var query = req.RequestUri!.Query;
            Assert.DoesNotContain("min_ts=", query, StringComparison.Ordinal);
            var batch = query.Contains("max_ts=", StringComparison.Ordinal)
                ? allListens.Skip(100).ToArray()
                : allListens.Take(100).ToArray();
            return MockHandler.Json(JsonSerializer.Serialize(new { payload = new { listens = batch } }));
        });

        var importer = NewImporter(handler);
        var result = await importer.ImportListenBrainzAsync("incuser", maxListens: 0, userToken: null, incremental: true);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, result.PagesFetched);
        Assert.Equal(150, result.Imported);
        Assert.Equal(oldWatermark + 150 * 300L, _config.GetListenBrainzWatermark("incuser"));
    }

    [Fact]
    public async Task ListenBrainz429RetriesCapAtFiveAndCancelledSyncDoesNotAdvanceWatermark()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        const long oldWatermark = 1765000000L;
        _config.SaveListenBrainzWatermark("rluser", oldWatermark);

        var attempts = 0;
        var rateLimitedHandler = new MockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/listen-count", StringComparison.OrdinalIgnoreCase))
            {
                return MockHandler.Json("""{"payload":{"count":100}}""");
            }
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });
        var rlImporter = NewImporter(rateLimitedHandler);
        var rlResult = await rlImporter.ImportListenBrainzAsync("rluser", maxListens: 0, userToken: null, incremental: true);

        Assert.False(rlResult.Ok);
        Assert.Equal(6, attempts);
        Assert.Equal(oldWatermark, _config.GetListenBrainzWatermark("rluser"));

        using var cts = new CancellationTokenSource();
        var page = 0;
        var cancelHandler = new MockHandler(_ =>
        {
            page++;
            if (page >= 2)
            {
                cts.Cancel();
            }
            var listens = Enumerable.Range(0, 100).Select(i => new
            {
                listened_at = oldWatermark + 10_000L - (page - 1) * 10_000L - i * 10L,
                track_metadata = new
                {
                    artist_name = track.ArtistName,
                    track_name = track.Title,
                    additional_info = new { recording_mbid = track.RecordingMbid },
                },
            });
            return MockHandler.Json(JsonSerializer.Serialize(new { payload = new { listens } }));
        });

        var cancelImporter = NewImporter(cancelHandler);
        var cancelledResult = await cancelImporter.ImportListenBrainzAsync(
            "rluser", maxListens: 0, userToken: null, incremental: true, cancellationToken: cts.Token);

        Assert.False(cancelledResult.Ok);
        Assert.Equal(oldWatermark, _config.GetListenBrainzWatermark("rluser"));
    }

    [Fact]
    public async Task SpotifyJsonArrayWithBomStreamsCleanly()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var importer = NewImporter(new MockHandler(_ => MockHandler.Empty()));
        var json = JsonSerializer.Serialize(new[]
        {
            new
            {
                ts = "2025-03-01T10:00:00Z",
                master_metadata_track_name = track.Title,
                master_metadata_album_artist_name = track.ArtistName,
                ms_played = 210000,
            },
            new
            {
                ts = "2025-03-01T10:05:00Z",
                master_metadata_track_name = track.Title,
                master_metadata_album_artist_name = track.ArtistName,
                ms_played = 210000,
            },
        });
        var bytesWithBomAndSpace = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("  \n" + json)).ToArray();
        await using var stream = new MemoryStream(bytesWithBomAndSpace);
        var result = await importer.ImportFileAsync(stream, "bom-spotify.json");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, result.Imported);
    }

    [Fact]
    public async Task ListenBrainzExportApi_UsesExportArchiveAndDeletesTemporaryExport()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var deletedExport = false;
        var statusPolls = 0;

        var jsonl = JsonSerializer.Serialize(new
        {
            listened_at = 1765001000,
            track_metadata = new
            {
                artist_name = track.ArtistName,
                track_name = track.Title,
                additional_info = new { recording_mbid = track.RecordingMbid },
            },
        });
        using var zipStream = CreateZip(
            ("listens/2026/01.jsonl", jsonl),
            ("feedback.json", "[]"));
        var zipBytes = zipStream.ToArray();

        var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/listen-count", StringComparison.OrdinalIgnoreCase))
                return MockHandler.Json("""{"payload":{"count":1}}""");
            if (path.EndsWith("/1/export/list", StringComparison.OrdinalIgnoreCase))
                return MockHandler.Json("[]");
            if (path.EndsWith("/1/export/", StringComparison.OrdinalIgnoreCase) && req.Method == HttpMethod.Post)
                return MockHandler.Json("""{"export_id":42,"status":"waiting"}""");
            if (path.EndsWith("/1/export/42", StringComparison.OrdinalIgnoreCase))
            {
                statusPolls++;
                return statusPolls == 1
                    ? MockHandler.Json("""{"export_id":42,"status":"in_progress","progress":"Exporting listens"}""")
                    : MockHandler.Json("""{"export_id":42,"status":"completed","filename":"export.zip"}""");
            }
            if (path.EndsWith("/1/export/42/download", StringComparison.OrdinalIgnoreCase))
            {
                var resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zipBytes),
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
                return resp;
            }
            if (path.EndsWith("/1/export/42/delete", StringComparison.OrdinalIgnoreCase) && req.Method == HttpMethod.Post)
            {
                deletedExport = true;
                return MockHandler.Json("""{"ok":true}""");
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var importer = NewImporter(handler);
        var result = await importer.ImportListenBrainzAsync(
            "exportuser",
            maxListens: 0,
            userToken: "lb-export-token",
            incremental: true);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Matched);
        Assert.True(deletedExport);
        Assert.Equal(1765001000, _history.GetListenBrainzWatermark("exportuser"));
    }

    [Fact]
    public async Task BackgroundImportJobService_PersistsCredentialsAndImportsUploadedFile()
    {
        using var lease = _store.Acquire();
        var track = lease.Snapshot.GetTrack(94)!;
        var handler = new MockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/listen-count", StringComparison.OrdinalIgnoreCase))
                return MockHandler.Json("""{"payload":{"count":0}}""");
            if (req.RequestUri!.AbsolutePath.EndsWith("/1/export/list", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            return MockHandler.Json("""{"payload":{"listens":[]}}""");
        });

        var importer = NewImporter(handler);
        using var jobService = new HistoryImportJobService(importer, NullLogger<HistoryImportJobService>.Instance, _config);

        var started = jobService.TryStartListenBrainzImport(
            "onboardinguser", "lb-onboard-token", true, 0, out _, out var code, out var err, saveCredentials: true);
        Assert.True(started, err);
        Assert.Equal(202, code);

        var saved = _config.GetSettings();
        Assert.Equal("onboardinguser", saved.ListenBrainzUsername);
        Assert.Equal("lb-onboard-token", saved.ListenBrainzToken);
        Assert.True(saved.ListenBrainzAutoSyncEnabled);
        Assert.Equal(24, saved.ListenBrainzSyncIntervalHours);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && jobService.GetStatus().State == "running")
        {
            await Task.Delay(20);
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"mb-test-upload-{Guid.NewGuid():N}.json");
        var payload = JsonSerializer.Serialize(new[]
        {
            new
            {
                ts = "2026-01-10T12:00:00Z",
                master_metadata_track_name = track.Title,
                master_metadata_album_artist_name = track.ArtistName,
                ms_played = 180000,
            },
        });
        await File.WriteAllTextAsync(tempFile, payload);

        var uploadStarted = jobService.TryStartFileImport(tempFile, "history.json", out var uploadSt, out var uploadCode, out var uploadErr);
        Assert.True(uploadStarted, uploadErr);
        Assert.Equal(202, uploadCode);
        Assert.Equal("upload", uploadSt.Source);

        deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && jobService.GetStatus().State == "running")
        {
            await Task.Delay(20);
        }
        var done = jobService.GetStatus();
        Assert.Equal("completed", done.State);
        Assert.Equal(1, done.Imported);
        Assert.False(File.Exists(tempFile));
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
