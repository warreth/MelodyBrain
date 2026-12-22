using System.Globalization;
using System.Text.Json;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Listening;
using Microsoft.Data.Sqlite;

namespace MelodyBrain.Api.Configuration;

public sealed record PlaylistSnapshotRecord
{
    public string SnapshotId { get; init; } = string.Empty;
    public string ServerId { get; init; } = string.Empty;
    public string ActionType { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public string SourcePlaylistId { get; init; } = string.Empty;
    public string SourcePlaylistName { get; init; } = string.Empty;
    public string? TargetPlaylistId { get; set; }
    public string TargetPlaylistName { get; init; } = string.Empty;
    public string PreviousTracksJson { get; init; } = "[]";
    public string NewTracksJson { get; init; } = "[]";
    public bool Undone { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? UndoneAt { get; set; }
}

public sealed record StoredPlaylistTrack(
    string ServerItemId,
    long? TrackId,
    string? RecordingMbid,
    string? Isrc,
    string Artist,
    string Title);

public sealed record StoredPlaylistDetail(
    string ServerId,
    string PlaylistId,
    string Name,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<StoredPlaylistTrack> Tracks);

public sealed class DownloadRequestRecord
{
    public string Id { get; init; } = string.Empty;
    public string? ServerId { get; init; }
    public long? TrackId { get; init; }
    public string? TrackMbid { get; init; }
    public string? Isrc { get; init; }
    public string Artist { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? TargetPlaylist { get; init; }
    public string? RemoteJobId { get; set; }
    public DateTimeOffset RequestedAt { get; init; } = DateTimeOffset.UtcNow;
    public string BridgeStatus { get; set; } = "queued";
    public string? BridgeError { get; set; }
    public int ProgressPercent { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? AppearedInLibraryAt { get; set; }
}

public sealed record BpmCacheEntry(
    string CacheKey,
    long? TrackId,
    string? RecordingMbid,
    string? Isrc,
    double? Bpm,
    string Source,
    double? Confidence,
    DateTimeOffset CheckedAt);

public sealed partial class AppConfigStore
{
    private static void InitializeHubTables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS registered_servers (
                server_id TEXT PRIMARY KEY,
                server_type TEXT NOT NULL,
                server_name TEXT NOT NULL,
                plugin_version TEXT,
                capabilities_json TEXT,
                last_seen_at TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS server_library_map (
                server_id TEXT NOT NULL,
                server_item_id TEXT NOT NULL,
                track_id INTEGER,
                recording_mbid TEXT,
                isrc TEXT,
                artist TEXT NOT NULL,
                title TEXT NOT NULL,
                album TEXT,
                year INTEGER,
                bpm REAL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (server_id, server_item_id)
            );
            CREATE INDEX IF NOT EXISTS idx_server_library_track_id
                ON server_library_map(track_id);
            CREATE INDEX IF NOT EXISTS idx_server_library_server
                ON server_library_map(server_id);
            CREATE TABLE IF NOT EXISTS server_playlists (
                server_id TEXT NOT NULL,
                playlist_id TEXT NOT NULL,
                name TEXT NOT NULL,
                track_count INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (server_id, playlist_id)
            );
            CREATE TABLE IF NOT EXISTS server_playlist_tracks (
                server_id TEXT NOT NULL,
                playlist_id TEXT NOT NULL,
                position INTEGER NOT NULL,
                server_item_id TEXT NOT NULL,
                track_id INTEGER,
                recording_mbid TEXT,
                isrc TEXT,
                artist TEXT NOT NULL,
                title TEXT NOT NULL,
                PRIMARY KEY (server_id, playlist_id, position)
            );
            CREATE TABLE IF NOT EXISTS server_favorites (
                server_id TEXT NOT NULL,
                user_id TEXT NOT NULL,
                server_item_id TEXT NOT NULL,
                track_id INTEGER,
                artist TEXT,
                title TEXT,
                synced_at TEXT NOT NULL,
                PRIMARY KEY (server_id, user_id, server_item_id)
            );
            CREATE TABLE IF NOT EXISTS playlist_action_snapshots (
                snapshot_id TEXT PRIMARY KEY,
                server_id TEXT NOT NULL,
                action_type TEXT NOT NULL,
                mode TEXT NOT NULL,
                source_playlist_id TEXT NOT NULL,
                source_playlist_name TEXT NOT NULL,
                target_playlist_id TEXT,
                target_playlist_name TEXT NOT NULL,
                previous_tracks_json TEXT NOT NULL,
                new_tracks_json TEXT NOT NULL,
                undone INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                undone_at TEXT
            );
            CREATE TABLE IF NOT EXISTS plugin_pending_actions (
                id TEXT PRIMARY KEY,
                server_id TEXT NOT NULL,
                snapshot_id TEXT,
                action_type TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending',
                claimed_at TEXT,
                error TEXT,
                created_at TEXT NOT NULL,
                completed_at TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_plugin_pending_server_status
                ON plugin_pending_actions(server_id, status, created_at);
            CREATE TABLE IF NOT EXISTS download_requests (
                id TEXT PRIMARY KEY,
                server_id TEXT,
                track_id INTEGER,
                track_mbid TEXT,
                isrc TEXT,
                artist TEXT NOT NULL,
                title TEXT NOT NULL,
                target_playlist TEXT,
                remote_job_id TEXT,
                requested_at TEXT NOT NULL,
                bridge_status TEXT NOT NULL,
                bridge_error TEXT,
                progress_percent INTEGER NOT NULL DEFAULT 0,
                completed_at TEXT,
                appeared_in_library_at TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_download_requests_requested
                ON download_requests(requested_at DESC);
            CREATE INDEX IF NOT EXISTS idx_download_requests_status
                ON download_requests(bridge_status, appeared_in_library_at);
            CREATE TABLE IF NOT EXISTS track_bpm_cache (
                cache_key TEXT PRIMARY KEY,
                track_id INTEGER,
                recording_mbid TEXT,
                isrc TEXT,
                bpm REAL,
                source TEXT NOT NULL,
                confidence REAL,
                checked_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_track_bpm_cache_track_id
                ON track_bpm_cache(track_id);
            """;
        command.ExecuteNonQuery();

        if (!HasColumn(connection, "plugin_pending_actions", "claimed_at"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE plugin_pending_actions ADD COLUMN claimed_at TEXT";
            alter.ExecuteNonQuery();
        }
        if (!HasColumn(connection, "server_library_map", "bpm"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE server_library_map ADD COLUMN bpm REAL";
            alter.ExecuteNonQuery();
        }
        if (!HasColumn(connection, "registered_servers", "is_blocked"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE registered_servers ADD COLUMN is_blocked INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        if (!HasColumn(connection, "registered_servers", "blocked_at"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE registered_servers ADD COLUMN blocked_at TEXT";
            alter.ExecuteNonQuery();
        }
    }

    private static bool HasColumn(SqliteConnection connection, string tableName, string columnName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public RegisteredServerDto UpsertServer(ServerRegisterRequest request)
    {
        var now = DateTimeOffset.UtcNow;
        var caps = request.Capabilities ?? new List<string>();
        var capsJson = JsonSerializer.Serialize(caps, JsonOptions);
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO registered_servers(
                    server_id, server_type, server_name, plugin_version,
                    capabilities_json, last_seen_at, created_at)
                VALUES ($id, $type, $name, $version, $caps, $now, $now)
                ON CONFLICT(server_id) DO UPDATE SET
                    server_type = excluded.server_type,
                    server_name = excluded.server_name,
                    plugin_version = excluded.plugin_version,
                    capabilities_json = excluded.capabilities_json,
                    last_seen_at = excluded.last_seen_at
                """;
            command.Parameters.AddWithValue("$id", request.ServerId);
            command.Parameters.AddWithValue("$type", request.ServerType);
            command.Parameters.AddWithValue("$name", request.ServerName);
            command.Parameters.AddWithValue("$version", (object?)request.PluginVersion ?? DBNull.Value);
            command.Parameters.AddWithValue("$caps", capsJson);
            command.Parameters.AddWithValue("$now", now.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
        return GetRegisteredServer(request.ServerId)
               ?? new RegisteredServerDto
               {
                   ServerId = request.ServerId,
                   ServerType = request.ServerType,
                   ServerName = request.ServerName,
                   PluginVersion = request.PluginVersion,
                   Capabilities = caps,
                   LastSeenAt = now,
               };
    }

    public RegisteredServerDto? GetRegisteredServer(string serverId)
    {
        return ListRegisteredServers()
            .FirstOrDefault(server => string.Equals(server.ServerId, serverId, StringComparison.Ordinal));
    }

    public IReadOnlyList<RegisteredServerDto> ListRegisteredServers()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                s.server_id,
                s.server_type,
                s.server_name,
                s.plugin_version,
                s.capabilities_json,
                s.last_seen_at,
                (SELECT count(*) FROM server_library_map m WHERE m.server_id = s.server_id),
                (SELECT count(*) FROM server_library_map m WHERE m.server_id = s.server_id AND m.track_id IS NOT NULL),
                (SELECT count(*) FROM server_playlists p WHERE p.server_id = s.server_id),
                s.is_blocked,
                s.blocked_at
            FROM registered_servers s
            ORDER BY s.last_seen_at DESC
            """;
        using var reader = command.ExecuteReader();
        var list = new List<RegisteredServerDto>();
        while (reader.Read())
        {
            var capsRaw = reader.IsDBNull(4) ? "[]" : reader.GetString(4);
            IReadOnlyList<string> caps;
            try
            {
                caps = JsonSerializer.Deserialize<List<string>>(capsRaw, JsonOptions) ?? new List<string>();
            }
            catch (JsonException)
            {
                caps = Array.Empty<string>();
            }
            var lastSeen = ParseTime(reader.GetString(5));
            var syncedTracks = reader.GetInt32(6);
            var isBlocked = !reader.IsDBNull(9) && reader.GetInt32(9) != 0;
            DateTimeOffset? blockedAt = reader.IsDBNull(10) ? null : ParseTime(reader.GetString(10));
            list.Add(new RegisteredServerDto
            {
                ServerId = reader.GetString(0),
                ServerType = reader.GetString(1),
                ServerName = reader.GetString(2),
                PluginVersion = reader.IsDBNull(3) ? null : reader.GetString(3),
                Capabilities = caps,
                LastSeenAt = lastSeen,
                SyncedTrackCount = syncedTracks,
                SyncedTracks = syncedTracks,
                MatchedTrackCount = reader.GetInt32(7),
                PlaylistCount = reader.GetInt32(8),
                IsConnected = !isBlocked && lastSeen >= DateTimeOffset.UtcNow.AddMinutes(-10),
                IsBlocked = isBlocked,
                BlockedAt = blockedAt,
            });
        }
        return list;
    }

    public void TouchServerLastSeen(string serverId)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE registered_servers SET last_seen_at = $now WHERE server_id = $id";
            command.Parameters.AddWithValue("$id", serverId);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    public bool IsServerBlocked(string? serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId)) return false;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT is_blocked FROM registered_servers WHERE server_id = $id";
        command.Parameters.AddWithValue("$id", serverId.Trim());
        var result = command.ExecuteScalar();
        return result is long l && l != 0;
    }

    public RegisteredServerDto? SetServerBlocked(string serverId, bool blocked)
    {
        var id = serverId.Trim();
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE registered_servers
                SET is_blocked = $blocked,
                    blocked_at = $blockedAt
                WHERE server_id = $id
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$blocked", blocked ? 1 : 0);
            command.Parameters.AddWithValue("$blockedAt", blocked ? DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            var changed = command.ExecuteNonQuery();
            if (changed == 0) return null;
        }
        return GetRegisteredServer(id);
    }

    public bool DeleteServer(string serverId)
    {
        var id = serverId.Trim();
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            int removed;
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = tx;
                delete.CommandText = """
                    DELETE FROM server_library_map WHERE server_id = $id;
                    DELETE FROM server_playlist_tracks WHERE server_id = $id;
                    DELETE FROM server_playlists WHERE server_id = $id;
                    DELETE FROM server_favorites WHERE server_id = $id;
                    DELETE FROM plugin_pending_actions WHERE server_id = $id;
                    DELETE FROM registered_servers WHERE server_id = $id;
                    """;
                delete.Parameters.AddWithValue("$id", id);
                removed = delete.ExecuteNonQuery();
            }
            tx.Commit();
            return removed > 0;
        }
    }

    public void ReplaceServerLibrary(
        string serverId,
        IReadOnlyList<(HubLibraryItemInput Item, long? TrackId, string? Mbid, string? Isrc)> rows)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM server_library_map WHERE server_id = $serverId";
                delete.Parameters.AddWithValue("$serverId", serverId);
                delete.ExecuteNonQuery();
            }
            InsertOrUpdateServerLibraryCore(connection, tx, serverId, rows, now);
            tx.Commit();
        }
    }

    public void UpsertServerLibraryItems(
        string serverId,
        IReadOnlyList<(HubLibraryItemInput Item, long? TrackId, string? Mbid, string? Isrc)> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            InsertOrUpdateServerLibraryCore(connection, tx, serverId, rows, now);
            tx.Commit();
        }
    }

    private static void InsertOrUpdateServerLibraryCore(
        SqliteConnection connection,
        SqliteTransaction tx,
        string serverId,
        IReadOnlyList<(HubLibraryItemInput Item, long? TrackId, string? Mbid, string? Isrc)> rows,
        string now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO server_library_map(
                server_id, server_item_id, track_id, recording_mbid, isrc,
                artist, title, album, year, bpm, updated_at)
            VALUES ($serverId, $itemId, $trackId, $mbid, $isrc, $artist, $title, $album, $year, $bpm, $now)
            ON CONFLICT(server_id, server_item_id) DO UPDATE SET
                track_id = excluded.track_id,
                recording_mbid = excluded.recording_mbid,
                isrc = excluded.isrc,
                artist = excluded.artist,
                title = excluded.title,
                album = excluded.album,
                year = excluded.year,
                bpm = COALESCE(excluded.bpm, server_library_map.bpm),
                updated_at = excluded.updated_at
            """;
        var pServerId = command.Parameters.Add("$serverId", SqliteType.Text);
        var pItemId = command.Parameters.Add("$itemId", SqliteType.Text);
        var pTrackId = command.Parameters.Add("$trackId", SqliteType.Integer);
        var pMbid = command.Parameters.Add("$mbid", SqliteType.Text);
        var pIsrc = command.Parameters.Add("$isrc", SqliteType.Text);
        var pArtist = command.Parameters.Add("$artist", SqliteType.Text);
        var pTitle = command.Parameters.Add("$title", SqliteType.Text);
        var pAlbum = command.Parameters.Add("$album", SqliteType.Text);
        var pYear = command.Parameters.Add("$year", SqliteType.Integer);
        var pBpm = command.Parameters.Add("$bpm", SqliteType.Real);
        var pNow = command.Parameters.Add("$now", SqliteType.Text);
        pServerId.Value = serverId;
        pNow.Value = now;

        foreach (var row in rows)
        {
            pItemId.Value = row.Item.ServerItemId;
            pTrackId.Value = (object?)row.TrackId ?? DBNull.Value;
            pMbid.Value = (object?)row.Mbid ?? DBNull.Value;
            pIsrc.Value = (object?)row.Isrc ?? DBNull.Value;
            pArtist.Value = row.Item.Artist ?? string.Empty;
            pTitle.Value = row.Item.Title ?? string.Empty;
            pAlbum.Value = (object?)row.Item.Album ?? DBNull.Value;
            pYear.Value = (object?)row.Item.Year ?? DBNull.Value;
            pBpm.Value = BpmMatcher.IsValidBpm(row.Item.Bpm) ? row.Item.Bpm!.Value : DBNull.Value;
            command.ExecuteNonQuery();
        }
    }

    public int DeleteServerLibraryItems(string serverId, IReadOnlyList<string> serverItemIds)
    {
        if (serverItemIds.Count == 0)
        {
            return 0;
        }
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            var removed = 0;
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "DELETE FROM server_library_map WHERE server_id = $serverId AND server_item_id = $itemId";
            var pServerId = command.Parameters.Add("$serverId", SqliteType.Text);
            var pItemId = command.Parameters.Add("$itemId", SqliteType.Text);
            pServerId.Value = serverId;
            foreach (var itemId in serverItemIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
            {
                pItemId.Value = itemId;
                removed += command.ExecuteNonQuery();
            }
            tx.Commit();
            return removed;
        }
    }

    public HashSet<long> GetServerLibraryTrackIds(string? serverId = null)
    {
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return GetLibraryTrackIds();
        }
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT track_id
            FROM server_library_map
            WHERE server_id = $serverId AND track_id IS NOT NULL
            """;
        command.Parameters.AddWithValue("$serverId", serverId);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    public IReadOnlyDictionary<long, string> GetServerItemIdsByTrackId(string? serverId = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = string.IsNullOrWhiteSpace(serverId)
            ? """
              SELECT track_id, server_item_id
              FROM server_library_map
              WHERE track_id IS NOT NULL
              """
            : """
              SELECT track_id, server_item_id
              FROM server_library_map
              WHERE server_id = $serverId AND track_id IS NOT NULL
              """;
        if (!string.IsNullOrWhiteSpace(serverId))
        {
            command.Parameters.AddWithValue("$serverId", serverId);
        }
        using var reader = command.ExecuteReader();
        var map = new Dictionary<long, string>();
        while (reader.Read())
        {
            var trackId = reader.GetInt64(0);
            if (!map.ContainsKey(trackId))
            {
                map[trackId] = reader.GetString(1);
            }
        }
        return map;
    }

    public Dictionary<string, long?> GetServerLibraryItemMap(string serverId)
    {
        var map = new Dictionary<string, long?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return map;
        }
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT server_item_id, track_id
            FROM server_library_map
            WHERE server_id = $serverId
            """;
        command.Parameters.AddWithValue("$serverId", serverId.Trim());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }
        return map;
    }

    public long? FindTrackIdByServerItemId(string? serverId, string? serverItemId)
    {
        if (string.IsNullOrWhiteSpace(serverItemId))
        {
            return null;
        }
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = string.IsNullOrWhiteSpace(serverId)
            ? """
              SELECT track_id FROM server_library_map
              WHERE server_item_id = $itemId AND track_id IS NOT NULL
              LIMIT 1
              """
            : """
              SELECT track_id FROM server_library_map
              WHERE server_id = $serverId AND server_item_id = $itemId AND track_id IS NOT NULL
              LIMIT 1
              """;
        if (!string.IsNullOrWhiteSpace(serverId))
        {
            command.Parameters.AddWithValue("$serverId", serverId);
        }
        command.Parameters.AddWithValue("$itemId", serverItemId);
        var scalar = command.ExecuteScalar();
        return scalar is null || scalar is DBNull ? null : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    public void SaveServerPlaylists(
        string serverId,
        bool replaceAll,
        IReadOnlyList<StoredPlaylistDetail> playlists)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            if (replaceAll)
            {
                using var delTracks = connection.CreateCommand();
                delTracks.Transaction = tx;
                delTracks.CommandText = "DELETE FROM server_playlist_tracks WHERE server_id = $serverId";
                delTracks.Parameters.AddWithValue("$serverId", serverId);
                delTracks.ExecuteNonQuery();

                using var delPlaylists = connection.CreateCommand();
                delPlaylists.Transaction = tx;
                delPlaylists.CommandText = "DELETE FROM server_playlists WHERE server_id = $serverId";
                delPlaylists.Parameters.AddWithValue("$serverId", serverId);
                delPlaylists.ExecuteNonQuery();
            }

            foreach (var playlist in playlists)
            {
                UpsertPlaylistInTransaction(connection, tx, playlist with { UpdatedAt = DateTimeOffset.Parse(now, CultureInfo.InvariantCulture) });
            }
            tx.Commit();
        }
    }

    public void UpsertServerPlaylist(StoredPlaylistDetail playlist)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            UpsertPlaylistInTransaction(connection, tx, playlist);
            tx.Commit();
        }
    }

    public void DeleteServerPlaylist(string serverId, string playlistId)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            using (var delTracks = connection.CreateCommand())
            {
                delTracks.Transaction = tx;
                delTracks.CommandText = """
                    DELETE FROM server_playlist_tracks
                    WHERE server_id = $serverId AND playlist_id = $playlistId
                    """;
                delTracks.Parameters.AddWithValue("$serverId", serverId);
                delTracks.Parameters.AddWithValue("$playlistId", playlistId);
                delTracks.ExecuteNonQuery();
            }
            using (var delPlaylist = connection.CreateCommand())
            {
                delPlaylist.Transaction = tx;
                delPlaylist.CommandText = """
                    DELETE FROM server_playlists
                    WHERE server_id = $serverId AND playlist_id = $playlistId
                    """;
                delPlaylist.Parameters.AddWithValue("$serverId", serverId);
                delPlaylist.Parameters.AddWithValue("$playlistId", playlistId);
                delPlaylist.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private static void UpsertPlaylistInTransaction(
        SqliteConnection connection,
        SqliteTransaction tx,
        StoredPlaylistDetail playlist)
    {
        using (var delTracks = connection.CreateCommand())
        {
            delTracks.Transaction = tx;
            delTracks.CommandText = """
                DELETE FROM server_playlist_tracks
                WHERE server_id = $serverId AND playlist_id = $playlistId
                """;
            delTracks.Parameters.AddWithValue("$serverId", playlist.ServerId);
            delTracks.Parameters.AddWithValue("$playlistId", playlist.PlaylistId);
            delTracks.ExecuteNonQuery();
        }

        using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO server_playlists(server_id, playlist_id, name, track_count, updated_at)
                VALUES ($serverId, $playlistId, $name, $count, $now)
                ON CONFLICT(server_id, playlist_id) DO UPDATE SET
                    name = excluded.name,
                    track_count = excluded.track_count,
                    updated_at = excluded.updated_at
                """;
            upsert.Parameters.AddWithValue("$serverId", playlist.ServerId);
            upsert.Parameters.AddWithValue("$playlistId", playlist.PlaylistId);
            upsert.Parameters.AddWithValue("$name", playlist.Name);
            upsert.Parameters.AddWithValue("$count", playlist.Tracks.Count);
            upsert.Parameters.AddWithValue("$now", playlist.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
            upsert.ExecuteNonQuery();
        }

        using var insertTrack = connection.CreateCommand();
        insertTrack.Transaction = tx;
        insertTrack.CommandText = """
            INSERT INTO server_playlist_tracks(
                server_id, playlist_id, position, server_item_id, track_id,
                recording_mbid, isrc, artist, title)
            VALUES ($serverId, $playlistId, $pos, $itemId, $trackId, $mbid, $isrc, $artist, $title)
            """;
        var pServer = insertTrack.Parameters.Add("$serverId", SqliteType.Text);
        var pPlaylist = insertTrack.Parameters.Add("$playlistId", SqliteType.Text);
        var pPos = insertTrack.Parameters.Add("$pos", SqliteType.Integer);
        var pItem = insertTrack.Parameters.Add("$itemId", SqliteType.Text);
        var pTrack = insertTrack.Parameters.Add("$trackId", SqliteType.Integer);
        var pMbid = insertTrack.Parameters.Add("$mbid", SqliteType.Text);
        var pIsrc = insertTrack.Parameters.Add("$isrc", SqliteType.Text);
        var pArtist = insertTrack.Parameters.Add("$artist", SqliteType.Text);
        var pTitle = insertTrack.Parameters.Add("$title", SqliteType.Text);
        pServer.Value = playlist.ServerId;
        pPlaylist.Value = playlist.PlaylistId;

        for (var i = 0; i < playlist.Tracks.Count; i++)
        {
            var t = playlist.Tracks[i];
            pPos.Value = i;
            pItem.Value = t.ServerItemId;
            pTrack.Value = (object?)t.TrackId ?? DBNull.Value;
            pMbid.Value = (object?)t.RecordingMbid ?? DBNull.Value;
            pIsrc.Value = (object?)t.Isrc ?? DBNull.Value;
            pArtist.Value = t.Artist ?? string.Empty;
            pTitle.Value = t.Title ?? string.Empty;
            insertTrack.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<PlaylistSummaryDto> ListServerPlaylists(string? serverId = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.server_id, p.playlist_id, p.name, p.track_count,
                   coalesce(s.server_type, 'plugin'), p.updated_at
            FROM server_playlists p
            LEFT JOIN registered_servers s ON s.server_id = p.server_id
            WHERE ($serverId IS NULL OR p.server_id = $serverId)
            ORDER BY p.name ASC
            """;
        command.Parameters.AddWithValue("$serverId", string.IsNullOrWhiteSpace(serverId) ? (object)DBNull.Value : serverId);
        using var reader = command.ExecuteReader();
        var list = new List<PlaylistSummaryDto>();
        while (reader.Read())
        {
            list.Add(new PlaylistSummaryDto(
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetString(4),
                reader.GetString(0),
                ParseTime(reader.GetString(5))));
        }
        return list;
    }

    public StoredPlaylistDetail? GetServerPlaylist(string playlistId, string? serverId = null)
    {
        using var connection = Open();
        string resolvedServerId;
        string name;
        DateTimeOffset updatedAt;
        using (var head = connection.CreateCommand())
        {
            head.CommandText = """
                SELECT server_id, name, updated_at
                FROM server_playlists
                WHERE playlist_id = $playlistId
                  AND ($serverId IS NULL OR server_id = $serverId)
                ORDER BY updated_at DESC
                LIMIT 1
                """;
            head.Parameters.AddWithValue("$playlistId", playlistId);
            head.Parameters.AddWithValue("$serverId", string.IsNullOrWhiteSpace(serverId) ? (object)DBNull.Value : serverId);
            using var reader = head.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }
            resolvedServerId = reader.GetString(0);
            name = reader.GetString(1);
            updatedAt = ParseTime(reader.GetString(2));
        }

        var tracks = new List<StoredPlaylistTrack>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT server_item_id, track_id, recording_mbid, isrc, artist, title
                FROM server_playlist_tracks
                WHERE server_id = $serverId AND playlist_id = $playlistId
                ORDER BY position ASC
                """;
            cmd.Parameters.AddWithValue("$serverId", resolvedServerId);
            cmd.Parameters.AddWithValue("$playlistId", playlistId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                tracks.Add(new StoredPlaylistTrack(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5)));
            }
        }
        return new StoredPlaylistDetail(resolvedServerId, playlistId, name, updatedAt, tracks);
    }

    public void ReplaceServerFavorites(
        string serverId,
        string userId,
        IReadOnlyList<(string ServerItemId, long? TrackId, string Artist, string Title)> items)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = tx;
                delete.CommandText = """
                    DELETE FROM server_favorites
                    WHERE server_id = $serverId AND user_id = $userId
                    """;
                delete.Parameters.AddWithValue("$serverId", serverId);
                delete.Parameters.AddWithValue("$userId", userId);
                delete.ExecuteNonQuery();
            }
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO server_favorites(
                        server_id, user_id, server_item_id, track_id, artist, title, synced_at)
                    VALUES ($serverId, $userId, $itemId, $trackId, $artist, $title, $now)
                    """;
                var pServer = insert.Parameters.Add("$serverId", SqliteType.Text);
                var pUser = insert.Parameters.Add("$userId", SqliteType.Text);
                var pItem = insert.Parameters.Add("$itemId", SqliteType.Text);
                var pTrack = insert.Parameters.Add("$trackId", SqliteType.Integer);
                var pArtist = insert.Parameters.Add("$artist", SqliteType.Text);
                var pTitle = insert.Parameters.Add("$title", SqliteType.Text);
                var pNow = insert.Parameters.Add("$now", SqliteType.Text);
                pServer.Value = serverId;
                pUser.Value = userId;
                pNow.Value = now;
                foreach (var item in items)
                {
                    pItem.Value = item.ServerItemId;
                    pTrack.Value = (object?)item.TrackId ?? DBNull.Value;
                    pArtist.Value = item.Artist ?? string.Empty;
                    pTitle.Value = item.Title ?? string.Empty;
                    insert.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
    }

    public void SavePlaylistSnapshot(PlaylistSnapshotRecord snapshot)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO playlist_action_snapshots(
                    snapshot_id, server_id, action_type, mode, source_playlist_id,
                    source_playlist_name, target_playlist_id, target_playlist_name,
                    previous_tracks_json, new_tracks_json, undone, created_at, undone_at)
                VALUES ($id, $serverId, $actionType, $mode, $srcId, $srcName,
                    $tgtId, $tgtName, $prevJson, $newJson, $undone, $createdAt, $undoneAt)
                """;
            cmd.Parameters.AddWithValue("$id", snapshot.SnapshotId);
            cmd.Parameters.AddWithValue("$serverId", snapshot.ServerId);
            cmd.Parameters.AddWithValue("$actionType", snapshot.ActionType);
            cmd.Parameters.AddWithValue("$mode", snapshot.Mode);
            cmd.Parameters.AddWithValue("$srcId", snapshot.SourcePlaylistId);
            cmd.Parameters.AddWithValue("$srcName", snapshot.SourcePlaylistName);
            cmd.Parameters.AddWithValue("$tgtId", (object?)snapshot.TargetPlaylistId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tgtName", snapshot.TargetPlaylistName);
            cmd.Parameters.AddWithValue("$prevJson", snapshot.PreviousTracksJson);
            cmd.Parameters.AddWithValue("$newJson", snapshot.NewTracksJson);
            cmd.Parameters.AddWithValue("$undone", snapshot.Undone ? 1 : 0);
            cmd.Parameters.AddWithValue("$createdAt", snapshot.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$undoneAt", snapshot.UndoneAt?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public PlaylistSnapshotRecord? GetPlaylistSnapshot(string snapshotId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT snapshot_id, server_id, action_type, mode, source_playlist_id,
                   source_playlist_name, target_playlist_id, target_playlist_name,
                   previous_tracks_json, new_tracks_json, undone, created_at, undone_at
            FROM playlist_action_snapshots
            WHERE snapshot_id = $id
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$id", snapshotId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadPlaylistSnapshot(reader) : null;
    }

    public IReadOnlyList<PlaylistSnapshotRecord> ListPlaylistSnapshots(int limit = 25)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT snapshot_id, server_id, action_type, mode, source_playlist_id,
                   source_playlist_name, target_playlist_id, target_playlist_name,
                   previous_tracks_json, new_tracks_json, undone, created_at, undone_at
            FROM playlist_action_snapshots
            ORDER BY created_at DESC
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        using var reader = cmd.ExecuteReader();
        var rows = new List<PlaylistSnapshotRecord>();
        while (reader.Read())
        {
            rows.Add(ReadPlaylistSnapshot(reader));
        }
        return rows;
    }

    public bool MarkPlaylistSnapshotUndone(string snapshotId)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE playlist_action_snapshots
                SET undone = 1, undone_at = $now
                WHERE snapshot_id = $id AND undone = 0
                """;
            cmd.Parameters.AddWithValue("$id", snapshotId);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void UpdatePlaylistSnapshotTargetId(string snapshotId, string targetPlaylistId)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE playlist_action_snapshots
                SET target_playlist_id = $targetId
                WHERE snapshot_id = $id
                """;
            cmd.Parameters.AddWithValue("$id", snapshotId);
            cmd.Parameters.AddWithValue("$targetId", targetPlaylistId);
            cmd.ExecuteNonQuery();
        }
    }

    public string QueuePluginAction(
        string serverId,
        string? snapshotId,
        string actionType,
        object payload)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        lock (_writeGate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO plugin_pending_actions(
                    id, server_id, snapshot_id, action_type, payload_json, status, created_at)
                VALUES ($id, $serverId, $snapshotId, $actionType, $payloadJson, 'pending', $now)
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$serverId", serverId);
            cmd.Parameters.AddWithValue("$snapshotId", (object?)snapshotId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$actionType", actionType);
            cmd.Parameters.AddWithValue("$payloadJson", json);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
        return id;
    }

    public bool HasPendingPluginAction(string serverId, string actionType)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT 1
            FROM plugin_pending_actions
            WHERE server_id = $serverId
              AND action_type = $actionType
              AND status IN ('pending', 'in_progress')
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$serverId", serverId);
        cmd.Parameters.AddWithValue("$actionType", actionType);
        return cmd.ExecuteScalar() is not null;
    }

    public IReadOnlyList<PluginPendingActionDto> ListPendingPluginActions(
        string serverId,
        TimeSpan? leaseDuration = null)
    {
        var nowOffset = DateTimeOffset.UtcNow;
        var now = nowOffset.ToString("O", CultureInfo.InvariantCulture);
        var leaseCutoff = nowOffset.Subtract(leaseDuration ?? TimeSpan.FromMinutes(5))
            .ToString("O", CultureInfo.InvariantCulture);

        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            var list = new List<PluginPendingActionDto>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    SELECT id, server_id, snapshot_id, action_type, payload_json, created_at
                    FROM plugin_pending_actions
                    WHERE server_id = $serverId
                      AND (
                        status = 'pending'
                        OR (status = 'in_progress' AND (claimed_at IS NULL OR claimed_at < $leaseCutoff))
                      )
                    ORDER BY created_at ASC
                    """;
                cmd.Parameters.AddWithValue("$serverId", serverId);
                cmd.Parameters.AddWithValue("$leaseCutoff", leaseCutoff);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    object payload;
                    try
                    {
                        payload = JsonSerializer.Deserialize<JsonElement>(reader.GetString(4));
                    }
                    catch (JsonException)
                    {
                        payload = new { raw = reader.GetString(4) };
                    }
                    list.Add(new PluginPendingActionDto
                    {
                        Id = reader.GetString(0),
                        ServerId = reader.GetString(1),
                        SnapshotId = reader.IsDBNull(2) ? null : reader.GetString(2),
                        ActionType = reader.GetString(3),
                        Payload = payload,
                        Status = "in_progress",
                        CreatedAt = ParseTime(reader.GetString(5)),
                    });
                }
            }

            if (list.Count > 0)
            {
                using var claim = connection.CreateCommand();
                claim.Transaction = tx;
                claim.CommandText = """
                    UPDATE plugin_pending_actions
                    SET status = 'in_progress', claimed_at = $now
                    WHERE id = $id AND server_id = $serverId
                    """;
                var pNow = claim.Parameters.Add("$now", SqliteType.Text);
                var pId = claim.Parameters.Add("$id", SqliteType.Text);
                var pServer = claim.Parameters.Add("$serverId", SqliteType.Text);
                pNow.Value = now;
                pServer.Value = serverId;
                foreach (var item in list)
                {
                    pId.Value = item.Id;
                    claim.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return list;
        }
    }

    public int CancelPendingActionsForSnapshot(string snapshotId)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (_writeGate)
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE plugin_pending_actions
                SET status = 'cancelled', completed_at = $now
                WHERE snapshot_id = $snapshotId AND status = 'pending'
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$snapshotId", snapshotId);
            return cmd.ExecuteNonQuery();
        }
    }

    public bool CompletePluginAction(
        string serverId,
        string actionId,
        bool ok,
        string? targetPlaylistId,
        string? error,
        out string? snapshotId)
    {
        snapshotId = null;
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            string? actionType = null;
            using (var read = connection.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = """
                    SELECT snapshot_id, action_type FROM plugin_pending_actions
                    WHERE id = $id AND server_id = $serverId
                    LIMIT 1
                    """;
                read.Parameters.AddWithValue("$id", actionId);
                read.Parameters.AddWithValue("$serverId", serverId);
                using var reader = read.ExecuteReader();
                if (!reader.Read())
                {
                    return false;
                }
                snapshotId = reader.IsDBNull(0) ? null : reader.GetString(0);
                actionType = reader.IsDBNull(1) ? null : reader.GetString(1);
            }

            using (var update = connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE plugin_pending_actions
                    SET status = $status, error = $error, completed_at = $now
                    WHERE id = $id AND server_id = $serverId
                    """;
                update.Parameters.AddWithValue("$status", ok ? "completed" : "failed");
                update.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
                update.Parameters.AddWithValue("$now", now);
                update.Parameters.AddWithValue("$id", actionId);
                update.Parameters.AddWithValue("$serverId", serverId);
                update.ExecuteNonQuery();
            }

            if (ok && !string.IsNullOrWhiteSpace(snapshotId) && !string.IsNullOrWhiteSpace(targetPlaylistId))
            {
                string? oldTargetId = null;
                var targetName = string.Empty;
                var undone = false;
                using (var readSnap = connection.CreateCommand())
                {
                    readSnap.Transaction = tx;
                    readSnap.CommandText = """
                        SELECT target_playlist_id, target_playlist_name, undone
                        FROM playlist_action_snapshots
                        WHERE snapshot_id = $snapshotId
                        LIMIT 1
                        """;
                    readSnap.Parameters.AddWithValue("$snapshotId", snapshotId);
                    using var snapReader = readSnap.ExecuteReader();
                    if (snapReader.Read())
                    {
                        oldTargetId = snapReader.IsDBNull(0) ? null : snapReader.GetString(0);
                        targetName = snapReader.GetString(1);
                        undone = snapReader.GetInt32(2) != 0;
                    }
                }

                using (var snap = connection.CreateCommand())
                {
                    snap.Transaction = tx;
                    snap.CommandText = """
                        UPDATE playlist_action_snapshots
                        SET target_playlist_id = $targetId
                        WHERE snapshot_id = $snapshotId
                        """;
                    snap.Parameters.AddWithValue("$targetId", targetPlaylistId);
                    snap.Parameters.AddWithValue("$snapshotId", snapshotId);
                    snap.ExecuteNonQuery();
                }

                if (undone && string.Equals(actionType, "create_playlist", StringComparison.Ordinal))
                {
                    foreach (var staleId in new[] { oldTargetId, targetPlaylistId }
                                 .Where(s => !string.IsNullOrWhiteSpace(s))
                                 .Distinct(StringComparer.Ordinal))
                    {
                        DeletePlaylistInTransaction(connection, tx, serverId, staleId!);
                    }

                    using var qCmd = connection.CreateCommand();
                    qCmd.Transaction = tx;
                    qCmd.CommandText = """
                        INSERT INTO plugin_pending_actions(
                            id, server_id, snapshot_id, action_type, payload_json, status, created_at)
                        VALUES ($id, $serverId, $snapshotId, 'delete_playlist', $payloadJson, 'pending', $now)
                        """;
                    qCmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                    qCmd.Parameters.AddWithValue("$serverId", serverId);
                    qCmd.Parameters.AddWithValue("$snapshotId", snapshotId);
                    qCmd.Parameters.AddWithValue("$payloadJson", JsonSerializer.Serialize(new
                    {
                        snapshotId,
                        playlistId = targetPlaylistId,
                        name = targetName,
                    }, JsonOptions));
                    qCmd.Parameters.AddWithValue("$now", now);
                    qCmd.ExecuteNonQuery();
                }
                else if (!string.IsNullOrWhiteSpace(oldTargetId)
                         && !string.Equals(oldTargetId, targetPlaylistId, StringComparison.Ordinal))
                {
                    RekeyServerPlaylistInTransaction(connection, tx, serverId, oldTargetId, targetPlaylistId);
                }
            }
            tx.Commit();
            return true;
        }
    }

    private static void DeletePlaylistInTransaction(
        SqliteConnection connection,
        SqliteTransaction tx,
        string serverId,
        string playlistId)
    {
        using (var delTracks = connection.CreateCommand())
        {
            delTracks.Transaction = tx;
            delTracks.CommandText = """
                DELETE FROM server_playlist_tracks
                WHERE server_id = $serverId AND playlist_id = $playlistId
                """;
            delTracks.Parameters.AddWithValue("$serverId", serverId);
            delTracks.Parameters.AddWithValue("$playlistId", playlistId);
            delTracks.ExecuteNonQuery();
        }
        using (var delPl = connection.CreateCommand())
        {
            delPl.Transaction = tx;
            delPl.CommandText = """
                DELETE FROM server_playlists
                WHERE server_id = $serverId AND playlist_id = $playlistId
                """;
            delPl.Parameters.AddWithValue("$serverId", serverId);
            delPl.Parameters.AddWithValue("$playlistId", playlistId);
            delPl.ExecuteNonQuery();
        }
    }

    private static void RekeyServerPlaylistInTransaction(
        SqliteConnection connection,
        SqliteTransaction tx,
        string serverId,
        string oldPlaylistId,
        string newPlaylistId)
    {
        using var check = connection.CreateCommand();
        check.Transaction = tx;
        check.CommandText = """
            SELECT 1 FROM server_playlists
            WHERE server_id = $serverId AND playlist_id = $oldId
            LIMIT 1
            """;
        check.Parameters.AddWithValue("$serverId", serverId);
        check.Parameters.AddWithValue("$oldId", oldPlaylistId);
        if (check.ExecuteScalar() is null)
        {
            return;
        }

        DeletePlaylistInTransaction(connection, tx, serverId, newPlaylistId);

        using (var upPl = connection.CreateCommand())
        {
            upPl.Transaction = tx;
            upPl.CommandText = """
                UPDATE server_playlists
                SET playlist_id = $newId
                WHERE server_id = $serverId AND playlist_id = $oldId
                """;
            upPl.Parameters.AddWithValue("$newId", newPlaylistId);
            upPl.Parameters.AddWithValue("$serverId", serverId);
            upPl.Parameters.AddWithValue("$oldId", oldPlaylistId);
            upPl.ExecuteNonQuery();
        }

        using (var upTracks = connection.CreateCommand())
        {
            upTracks.Transaction = tx;
            upTracks.CommandText = """
                UPDATE server_playlist_tracks
                SET playlist_id = $newId
                WHERE server_id = $serverId AND playlist_id = $oldId
                """;
            upTracks.Parameters.AddWithValue("$newId", newPlaylistId);
            upTracks.Parameters.AddWithValue("$serverId", serverId);
            upTracks.Parameters.AddWithValue("$oldId", oldPlaylistId);
            upTracks.ExecuteNonQuery();
        }
    }

    private static PlaylistSnapshotRecord ReadPlaylistSnapshot(SqliteDataReader reader) => new()
    {
        SnapshotId = reader.GetString(0),
        ServerId = reader.GetString(1),
        ActionType = reader.GetString(2),
        Mode = reader.GetString(3),
        SourcePlaylistId = reader.GetString(4),
        SourcePlaylistName = reader.GetString(5),
        TargetPlaylistId = reader.IsDBNull(6) ? null : reader.GetString(6),
        TargetPlaylistName = reader.GetString(7),
        PreviousTracksJson = reader.GetString(8),
        NewTracksJson = reader.GetString(9),
        Undone = reader.GetInt32(10) != 0,
        CreatedAt = ParseTime(reader.GetString(11)),
        UndoneAt = reader.IsDBNull(12) ? null : ParseTime(reader.GetString(12)),
    };

    public int AddListeningEventsBatch(IReadOnlyList<ListeningEventRecord> items)
    {
        if (items.Count == 0)
        {
            return 0;
        }
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();

            using var dedupCmd = connection.CreateCommand();
            dedupCmd.Transaction = tx;
            dedupCmd.CommandText = """
                SELECT 1 FROM listening_events
                WHERE track_id = $track AND started_at BETWEEN $from AND $to
                LIMIT 1
                """;
            var pDedupTrack = dedupCmd.Parameters.Add("$track", SqliteType.Integer);
            var pDedupFrom = dedupCmd.Parameters.Add("$from", SqliteType.Text);
            var pDedupTo = dedupCmd.Parameters.Add("$to", SqliteType.Text);

            using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO listening_events(
                    server_user_id, track_id, track_mbid, server_item_id, artist, title,
                    started_at, ended_at, listened_seconds, duration_seconds,
                    completion_ratio, event_type, hour_of_day, day_of_week, source,
                    artist_key, created_at, updated_at)
                VALUES ($serverUserId, $trackId, $trackMbid, $serverItemId, $artist, $title,
                    $startedAt, $endedAt, $listenedSeconds, $durationSeconds,
                    $completionRatio, $eventType, $hourOfDay, $dayOfWeek, $source,
                    $artistKey, $createdAt, $createdAt)
                """;
            var pUser = insertCmd.Parameters.Add("$serverUserId", SqliteType.Text);
            var pTrack = insertCmd.Parameters.Add("$trackId", SqliteType.Integer);
            var pMbid = insertCmd.Parameters.Add("$trackMbid", SqliteType.Text);
            var pItemId = insertCmd.Parameters.Add("$serverItemId", SqliteType.Text);
            var pArtist = insertCmd.Parameters.Add("$artist", SqliteType.Text);
            var pTitle = insertCmd.Parameters.Add("$title", SqliteType.Text);
            var pStarted = insertCmd.Parameters.Add("$startedAt", SqliteType.Text);
            var pEnded = insertCmd.Parameters.Add("$endedAt", SqliteType.Text);
            var pListened = insertCmd.Parameters.Add("$listenedSeconds", SqliteType.Integer);
            var pDuration = insertCmd.Parameters.Add("$durationSeconds", SqliteType.Integer);
            var pRatio = insertCmd.Parameters.Add("$completionRatio", SqliteType.Real);
            var pEvent = insertCmd.Parameters.Add("$eventType", SqliteType.Text);
            var pHour = insertCmd.Parameters.Add("$hourOfDay", SqliteType.Integer);
            var pDow = insertCmd.Parameters.Add("$dayOfWeek", SqliteType.Integer);
            var pSource = insertCmd.Parameters.Add("$source", SqliteType.Text);
            var pArtistKey = insertCmd.Parameters.Add("$artistKey", SqliteType.Text);
            var pCreated = insertCmd.Parameters.Add("$createdAt", SqliteType.Text);

            var inserted = 0;
            var batchSeen = new HashSet<(long TrackId, long WindowBucket)>();
            var window = TimeSpan.FromMinutes(2);
            foreach (var item in items)
            {
                if (item.TrackId is not { } trackId)
                {
                    continue;
                }
                var bucket = item.StartedAt.ToUnixTimeSeconds() / 120;
                if (!batchSeen.Add((trackId, bucket)))
                {
                    continue;
                }
                pDedupTrack.Value = trackId;
                pDedupFrom.Value = item.StartedAt.Subtract(window).ToString("O", CultureInfo.InvariantCulture);
                pDedupTo.Value = item.StartedAt.Add(window).ToString("O", CultureInfo.InvariantCulture);
                if (dedupCmd.ExecuteScalar() is not null)
                {
                    continue;
                }

                pUser.Value = (object?)item.ServerUserId ?? DBNull.Value;
                pTrack.Value = trackId;
                pMbid.Value = (object?)item.TrackMbid ?? DBNull.Value;
                pItemId.Value = (object?)item.ServerItemId ?? DBNull.Value;
                pArtist.Value = item.Artist;
                pTitle.Value = item.Title;
                pStarted.Value = item.StartedAt.ToString("O", CultureInfo.InvariantCulture);
                pEnded.Value = item.EndedAt?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value;
                pListened.Value = item.ListenedSeconds;
                pDuration.Value = (object?)item.DurationSeconds ?? DBNull.Value;
                pRatio.Value = item.CompletionRatio;
                pEvent.Value = item.EventType;
                pHour.Value = item.HourOfDay;
                pDow.Value = item.DayOfWeek;
                pSource.Value = item.Source;
                pArtistKey.Value = string.IsNullOrWhiteSpace(item.ArtistKey)
                    ? TextNormalizer.PrimaryArtistKey(item.Artist)
                    : item.ArtistKey;
                pCreated.Value = item.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
                insertCmd.ExecuteNonQuery();
                inserted++;
            }
            tx.Commit();
            return inserted;
        }
    }

    public long? GetListenBrainzWatermark(string username)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", $"listenbrainz.watermark.{username.Trim().ToLowerInvariant()}");
        var raw = command.ExecuteScalar() as string;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts) ? ts : null;
    }

    public void SaveListenBrainzWatermark(string username, long latestUnixSeconds)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO settings(key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            command.Parameters.AddWithValue("$key", $"listenbrainz.watermark.{username.Trim().ToLowerInvariant()}");
            command.Parameters.AddWithValue("$value", latestUnixSeconds.ToString(CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    public void UpsertDownloadRequest(DownloadRequestRecord record)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO download_requests(
                    id, server_id, track_id, track_mbid, isrc, artist, title,
                    target_playlist, remote_job_id, requested_at, bridge_status,
                    bridge_error, progress_percent, completed_at, appeared_in_library_at)
                VALUES ($id, $serverId, $trackId, $trackMbid, $isrc, $artist, $title,
                    $targetPlaylist, $remoteJobId, $requestedAt, $status,
                    $error, $progress, $completedAt, $appearedAt)
                ON CONFLICT(id) DO UPDATE SET
                    server_id = COALESCE(excluded.server_id, download_requests.server_id),
                    remote_job_id = COALESCE(excluded.remote_job_id, download_requests.remote_job_id),
                    bridge_status = excluded.bridge_status,
                    bridge_error = excluded.bridge_error,
                    progress_percent = excluded.progress_percent,
                    completed_at = COALESCE(download_requests.completed_at, excluded.completed_at),
                    appeared_in_library_at = COALESCE(download_requests.appeared_in_library_at, excluded.appeared_in_library_at)
                """;
            command.Parameters.AddWithValue("$id", record.Id);
            command.Parameters.AddWithValue("$serverId", (object?)record.ServerId ?? DBNull.Value);
            command.Parameters.AddWithValue("$trackId", (object?)record.TrackId ?? DBNull.Value);
            command.Parameters.AddWithValue("$trackMbid", (object?)record.TrackMbid ?? DBNull.Value);
            command.Parameters.AddWithValue("$isrc", (object?)record.Isrc ?? DBNull.Value);
            command.Parameters.AddWithValue("$artist", record.Artist);
            command.Parameters.AddWithValue("$title", record.Title);
            command.Parameters.AddWithValue("$targetPlaylist", (object?)record.TargetPlaylist ?? DBNull.Value);
            command.Parameters.AddWithValue("$remoteJobId", (object?)record.RemoteJobId ?? DBNull.Value);
            command.Parameters.AddWithValue("$requestedAt", record.RequestedAt.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$status", record.BridgeStatus);
            command.Parameters.AddWithValue("$error", (object?)record.BridgeError ?? DBNull.Value);
            command.Parameters.AddWithValue("$progress", record.ProgressPercent);
            command.Parameters.AddWithValue("$completedAt", record.CompletedAt?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("$appearedAt", record.AppearedInLibraryAt?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public void UpdateDownloadRequestProgress(
        string id,
        string? remoteJobId,
        string bridgeStatus,
        string? bridgeError,
        int progressPercent,
        DateTimeOffset? completedAt)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE download_requests
                SET remote_job_id = COALESCE($remoteJobId, remote_job_id),
                    bridge_status = $status,
                    bridge_error = $error,
                    progress_percent = $progress,
                    completed_at = COALESCE(completed_at, $completedAt)
                WHERE id = $id
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$remoteJobId", (object?)remoteJobId ?? DBNull.Value);
            command.Parameters.AddWithValue("$status", bridgeStatus);
            command.Parameters.AddWithValue("$error", (object?)bridgeError ?? DBNull.Value);
            command.Parameters.AddWithValue("$progress", Math.Clamp(progressPercent, 0, 100));
            command.Parameters.AddWithValue("$completedAt", completedAt?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<DownloadRequestRecord> ListRecentDownloadRequests(int limit = 50)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, server_id, track_id, track_mbid, isrc, artist, title,
                   target_playlist, remote_job_id, requested_at, bridge_status,
                   bridge_error, progress_percent, completed_at, appeared_in_library_at
            FROM download_requests
            ORDER BY requested_at DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        using var reader = command.ExecuteReader();
        var list = new List<DownloadRequestRecord>();
        while (reader.Read())
        {
            list.Add(new DownloadRequestRecord
            {
                Id = reader.GetString(0),
                ServerId = reader.IsDBNull(1) ? null : reader.GetString(1),
                TrackId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                TrackMbid = reader.IsDBNull(3) ? null : reader.GetString(3),
                Isrc = reader.IsDBNull(4) ? null : reader.GetString(4),
                Artist = reader.GetString(5),
                Title = reader.GetString(6),
                TargetPlaylist = reader.IsDBNull(7) ? null : reader.GetString(7),
                RemoteJobId = reader.IsDBNull(8) ? null : reader.GetString(8),
                RequestedAt = ParseTime(reader.GetString(9)),
                BridgeStatus = reader.GetString(10),
                BridgeError = reader.IsDBNull(11) ? null : reader.GetString(11),
                ProgressPercent = reader.GetInt32(12),
                CompletedAt = reader.IsDBNull(13) ? null : ParseTime(reader.GetString(13)),
                AppearedInLibraryAt = reader.IsDBNull(14) ? null : ParseTime(reader.GetString(14)),
            });
        }
        return list;
    }

    public int MarkAppearedDownloadRequests(DateTimeOffset now)
    {
        var pending = ListRecentDownloadRequests(200)
            .Where(r => string.Equals(r.BridgeStatus, "completed", StringComparison.OrdinalIgnoreCase)
                        && r.AppearedInLibraryAt is null)
            .ToList();
        if (pending.Count == 0)
        {
            return 0;
        }

        var updated = 0;
        lock (_writeGate)
        {
            using var connection = Open();
            using var mapCmd = connection.CreateCommand();
            mapCmd.CommandText = "SELECT server_id, track_id, recording_mbid, isrc, artist, title FROM server_library_map";
            var libraryRows = new List<(string ServerId, long? TrackId, string? Mbid, string? Isrc, string ArtistKey, string TitleKey)>();
            using (var reader = mapCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    libraryRows.Add((
                        reader.GetString(0),
                        reader.IsDBNull(1) ? null : reader.GetInt64(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        TextNormalizer.PrimaryArtistKey(reader.GetString(4)),
                        TextNormalizer.Normalize(reader.GetString(5))));
                }
            }
            if (libraryRows.Count == 0)
            {
                return 0;
            }

            var nowText = now.ToString("O", CultureInfo.InvariantCulture);
            using var updateCmd = connection.CreateCommand();
            updateCmd.CommandText = "UPDATE download_requests SET appeared_in_library_at = $at WHERE id = $id";
            var pAt = updateCmd.Parameters.Add("$at", SqliteType.Text);
            var pId = updateCmd.Parameters.Add("$id", SqliteType.Text);

            foreach (var req in pending)
            {
                var reqArtist = TextNormalizer.PrimaryArtistKey(req.Artist);
                var reqTitle = TextNormalizer.Normalize(req.Title);
                var found = libraryRows.Any(lib =>
                    (string.IsNullOrWhiteSpace(req.ServerId) || string.Equals(lib.ServerId, req.ServerId, StringComparison.Ordinal))
                    && ((req.TrackId is not null && lib.TrackId == req.TrackId)
                        || (!string.IsNullOrWhiteSpace(req.TrackMbid) && string.Equals(lib.Mbid, req.TrackMbid, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(req.Isrc) && string.Equals(lib.Isrc, req.Isrc, StringComparison.OrdinalIgnoreCase))
                        || (reqArtist.Length > 0 && reqTitle.Length > 0 && lib.ArtistKey == reqArtist
                            && (lib.TitleKey == reqTitle
                                || (reqTitle.Length >= 5 && lib.TitleKey.StartsWith(reqTitle + " ", StringComparison.Ordinal))
                                || (lib.TitleKey.Length >= 5 && reqTitle.StartsWith(lib.TitleKey + " ", StringComparison.Ordinal))))));
                if (found)
                {
                    pAt.Value = nowText;
                    pId.Value = req.Id;
                    updateCmd.ExecuteNonQuery();
                    updated++;
                }
            }
        }
        return updated;
    }

    public IReadOnlyDictionary<long, double> GetServerLibraryBpms(string? serverId = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = string.IsNullOrWhiteSpace(serverId)
            ? """
              SELECT track_id, bpm
              FROM server_library_map
              WHERE track_id IS NOT NULL AND bpm IS NOT NULL
              """
            : """
              SELECT track_id, bpm
              FROM server_library_map
              WHERE server_id = $serverId AND track_id IS NOT NULL AND bpm IS NOT NULL
              """;
        if (!string.IsNullOrWhiteSpace(serverId))
        {
            command.Parameters.AddWithValue("$serverId", serverId);
        }
        using var reader = command.ExecuteReader();
        var map = new Dictionary<long, double>();
        while (reader.Read())
        {
            var trackId = reader.GetInt64(0);
            var bpm = reader.GetDouble(1);
            if (!map.ContainsKey(trackId) && BpmMatcher.IsValidBpm(bpm))
            {
                map[trackId] = bpm;
            }
        }
        return map;
    }

    public IReadOnlyDictionary<string, double> GetServerLibraryBpmsByItemId(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return new Dictionary<string, double>(StringComparer.Ordinal);
        }
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT server_item_id, bpm
            FROM server_library_map
            WHERE server_id = $serverId AND bpm IS NOT NULL
            """;
        command.Parameters.AddWithValue("$serverId", serverId);
        using var reader = command.ExecuteReader();
        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var itemId = reader.GetString(0);
            var bpm = reader.GetDouble(1);
            if (BpmMatcher.IsValidBpm(bpm))
            {
                map[itemId] = bpm;
            }
        }
        return map;
    }

    public IReadOnlyDictionary<string, BpmCacheEntry> GetCachedBpms(
        IEnumerable<string> cacheKeys,
        DateTimeOffset? now = null)
    {
        var keys = cacheKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var result = new Dictionary<string, BpmCacheEntry>(StringComparer.Ordinal);
        if (keys.Length == 0)
        {
            return result;
        }

        var cutoff = (now ?? DateTimeOffset.UtcNow).AddDays(-7);
        using var connection = Open();
        foreach (var chunk in keys.Chunk(400))
        {
            using var command = connection.CreateCommand();
            var placeholders = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                placeholders[i] = "$k" + i;
                command.Parameters.AddWithValue(placeholders[i], chunk[i]);
            }
            command.CommandText = $"""
                SELECT cache_key, track_id, recording_mbid, isrc, bpm, source, confidence, checked_at
                FROM track_bpm_cache
                WHERE cache_key IN ({string.Join(',', placeholders)})
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                var bpm = reader.IsDBNull(4) ? (double?)null : reader.GetDouble(4);
                var checkedAt = ParseTime(reader.GetString(7));
                if (bpm is null && checkedAt < cutoff)
                {
                    continue;
                }
                result[key] = new BpmCacheEntry(
                    key,
                    reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    bpm,
                    reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetDouble(6),
                    checkedAt);
            }
        }
        return result;
    }

    public void UpsertCachedBpms(IEnumerable<BpmCacheEntry> entries)
    {
        var list = entries.Where(e => !string.IsNullOrWhiteSpace(e.CacheKey)).ToList();
        if (list.Count == 0)
        {
            return;
        }
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO track_bpm_cache(
                    cache_key, track_id, recording_mbid, isrc, bpm, source, confidence, checked_at)
                VALUES ($key, $trackId, $mbid, $isrc, $bpm, $source, $conf, $checkedAt)
                ON CONFLICT(cache_key) DO UPDATE SET
                    track_id = COALESCE(excluded.track_id, track_bpm_cache.track_id),
                    recording_mbid = COALESCE(excluded.recording_mbid, track_bpm_cache.recording_mbid),
                    isrc = COALESCE(excluded.isrc, track_bpm_cache.isrc),
                    bpm = excluded.bpm,
                    source = excluded.source,
                    confidence = excluded.confidence,
                    checked_at = excluded.checked_at
                """;
            var pKey = command.Parameters.Add("$key", SqliteType.Text);
            var pTrackId = command.Parameters.Add("$trackId", SqliteType.Integer);
            var pMbid = command.Parameters.Add("$mbid", SqliteType.Text);
            var pIsrc = command.Parameters.Add("$isrc", SqliteType.Text);
            var pBpm = command.Parameters.Add("$bpm", SqliteType.Real);
            var pSource = command.Parameters.Add("$source", SqliteType.Text);
            var pConf = command.Parameters.Add("$conf", SqliteType.Real);
            var pAt = command.Parameters.Add("$checkedAt", SqliteType.Text);

            foreach (var entry in list)
            {
                pKey.Value = entry.CacheKey;
                pTrackId.Value = (object?)entry.TrackId ?? DBNull.Value;
                pMbid.Value = (object?)entry.RecordingMbid ?? DBNull.Value;
                pIsrc.Value = (object?)entry.Isrc ?? DBNull.Value;
                pBpm.Value = entry.Bpm is { } b && BpmMatcher.IsValidBpm(b) ? b : DBNull.Value;
                pSource.Value = entry.Source;
                pConf.Value = (object?)entry.Confidence ?? DBNull.Value;
                pAt.Value = entry.CheckedAt.ToString("O", CultureInfo.InvariantCulture);
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
}
