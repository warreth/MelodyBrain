using System.Text.Json.Serialization;

namespace MelodyBrain.Api.Connectors.Downloaders;

public sealed class MelodyBridgeTrackRequest
{
    [JsonPropertyName("isrc")]
    public string? Isrc { get; set; }

    [JsonPropertyName("recording_mbid")]
    public string? RecordingMbid { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("duration_seconds")]
    public int? DurationSeconds { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; } = "default";

    [JsonPropertyName("target_playlist")]
    public string? TargetPlaylist { get; set; } = "downloads";

    [JsonPropertyName("priority")]
    public string? Priority { get; set; } = "normal";
}

public sealed class MelodyBridgeHealth
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("app")]
    public string? App { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("downloads_playlist_id")]
    public string? DownloadsPlaylistId { get; set; }

    [JsonPropertyName("liked_playlist_id")]
    public string? LikedPlaylistId { get; set; }

    [JsonPropertyName("features")]
    public List<string> Features { get; set; } = new();

    [JsonPropertyName("preflight_warnings")]
    public List<MelodyBridgePreflightWarning> PreflightWarnings { get; set; } = new();
}

public sealed class MelodyBridgePreflightWarning
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("secondary_path")]
    public string? SecondaryPath { get; set; }
}

public sealed class MelodyBridgePlaylist
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("is_system_downloads")]
    public bool IsSystemDownloads { get; set; }

    [JsonPropertyName("is_system_liked")]
    public bool IsSystemLiked { get; set; }

    [JsonPropertyName("quality")]
    public string? Quality { get; set; }

    [JsonPropertyName("quality_stored")]
    public string? QualityStored { get; set; }
}

public sealed class MelodyBridgeDownloadsSettings
{
    [JsonPropertyName("playlist_id")]
    public string? PlaylistId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("retention_days")]
    public int RetentionDays { get; set; }

    [JsonPropertyName("max_gb")]
    public double MaxGb { get; set; }

    [JsonPropertyName("max_bytes")]
    public long MaxBytes { get; set; }

    [JsonPropertyName("quality")]
    public string? Quality { get; set; }

    [JsonPropertyName("quality_name")]
    public string? QualityName { get; set; }

    [JsonPropertyName("managed_connection_id")]
    public string? ManagedConnectionId { get; set; }

    [JsonPropertyName("used_bytes")]
    public long? UsedBytes { get; set; }

    [JsonPropertyName("track_count")]
    public int? TrackCount { get; set; }

    [JsonPropertyName("eviction_policy")]
    public string? EvictionPolicy { get; set; }
}

public sealed class MelodyBridgeDownloadsUpdate
{
    [JsonPropertyName("retention_days")]
    public int? RetentionDays { get; set; }

    [JsonPropertyName("max_gb")]
    public double? MaxGb { get; set; }

    [JsonPropertyName("quality")]
    public string? Quality { get; set; }

    [JsonPropertyName("managed_connection_id")]
    public string? ManagedConnectionId { get; set; }
}

public sealed class MelodyBridgeDownloadsStatusSummary
{
    [JsonPropertyName("queued")]
    public int Queued { get; set; }

    [JsonPropertyName("downloading")]
    public int Downloading { get; set; }

    [JsonPropertyName("completed")]
    public int Completed { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }

    [JsonPropertyName("total")]
    public int Total { get; set; }
}

public sealed class MelodyBridgeDownloadsStatusItem
{
    [JsonPropertyName("job_id")]
    public string JobId { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "queued";

    [JsonPropertyName("stage")]
    public string? Stage { get; set; }

    [JsonPropertyName("progress_percent")]
    public int ProgressPercent { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("recording_mbid")]
    public string? RecordingMbid { get; set; }

    [JsonPropertyName("target_playlist_id")]
    public string? TargetPlaylistId { get; set; }

    [JsonPropertyName("already_exists")]
    public bool AlreadyExists { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("melody_id")]
    public string? MelodyId { get; set; }

    [JsonPropertyName("plugin")]
    public string? Plugin { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class MelodyBridgeDownloadsStatusResponse
{
    [JsonPropertyName("summary")]
    public MelodyBridgeDownloadsStatusSummary Summary { get; set; } = new();

    [JsonPropertyName("items")]
    public List<MelodyBridgeDownloadsStatusItem> Items { get; set; } = new();
}
