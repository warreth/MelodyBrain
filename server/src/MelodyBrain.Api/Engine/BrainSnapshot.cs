using System.Collections.Concurrent;
using System.Text.Json;
using Cloud.Unum.USearch;
using MelodyBrain.Api.Models;
using Microsoft.Data.Sqlite;

namespace MelodyBrain.Api.Engine;

public sealed class BrainSnapshot : IDisposable
{
    private const int MaxCachedTrackVectors = 25_000;
    private readonly string _connectionString;
    private readonly string _trackSelect;
    private readonly AsyncLocal<SqliteConnection?> _scopedConnection = new();
    private readonly ConcurrentDictionary<long, sbyte[]?> _trackVectorCache = new();
    private int _disposed;

    public string RootPath { get; }
    public BundleMeta Meta { get; }
    public long BundleBytes { get; }
    public USearchIndex TracksIndex { get; }
    public USearchIndex ArtistsIndex { get; }

    public long TrackCount => (long)TracksIndex.Size();
    public long ArtistCount => (long)ArtistsIndex.Size();

    private BrainSnapshot(
        string rootPath,
        BundleMeta meta,
        USearchIndex tracksIndex,
        USearchIndex artistsIndex,
        bool hasBpm,
        bool hasBpmConf)
    {
        RootPath = rootPath;
        Meta = meta;
        TracksIndex = tracksIndex;
        ArtistsIndex = artistsIndex;
        BundleBytes = new[] { "brain.sqlite", "vectors.usearch", "artists.usearch", "bundle_meta.json" }
            .Select(name => new FileInfo(Path.Combine(rootPath, name)).Length)
            .Sum();
        _connectionString =
            $"Data Source={Path.Combine(rootPath, "brain.sqlite")};Mode=ReadOnly;Pooling=False;Default Timeout=5";
        var bpmExpr = hasBpm ? "t.bpm" : "NULL AS bpm";
        var bpmConfExpr = hasBpmConf ? "t.bpm_conf" : "NULL AS bpm_conf";
        _trackSelect = $"""
            SELECT t.track_id, t.recording_mbid, t.isrc, t.artist_id, t.artist_name,
                   t.title, t.norm_key, t.release_year, t.popularity, t.tags,
                   a.popularity AS artist_popularity, {bpmExpr}, {bpmConfExpr}
            FROM tracks t
            JOIN artists a ON a.artist_id = t.artist_id
            """;
    }

    public static BrainSnapshot Load(string path)
    {
        var root = Path.GetFullPath(path);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Model directory not found: {root}");
        }

        var brainPath = Path.Combine(root, "brain.sqlite");
        var tracksPath = Path.Combine(root, "vectors.usearch");
        var artistsPath = Path.Combine(root, "artists.usearch");
        if (!File.Exists(brainPath) || !File.Exists(tracksPath) || !File.Exists(artistsPath))
        {
            throw new FileNotFoundException(
                $"Model bundle at {root} is incomplete; expected brain.sqlite, vectors.usearch and artists.usearch.");
        }

