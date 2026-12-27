using System.Text.Json;

namespace MelodyBrain.JellyfinPlugin.Services;

public sealed class HubHealthResponse
{
    public string Status { get; set; } = string.Empty;
    public bool ModelReady { get; set; }
}

public sealed class HubServerRegisterRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string ServerType { get; set; } = "jellyfin";
    public string ServerName { get; set; } = string.Empty;
    public string? PluginVersion { get; set; }
    public List<string> Capabilities { get; set; } = new();
}

public sealed class HubLibraryItemInput
{
    public string ServerItemId { get; set; } = string.Empty;
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Album { get; set; }
    public int? Year { get; set; }
}

public sealed class HubLibrarySyncRequest
{
    public string ServerId { get; set; } = string.Empty;
    public bool ReplaceAll { get; set; } = true;
    public List<HubLibraryItemInput> Items { get; set; } = new();
}

public sealed class HubLibrarySyncResponse
{
    public string ServerId { get; set; } = string.Empty;
    public int Total { get; set; }
    public int Matched { get; set; }
    public int Unmatched { get; set; }
}

public sealed class HubLibraryDeleteRequest
{
    public string ServerId { get; set; } = string.Empty;
    public List<string> ServerItemIds { get; set; } = new();
}

public sealed class HubPlaylistTrackInput
{
    public string ServerItemId { get; set; } = string.Empty;
    public long? TrackId { get; set; }
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

public sealed class HubPlaylistSyncItem
{
    public string PlaylistId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<HubPlaylistTrackInput> Tracks { get; set; } = new();
}

public sealed class HubPlaylistsSyncRequest
{
    public string ServerId { get; set; } = string.Empty;
    public bool ReplaceAll { get; set; } = true;
    public List<HubPlaylistSyncItem> Playlists { get; set; } = new();
}

public sealed class HubFavoritesSyncRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string UserId { get; set; } = "default";
    public List<HubPlaylistTrackInput> Items { get; set; } = new();
}

public sealed class HubEventInput
{
    public string? ServerId { get; set; }
    public string? UserId { get; set; }
    public string? ServerItemId { get; set; }
    public long? TrackId { get; set; }
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string? Artist { get; set; }
    public string? Title { get; set; }
    public string EventType { get; set; } = "completed";
    public int? DurationSeconds { get; set; }
    public int? ListenedSeconds { get; set; }
    public DateTimeOffset? PlayedAt { get; set; }
}

public sealed class HubSeedInput
{
    public string? ServerItemId { get; set; }
    public string? Mbid { get; set; }
    public string? Artist { get; set; }
    public List<string>? Artists { get; set; }
    public string? Title { get; set; }
    public string? Query { get; set; }
}

public sealed class HubSimilarRequest
{
    public string? ServerId { get; set; }
    public string? UserId { get; set; }
    public HubSeedInput? Seed { get; set; }
    public List<HubSeedInput> Seeds { get; set; } = new();
    public bool LibraryOnly { get; set; } = true;
    public bool IncludeMissing { get; set; }
    public int? FamiliarityMix { get; set; }
    public int Limit { get; set; } = 25;
    public int PrefetchMissingCount { get; set; }
    public string? RequestSource { get; set; }
    public string? ClientName { get; set; }
    public List<string>? ExcludeServerItemIds { get; set; }
    public bool? ExcludeRecentPlayed { get; set; }
}

public sealed class HubClientActivityRequest
{
    public string Category { get; set; } = "queue";
    public string Source { get; set; } = "jellyfin_plugin";
    public string? ClientName { get; set; }
    public string? ServerId { get; set; }
    public string? SessionId { get; set; }
    public string? Action { get; set; }
    public List<string>? TrackIds { get; set; }
    public string Status { get; set; } = "ok";
    public string Summary { get; set; } = string.Empty;
    public string? Decision { get; set; }
    public string? Reason { get; set; }
}

public sealed class HubNowPlayingRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string? ClientName { get; set; }
    public string? DeviceId { get; set; }
    public string? ItemId { get; set; }
    public string? Artist { get; set; }
    public string? Title { get; set; }
    public string? Album { get; set; }
    public bool IsPlaying { get; set; }
    public bool IsPaused { get; set; }
    public long PositionMs { get; set; }
    public long? DurationMs { get; set; }
    public bool ClientRadioActive { get; set; }
    public string? ClientRadioClientName { get; set; }
    public string? ClientRadioSource { get; set; }
    public DateTimeOffset? ClientRadioExpiresAt { get; set; }
}

public sealed class HubNowPlayingResponse
{
    public bool Ok { get; set; }
    public bool WantsArtwork { get; set; }
}

public sealed class HubNowPlayingArtworkRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string ContentType { get; set; } = "image/jpeg";
    public string Base64 { get; set; } = string.Empty;
}

