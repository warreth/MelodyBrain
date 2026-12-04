using System.Security.Cryptography;
using Cloud.Unum.USearch;
using MelodyBrain.Api.Engine;
using Microsoft.Data.Sqlite;
using SharpCompress.Readers;
using SharpCompress.Readers.Tar;
using ZstdSharp;

namespace MelodyBrain.Api.Tests;

internal static class TestPaths
{
    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "trainer", "build", "dev", "export")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root");
        }
    }

    public static string DevExport => Path.Combine(RepoRoot, "trainer", "build", "dev", "export");
    public static string DevBundle => Path.Combine(DevExport, "bundle");
    public static string DevTar => Path.Combine(DevExport, "melodybrain-lite.tar.zst");
    public static string DevManifest => Path.Combine(DevExport, "manifest.json");
}

public sealed class SmokeBundleTests
{
    [Fact]
    public void DevArtifactsExist()
    {
        Assert.True(Directory.Exists(TestPaths.DevBundle));
        Assert.True(File.Exists(Path.Combine(TestPaths.DevBundle, "brain.sqlite")));
        Assert.True(File.Exists(Path.Combine(TestPaths.DevBundle, "vectors.usearch")));
        Assert.True(File.Exists(Path.Combine(TestPaths.DevBundle, "artists.usearch")));
        Assert.True(File.Exists(TestPaths.DevTar));
        Assert.True(File.Exists(TestPaths.DevManifest));
    }

    [Fact]
    public void UsearchOpensInt8CosineIndexAsView()
    {
        using var tracks = new USearchIndex(Path.Combine(TestPaths.DevBundle, "vectors.usearch"), true);
        using var artists = new USearchIndex(Path.Combine(TestPaths.DevBundle, "artists.usearch"), true);

        Assert.Equal(3701UL, tracks.Size());
        Assert.Equal(64UL, tracks.Dimensions());
        Assert.Equal(16UL, tracks.Connectivity());
        Assert.Equal(793UL, artists.Size());
        Assert.Equal(64UL, artists.Dimensions());

        Assert.Equal(1, tracks.Get(94, out sbyte[] vector));
        Assert.Equal(64, vector.Length);
        Assert.Equal(1, tracks.Get(94, out sbyte[] exact));
        var found = tracks.Search(exact, 1, out var keys, out var distances);
        Assert.Equal(1, found);
        Assert.Equal(94UL, keys[0]);
        Assert.True(distances[0] < 0.001f, $"self distance was {distances[0]}");
    }

    [Fact]
    public void SqliteFtsAndTrackSchemaWork()
    {
        using var connection = new SqliteConnection(
            $"Data Source={Path.Combine(TestPaths.DevBundle, "brain.sqlite")};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.track_id, t.artist_name, t.title
            FROM tracks_fts f JOIN tracks t ON t.track_id = f.rowid
            WHERE tracks_fts MATCH 'daft punk one more time'
            LIMIT 1
            """;
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(94L, reader.GetInt64(0));
        Assert.Equal("Daft Punk", reader.GetString(1));
        Assert.Equal("One More Time", reader.GetString(2));

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "SELECT count(*) FROM tracks";
        Assert.Equal(3701L, Convert.ToInt64(pragma.ExecuteScalar()));
    }

    [Fact]
    public async Task ZstdAndSharpCompressReadTheBundle()
    {
        var tempTar = Path.Combine(Path.GetTempPath(), $"melodybrain-smoke-{Guid.NewGuid():N}.tar");
        try
        {
            await using (var source = File.OpenRead(TestPaths.DevTar))
            await using (var zstd = new DecompressionStream(source))
            await using (var output = File.Create(tempTar))
            {
                await zstd.CopyToAsync(output);
            }

            var names = new List<string>();
            using (var reader = TarReader.OpenReader(tempTar, ReaderOptions.ForFilePath))
            {
                while (reader.MoveToNextEntry())
                {
                    if (reader.Entry.IsDirectory || reader.Entry.Key!.StartsWith("././@PaxHeader", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    names.Add(reader.Entry.Key!);
                }
            }
            Assert.Equal(
                ["brain.sqlite", "vectors.usearch", "artists.usearch", "bundle_meta.json"],
                names);
        }
        finally
        {
            File.Delete(tempTar);
        }
    }

    [Fact]
    public void StoreRejectsAcquireAfterDispose()
    {
        var store = new BrainStore(TestPaths.DevBundle);
        store.Dispose();
        Assert.Throws<ObjectDisposedException>(() => store.Acquire());
    }

    [Fact]
    public void BundleManifestShaMatchesTar()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(TestPaths.DevManifest));
        var sha = doc.RootElement.GetProperty("models").GetProperty("lite").GetProperty("sha256").GetString();
        using var stream = File.OpenRead(TestPaths.DevTar);
        var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        Assert.NotNull(sha);
        Assert.Equal(sha, actual);
    }
}
