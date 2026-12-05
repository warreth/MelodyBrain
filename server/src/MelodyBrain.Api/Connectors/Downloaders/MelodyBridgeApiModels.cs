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

public sealed class MelodyBridgeConnection
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("username")]
    public string? Username { get; set; }

    [JsonPropertyName("api_key")]
    public string? ApiKey { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("has_api_key")]
    public bool HasApiKey { get; set; }

    [JsonPropertyName("has_token")]
    public bool HasToken { get; set; }

    [JsonPropertyName("user_id")]
    public string? UserId { get; set; }

    [JsonPropertyName("has_managed_library")]
    public bool HasManagedLibrary { get; set; }

    [JsonPropertyName("library_path")]
    public string? LibraryPath { get; set; }

    [JsonPropertyName("warning")]
    public string? Warning { get; set; }
}

public sealed class MelodyBridgeConnectionRequest
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("username")]
    public string? Username { get; set; }

    [JsonPropertyName("api_key")]
    public string? ApiKey { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("user_id")]
    public string? UserId { get; set; }

    [JsonPropertyName("library_path")]
    public string? LibraryPath { get; set; }

    [JsonPropertyName("library_path_in_server")]
    public string? LibraryPathInServer { get; set; }

    [JsonPropertyName("allow_copies")]
    public bool AllowCopies { get; set; }

    [JsonPropertyName("update_existing")]
    public bool UpdateExisting { get; set; }
}
