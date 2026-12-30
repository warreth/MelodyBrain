using System.Globalization;
using System.Text.Json;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Listening;
using Microsoft.Data.Sqlite;

namespace MelodyBrain.Api.Configuration;

public sealed class AppSettings
{
    public string DownloaderProvider { get; set; } = "none";
    public string? DownloaderUrl { get; set; } = "http://melodybridge:3333";
    public string? DownloaderPublicUrl { get; set; } = "http://localhost:3333";
    public bool DownloaderAutoDetected { get; set; }
    public bool DownloaderUserDisabled { get; set; }
    public string DownloadFormat { get; set; } = "default";
    public string DownloadTarget { get; set; } = "discovery";
    public string DownloadTargetPlaylist { get; set; } = "downloads";
    public string ModelTier { get; set; } = "lite";
    public string UpdateChannel { get; set; } = "beta";
    public bool PersonalizationEnabled { get; set; } = true;
    public bool TrackingEnabled { get; set; } = true;
    public int EarlySkipSeconds { get; set; } = 3;
    public bool TimeOfDayAwareness { get; set; } = true;
    public string RerankerPreset { get; set; } = "balanced";
    public int FamiliarityMix { get; set; } = 60;
    public bool AutoPrefetchMissing { get; set; }
    public int AutoPrefetchDailyLimit { get; set; } = 20;
    public bool SmartQueueEnabled { get; set; }
    public int SmartQueueTriggerPercent { get; set; } = 50;
    public int SmartQueueBatchSize { get; set; } = 4;
    public int SmartQueueFamiliarityMix { get; set; } = 50;
    public bool SmartShuffleLiveEnabled { get; set; }
    public int SmartShuffleInsertEvery { get; set; } = 3;
    public int? SmartShuffleInsertInterval { get; set; }
    public int SmartShuffleFamiliarityMix { get; set; } = 60;
    public string? ListenBrainzUsername { get; set; }
    public string? ListenBrainzToken { get; set; }
    public bool ClearListenBrainzToken { get; set; }
    public bool ListenBrainzIncremental { get; set; } = true;
    public bool ListenBrainzAutoSyncEnabled { get; set; }
    public int ListenBrainzSyncIntervalHours { get; set; } = 24;
    public DateTimeOffset? ListenBrainzLastSyncedAt { get; set; }
    public bool AutoRefreshAfterDownload { get; set; } = true;
}

public sealed class SettingsResponse
{
    public string DownloaderProvider { get; init; } = "none";
    public string? DownloaderUrl { get; init; }
    public string? DownloaderPublicUrl { get; init; }
    public bool DownloaderAutoDetected { get; init; }
    public string DownloadFormat { get; init; } = "default";
    public string DownloadTarget { get; init; } = "discovery";
    public string DownloadTargetPlaylist { get; init; } = "downloads";
    public string ModelTier { get; init; } = "lite";
    public string UpdateChannel { get; init; } = "beta";
    public bool PersonalizationEnabled { get; init; } = true;
    public bool TrackingEnabled { get; init; } = true;
    public int EarlySkipSeconds { get; init; } = 3;
    public bool TimeOfDayAwareness { get; init; } = true;
    public string RerankerPreset { get; init; } = "balanced";
    public int FamiliarityMix { get; init; } = 60;
    public bool AutoPrefetchMissing { get; init; }
    public int AutoPrefetchDailyLimit { get; init; } = 20;
    public bool SmartQueueEnabled { get; init; }
    public int SmartQueueTriggerPercent { get; init; } = 50;
    public int SmartQueueBatchSize { get; init; } = 4;
    public int SmartQueueFamiliarityMix { get; init; } = 50;
    public bool SmartShuffleLiveEnabled { get; init; }
    public int SmartShuffleInsertEvery { get; init; } = 3;
    public int SmartShuffleInsertInterval { get; init; } = 3;
    public int SmartShuffleFamiliarityMix { get; init; } = 60;
    public string? ListenBrainzUsername { get; init; }
    public bool HasListenBrainzToken { get; init; }
    public string? ListenBrainzTokenHint { get; init; }
    public bool ListenBrainzIncremental { get; init; } = true;
    public bool ListenBrainzAutoSyncEnabled { get; init; }
    public int ListenBrainzSyncIntervalHours { get; init; } = 24;
    public DateTimeOffset? ListenBrainzLastSyncedAt { get; init; }
    public bool AutoRefreshAfterDownload { get; init; } = true;

    private static string? MaskToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        if (clean.StartsWith("Token ", StringComparison.OrdinalIgnoreCase))
            clean = clean[6..].Trim();
        if (clean.Length <= 6) return "saved";
        return $"...{clean[^4..]}";
    }

    public static SettingsResponse From(AppSettings settings) => new()
    {
        DownloaderProvider = settings.DownloaderProvider,
        DownloaderUrl = settings.DownloaderUrl,
        DownloaderPublicUrl = settings.DownloaderPublicUrl,
        DownloaderAutoDetected = settings.DownloaderAutoDetected,
        DownloadFormat = settings.DownloadFormat,
        DownloadTarget = settings.DownloadTarget,
        DownloadTargetPlaylist = settings.DownloadTargetPlaylist,
        ModelTier = settings.ModelTier,
        UpdateChannel = settings.UpdateChannel,
        PersonalizationEnabled = settings.PersonalizationEnabled,
        TrackingEnabled = settings.TrackingEnabled,
        EarlySkipSeconds = settings.EarlySkipSeconds,
        TimeOfDayAwareness = settings.TimeOfDayAwareness,
        RerankerPreset = settings.RerankerPreset,
        FamiliarityMix = settings.FamiliarityMix,
        AutoPrefetchMissing = settings.AutoPrefetchMissing,
        AutoPrefetchDailyLimit = settings.AutoPrefetchDailyLimit,
        SmartQueueEnabled = settings.SmartQueueEnabled,
        SmartQueueTriggerPercent = settings.SmartQueueTriggerPercent,
        SmartQueueBatchSize = settings.SmartQueueBatchSize,
        SmartQueueFamiliarityMix = settings.SmartQueueFamiliarityMix,
        SmartShuffleLiveEnabled = settings.SmartShuffleLiveEnabled,
        SmartShuffleInsertEvery = settings.SmartShuffleInsertEvery,
        SmartShuffleInsertInterval = settings.SmartShuffleInsertEvery,
        SmartShuffleFamiliarityMix = settings.SmartShuffleFamiliarityMix,
        ListenBrainzUsername = settings.ListenBrainzUsername,
        HasListenBrainzToken = !string.IsNullOrWhiteSpace(settings.ListenBrainzToken),
        ListenBrainzTokenHint = MaskToken(settings.ListenBrainzToken),
        ListenBrainzIncremental = settings.ListenBrainzIncremental,
        ListenBrainzAutoSyncEnabled = settings.ListenBrainzAutoSyncEnabled,
        ListenBrainzSyncIntervalHours = Math.Clamp(settings.ListenBrainzSyncIntervalHours <= 0 ? 24 : settings.ListenBrainzSyncIntervalHours, 1, 168),
        ListenBrainzLastSyncedAt = settings.ListenBrainzLastSyncedAt,
        AutoRefreshAfterDownload = settings.AutoRefreshAfterDownload,
    };
}

public sealed record LibraryMatch(
    string Provider,
    string ServerTrackId,
    long? TrackId,
    string? RecordingMbid,
    string? Isrc,
    string Artist,
    string Title,
    string? Album,
    string? Path,
    DateTimeOffset UpdatedAt);

public sealed record LibraryStatus(
    string Provider,
    int Matched,
    int Total,
    DateTimeOffset? UpdatedAt);

