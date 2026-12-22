using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MelodyBrain.Api.Configuration;

public sealed record ActivityTrackEntry(
    long? TrackId,
    string Artist,
    string Title,
    string Status,
    string? Reason = null,
    string? ServerItemId = null);

public sealed record ActivityEventRecord
{
    public long Id { get; init; }
    public string Category { get; init; } = "general";
    public string Source { get; init; } = "system";
    public string? ClientName { get; init; }
    public string? ServerId { get; init; }
    public string Status { get; init; } = "ok";
    public string Summary { get; init; } = string.Empty;
    public string? Decision { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyList<ActivityTrackEntry> Tracks { get; init; } = Array.Empty<ActivityTrackEntry>();
    public string? RawJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class ActivityEventInput
{
    public string Category { get; set; } = "general";
    public string Source { get; set; } = "system";
    public string? ClientName { get; set; }
    public string? ServerId { get; set; }
    public string Status { get; set; } = "ok";
    public string Summary { get; set; } = string.Empty;
    public string? Decision { get; set; }
    public string? Reason { get; set; }
    public IReadOnlyList<ActivityTrackEntry>? Tracks { get; set; }
    public object? Raw { get; set; }
}

public sealed partial class AppConfigStore
{
    private const int MaxActivityEvents = 2000;

    private volatile bool _activityTableReady;

    private void EnsureActivityTable()
    {
        if (_activityTableReady) return;
        lock (_writeGate)
        {
            if (_activityTableReady) return;
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS activity_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    category TEXT NOT NULL,
                    source TEXT NOT NULL,
                    client_name TEXT,
                    server_id TEXT,
                    status TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    decision TEXT,
                    reason TEXT,
                    tracks_json TEXT,
                    raw_json TEXT,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_activity_events_created
                    ON activity_events(created_at DESC);
                CREATE INDEX IF NOT EXISTS idx_activity_events_category
                    ON activity_events(category, id DESC);
                CREATE INDEX IF NOT EXISTS idx_activity_events_category_created
                    ON activity_events(category, created_at DESC);
                """;
            command.ExecuteNonQuery();
            _activityTableReady = true;
        }
    }

    public long AddActivityEvent(ActivityEventInput input)
    {
        EnsureActivityTable();
        var now = DateTimeOffset.UtcNow;
        var tracksJson = input.Tracks is { Count: > 0 }
            ? JsonSerializer.Serialize(input.Tracks, JsonOptions)
            : null;
        string? rawJson = null;
        if (input.Raw is string rawStr)
        {
            rawJson = rawStr;
        }
        else if (input.Raw is not null)
        {
            try
            {
                rawJson = JsonSerializer.Serialize(input.Raw, JsonOptions);
            }
            catch
            {
                rawJson = null;
            }
        }

        if (rawJson is { Length: > 16000 })
        {
            rawJson = rawJson[..16000];
        }

        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO activity_events(
                    category, source, client_name, server_id, status,
                    summary, decision, reason, tracks_json, raw_json, created_at)
                VALUES (
                    $category, $source, $clientName, $serverId, $status,
                    $summary, $decision, $reason, $tracksJson, $rawJson, $createdAt);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$category", string.IsNullOrWhiteSpace(input.Category) ? "general" : input.Category.Trim().ToLowerInvariant());
            command.Parameters.AddWithValue("$source", string.IsNullOrWhiteSpace(input.Source) ? "system" : input.Source.Trim());
            command.Parameters.AddWithValue("$clientName", (object?)input.ClientName ?? DBNull.Value);
            command.Parameters.AddWithValue("$serverId", (object?)input.ServerId ?? DBNull.Value);
            command.Parameters.AddWithValue("$status", string.IsNullOrWhiteSpace(input.Status) ? "ok" : input.Status.Trim().ToLowerInvariant());
            command.Parameters.AddWithValue("$summary", (input.Summary ?? string.Empty).Trim());
            command.Parameters.AddWithValue("$decision", (object?)input.Decision ?? DBNull.Value);
            command.Parameters.AddWithValue("$reason", (object?)input.Reason ?? DBNull.Value);
            command.Parameters.AddWithValue("$tracksJson", (object?)tracksJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$rawJson", (object?)rawJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$createdAt", now.ToString("O", CultureInfo.InvariantCulture));
            var id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);

            if (id % 50 == 0)
            {
                using var prune = connection.CreateCommand();
                prune.CommandText = """
                    DELETE FROM activity_events
                    WHERE id NOT IN (
                        SELECT id FROM activity_events ORDER BY id DESC LIMIT $keep
                    )
                    """;
                prune.Parameters.AddWithValue("$keep", MaxActivityEvents);
                prune.ExecuteNonQuery();
            }
            return id;
        }
    }

    public IReadOnlyList<ActivityEventRecord> ListActivityEvents(
        string? category = null,
        string? status = null,
        string? query = null,
        int limit = 100)
    {
        EnsureActivityTable();
        var clamped = Math.Clamp(limit, 1, 500);
        using var connection = Open();
        using var command = connection.CreateCommand();

        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("category = $category");
            command.Parameters.AddWithValue("$category", category.Trim().ToLowerInvariant());
        }
        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
        {
            clauses.Add("status = $status");
            command.Parameters.AddWithValue("$status", status.Trim().ToLowerInvariant());
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            clauses.Add("(summary LIKE $q OR decision LIKE $q OR reason LIKE $q OR client_name LIKE $q OR source LIKE $q OR tracks_json LIKE $q)");
            command.Parameters.AddWithValue("$q", $"%{query.Trim()}%");
        }

        var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
        command.CommandText = $"""
            SELECT id, category, source, client_name, server_id, status,
                   summary, decision, reason, tracks_json, raw_json, created_at
            FROM activity_events
            {where}
            ORDER BY id DESC
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", clamped);

        using var reader = command.ExecuteReader();
        var list = new List<ActivityEventRecord>();
        while (reader.Read())
        {
            IReadOnlyList<ActivityTrackEntry> tracks = Array.Empty<ActivityTrackEntry>();
            if (!reader.IsDBNull(9))
            {
                try
                {
                    tracks = JsonSerializer.Deserialize<List<ActivityTrackEntry>>(reader.GetString(9), JsonOptions)
                        ?? new List<ActivityTrackEntry>();
                }
                catch (JsonException)
                {
                    tracks = Array.Empty<ActivityTrackEntry>();
                }
            }
            list.Add(new ActivityEventRecord
            {
                Id = reader.GetInt64(0),
                Category = reader.GetString(1),
                Source = reader.GetString(2),
                ClientName = reader.IsDBNull(3) ? null : reader.GetString(3),
                ServerId = reader.IsDBNull(4) ? null : reader.GetString(4),
                Status = reader.GetString(5),
                Summary = reader.GetString(6),
                Decision = reader.IsDBNull(7) ? null : reader.GetString(7),
                Reason = reader.IsDBNull(8) ? null : reader.GetString(8),
                Tracks = tracks,
                RawJson = reader.IsDBNull(10) ? null : reader.GetString(10),
                CreatedAt = ParseTime(reader.GetString(11)),
            });
        }
        return list;
    }

    public void AddQueueAction(
        string? sessionId,
        string? deviceName,
        string action,
        IReadOnlyList<string> trackIds,
        string status,
        string? message)
    {
        lock (_writeGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO queue_actions(session_id, device_name, action, track_ids, status, message, created_at)
                VALUES ($sessionId, $deviceName, $action, $trackIds, $status, $message, $createdAt)
                """;
            command.Parameters.AddWithValue("$sessionId", (object?)sessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$deviceName", (object?)deviceName ?? DBNull.Value);
            command.Parameters.AddWithValue("$action", action);
            command.Parameters.AddWithValue("$trackIds", string.Join(",", trackIds));
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
            command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }
}