public sealed class HubPluginConfig
{
    public string ServerId { get; set; } = string.Empty;
    public bool SmartQueueEnabled { get; set; }
    public int SmartQueueTriggerPercent { get; set; } = 50;
    public int SmartQueueBatchSize { get; set; } = 4;
    public int SmartQueueFamiliarityMix { get; set; } = 50;
    public bool SmartShuffleLiveEnabled { get; set; }
    public int SmartShuffleInsertInterval { get; set; } = 3;
    public int SmartShuffleFamiliarityMix { get; set; } = 60;
    public bool PersonalizationEnabled { get; set; } = true;
    public bool AutoDownloadMissingEnabled { get; set; }
    public int AutoDownloadDailyLimit { get; set; } = 20;
    public int PollIntervalSeconds { get; set; } = 60;
}

public sealed class HubRecommendItem
{
    public long TrackId { get; set; }
    public string? ServerItemId { get; set; }
    public string? RecordingMbid { get; set; }
    public string? Isrc { get; set; }
    public string ArtistName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public double Score { get; set; }
    public int MatchPercent { get; set; }
    public bool InLibrary { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class HubSimilarResponse
{
    public List<HubRecommendItem> Items { get; set; } = new();
}

public sealed class HubPlaylistActionRequest
{
    public string? ServerId { get; set; }
    public string PlaylistId { get; set; } = string.Empty;
    public string Mode { get; set; } = "create_copy";
    public bool PreviewOnly { get; set; }
    public string? TargetName { get; set; }
    public int Limit { get; set; } = 12;
    public int InsertEvery { get; set; } = 3;
    public bool PrefetchMissing { get; set; }
}

public sealed class HubPlaylistActionResponse
{
    public bool Ok { get; set; }
    public string? SnapshotId { get; set; }
    public string? PendingActionId { get; set; }
    public string ActionType { get; set; } = "extend";
    public string Mode { get; set; } = "create_copy";
    public string OriginalPlaylistId { get; set; } = string.Empty;
    public string OriginalPlaylistName { get; set; } = string.Empty;
    public string TargetPlaylistId { get; set; } = string.Empty;
    public string TargetPlaylistName { get; set; } = string.Empty;
}

public sealed class HubUndoResponse
{
    public bool Ok { get; set; }
    public string SnapshotId { get; set; } = string.Empty;
    public string? PendingActionId { get; set; }
    public bool Undone { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class HubPendingAction
{
    public string Id { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public string? SnapshotId { get; set; }
    public string ActionType { get; set; } = string.Empty;
    public JsonElement Payload { get; set; }
    public string Status { get; set; } = "pending";
}

public sealed class HubPendingActionPayload
{
    public string? SnapshotId { get; set; }
    public string? PlaylistId { get; set; }
    public string? SourcePlaylistId { get; set; }
    public string? Name { get; set; }
    public List<string> TrackIds { get; set; } = new();
}

public sealed class HubActionCompleteRequest
{
    public bool Ok { get; set; } = true;
    public string? TargetPlaylistId { get; set; }
    public string? Error { get; set; }
}

public sealed class HubMixRequest
{
    public string? ServerId { get; set; }
    public string? UserId { get; set; }
    public string Type { get; set; } = "discover_weekly";
    public int Limit { get; set; } = 25;
    public int MixCount { get; set; } = 3;
    public int TracksPerMix { get; set; } = 15;
}

public sealed class HubDailyMixDto
{
    public string Name { get; set; } = string.Empty;
    public int Cluster { get; set; }
    public List<HubRecommendItem> Items { get; set; } = new();
}

public sealed class HubMixResponse
{
    public string Type { get; set; } = string.Empty;
    public List<HubRecommendItem> Items { get; set; } = new();
    public List<HubDailyMixDto> Mixes { get; set; } = new();
}

public sealed class HubPathTrackInput
{
    public string? ServerItemId { get; set; }
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string? Artist { get; set; }
    public string? Title { get; set; }
    public string? Query { get; set; }
}

public sealed class HubPathRequest
{
    public string? ServerId { get; set; }
    public string? UserId { get; set; }
    public HubPathTrackInput? StartTrack { get; set; }
    public HubPathTrackInput? EndTrack { get; set; }
    public int MaxSteps { get; set; } = 15;
    public bool LibraryOnly { get; set; } = true;
    public string? RequestSource { get; set; }
    public string? ClientName { get; set; }
}

public sealed class HubPathStep
{
    public long TrackId { get; set; }
    public string? ServerItemId { get; set; }
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public double Distance { get; set; }
}

public sealed class HubPathResponse
{
    public List<HubPathStep> Path { get; set; } = new();
    public double TotalDistance { get; set; }
}
