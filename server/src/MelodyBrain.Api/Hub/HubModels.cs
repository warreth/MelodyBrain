namespace MelodyBrain.Api.Hub;

public sealed class ServerRegisterRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string ServerType { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public string? PluginVersion { get; set; }
    public List<string>? Capabilities { get; set; }
}

public sealed class RegisteredServerDto
{
    public string ServerId { get; init; } = string.Empty;
    public string ServerType { get; init; } = string.Empty;
    public string ServerName { get; init; } = string.Empty;
    public string? PluginVersion { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
    public DateTimeOffset LastSeenAt { get; init; }
    public int SyncedTrackCount { get; init; }
    public int SyncedTracks { get; init; }
    public int MatchedTrackCount { get; init; }
    public int PlaylistCount { get; init; }
    public bool IsConnected { get; init; }
    public bool IsBlocked { get; init; }
    public DateTimeOffset? BlockedAt { get; init; }
}

public sealed class ServerHeartbeatRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string? ServerType { get; set; }
    public string? ServerName { get; set; }
    public string? PluginVersion { get; set; }
}

public sealed class HubPluginConfigResponse
{
    public string ServerId { get; init; } = string.Empty;
    public bool SmartQueueEnabled { get; init; }
    public int SmartQueueTriggerPercent { get; init; } = 50;
    public int SmartQueueBatchSize { get; init; } = 4;
    public int SmartQueueFamiliarityMix { get; init; } = 50;
    public bool SmartShuffleLiveEnabled { get; init; }
    public int SmartShuffleInsertInterval { get; init; } = 3;
    public int SmartShuffleFamiliarityMix { get; init; } = 60;
    public bool PersonalizationEnabled { get; init; } = true;
    public bool AutoDownloadMissingEnabled { get; init; }
    public int AutoDownloadDailyLimit { get; init; } = 20;
    public int PollIntervalSeconds { get; init; } = 60;
}

public sealed class HubDiagnosticWarningDto
{
    public string Code { get; init; } = string.Empty;
    public string Severity { get; init; } = "warning";
    public string Message { get; init; } = string.Empty;
    public int Count { get; init; }
}