public sealed class DownloadJobRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public long? TrackId { get; set; }
    public string? RecordingMbid { get; set; }
    public string? Isrc { get; set; }
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int? DurationSeconds { get; set; }
    public string Format { get; set; } = "default";
    public string Target { get; set; } = "discovery";
    public string TargetPlaylist { get; set; } = "downloads";
    public string Source { get; set; } = "user";
    public string Priority { get; set; } = "normal";
    public string Status { get; set; } = "queued";
    public string? Path { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AppConfigUnavailableException : Exception
{
    public AppConfigUnavailableException(string path, string reason, Exception? inner = null)
        : base($"MelodyBrain cannot open its settings database at '{path}'. {reason}", inner)
    {
        DatabasePath = path;
    }

    public string DatabasePath { get; }
}

public sealed partial class AppConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly object _writeGate = new();

    public AppConfigStore(string path)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        var directory = System.IO.Path.GetDirectoryName(fullPath) ?? ".";
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or NotSupportedException
                                          or ArgumentException)
        {
            throw new AppConfigUnavailableException(fullPath,
                $"The data folder '{directory}' is not writable. Check its owner and permissions.", exception);
        }

        _connectionString =
            $"Data Source={fullPath};Cache=Shared;Pooling=True;Default Timeout=30";
        try
        {
            Initialize();
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 14)
        {
            throw new AppConfigUnavailableException(fullPath,
                "SQLite could not open the file. The data folder is not writable by the container user.", exception);
        }
    }

    public bool HasRecentDownloadJob(
        long? trackId,
        string? recordingMbid,
        string artist,
        string title)
    {
        var completedCutoff = DateTimeOffset.UtcNow.AddDays(-14).ToString("O", CultureInfo.InvariantCulture);
        var failedCutoff = DateTimeOffset.UtcNow.AddHours(-24).ToString("O", CultureInfo.InvariantCulture);
        var normArtist = (artist ?? string.Empty).Trim().ToLowerInvariant();
        var normTitle = (title ?? string.Empty).Trim().ToLowerInvariant();

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1
            FROM download_jobs
            WHERE (
                status IN ('queued', 'downloading')
                OR (status = 'completed' AND updated_at >= $completedCutoff)
                OR (status = 'failed' AND updated_at >= $failedCutoff)
            )
            AND (
                ($trackId IS NOT NULL AND track_id = $trackId)
                OR ($mbid IS NOT NULL AND lower(recording_mbid) = lower($mbid))
                OR ($artist != '' AND $title != '' AND lower(trim(artist)) = $artist AND lower(trim(title)) = $title)
            )
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$completedCutoff", completedCutoff);
        command.Parameters.AddWithValue("$failedCutoff", failedCutoff);
        command.Parameters.AddWithValue("$trackId", (object?)trackId ?? DBNull.Value);
        command.Parameters.AddWithValue("$mbid", string.IsNullOrWhiteSpace(recordingMbid) ? DBNull.Value : recordingMbid.Trim());
        command.Parameters.AddWithValue("$artist", normArtist);
        command.Parameters.AddWithValue("$title", normTitle);
        return command.ExecuteScalar() is not null;
    }

    public HashSet<long> GetRecentlyAutoDownloadedTrackIds(DateTimeOffset since, string? userId = null)
    {
        var jobCreatedByTrack = new Dictionary<long, DateTimeOffset>();
        using var connection = Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT dj.track_id, dj.created_at, dj.updated_at
                FROM download_jobs dj
                LEFT JOIN download_requests dr ON dr.id = dj.id
                WHERE dj.track_id IS NOT NULL
                  AND dj.source IN ('autoplay', 'smart_shuffle', 'automation', 'user')
                  AND (dj.status = 'completed' OR dr.bridge_status = 'completed')
                  AND (dj.updated_at >= $since OR (dr.completed_at IS NOT NULL AND dr.completed_at >= $since))
                """;
            command.Parameters.AddWithValue("$since", since.ToString("O", CultureInfo.InvariantCulture));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                var trackId = reader.GetInt64(0);
                var created = reader.IsDBNull(1) ? since : ParseTime(reader.GetString(1));
                var updated = reader.IsDBNull(2) ? created : ParseTime(reader.GetString(2));
                var baseline = created != DateTimeOffset.MinValue ? created : updated;
                if (!jobCreatedByTrack.TryGetValue(trackId, out var existing) || baseline > existing)
                {
                    jobCreatedByTrack[trackId] = baseline;
                }
            }
        }

        if (jobCreatedByTrack.Count == 0)
        {
            return new HashSet<long>();
        }

        var filterUser = !string.IsNullOrWhiteSpace(userId)
            && !string.Equals(userId.Trim(), "default", StringComparison.OrdinalIgnoreCase)
            ? userId.Trim()
            : null;

        // Exclude auto-downloaded tracks that have already been played since they were queued.
        var playedTrackIds = new HashSet<long>();
        var trackIds = jobCreatedByTrack.Keys.ToList();
        foreach (var chunk in trackIds.Chunk(400))
        {
            using var playedCmd = connection.CreateCommand();
            var placeholders = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                placeholders[i] = "$t" + i;
                playedCmd.Parameters.AddWithValue(placeholders[i], chunk[i]);
            }
            playedCmd.CommandText = $"""
                SELECT track_id, server_user_id, started_at
                FROM listening_events
                WHERE track_id IN ({string.Join(',', placeholders)})
                """;
            using var reader = playedCmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                var tid = reader.GetInt64(0);
                var evUser = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (filterUser is not null
                    && !string.IsNullOrWhiteSpace(evUser)
                    && !string.Equals(evUser.Trim(), filterUser, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var startedAt = reader.IsDBNull(2) ? DateTimeOffset.MinValue : ParseTime(reader.GetString(2));
                if (jobCreatedByTrack.TryGetValue(tid, out var dlBaseline) && startedAt >= dlBaseline)
                {
                    playedTrackIds.Add(tid);
                }
            }
        }

        var ids = new HashSet<long>();
        foreach (var tid in jobCreatedByTrack.Keys)
        {
            if (!playedTrackIds.Contains(tid))
            {
                ids.Add(tid);
            }
        }
        return ids;
    }

    public string DatabasePath => new SqliteConnectionStringBuilder(_connectionString).DataSource;

    private void Initialize()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS library_tracks (
                provider TEXT NOT NULL,
                server_track_id TEXT NOT NULL,
                track_id INTEGER,
                recording_mbid TEXT,
                isrc TEXT,
                artist TEXT NOT NULL,
                title TEXT NOT NULL,
                album TEXT,
                path TEXT,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (provider, server_track_id)
            );
            CREATE INDEX IF NOT EXISTS idx_library_track_id ON library_tracks(track_id);
            CREATE TABLE IF NOT EXISTS download_jobs (
                id TEXT PRIMARY KEY,
                track_id INTEGER,
                recording_mbid TEXT,
                isrc TEXT,
                artist TEXT NOT NULL,
                title TEXT NOT NULL,
                duration_seconds INTEGER,
                format TEXT NOT NULL,
                target TEXT NOT NULL,
                target_playlist TEXT,
                source TEXT NOT NULL DEFAULT 'user',
                priority TEXT NOT NULL DEFAULT 'normal',
                status TEXT NOT NULL,
                path TEXT,
                error TEXT,
                attempts INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_download_jobs_status_updated
                ON download_jobs(status, updated_at);
            CREATE TABLE IF NOT EXISTS listening_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                server_user_id TEXT,
                track_id INTEGER,
                track_mbid TEXT,
                server_item_id TEXT,
                artist TEXT NOT NULL,
                title TEXT NOT NULL,
                started_at TEXT NOT NULL,
                ended_at TEXT,
                listened_seconds INTEGER NOT NULL DEFAULT 0,
                duration_seconds INTEGER,
                completion_ratio REAL NOT NULL DEFAULT 0,
                event_type TEXT NOT NULL,
                hour_of_day INTEGER NOT NULL,
                day_of_week INTEGER NOT NULL,
                source TEXT NOT NULL,
                artist_key TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_listening_events_started
                ON listening_events(started_at);
            CREATE INDEX IF NOT EXISTS idx_listening_events_user_started
                ON listening_events(server_user_id, started_at DESC);
            CREATE INDEX IF NOT EXISTS idx_listening_events_track
                ON listening_events(track_id);
            CREATE INDEX IF NOT EXISTS idx_listening_events_item
                ON listening_events(server_item_id);
            CREATE TABLE IF NOT EXISTS listening_aggregates (
                server_user_id TEXT NOT NULL DEFAULT '',
                track_key TEXT NOT NULL,
                track_id INTEGER,
                track_mbid TEXT,
                artist_key TEXT NOT NULL,
                artist TEXT NOT NULL,
                completed_count INTEGER NOT NULL DEFAULT 0,
                skip_count INTEGER NOT NULL DEFAULT 0,
                last_played_at TEXT NOT NULL,
                PRIMARY KEY (server_user_id, track_key)
            );
            CREATE INDEX IF NOT EXISTS idx_listening_aggregates_track
                ON listening_aggregates(track_id);
            CREATE TABLE IF NOT EXISTS track_feedback (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                track_id INTEGER,
                artist_id INTEGER,
                recording_mbid TEXT,
                action TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'user',
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_track_feedback_track
                ON track_feedback(track_id);
            CREATE INDEX IF NOT EXISTS idx_track_feedback_artist
                ON track_feedback(artist_id);
            CREATE TABLE IF NOT EXISTS queue_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT,
                device_name TEXT,
                action TEXT NOT NULL,
                track_ids TEXT,
                status TEXT NOT NULL,
                message TEXT,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS listening_sync_state (
                provider TEXT NOT NULL,
                server_item_id TEXT NOT NULL,
                last_play_count INTEGER NOT NULL DEFAULT 0,
                last_played_at TEXT,
                PRIMARY KEY (provider, server_item_id)
            );
            """;
        command.ExecuteNonQuery();
        EnsureActivityTable();

        foreach (var column in new[]
                 {
                     "duration_seconds INTEGER",
                     "target_playlist TEXT",
                     "source TEXT NOT NULL DEFAULT 'user'",
                     "priority TEXT NOT NULL DEFAULT 'normal'",
                 })
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE download_jobs ADD COLUMN {column}";
            try
            {
                alter.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                // The column already exists on a current database.
            }
        }

        var addedFeedbackSource = false;
        using (var alter = connection.CreateCommand())
        {
            alter.CommandText =
                "ALTER TABLE track_feedback ADD COLUMN source TEXT NOT NULL DEFAULT 'user'";
            try
            {
                alter.ExecuteNonQuery();
                addedFeedbackSource = true;
            }
            catch (SqliteException)
            {
                // The column already exists on a current database.
            }
        }
        if (addedFeedbackSource)
        {
            using var legacy = connection.CreateCommand();
            legacy.CommandText =
                "UPDATE track_feedback SET source = 'favorite' WHERE action = 'liked'";
            legacy.ExecuteNonQuery();
        }

        using (var alter = connection.CreateCommand())
        {
            alter.CommandText = "ALTER TABLE listening_events ADD COLUMN updated_at TEXT";
            try
            {
                alter.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                // The column already exists on a current database.
            }
        }
        using (var backfill = connection.CreateCommand())
        {
            backfill.CommandText =
                "UPDATE listening_events SET updated_at = created_at WHERE updated_at IS NULL";
            backfill.ExecuteNonQuery();
        }

        using (var alter = connection.CreateCommand())
        {
            alter.CommandText =
                "ALTER TABLE listening_events ADD COLUMN artist_key TEXT NOT NULL DEFAULT ''";
            try
            {
                alter.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                // The column already exists on a current database.
            }
        }
        var artistBackfill = new List<(long Id, string Artist)>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText =
                "SELECT id, artist FROM listening_events WHERE artist_key = ''";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                artistBackfill.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }
        foreach (var item in artistBackfill)
        {
            using var update = connection.CreateCommand();
            update.CommandText =
                "UPDATE listening_events SET artist_key = $key WHERE id = $id";
            update.Parameters.AddWithValue("$key", TextNormalizer.PrimaryArtistKey(item.Artist));
            update.Parameters.AddWithValue("$id", item.Id);
            update.ExecuteNonQuery();
        }

        InitializeHubTables(connection);
        NormalizeAndDeduplicateListeningEvents(connection);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 14)
        {
            connection.Dispose();
            throw new AppConfigUnavailableException(DatabasePath,
                "SQLite could not open the file. The data folder is not writable by the container user.", exception);
        }
        using var command = connection.CreateCommand();
        // WAL lets readers proceed during writes. The timeout handles the
        // remaining writer collisions from the queue and library sync.
        command.CommandText = "PRAGMA busy_timeout = 15000; PRAGMA synchronous = NORMAL;";
        command.ExecuteNonQuery();
        return connection;
    }

    public AppSettings GetSettings()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = 'app'";
        var json = command.ExecuteScalar() as string;
        if (!string.IsNullOrWhiteSpace(json))
        {
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }

        var defaults = new AppSettings();
        var downloaderUrl = Environment.GetEnvironmentVariable("DOWNLOADER_URL");
        if (!string.IsNullOrWhiteSpace(downloaderUrl))
        {
            defaults.DownloaderProvider = "melodybridge";
            defaults.DownloaderUrl = downloaderUrl;
        }
        defaults.ModelTier = Environment.GetEnvironmentVariable("MODEL_TIER") is "deep" ? "deep" : "lite";
        defaults.UpdateChannel = Environment.GetEnvironmentVariable("MODEL_CHANNEL") is "stable" ? "stable" : "beta";
        return defaults;
    }

    public void SaveSettings(AppSettings settings)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO settings(key, value) VALUES ('app', $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(settings, JsonOptions));
            command.ExecuteNonQuery();
        }
    }

    public HistoryImportStatus? GetListenBrainzLastStatus()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = 'listenbrainz_last_status'";
        var json = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<HistoryImportStatus>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SaveListenBrainzLastStatus(HistoryImportStatus status)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO settings(key, value) VALUES ('listenbrainz_last_status', $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(status, JsonOptions));
            command.ExecuteNonQuery();
        }
    }

    public string? GetSmartShufflePlaylistId(string sourcePlaylistId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", $"smart_shuffle.playlist.{sourcePlaylistId}");
        return command.ExecuteScalar() as string;
    }

    public void SaveSmartShufflePlaylistId(string sourcePlaylistId, string playlistId)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO settings(key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            command.Parameters.AddWithValue("$key", $"smart_shuffle.playlist.{sourcePlaylistId}");
            command.Parameters.AddWithValue("$value", playlistId);
            command.ExecuteNonQuery();
        }
    }

    public AutomationConfig GetAutomationConfig()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = 'automation.config'";
        var json = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(json))
        {
            return new AutomationConfig();
        }
        try
        {
            return (JsonSerializer.Deserialize<AutomationConfig>(json, JsonOptions) ?? new AutomationConfig())
                .Normalized();
        }
        catch (JsonException)
        {
            return new AutomationConfig();
        }
    }

    public void SaveAutomationConfig(AutomationConfig config)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO settings(key, value) VALUES ('automation.config', $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(config.Normalized(), JsonOptions));
            command.ExecuteNonQuery();
        }
    }

    public AutomationRunState GetAutomationRun(string task)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", $"automation.run.{AutomationTaskNames.Normalize(task)}");
        var json = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(json))
        {
            return new AutomationRunState();
        }
        try
        {
            return JsonSerializer.Deserialize<AutomationRunState>(json, JsonOptions)
                   ?? new AutomationRunState();
        }
        catch (JsonException)
        {
            return new AutomationRunState();
        }
    }

    public void SaveAutomationRun(string task, AutomationRunState state)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO settings(key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            command.Parameters.AddWithValue("$key", $"automation.run.{AutomationTaskNames.Normalize(task)}");
            command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(state, JsonOptions));
            command.ExecuteNonQuery();
        }
    }

    public void ReplaceLibrary(string provider, IReadOnlyList<LibraryMatch> matches)
    {
        lock (_writeGate)
        {
            ReplaceLibraryCore(provider, matches);
        }
    }

    private void ReplaceLibraryCore(string provider, IReadOnlyList<LibraryMatch> matches)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM library_tracks WHERE provider = $provider";
            delete.Parameters.AddWithValue("$provider", provider);
            delete.ExecuteNonQuery();
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO library_tracks(
                    provider, server_track_id, track_id, recording_mbid, isrc,
                    artist, title, album, path, updated_at)
                VALUES ($provider, $serverTrackId, $trackId, $recordingMbid, $isrc,
                    $artist, $title, $album, $path, $updatedAt)
                """;
            foreach (var match in matches)
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$provider", match.Provider);
                insert.Parameters.AddWithValue("$serverTrackId", match.ServerTrackId);
                insert.Parameters.AddWithValue("$trackId", (object?)match.TrackId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$recordingMbid", (object?)match.RecordingMbid ?? DBNull.Value);
                insert.Parameters.AddWithValue("$isrc", (object?)match.Isrc ?? DBNull.Value);
                insert.Parameters.AddWithValue("$artist", match.Artist);
                insert.Parameters.AddWithValue("$title", match.Title);
                insert.Parameters.AddWithValue("$album", (object?)match.Album ?? DBNull.Value);
                insert.Parameters.AddWithValue("$path", (object?)match.Path ?? DBNull.Value);
                insert.Parameters.AddWithValue("$updatedAt", match.UpdatedAt.ToString("O"));
                insert.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        InvalidateServerLibraryCache();
    }

    public HashSet<long> GetLibraryTrackIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT track_id FROM server_library_map WHERE track_id IS NOT NULL
            UNION
            SELECT DISTINCT track_id FROM library_tracks WHERE track_id IS NOT NULL
            """;
        using var reader = command.ExecuteReader();
        var ids = new HashSet<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    public IReadOnlyDictionary<string, LibraryMatch> GetLibraryMap(string provider)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT provider, server_track_id, track_id, recording_mbid, isrc,
                   artist, title, album, path, updated_at
            FROM library_tracks WHERE provider = $provider
            """;
        command.Parameters.AddWithValue("$provider", provider);
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, LibraryMatch>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var match = new LibraryMatch(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                DateTimeOffset.TryParse(reader.GetString(9), out var updated) ? updated : DateTimeOffset.MinValue);
            result[match.ServerTrackId] = match;
        }
        return result;
    }

    public LibraryStatus GetLibraryStatus(string provider)
    {
        using var connection = Open();
        if (string.Equals(provider, "hub", StringComparison.OrdinalIgnoreCase))
        {
            using var hubCmd = connection.CreateCommand();
            hubCmd.CommandText = """
                SELECT count(*), count(track_id), max(updated_at)
                FROM server_library_map
                """;
            using var hubReader = hubCmd.ExecuteReader();
            if (hubReader.Read() && hubReader.GetInt64(0) > 0)
            {
                return new LibraryStatus(
                    provider,
                    Convert.ToInt32(hubReader.GetInt64(1)),
                    Convert.ToInt32(hubReader.GetInt64(0)),
                    hubReader.IsDBNull(2) || !DateTimeOffset.TryParse(hubReader.GetString(2), out var hubUpdated)
                        ? null
                        : hubUpdated);
            }
        }
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*), count(track_id), max(updated_at)
            FROM library_tracks WHERE provider = $provider
            """;
        command.Parameters.AddWithValue("$provider", provider);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return new LibraryStatus(provider, 0, 0, null);
        }
        return new LibraryStatus(
            provider,
            Convert.ToInt32(reader.GetInt64(1)),
            Convert.ToInt32(reader.GetInt64(0)),
            reader.IsDBNull(2) || !DateTimeOffset.TryParse(reader.GetString(2), out var updated)
                ? null
                : updated);
    }

    public LibraryMatch? FindLibraryMatch(string provider, long trackId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT provider, server_track_id, track_id, recording_mbid, isrc,
                   artist, title, album, path, updated_at
            FROM library_tracks
            WHERE provider = $provider AND track_id = $trackId
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$trackId", trackId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }
        return new LibraryMatch(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            DateTimeOffset.TryParse(reader.GetString(9), out var updated) ? updated : DateTimeOffset.MinValue);
    }

    public void SaveDownloadJob(DownloadJobRecord job)
    {
        lock (_writeGate)
        {
            SaveDownloadJobCore(job);
        }
    }

    private void SaveDownloadJobCore(DownloadJobRecord job)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO download_jobs(
                id, track_id, recording_mbid, isrc, artist, title, duration_seconds,
                format, target, target_playlist, source, priority, status, path, error, attempts,
                created_at, updated_at)
            VALUES ($id, $trackId, $recordingMbid, $isrc, $artist, $title, $durationSeconds,
                $format, $target, $targetPlaylist, $source, $priority, $status, $path, $error, $attempts,
                $createdAt, $updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                status = excluded.status,
                path = excluded.path,
                error = excluded.error,
                attempts = excluded.attempts,
                updated_at = excluded.updated_at
            """;
        command.Parameters.AddWithValue("$id", job.Id);
        command.Parameters.AddWithValue("$trackId", (object?)job.TrackId ?? DBNull.Value);
        command.Parameters.AddWithValue("$recordingMbid", (object?)job.RecordingMbid ?? DBNull.Value);
        command.Parameters.AddWithValue("$isrc", (object?)job.Isrc ?? DBNull.Value);
        command.Parameters.AddWithValue("$artist", job.Artist);
        command.Parameters.AddWithValue("$title", job.Title);
        command.Parameters.AddWithValue("$durationSeconds", (object?)job.DurationSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$format", job.Format);
        command.Parameters.AddWithValue("$target", job.Target);
        command.Parameters.AddWithValue("$targetPlaylist", job.TargetPlaylist);
        command.Parameters.AddWithValue("$source", job.Source);
        command.Parameters.AddWithValue("$priority", job.Priority);
        command.Parameters.AddWithValue("$status", job.Status);
        command.Parameters.AddWithValue("$path", (object?)job.Path ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)job.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$attempts", job.Attempts);
        command.Parameters.AddWithValue("$createdAt", job.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", job.UpdatedAt.ToString("O"));
        command.ExecuteNonQuery();
    }

    public DownloadJobRecord? GetDownloadJob(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM download_jobs WHERE id = $id LIMIT 1";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadDownloadJob(reader) : null;
    }

    public IReadOnlyList<DownloadJobRecord> ListDownloadJobs(int limit = 50)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM download_jobs ORDER BY created_at DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        using var reader = command.ExecuteReader();
        var result = new List<DownloadJobRecord>();
        while (reader.Read())
        {
            result.Add(ReadDownloadJob(reader));
        }
        return result;
    }

    public IReadOnlyList<DownloadJobRecord> GetPendingDownloadJobs(int limit = 200)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM download_jobs
            WHERE status IN ('queued', 'downloading')
            ORDER BY created_at ASC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        using var reader = command.ExecuteReader();
        var result = new List<DownloadJobRecord>();
        while (reader.Read())
        {
            result.Add(ReadDownloadJob(reader));
        }
        return result;
    }

    public enum ListeningEventWriteResult
    {
        Inserted,
        Upgraded,
        Deduplicated,
    }

    private static string FormatUtc(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static bool IsRichPluginSource(string? source) =>
        !string.IsNullOrWhiteSpace(source)
        && source.Trim().StartsWith("plugin", StringComparison.OrdinalIgnoreCase);

    private static int CrossSourceWindowSeconds(int? durationA, int? durationB)
    {
        var dur = Math.Max(durationA ?? 0, durationB ?? 0);
        if (dur <= 0)
        {
            return 360;
        }
        return Math.Clamp(dur + 120, 300, 600);
    }

    private static bool IsDuplicateListeningIdentity(
        long? candTrackId,
        string? candMbid,
        string? candArtistKey,
        string candTitle,
        string? candServerItemId,
        ListeningEventRecord incoming)
    {
        if (incoming.TrackId is { } inTid && candTrackId is { } exTid && inTid == exTid)
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(incoming.TrackMbid)
            && !string.IsNullOrWhiteSpace(candMbid)
            && string.Equals(incoming.TrackMbid.Trim(), candMbid.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(incoming.ServerItemId)
            && !string.IsNullOrWhiteSpace(candServerItemId)
            && !string.Equals(incoming.ServerItemId.Trim(), "history_upload", StringComparison.OrdinalIgnoreCase)
            && string.Equals(incoming.ServerItemId.Trim(), candServerItemId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var inArtistKey = string.IsNullOrWhiteSpace(incoming.ArtistKey)
            ? TextNormalizer.PrimaryArtistKey(incoming.Artist)
            : incoming.ArtistKey;
        if (!string.IsNullOrWhiteSpace(inArtistKey)
            && !string.IsNullOrWhiteSpace(candArtistKey)
            && string.Equals(inArtistKey, candArtistKey, StringComparison.OrdinalIgnoreCase))
        {
            var inTitle = TextNormalizer.Normalize(incoming.Title);
            var exTitle = TextNormalizer.Normalize(candTitle);
            if (inTitle.Length > 0 && string.Equals(inTitle, exTitle, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static (long Id, string Source, string EventType)? TryFindDuplicateListeningEvent(
        SqliteConnection connection,
        SqliteTransaction? tx,
        ListeningEventRecord incoming)
    {
        var maxWindow = TimeSpan.FromMinutes(10);
        var fromUtc = FormatUtc(incoming.StartedAt.Subtract(maxWindow));
        var toUtc = FormatUtc(incoming.StartedAt.Add(maxWindow));
        var inArtistKey = string.IsNullOrWhiteSpace(incoming.ArtistKey)
            ? TextNormalizer.PrimaryArtistKey(incoming.Artist)
            : incoming.ArtistKey;
        var inItemId = string.IsNullOrWhiteSpace(incoming.ServerItemId)
                       || string.Equals(incoming.ServerItemId.Trim(), "history_upload", StringComparison.OrdinalIgnoreCase)
            ? null
            : incoming.ServerItemId.Trim();

        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT id, track_id, track_mbid, server_item_id, artist_key, title,
                   started_at, duration_seconds, source, event_type
            FROM listening_events
            WHERE started_at BETWEEN $from AND $to
              AND (
                ($trackId IS NOT NULL AND track_id = $trackId)
                OR ($mbid IS NOT NULL AND track_mbid IS NOT NULL AND lower(track_mbid) = lower($mbid))
                OR ($itemId IS NOT NULL AND server_item_id = $itemId)
                OR ($artistKey <> '' AND artist_key = $artistKey)
              )
            ORDER BY started_at DESC
            LIMIT 50
            """;
        command.Parameters.AddWithValue("$from", fromUtc);
        command.Parameters.AddWithValue("$to", toUtc);
        command.Parameters.AddWithValue("$trackId", (object?)incoming.TrackId ?? DBNull.Value);
        command.Parameters.AddWithValue("$mbid", string.IsNullOrWhiteSpace(incoming.TrackMbid) ? DBNull.Value : incoming.TrackMbid.Trim());
        command.Parameters.AddWithValue("$itemId", (object?)inItemId ?? DBNull.Value);
        command.Parameters.AddWithValue("$artistKey", inArtistKey);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var candTrackId = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1);
            var candMbid = reader.IsDBNull(2) ? null : reader.GetString(2);
            var candItemId = reader.IsDBNull(3) ? null : reader.GetString(3);
            var candArtistKey = reader.IsDBNull(4) ? null : reader.GetString(4);
            var candTitle = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
            var candStartedAt = ParseTime(reader.GetString(6));
            var candDuration = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7);
            var candSource = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);
            var candEventType = reader.IsDBNull(9) ? string.Empty : reader.GetString(9);

            if (!IsDuplicateListeningIdentity(candTrackId, candMbid, candArtistKey, candTitle, candItemId, incoming))
            {
                continue;
            }

            var diffSeconds = Math.Abs((candStartedAt - incoming.StartedAt).TotalSeconds);
            var sameSource = string.Equals(candSource, incoming.Source, StringComparison.OrdinalIgnoreCase);
            var thresholdSeconds = sameSource
                ? 120
                : CrossSourceWindowSeconds(candDuration, incoming.DurationSeconds);
            if (diffSeconds <= thresholdSeconds)
            {
                return (id, candSource, candEventType);
            }
        }
        return null;
    }

    public ListeningEventWriteResult RecordOrUpgradeListeningEvent(ListeningEventRecord item)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction();
            var existing = TryFindDuplicateListeningEvent(connection, tx, item);
            if (existing is { } match)
            {
                if (IsRichPluginSource(item.Source) && !IsRichPluginSource(match.Source))
                {
                    using var update = connection.CreateCommand();
                    update.Transaction = tx;
                    update.CommandText = """
                        UPDATE listening_events
                        SET server_user_id = coalesce($serverUserId, server_user_id),
                            track_id = coalesce($trackId, track_id),
                            track_mbid = coalesce($trackMbid, track_mbid),
                            server_item_id = coalesce($serverItemId, server_item_id),
                            started_at = $startedAt,
                            ended_at = coalesce($endedAt, ended_at),
                            listened_seconds = $listenedSeconds,
                            duration_seconds = coalesce($durationSeconds, duration_seconds),
                            completion_ratio = $completionRatio,
                            event_type = $eventType,
                            source = $source,
                            artist_key = $artistKey,
                            updated_at = $updatedAt
                        WHERE id = $id
                        """;
                    update.Parameters.AddWithValue("$id", match.Id);
                    update.Parameters.AddWithValue("$serverUserId", (object?)item.ServerUserId ?? DBNull.Value);
                    update.Parameters.AddWithValue("$trackId", (object?)item.TrackId ?? DBNull.Value);
                    update.Parameters.AddWithValue("$trackMbid", (object?)item.TrackMbid ?? DBNull.Value);
                    update.Parameters.AddWithValue("$serverItemId", (object?)item.ServerItemId ?? DBNull.Value);
                    update.Parameters.AddWithValue("$startedAt", FormatUtc(item.StartedAt));
                    update.Parameters.AddWithValue("$endedAt", item.EndedAt is { } e ? FormatUtc(e) : DBNull.Value);
                    update.Parameters.AddWithValue("$listenedSeconds", item.ListenedSeconds);
                    update.Parameters.AddWithValue("$durationSeconds", (object?)item.DurationSeconds ?? DBNull.Value);
                    update.Parameters.AddWithValue("$completionRatio", item.CompletionRatio);
                    update.Parameters.AddWithValue("$eventType", item.EventType);
                    update.Parameters.AddWithValue("$source", item.Source);
                    update.Parameters.AddWithValue(
                        "$artistKey",
                        string.IsNullOrWhiteSpace(item.ArtistKey)
                            ? TextNormalizer.PrimaryArtistKey(item.Artist)
                            : item.ArtistKey);
                    update.Parameters.AddWithValue("$updatedAt", FormatUtc(DateTimeOffset.UtcNow));
                    update.ExecuteNonQuery();
                    tx.Commit();
                    return ListeningEventWriteResult.Upgraded;
                }
                tx.Commit();
                return ListeningEventWriteResult.Deduplicated;
            }

            InsertListeningEventCore(connection, tx, item);
            tx.Commit();
            return ListeningEventWriteResult.Inserted;
        }
    }

    private static long InsertListeningEventCore(
        SqliteConnection connection,
        SqliteTransaction? tx,
        ListeningEventRecord item)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO listening_events(
                server_user_id, track_id, track_mbid, server_item_id, artist, title,
                started_at, ended_at, listened_seconds, duration_seconds,
                completion_ratio, event_type, hour_of_day, day_of_week, source,
                artist_key, created_at, updated_at)
            VALUES ($serverUserId, $trackId, $trackMbid, $serverItemId, $artist, $title,
                $startedAt, $endedAt, $listenedSeconds, $durationSeconds,
                $completionRatio, $eventType, $hourOfDay, $dayOfWeek, $source,
                $artistKey, $createdAt, $createdAt);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$serverUserId", (object?)item.ServerUserId ?? DBNull.Value);
        command.Parameters.AddWithValue("$trackId", (object?)item.TrackId ?? DBNull.Value);
        command.Parameters.AddWithValue("$trackMbid", (object?)item.TrackMbid ?? DBNull.Value);
        command.Parameters.AddWithValue("$serverItemId", (object?)item.ServerItemId ?? DBNull.Value);
        command.Parameters.AddWithValue("$artist", item.Artist);
        command.Parameters.AddWithValue("$title", item.Title);
        command.Parameters.AddWithValue("$startedAt", FormatUtc(item.StartedAt));
        command.Parameters.AddWithValue("$endedAt", item.EndedAt is { } e ? FormatUtc(e) : DBNull.Value);
        command.Parameters.AddWithValue("$listenedSeconds", item.ListenedSeconds);
        command.Parameters.AddWithValue("$durationSeconds", (object?)item.DurationSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$completionRatio", item.CompletionRatio);
        command.Parameters.AddWithValue("$eventType", item.EventType);
        command.Parameters.AddWithValue("$hourOfDay", item.HourOfDay);
        command.Parameters.AddWithValue("$dayOfWeek", item.DayOfWeek);
        command.Parameters.AddWithValue("$source", item.Source);
        command.Parameters.AddWithValue(
            "$artistKey",
            string.IsNullOrWhiteSpace(item.ArtistKey)
                ? TextNormalizer.PrimaryArtistKey(item.Artist)
                : item.ArtistKey);
        command.Parameters.AddWithValue("$createdAt", FormatUtc(item.CreatedAt));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public long AddListeningEvent(ListeningEventRecord item)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            return InsertListeningEventCore(connection, tx: null, item);
        }
    }

    private void NormalizeAndDeduplicateListeningEvents(SqliteConnection connection)
    {
        using (var check = connection.CreateCommand())
        {
            check.CommandText = """
                SELECT count(*) FROM settings
                WHERE key IN ('listening_dedup_v1', 'listening_dedup_v2') AND value = '1'
                """;
            if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) >= 2)
            {
                return;
            }
        }

        using var tx = connection.BeginTransaction();
        var rows = new List<(long Id, long? TrackId, string? Mbid, string ArtistKey, string Title, DateTimeOffset StartedAt, string RawStartedAt, DateTimeOffset? EndedAt, string? RawEndedAt, int? DurationSeconds, string Source, string EventType)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT id, track_id, track_mbid, artist_key, title, started_at, ended_at, duration_seconds, source, event_type
                FROM listening_events
                """;
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var rawStart = reader.GetString(5);
                var rawEnd = reader.IsDBNull(6) ? null : reader.GetString(6);
                rows.Add((
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                    reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    ParseTime(rawStart),
                    rawStart,
                    rawEnd is null ? null : ParseTime(rawEnd),
                    rawEnd,
                    reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
                    reader.IsDBNull(9) ? string.Empty : reader.GetString(9)));
            }
        }

        var utcUpdates = new List<(long Id, string StartedUtc, string? EndedUtc)>();
        foreach (var row in rows)
        {
            var startUtc = FormatUtc(row.StartedAt);
            var endUtc = row.EndedAt is { } e ? FormatUtc(e) : null;
            if (!string.Equals(row.RawStartedAt, startUtc, StringComparison.Ordinal)
                || !string.Equals(row.RawEndedAt, endUtc, StringComparison.Ordinal))
            {
                utcUpdates.Add((row.Id, startUtc, endUtc));
            }
        }

        if (utcUpdates.Count > 0)
        {
            using var upd = connection.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE listening_events SET started_at = $start, ended_at = $end WHERE id = $id";
            var pStart = upd.Parameters.Add("$start", SqliteType.Text);
            var pEnd = upd.Parameters.Add("$end", SqliteType.Text);
            var pId = upd.Parameters.Add("$id", SqliteType.Integer);
            foreach (var u in utcUpdates)
            {
                pId.Value = u.Id;
                pStart.Value = u.StartedUtc;
                pEnd.Value = (object?)u.EndedUtc ?? DBNull.Value;
                upd.ExecuteNonQuery();
            }
        }

        var ordered = rows.OrderBy(r => r.StartedAt).ThenByDescending(r => IsRichPluginSource(r.Source)).ThenBy(r => r.Id).ToList();
        var kept = new List<(long Id, long? TrackId, string? Mbid, string ArtistKey, string NormTitle, DateTimeOffset StartedAt, int? DurationSeconds, string Source, string EventType)>();
        var deleteIds = new HashSet<long>();
        foreach (var row in ordered)
        {
            var normTitle = TextNormalizer.Normalize(row.Title);
            var duplicateIdx = -1;
            for (var i = kept.Count - 1; i >= 0; i--)
            {
                var prev = kept[i];
                var diff = (row.StartedAt - prev.StartedAt).TotalSeconds;
                if (diff > 900)
                {
                    break;
                }
                var sameId = (row.TrackId is { } tid && prev.TrackId is { } ptid && tid == ptid)
                             || (!string.IsNullOrWhiteSpace(row.Mbid) && !string.IsNullOrWhiteSpace(prev.Mbid) && string.Equals(row.Mbid.Trim(), prev.Mbid.Trim(), StringComparison.OrdinalIgnoreCase))
                             || (!string.IsNullOrWhiteSpace(row.ArtistKey) && string.Equals(row.ArtistKey, prev.ArtistKey, StringComparison.OrdinalIgnoreCase) && normTitle.Length > 0 && string.Equals(normTitle, prev.NormTitle, StringComparison.Ordinal));
                if (!sameId)
                {
                    continue;
                }
                var sameSource = string.Equals(prev.Source, row.Source, StringComparison.OrdinalIgnoreCase);
                if (sameSource)
                {
                    var isEchoReplay = string.Equals(row.EventType, "replayed", StringComparison.OrdinalIgnoreCase)
                                       && (string.Equals(prev.EventType, "completed", StringComparison.OrdinalIgnoreCase)
                                           || string.Equals(prev.EventType, "replayed", StringComparison.OrdinalIgnoreCase));
                    if (isEchoReplay && diff <= 120)
                    {
                        duplicateIdx = i;
                        break;
                    }
                    continue;
                }
                if (diff <= CrossSourceWindowSeconds(prev.DurationSeconds, row.DurationSeconds))
                {
                    duplicateIdx = i;
                    break;
                }
            }

            if (duplicateIdx >= 0)
            {
                var prev = kept[duplicateIdx];
                if (IsRichPluginSource(row.Source) && !IsRichPluginSource(prev.Source))
                {
                    deleteIds.Add(prev.Id);
                    kept[duplicateIdx] = (row.Id, row.TrackId, row.Mbid, row.ArtistKey, normTitle, row.StartedAt, row.DurationSeconds, row.Source, row.EventType);
                }
                else
                {
                    deleteIds.Add(row.Id);
                }
            }
            else
            {
                kept.Add((row.Id, row.TrackId, row.Mbid, row.ArtistKey, normTitle, row.StartedAt, row.DurationSeconds, row.Source, row.EventType));
            }
        }

        if (deleteIds.Count > 0)
        {
            using var del = connection.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM listening_events WHERE id = $id";
            var pId = del.Parameters.Add("$id", SqliteType.Integer);
            foreach (var id in deleteIds)
            {
                pId.Value = id;
                del.ExecuteNonQuery();
            }
        }

        using (var mark = connection.CreateCommand())
        {
            mark.Transaction = tx;
            mark.CommandText = """
                INSERT INTO settings(key, value) VALUES ('listening_dedup_v1', '1')
                ON CONFLICT(key) DO UPDATE SET value = '1';
                INSERT INTO settings(key, value) VALUES ('listening_dedup_v2', '1')
                ON CONFLICT(key) DO UPDATE SET value = '1';
                """;
            mark.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void UpdateListeningEvent(
        long id,
        DateTimeOffset endedAt,
        int listenedSeconds,
        double completionRatio,
        string eventType)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE listening_events
                SET ended_at = $endedAt,
                    listened_seconds = $listenedSeconds,
                    completion_ratio = $completionRatio,
                    event_type = $eventType,
                    updated_at = $updatedAt
                WHERE id = $id
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$endedAt", FormatUtc(endedAt));
            command.Parameters.AddWithValue("$listenedSeconds", Math.Max(0, listenedSeconds));
            command.Parameters.AddWithValue("$completionRatio", Math.Clamp(completionRatio, 0, 1));
            command.Parameters.AddWithValue("$eventType", eventType);
            command.Parameters.AddWithValue("$updatedAt", FormatUtc(DateTimeOffset.UtcNow));
            command.ExecuteNonQuery();
        }
    }

    public void DeleteListeningEvent(long id)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM listening_events WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ListeningEventRecord> ListListeningEvents(
        int limit = 100,
        DateTimeOffset? since = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, server_user_id, track_id, track_mbid, server_item_id, artist,
                   title, started_at, ended_at, listened_seconds, duration_seconds,
                   completion_ratio, event_type, hour_of_day, day_of_week, source,
                   created_at
            FROM listening_events
            WHERE ($since IS NULL OR started_at >= $since)
            ORDER BY started_at DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$since", since is { } s ? FormatUtc(s) : DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));
        using var reader = command.ExecuteReader();
        var rows = new List<ListeningEventRecord>();
        while (reader.Read())
        {
            rows.Add(new ListeningEventRecord
            {
                Id = reader.GetInt64(0),
                ServerUserId = reader.IsDBNull(1) ? null : reader.GetString(1),
                TrackId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                TrackMbid = reader.IsDBNull(3) ? null : reader.GetString(3),
                ServerItemId = reader.IsDBNull(4) ? null : reader.GetString(4),
                Artist = reader.GetString(5),
                Title = reader.GetString(6),
                StartedAt = ParseTime(reader.GetString(7)),
                EndedAt = reader.IsDBNull(8) ? null : ParseTime(reader.GetString(8)),
                ListenedSeconds = reader.GetInt32(9),
                DurationSeconds = reader.IsDBNull(10) ? null : reader.GetInt32(10),
                CompletionRatio = reader.GetDouble(11),
                EventType = reader.GetString(12),
                HourOfDay = reader.GetInt32(13),
                DayOfWeek = reader.GetInt32(14),
                Source = reader.GetString(15),
                CreatedAt = ParseTime(reader.GetString(16)),
            });
        }
        return rows;
    }

    public bool HasListeningEventNear(
        string serverItemId,
        DateTimeOffset at,
        TimeSpan window,
        string? source = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM listening_events
            WHERE server_item_id = $item
              AND started_at BETWEEN $from AND $to
              AND ($source IS NULL OR source = $source)
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$item", serverItemId);
        command.Parameters.AddWithValue("$from", FormatUtc(at.Subtract(window)));
        command.Parameters.AddWithValue("$to", FormatUtc(at.Add(window)));
        command.Parameters.AddWithValue("$source", (object?)source ?? DBNull.Value);
        return command.ExecuteScalar() is not null;
    }

    public bool HasTrackEventNear(long trackId, DateTimeOffset at, TimeSpan window)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM listening_events
            WHERE track_id = $track
              AND started_at BETWEEN $from AND $to
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$track", trackId);
        command.Parameters.AddWithValue("$from", FormatUtc(at.Subtract(window)));
        command.Parameters.AddWithValue("$to", FormatUtc(at.Add(window)));
        return command.ExecuteScalar() is not null;
    }

    public int PruneListeningEvents(DateTimeOffset before)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using (var aggregate = connection.CreateCommand())
            {
                aggregate.Transaction = transaction;
                aggregate.CommandText = """
                    INSERT INTO listening_aggregates(
                        server_user_id, track_key, track_id, track_mbid, artist_key,
                        artist, completed_count, skip_count, last_played_at)
                    SELECT
                        coalesce(server_user_id, ''),
                        CASE
                            WHEN track_mbid IS NOT NULL AND track_mbid <> '' THEN track_mbid
                            WHEN track_id IS NOT NULL THEN 'id:' || track_id
                            ELSE 'artist:' || artist_key
                        END,
                        max(track_id),
                        max(track_mbid),
                        artist_key,
                        max(artist),
                        sum(CASE WHEN event_type IN ('completed', 'replayed', 'synced_play')
                                 THEN 1 ELSE 0 END),
                        sum(CASE WHEN event_type IN ('early_skip', 'mid_skip')
                                 THEN 1 ELSE 0 END),
                        max(started_at)
                    FROM listening_events
                    WHERE started_at < $before
                    GROUP BY coalesce(server_user_id, ''), artist_key, track_mbid, track_id,
                             CASE
                                 WHEN track_mbid IS NOT NULL AND track_mbid <> '' THEN track_mbid
                                 WHEN track_id IS NOT NULL THEN 'id:' || track_id
                                 ELSE 'artist:' || artist_key
                             END
                    ON CONFLICT(server_user_id, track_key) DO UPDATE SET
                        completed_count = listening_aggregates.completed_count
                                          + excluded.completed_count,
                        skip_count = listening_aggregates.skip_count + excluded.skip_count,
                        last_played_at = max(listening_aggregates.last_played_at,
                                             excluded.last_played_at),
                        track_id = coalesce(excluded.track_id, listening_aggregates.track_id),
                        track_mbid = coalesce(excluded.track_mbid,
                                              listening_aggregates.track_mbid),
                        artist = excluded.artist
                    """;
                aggregate.Parameters.AddWithValue("$before", FormatUtc(before));
                aggregate.ExecuteNonQuery();
            }
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM listening_events WHERE started_at < $before";
                delete.Parameters.AddWithValue("$before", FormatUtc(before));
                var removed = delete.ExecuteNonQuery();
                transaction.Commit();
                return removed;
            }
        }
    }

    public IReadOnlyList<ListeningAggregateRecord> ListListeningAggregates(int limit = 5000)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT server_user_id, track_key, track_id, track_mbid, artist_key,
                   artist, completed_count, skip_count, last_played_at
            FROM listening_aggregates
            ORDER BY last_played_at DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 20000));
        using var reader = command.ExecuteReader();
        var rows = new List<ListeningAggregateRecord>();
        while (reader.Read())
        {
            rows.Add(new ListeningAggregateRecord
            {
                ServerUserId = reader.GetString(0),
                TrackKey = reader.GetString(1),
                TrackId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                TrackMbid = reader.IsDBNull(3) ? null : reader.GetString(3),
                ArtistKey = reader.GetString(4),
                Artist = reader.GetString(5),
                CompletedCount = reader.GetInt32(6),
                SkipCount = reader.GetInt32(7),
                LastPlayedAt = ParseTime(reader.GetString(8)),
            });
        }
        return rows;
    }

    public long AddFeedback(TrackFeedbackRecord feedback)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO track_feedback(
                    track_id, artist_id, recording_mbid, action, source, created_at)
                VALUES ($trackId, $artistId, $recordingMbid, $action, $source, $createdAt);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$trackId", (object?)feedback.TrackId ?? DBNull.Value);
            command.Parameters.AddWithValue("$artistId", (object?)feedback.ArtistId ?? DBNull.Value);
            command.Parameters.AddWithValue("$recordingMbid", (object?)feedback.RecordingMbid ?? DBNull.Value);
            command.Parameters.AddWithValue("$action", feedback.Action);
            command.Parameters.AddWithValue("$source", feedback.Source);
            command.Parameters.AddWithValue("$createdAt", feedback.CreatedAt.ToString("O"));
            return Convert.ToInt64(command.ExecuteScalar());
        }
    }

    public IReadOnlyList<TrackFeedbackRecord> ListFeedback(
        int limit = 200,
        string? source = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, track_id, artist_id, recording_mbid, action, source, created_at
            FROM track_feedback
            WHERE ($source IS NULL OR source = $source)
            ORDER BY created_at DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        command.Parameters.AddWithValue("$source", (object?)source ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<TrackFeedbackRecord>();
        while (reader.Read())
        {
            rows.Add(new TrackFeedbackRecord
            {
                Id = reader.GetInt64(0),
                TrackId = reader.IsDBNull(1) ? null : reader.GetInt64(1),
                ArtistId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                RecordingMbid = reader.IsDBNull(3) ? null : reader.GetString(3),
                Action = reader.GetString(4),
                Source = reader.GetString(5),
                CreatedAt = ParseTime(reader.GetString(6)),
            });
        }
        return rows;
    }

    public bool DeleteFeedback(long id)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM track_feedback WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery() > 0;
        }
    }

    public IReadOnlySet<long> GetFavoriteTrackIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT track_id FROM track_feedback
            WHERE source = 'favorite' AND track_id IS NOT NULL
            UNION
            SELECT DISTINCT track_id FROM server_favorites
            WHERE track_id IS NOT NULL
            """;
        using var reader = command.ExecuteReader();
        var ids = new HashSet<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    public int ReplaceFavoriteFeedback(IReadOnlyList<TrackFeedbackRecord> favorites)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var previous = new HashSet<long>();
            using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = """
                    SELECT track_id FROM track_feedback
                    WHERE source = 'favorite' AND track_id IS NOT NULL
                    """;
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    previous.Add(reader.GetInt64(0));
                }
            }

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM track_feedback WHERE source = 'favorite'";
                delete.ExecuteNonQuery();
            }

            var positive = new HashSet<long>();
            using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = """
                    SELECT DISTINCT track_id FROM track_feedback
                    WHERE track_id IS NOT NULL AND action IN ('liked', 'boost')
                    """;
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    positive.Add(reader.GetInt64(0));
                }
            }

            var added = 0;
            foreach (var item in favorites
                         .Where(item => item.TrackId is not null)
                         .GroupBy(item => item.TrackId!.Value)
                         .Select(group => group.First()))
            {
                if (!positive.Add(item.TrackId!.Value))
                {
                    continue;
                }
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO track_feedback(
                        track_id, artist_id, recording_mbid, action, source, created_at)
                    VALUES ($trackId, $artistId, $recordingMbid, $action, $source, $createdAt)
                    """;
                insert.Parameters.AddWithValue("$trackId", item.TrackId);
                insert.Parameters.AddWithValue("$artistId", (object?)item.ArtistId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$recordingMbid", (object?)item.RecordingMbid ?? DBNull.Value);
                insert.Parameters.AddWithValue("$action", FeedbackActions.Liked);
                insert.Parameters.AddWithValue("$source", FeedbackSources.Favorite);
                insert.Parameters.AddWithValue("$createdAt", item.CreatedAt.ToString("O"));
                insert.ExecuteNonQuery();
                if (!previous.Contains(item.TrackId!.Value))
                {
                    added++;
                }
            }
            transaction.Commit();
            return added;
        }
    }

    public long AddQueueAction(QueueActionRecord action)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO queue_actions(
                    session_id, device_name, action, track_ids, status, message, created_at)
                VALUES ($sessionId, $deviceName, $action, $trackIds, $status, $message, $createdAt);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$sessionId", (object?)action.SessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$deviceName", (object?)action.DeviceName ?? DBNull.Value);
            command.Parameters.AddWithValue("$action", action.Action);
            command.Parameters.AddWithValue("$trackIds", action.TrackIds);
            command.Parameters.AddWithValue("$status", action.Status);
            command.Parameters.AddWithValue("$message", (object?)action.Message ?? DBNull.Value);
            command.Parameters.AddWithValue("$createdAt", action.CreatedAt.ToString("O"));
            return Convert.ToInt64(command.ExecuteScalar());
        }
    }

    public IReadOnlyList<QueueActionRecord> ListQueueActions(int limit = 20)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, device_name, action, track_ids, status, message, created_at
            FROM queue_actions
            ORDER BY created_at DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        using var reader = command.ExecuteReader();
        var rows = new List<QueueActionRecord>();
        while (reader.Read())
        {
            rows.Add(new QueueActionRecord
            {
                Id = reader.GetInt64(0),
                SessionId = reader.IsDBNull(1) ? null : reader.GetString(1),
                DeviceName = reader.IsDBNull(2) ? null : reader.GetString(2),
                Action = reader.GetString(3),
                TrackIds = reader.GetString(4),
                Status = reader.GetString(5),
                Message = reader.IsDBNull(6) ? null : reader.GetString(6),
                CreatedAt = ParseTime(reader.GetString(7)),
            });
        }
        return rows;
    }

    public DateTimeOffset? GetLastQueueAction(string sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT max(created_at) FROM queue_actions WHERE session_id = $sessionId
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId);
        var value = command.ExecuteScalar() as string;
        return string.IsNullOrWhiteSpace(value) ? null : ParseTime(value);
    }

    public ListeningSyncState? GetSyncState(string provider, string serverItemId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT provider, server_item_id, last_play_count, last_played_at
            FROM listening_sync_state
            WHERE provider = $provider AND server_item_id = $item
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$item", serverItemId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }
        return new ListeningSyncState
        {
            Provider = reader.GetString(0),
            ServerItemId = reader.GetString(1),
            LastPlayCount = reader.GetInt32(2),
            LastPlayedAt = reader.IsDBNull(3) ? null : ParseTime(reader.GetString(3)),
        };
    }

    public void SaveSyncState(ListeningSyncState state)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO listening_sync_state(
                    provider, server_item_id, last_play_count, last_played_at)
                VALUES ($provider, $item, $count, $playedAt)
                ON CONFLICT(provider, server_item_id) DO UPDATE SET
                    last_play_count = excluded.last_play_count,
                    last_played_at = excluded.last_played_at
                """;
            command.Parameters.AddWithValue("$provider", state.Provider);
            command.Parameters.AddWithValue("$item", state.ServerItemId);
            command.Parameters.AddWithValue("$count", state.LastPlayCount);
            command.Parameters.AddWithValue("$playedAt", state.LastPlayedAt?.ToString("O") ?? (object)DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    public int CountPrefetchJobsSince(DateTimeOffset since)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM download_jobs
            WHERE source IN ('autoplay', 'smart_shuffle')
              AND created_at >= $since
            """;
        command.Parameters.AddWithValue("$since", since.ToString("O"));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public string GetListeningVersion()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT count(*) || ':' || coalesce(max(id), 0) || ':' ||
                        coalesce(max(updated_at), '') FROM listening_events),
                (SELECT count(*) || ':' || coalesce(max(id), 0) FROM track_feedback),
                (SELECT count(*) || ':' || coalesce(max(last_played_at), '')
                 FROM listening_aggregates),
                (SELECT count(*) || ':' || coalesce(max(synced_at), '')
                 FROM server_favorites)
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        return $"{reader.GetString(0)}:{reader.GetString(1)}:{reader.GetString(2)}:{reader.GetString(3)}";
    }

    public (int Total, int Live, IReadOnlyDictionary<string, int> ByType) GetListeningCounts()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var total = 0;
        var live = 0;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT count(*),
                       coalesce(sum(CASE WHEN source = 'session_live' OR source LIKE 'plugin%' THEN 1 ELSE 0 END), 0)
                FROM listening_events
                """;
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                total = reader.GetInt32(0);
                live = reader.GetInt32(1);
            }
        }

        var byType = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT event_type, count(*) FROM listening_events GROUP BY event_type
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                byType[reader.GetString(0)] = reader.GetInt32(1);
            }
        }
        transaction.Commit();
        return (total, live, byType);
    }

    public IReadOnlyList<TasteArtist> GetTopListeningArtists(int limit = 8)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT artist, count(*) AS plays
            FROM listening_events
            WHERE event_type IN ('completed', 'replayed', 'synced_play')
            GROUP BY artist
            ORDER BY plays DESC, artist ASC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 50));
        using var reader = command.ExecuteReader();
        var rows = new List<TasteArtist>();
        while (reader.Read())
        {
            rows.Add(new TasteArtist
            {
                Name = reader.GetString(0),
                Plays = reader.GetInt32(1),
            });
        }
        return rows;
    }

    public IReadOnlyList<FeedbackResponse> GetFeedbackResponses(
        int limit = 100,
        string? source = null)
    {
        var feedback = ListFeedback(limit, source);
        return feedback.Select(item => new FeedbackResponse
        {
            Id = item.Id,
            TrackId = item.TrackId,
            ArtistId = item.ArtistId,
            RecordingMbid = item.RecordingMbid,
            Action = item.Action,
            CreatedAt = item.CreatedAt,
        }).ToList();
    }

    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.MinValue;

    private static DownloadJobRecord ReadDownloadJob(SqliteDataReader reader)
    {
        var job = new DownloadJobRecord
        {
            Id = reader.GetString(reader.GetOrdinal("id")),
            TrackId = reader.IsDBNull(reader.GetOrdinal("track_id"))
                ? null
                : reader.GetInt64(reader.GetOrdinal("track_id")),
            RecordingMbid = reader.IsDBNull(reader.GetOrdinal("recording_mbid"))
                ? null
                : reader.GetString(reader.GetOrdinal("recording_mbid")),
            Isrc = reader.IsDBNull(reader.GetOrdinal("isrc"))
                ? null
                : reader.GetString(reader.GetOrdinal("isrc")),
            Artist = reader.GetString(reader.GetOrdinal("artist")),
            Title = reader.GetString(reader.GetOrdinal("title")),
            DurationSeconds = reader.IsDBNull(reader.GetOrdinal("duration_seconds"))
                ? null
                : reader.GetInt32(reader.GetOrdinal("duration_seconds")),
            Format = reader.GetString(reader.GetOrdinal("format")),
            Target = reader.GetString(reader.GetOrdinal("target")),
            TargetPlaylist = reader.IsDBNull(reader.GetOrdinal("target_playlist"))
                ? "downloads"
                : reader.GetString(reader.GetOrdinal("target_playlist")),
            Source = reader.IsDBNull(reader.GetOrdinal("source"))
                ? "user"
                : reader.GetString(reader.GetOrdinal("source")),
            Priority = reader.IsDBNull(reader.GetOrdinal("priority"))
                ? "normal"
                : reader.GetString(reader.GetOrdinal("priority")),
            Status = reader.GetString(reader.GetOrdinal("status")),
            Path = reader.IsDBNull(reader.GetOrdinal("path"))
                ? null
                : reader.GetString(reader.GetOrdinal("path")),
            Error = reader.IsDBNull(reader.GetOrdinal("error"))
                ? null
                : reader.GetString(reader.GetOrdinal("error")),
            Attempts = reader.GetInt32(reader.GetOrdinal("attempts")),
            CreatedAt = DateTimeOffset.TryParse(reader.GetString(reader.GetOrdinal("created_at")), out var created)
                ? created
                : DateTimeOffset.MinValue,
            UpdatedAt = DateTimeOffset.TryParse(reader.GetString(reader.GetOrdinal("updated_at")), out var updated)
                ? updated
                : DateTimeOffset.MinValue,
        };
        return job;
    }
}