        var meta = ReadMeta(root);
        var tracks = new USearchIndex(tracksPath, true);
        USearchIndex? artists = null;
        try
        {
            artists = new USearchIndex(artistsPath, true);
            if (meta.Dims > 0 && tracks.Dimensions() != (ulong)meta.Dims)
            {
                throw new InvalidDataException(
                    $"vectors.usearch has {tracks.Dimensions()} dimensions, bundle_meta says {meta.Dims}.");
            }
            if (meta.Tracks > 0 && tracks.Size() != (ulong)meta.Tracks)
            {
                throw new InvalidDataException(
                    $"vectors.usearch has {tracks.Size()} keys, bundle_meta says {meta.Tracks}.");
            }
            if (meta.Artists > 0 && artists.Size() != (ulong)meta.Artists)
            {
                throw new InvalidDataException(
                    $"artists.usearch has {artists.Size()} keys, bundle_meta says {meta.Artists}.");
            }
            var (hasBpm, hasBpmConf) = InspectTrackColumns(brainPath);
            return new BrainSnapshot(root, meta, tracks, artists, hasBpm, hasBpmConf);
        }
        catch
        {
            tracks.Dispose();
            artists?.Dispose();
            throw;
        }
    }

    private static BundleMeta ReadMeta(string root)
    {
        var metaPath = Path.Combine(root, "bundle_meta.json");
        if (!File.Exists(metaPath))
        {
            throw new FileNotFoundException("bundle_meta.json is missing", metaPath);
        }

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var meta = JsonSerializer.Deserialize<BundleMeta>(File.ReadAllText(metaPath), options)
                   ?? throw new InvalidDataException("bundle_meta.json could not be parsed.");
        var manifestPath = Path.Combine(root, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            manifestPath = Path.Combine(Path.GetDirectoryName(root) ?? root, "manifest.json");
        }
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<ManifestDocument>(
                    File.ReadAllText(manifestPath), options);
                if (manifest?.Models.TryGetValue(meta.Tier, out var entry) == true)
                {
                    meta.Sha256 = entry.Sha256;
                }
            }
            catch (JsonException)
            {
                // The bundle itself is still usable; the updater can compare versions.
            }
        }
        return meta;
    }

    /// <summary>Warms SQLite, FTS and USearch pages before the first request.</summary>
    public void Prewarm()
    {
        WithConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM tracks";
            command.ExecuteScalar();
            return 0;
        });
        if (TracksIndex.Size() > 0 && GetTrackVector(0) is { } vector)
        {
            SearchTracks(vector, 5);
        }
    }

    /// <summary>Reuses one read-only SQLite connection within the current async flow to avoid per-track connection open overhead.</summary>
    public IDisposable BeginReadScope()
    {
        if (_scopedConnection.Value is not null)
        {
            return NoopScope.Instance;
        }
        var connection = Open();
        _scopedConnection.Value = connection;
        return new ReadScope(this, connection);
    }

    private T WithConnection<T>(Func<SqliteConnection, T> action)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(BrainSnapshot));
        }
        var scoped = _scopedConnection.Value;
        if (scoped is not null)
        {
            return action(scoped);
        }
        using var connection = Open();
        return action(connection);
    }

    public TrackRecord? GetTrack(long trackId) => WithConnection(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = _trackSelect + " WHERE t.track_id = $trackId LIMIT 1";
        command.Parameters.AddWithValue("$trackId", trackId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTrack(reader) : null;
    });

    public TrackRecord? GetTrackByMbid(string mbid) => WithConnection(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = _trackSelect + " WHERE t.recording_mbid = $mbid LIMIT 1";
        command.Parameters.AddWithValue("$mbid", mbid);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTrack(reader) : null;
    });

    public TrackRecord? GetTrackByIsrc(string isrc) => WithConnection(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = _trackSelect + " WHERE t.isrc = $isrc LIMIT 1";
        command.Parameters.AddWithValue("$isrc", isrc);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTrack(reader) : null;
    });

    public TrackRecord? FindTrackByNormKey(string normKey) => WithConnection(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = _trackSelect + " WHERE t.norm_key = $norm LIMIT 1";
        command.Parameters.AddWithValue("$norm", normKey);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTrack(reader) : null;
    });

    public IReadOnlyList<TrackRecord> SearchTracksFts(string match, int limit = 25)
    {
        if (string.IsNullOrWhiteSpace(match) || limit <= 0)
        {
            return Array.Empty<TrackRecord>();
        }

        return WithConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                {_trackSelect}
                JOIN tracks_fts f ON f.rowid = t.track_id
                WHERE tracks_fts MATCH $match
                ORDER BY bm25(tracks_fts) ASC, t.popularity DESC
                LIMIT $limit
                """;
            command.Parameters.AddWithValue("$match", match);
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var rows = new List<TrackRecord>();
            while (reader.Read())
            {
                rows.Add(ReadTrack(reader));
            }
            return rows;
        });
    }

    public ArtistRecord? FindArtist(string artistName)
    {
        var normalized = TextNormalizer.Normalize(artistName);
        if (normalized.Length == 0)
        {
            return null;
        }

        return WithConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT artist_id, artist_mbid, name, norm_name, popularity
                FROM artists
                WHERE norm_name = $norm
                ORDER BY popularity DESC
                LIMIT 1
                """;
            command.Parameters.AddWithValue("$norm", normalized);
            using (var reader = command.ExecuteReader())
            {
                if (reader.Read())
                {
                    return ReadArtist(reader);
                }
            }

            command.CommandText = """
                SELECT artist_id, artist_mbid, name, norm_name, popularity
                FROM artists
                WHERE norm_name LIKE $like
                ORDER BY popularity DESC
                LIMIT 1
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$like", $"%{normalized}%");
            using var fuzzyReader = command.ExecuteReader();
            return fuzzyReader.Read() ? ReadArtist(fuzzyReader) : null;
        });
    }

    public ArtistRecord? GetArtist(long artistId) => WithConnection(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT artist_id, artist_mbid, name, norm_name, popularity
            FROM artists WHERE artist_id = $artistId LIMIT 1
            """;
        command.Parameters.AddWithValue("$artistId", artistId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadArtist(reader) : null;
    });

    public IReadOnlyList<TrackRecord> FindTracksByArtist(string artistName, int limit = 400)
    {
        var normalized = TextNormalizer.Normalize(artistName);
        if (normalized.Length == 0 || limit <= 0)
        {
            return Array.Empty<TrackRecord>();
        }

        return WithConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = _trackSelect + """
                 WHERE a.norm_name = $norm
                 ORDER BY t.popularity DESC
                 LIMIT $limit
                """;
            command.Parameters.AddWithValue("$norm", normalized);
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var rows = new List<TrackRecord>();
            while (reader.Read())
            {
                rows.Add(ReadTrack(reader));
            }
            return rows;
        });
    }

    public IReadOnlyDictionary<long, TrackRecord> GetTracksByIds(IEnumerable<long> trackIds)
    {
        var ids = trackIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<long, TrackRecord>();
        }

        return WithConnection(connection =>
        {
            using var command = connection.CreateCommand();
            var placeholders = new string[ids.Length];
            for (var i = 0; i < ids.Length; i++)
            {
                placeholders[i] = "$id" + i;
                command.Parameters.AddWithValue(placeholders[i], ids[i]);
            }
            command.CommandText = $"{_trackSelect} WHERE t.track_id IN ({string.Join(',', placeholders)})";
            using var reader = command.ExecuteReader();
            var result = new Dictionary<long, TrackRecord>(ids.Length);
            while (reader.Read())
            {
                var track = ReadTrack(reader);
                result[track.TrackId] = track;
            }
            return result;
        });
    }

    public IReadOnlyList<TrackRecord> GetPopularTracks(int limit, string? genreFilter = null) => WithConnection(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = _trackSelect + """
             ORDER BY t.popularity DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10_000));
        using var reader = command.ExecuteReader();
        var rows = new List<TrackRecord>();
        while (reader.Read())
        {
            var track = ReadTrack(reader);
            if (TextNormalizer.MatchesGenre(track.Tags, genreFilter))
            {
                rows.Add(track);
            }
        }
        return rows;
    });

    public sbyte[]? GetTrackVector(long trackId)
    {
        if (_trackVectorCache.TryGetValue(trackId, out var cached))
        {
            return cached;
        }
        var vector = TracksIndex.Get((ulong)trackId, out sbyte[] found) == 1 ? found : null;
        if (_trackVectorCache.Count < MaxCachedTrackVectors)
        {
            _trackVectorCache.TryAdd(trackId, vector);
        }
        return vector;
    }

    public sbyte[]? GetArtistVector(long artistId)
    {
        return ArtistsIndex.Get((ulong)artistId, out sbyte[] vector) == 1 ? vector : null;
    }

    public IReadOnlyList<SearchHit> SearchTracks(sbyte[] vector, int count)
    {
        var found = TracksIndex.Search(vector, Math.Max(1, count), out ulong[] keys, out float[] distances);
        var hits = new List<SearchHit>(found);
        for (var i = 0; i < found; i++)
        {
            hits.Add(new SearchHit(keys[i], distances[i]));
        }
        return hits;
    }

    public IReadOnlyList<SearchHit> SearchArtists(sbyte[] vector, int count)
    {
        var found = ArtistsIndex.Search(vector, Math.Max(1, count), out ulong[] keys, out float[] distances);
        var hits = new List<SearchHit>(found);
        for (var i = 0; i < found; i++)
        {
            hits.Add(new SearchHit(keys[i], distances[i]));
        }
        return hits;
    }

    private SqliteConnection Open()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(BrainSnapshot));
        }
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static (bool HasBpm, bool HasBpmConf) InspectTrackColumns(string brainPath)
    {
        using var connection = new SqliteConnection(
            $"Data Source={brainPath};Mode=ReadOnly;Pooling=False;Default Timeout=5");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(tracks)";
        using var reader = command.ExecuteReader();
        var hasBpm = false;
        var hasBpmConf = false;
        while (reader.Read())
        {
            var name = reader.GetString(1);
            if (string.Equals(name, "bpm", StringComparison.OrdinalIgnoreCase))
            {
                hasBpm = true;
            }
            else if (string.Equals(name, "bpm_conf", StringComparison.OrdinalIgnoreCase))
            {
                hasBpmConf = true;
            }
        }
        return (hasBpm, hasBpmConf);
    }

    private static TrackRecord ReadTrack(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.GetDouble(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetDouble(10),
            reader.IsDBNull(11) ? null : reader.GetDouble(11),
            reader.IsDBNull(12) ? null : reader.GetDouble(12));

    private static ArtistRecord ReadArtist(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetDouble(4));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        TracksIndex.Dispose();
        ArtistsIndex.Dispose();
    }

    private sealed class ReadScope : IDisposable
    {
        private readonly BrainSnapshot _owner;
        private readonly SqliteConnection _connection;
        private int _closed;

        public ReadScope(BrainSnapshot owner, SqliteConnection connection)
        {
            _owner = owner;
            _connection = connection;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }
            if (ReferenceEquals(_owner._scopedConnection.Value, _connection))
            {
                _owner._scopedConnection.Value = null;
            }
            _connection.Dispose();
        }
    }

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();
        public void Dispose() { }
    }
}
