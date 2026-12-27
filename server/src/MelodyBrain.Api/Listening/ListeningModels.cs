using MelodyBrain.Api.Connectors;

namespace MelodyBrain.Api.Listening;

public static class ListeningEventTypes
{
    public const string Completed = "completed";
    public const string EarlySkip = "early_skip";
    public const string MidSkip = "mid_skip";
    public const string Replayed = "replayed";
    public const string SyncedPlay = "synced_play";

    public static bool IsValid(string? value) =>
        value is Completed or EarlySkip or MidSkip or Replayed or SyncedPlay;
}

public static class FeedbackSources
{
    public const string User = "user";
    public const string Favorite = "favorite";
}

public static class FeedbackActions
{
    public const string LessLike = "less_like_this";
    public const string ThumbsDown = "thumbs_down";
    public const string Boost = "boost";
    public const string Liked = "liked";
    public const string ArtistMute = "artist_mute";

    public static bool IsValid(string? value) =>
        value is LessLike or ThumbsDown or Boost or Liked or ArtistMute;

    public static bool IsNegative(string? value) =>
        value is LessLike or ThumbsDown or ArtistMute;

    public static bool IsPositive(string? value) =>
        value is Boost or Liked;
}

public sealed class ListeningEventRecord
{
    public long Id { get; set; }
    public string? ServerUserId { get; set; }
    public long? TrackId { get; set; }
    public string? TrackMbid { get; set; }
    public string? ServerItemId { get; set; }
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public int ListenedSeconds { get; set; }
    public int? DurationSeconds { get; set; }
    public double CompletionRatio { get; set; }
    public string EventType { get; set; } = ListeningEventTypes.SyncedPlay;
    public int HourOfDay { get; set; }
    public int DayOfWeek { get; set; }
    public string Source { get; set; } = "session_live";
    public string ArtistKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ListeningAggregateRecord
{
    public string ServerUserId { get; set; } = string.Empty;
    public string TrackKey { get; set; } = string.Empty;
    public long? TrackId { get; set; }
    public string? TrackMbid { get; set; }
    public string ArtistKey { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public int CompletedCount { get; set; }
    public int SkipCount { get; set; }
    public DateTimeOffset LastPlayedAt { get; set; }
}

public sealed class TrackFeedbackRecord
{
    public long Id { get; set; }
    public long? TrackId { get; set; }
    public long? ArtistId { get; set; }
    public string? RecordingMbid { get; set; }
    public string ArtistName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Action { get; set; } = FeedbackActions.LessLike;
    public string Source { get; set; } = FeedbackSources.User;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class QueueActionRecord
{
    public long Id { get; set; }
    public string? SessionId { get; set; }
    public string? DeviceName { get; set; }
    public string Action { get; set; } = string.Empty;
    public string TrackIds { get; set; } = string.Empty;
    public string Status { get; set; } = "ok";
    public string? Message { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ListeningSyncState
{
    public string Provider { get; set; } = string.Empty;
    public string ServerItemId { get; set; } = string.Empty;
    public int LastPlayCount { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }
}

public sealed class FeedbackRequest
{
    public long? TrackId { get; set; }
    public long? ArtistId { get; set; }
    public string? RecordingMbid { get; set; }
    public string Action { get; set; } = FeedbackActions.LessLike;
}

public sealed class FeedbackResponse
{
    public long Id { get; init; }
    public long? TrackId { get; init; }
    public long? ArtistId { get; init; }
    public string? RecordingMbid { get; init; }
    public string Action { get; init; } = FeedbackActions.LessLike;
    public string ArtistName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class TasteArtist
{
    public long? ArtistId { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Plays { get; init; }
}

public sealed class TasteEvent
{
    public long Id { get; init; }
    public string? Artist { get; init; }
    public string? Title { get; init; }
    public string EventType { get; init; } = string.Empty;
    public DateTimeOffset StartedAt { get; init; }
    public int ListenedSeconds { get; init; }
    public int? DurationSeconds { get; init; }
    public string Source { get; init; } = string.Empty;
}

public sealed class TasteSummary
{
    public int TotalEvents { get; init; }
    public int Completed { get; init; }
    public int EarlySkips { get; init; }
    public int MidSkips { get; init; }
    public int Replayed { get; init; }
    public int SyncedPlays { get; init; }
    public int LivePlays { get; init; }
    public string ActiveTimeSlot { get; init; } = "unknown";
    public string ActiveDayPart { get; init; } = "unknown";
    public IReadOnlyList<TasteArtist> TopArtists { get; init; } = Array.Empty<TasteArtist>();
    public IReadOnlyList<string> TopTags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<FeedbackResponse> LessLike { get; init; } = Array.Empty<FeedbackResponse>();
    public IReadOnlyList<TasteEvent> Recent { get; init; } = Array.Empty<TasteEvent>();
    public int LibraryTracks { get; init; }
    public bool TrackingEnabled { get; init; }
    public bool PersonalizationEnabled { get; init; }
    public bool HasEnoughHistory { get; init; }
}

public sealed class ListenBrainzImportRequest
{
    public string Username { get; set; } = string.Empty;
    public string? Token { get; set; }
    public bool Incremental { get; set; }
    public int MaxListens { get; set; }
    public bool SaveCredentials { get; set; }
}

public sealed class ListenBrainzTestRequest
{
    public string Username { get; set; } = string.Empty;
    public string? Token { get; set; }
}

public sealed class ListenBrainzTestResult
{
    public bool Ok { get; init; }
    public string? Username { get; init; }
    public long? ListenCount { get; init; }
    public bool? TokenValid { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed class HistoryImportResult
{
    public bool Ok { get; init; }
    public int Imported { get; init; }
    public int AlreadyImported { get; init; }
    public int Matched { get; init; }
    public int Skipped { get; init; }
    public int PagesFetched { get; init; }
    public long? TotalListens { get; init; }
    public int? ProgressPercent { get; init; }
    public DateTimeOffset? OldestDate { get; init; }
    public DateTimeOffset? NewestDate { get; init; }
    public bool Cancelled { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed class HistoryImportStatus
{
    public string State { get; init; } = "idle";
    public string? Source { get; init; }
    public string? Username { get; init; }
    public int Imported { get; init; }
    public int AlreadyImported { get; init; }
    public int Matched { get; init; }
    public int Skipped { get; init; }
    public int PagesFetched { get; init; }
    public long? TotalListens { get; init; }
    public int? ProgressPercent { get; init; }
    public DateTimeOffset? OldestDate { get; init; }
    public DateTimeOffset? NewestDate { get; init; }
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

public sealed class QueueActionResult
{
    public bool Queued { get; init; }
    public int Added { get; init; }
    public int PrefetchQueued { get; init; }
    public string Message { get; init; } = string.Empty;
}