public sealed class HubDownloadActivityItemDto
{
    public string Id { get; init; } = string.Empty;
    public string? ServerId { get; init; }
    public long? TrackId { get; init; }
    public string? TrackMbid { get; init; }
    public string Artist { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? TargetPlaylist { get; init; }
    public string Status { get; init; } = "queued";
    public int ProgressPercent { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? AppearedInLibraryAt { get; init; }
    public bool MissingInLibrary { get; init; }
}

public sealed class HubDownloadActivityResponse
{
    public bool Configured { get; init; }
    public bool Reachable { get; init; }
    public int ActiveCount { get; init; }
    public int QueuedCount { get; init; }
    public int DownloadingCount { get; init; }
    public int CompletedCount { get; init; }
    public int FailedCount { get; init; }
    public int WaitingForLibraryCount { get; init; }
    public int MissingInLibraryCount { get; init; }
    public List<HubDiagnosticWarningDto> Warnings { get; init; } = new();
    public List<HubDownloadActivityItemDto> Items { get; init; } = new();
}

public sealed class HubStatusResponse
{
    public bool ModelReady { get; init; }
    public string ActiveTier { get; init; } = "none";
    public MelodyBrain.Api.Models.ModelInfo Model { get; init; } = default!;
    public IReadOnlyList<RegisteredServerDto> Servers { get; init; } = Array.Empty<RegisteredServerDto>();
    public MelodyBridgeStatusDto MelodyBridge { get; init; } = new();
    public NowPlayingRecord? NowPlaying { get; init; }
    public ClientRadioPauseDto ClientRadioPause { get; init; } = new();
    public List<HubDiagnosticWarningDto> Warnings { get; init; } = new();
}

public sealed class MelodyBridgeStatusDto
{
    public bool Configured { get; init; }
    public string? Url { get; init; }
    public string? PublicUrl { get; init; }
    public bool Reachable { get; init; }
    public bool AutoDetected { get; init; }
    public string? Version { get; init; }
    public string Message { get; init; } = string.Empty;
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
    public double? Bpm { get; set; }
}

public sealed class HubLibrarySyncRequest
{
    public string ServerId { get; set; } = string.Empty;
    public bool ReplaceAll { get; set; } = true;
    public List<HubLibraryItemInput> Items { get; set; } = new();
}

public sealed class HubLibraryDeleteRequest
{
    public string ServerId { get; set; } = string.Empty;
    public List<string> ServerItemIds { get; set; } = new();
}

public sealed class HubLibrarySyncResponse
{
    public string ServerId { get; init; } = string.Empty;
    public int Total { get; init; }
    public int Matched { get; init; }
    public int Unmatched { get; init; }
    public DateTimeOffset SyncedAt { get; init; } = DateTimeOffset.UtcNow;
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
    public List<HubEventInput>? Events { get; set; }
}

public sealed class HubEventsResponse
{
    public int Accepted { get; init; }
    public int Deduplicated { get; init; }
    public int Unmatched { get; init; }
}

public sealed class HubFavoritesSyncRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string UserId { get; set; } = "default";
    public List<HubPlaylistTrackInput> Items { get; set; } = new();
}

public sealed class HubSimilarRequest
{
    public string? ServerId { get; set; }
    public string? UserId { get; set; }
    public long? SeedTrackId { get; set; }
    public MelodyBrain.Api.Models.SeedInput? Seed { get; set; }
    public List<MelodyBrain.Api.Models.SeedInput> Seeds { get; set; } = new();
    public bool LibraryOnly { get; set; }
    public bool IncludeMissing { get; set; } = true;
    public int? FamiliarityMix { get; set; }
    public int Limit { get; set; } = 25;
    public double Adventure { get; set; } = 0.5;
    public string? GenreFilter { get; set; }
    public bool? UsePersonalization { get; set; }
    public int PrefetchMissingCount { get; set; }
    public string? RequestSource { get; set; }
    public string? ClientName { get; set; }
    public List<string>? ExcludeServerItemIds { get; set; }
    public List<long>? ExcludeTrackIds { get; set; }
    public bool? ExcludeRecentPlayed { get; set; }
}

public sealed class HubRecommendItemDto
{
    public long TrackId { get; init; }
    public string? ServerItemId { get; init; }
    public string? RecordingMbid { get; init; }
    public string? Isrc { get; init; }
    public long ArtistId { get; init; }
    public string ArtistName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public int? ReleaseYear { get; init; }
    public double Popularity { get; init; }
    public string? Tags { get; init; }
    public double Score { get; init; }
    public int MatchPercent { get; init; }
    public bool InLibrary { get; init; }
    public string Reason { get; init; } = "Similar vibe";
}

public sealed class HubSimilarResponse
{
    public string Mode { get; init; } = "similar";
    public MelodyBrain.Api.Models.ModelInfo Model { get; init; } = default!;
    public string? SeedMethod { get; init; }
    public long? SeedTrackId { get; init; }
    public int Count { get; init; }
    public int FamiliarityMix { get; init; }
    public int InLibraryCount { get; init; }
    public int DiscoveryCount { get; init; }
    public string? MixNote { get; init; }
    public int PrefetchQueued { get; init; }
    public List<HubRecommendItemDto> Items { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public long ElapsedMs { get; init; }
}

public sealed class HubMixRequest
{
    public string? ServerId { get; set; }
    public string? UserId { get; set; }
    public string Type { get; set; } = "discover_weekly";
    public int Limit { get; set; } = 25;
    public int MixCount { get; set; } = 4;
    public int TracksPerMix { get; set; } = 10;
    public bool LibraryOnly { get; set; }
    public int? FamiliarityMix { get; set; }
    public double Adventure { get; set; } = 0.5;
    public string? GenreFilter { get; set; }
}

public sealed class HubDailyMixDto
{
    public string Name { get; init; } = string.Empty;
    public int Cluster { get; init; }
    public int Count => Items.Count;
    public List<HubRecommendItemDto> Items { get; init; } = new();
}

public sealed class HubMixResponse
{
    public string Type { get; init; } = string.Empty;
    public MelodyBrain.Api.Models.ModelInfo Model { get; init; } = default!;
    public int Count { get; init; }
    public int FamiliarityMix { get; init; }
    public int InLibraryCount { get; init; }
    public int DiscoveryCount { get; init; }
    public string? MixNote { get; init; }
    public List<HubRecommendItemDto> Items { get; init; } = new();
    public List<HubDailyMixDto> Mixes { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public long ElapsedMs { get; init; }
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
    public int? FamiliarityMix { get; set; }
    public double Adventure { get; set; } = 0.5;
    public string? GenreFilter { get; set; }
    public string? MusicSource { get; set; }
    public double? BpmMin { get; set; }
    public double? BpmMax { get; set; }
    public bool IncludeHalfDoubleTime { get; set; }
    public List<long>? SelectedTrackIds { get; set; }
    public bool PrefetchMissing { get; set; }
}

public sealed class HubPlaylistActionTrackDto
{
    public string? ServerItemId { get; init; }
    public long? TrackId { get; init; }
    public string? RecordingMbid { get; init; }
    public string? Isrc { get; init; }
    public string Artist { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Source { get; init; } = "existing";
    public bool IsNew { get; init; }
    public bool InLibrary { get; init; }
    public bool WillDownload { get; init; }
    public double? MatchScore { get; init; }
    public int? MatchPercent { get; init; }
    public string? Reason { get; init; }
    public double? Bpm { get; init; }
    public string? BpmSource { get; init; }
    public string? BpmMatchKind { get; init; }
}

public sealed class HubPlaylistActionResponse
{
    public bool Ok { get; init; } = true;
    public string? SnapshotId { get; init; }
    public string? PendingActionId { get; init; }
    public string ServerId { get; init; } = string.Empty;
    public string ActionType { get; init; } = "extend";
    public string Mode { get; init; } = "create_copy";
    public bool PreviewOnly { get; init; }
    public string OriginalPlaylistId { get; init; } = string.Empty;
    public string OriginalPlaylistName { get; init; } = string.Empty;
    public string TargetPlaylistId { get; init; } = string.Empty;
    public string TargetPlaylistName { get; init; } = string.Empty;
    public int OriginalCount { get; init; }
    public int NewCount { get; init; }
    public int InLibraryNewCount { get; init; }
    public int MissingNewCount { get; init; }
    public int DownloadsQueued { get; init; }
    public List<string> DownloadJobIds { get; init; } = new();
    public List<HubPlaylistActionTrackDto> ExistingTracks { get; init; } = new();
    public List<HubPlaylistActionTrackDto> AddedTracks { get; init; } = new();
    public List<HubPlaylistActionTrackDto> MissingTracks { get; init; } = new();
    public List<HubPlaylistActionTrackDto> ProposedNewTracks { get; init; } = new();
    public List<HubPlaylistActionTrackDto> ResultTracks { get; init; } = new();
    public MelodyBrain.Api.Models.BpmFilterSummaryDto? BpmFilter { get; init; }
    public List<string> Warnings { get; init; } = new();
}

public sealed class HubPlaylistTrackBpmDto
{
    public string? ServerItemId { get; init; }
    public long? TrackId { get; init; }
    public string Artist { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public double? Bpm { get; init; }
    public string? BpmSource { get; init; }
}

public sealed class HubPlaylistBpmResponse
{
    public string PlaylistId { get; init; } = string.Empty;
    public string PlaylistName { get; init; } = string.Empty;
    public int TrackCount { get; init; }
    public int ResolvedCount { get; init; }
    public double? MedianBpm { get; init; }
    public double? MinBpm { get; init; }
    public double? MaxBpm { get; init; }
    public double? SuggestedMinBpm { get; init; }
    public double? SuggestedMaxBpm { get; init; }
    public List<HubPlaylistTrackBpmDto> Tracks { get; init; } = new();
}

public sealed class PlaylistSnapshotSummaryDto
{
    public string SnapshotId { get; init; } = string.Empty;
    public string ServerId { get; init; } = string.Empty;
    public string ActionType { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public string SourcePlaylistId { get; init; } = string.Empty;
    public string SourcePlaylistName { get; init; } = string.Empty;
    public string? TargetPlaylistId { get; init; }
    public string TargetPlaylistName { get; init; } = string.Empty;
    public int PreviousCount { get; init; }
    public int NewCount { get; init; }
    public bool Undone { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? UndoneAt { get; init; }
}

public sealed class HubUndoResponse
{
    public bool Ok { get; init; }
    public string SnapshotId { get; init; } = string.Empty;
    public string? PendingActionId { get; init; }
    public bool Undone { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed class PluginPendingActionDto
{
    public string Id { get; init; } = string.Empty;
    public string ServerId { get; init; } = string.Empty;
    public string? SnapshotId { get; init; }
    public string ActionType { get; init; } = string.Empty;
    public object Payload { get; init; } = new();
    public string Status { get; init; } = "pending";
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class PluginActionCompleteRequest
{
    public bool Ok { get; set; } = true;
    public string? TargetPlaylistId { get; set; }
    public string? Error { get; set; }
}

public sealed class HubPathTrackInput
{
    public string? ServerItemId { get; set; }
    public long? TrackId { get; set; }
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

public sealed class HubPathStepDto
{
    public long TrackId { get; init; }
    public string? ServerItemId { get; init; }
    public string? Mbid { get; init; }
    public string? Isrc { get; init; }
    public string Artist { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public double Distance { get; init; }
}

public sealed class HubPathResponse
{
    public List<HubPathStepDto> Path { get; init; } = new();
    public double TotalDistance { get; init; }
    public long ElapsedMs { get; init; }
}
