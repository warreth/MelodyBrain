namespace MelodyBrain.Api.Models;

public sealed class SeedInput
{
    public string? ServerItemId { get; set; }
    public long? TrackId { get; set; }
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string? Artist { get; set; }
    public List<string>? Artists { get; set; }
    public string? Title { get; set; }
    public string? Query { get; set; }
}

public sealed class HistoryInput
{
    public long? TrackId { get; set; }
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string? Artist { get; set; }
    public string? Title { get; set; }
    public DateTimeOffset? PlayedAt { get; set; }
}

public class RecommendationRequestBase
{
    public List<SeedInput> Seeds { get; set; } = new();
    public List<long> SeedTrackIds { get; set; } = new();
    public int Limit { get; set; } = 25;
    public double Adventure { get; set; } = 0.5;
    public string? GenreFilter { get; set; }
    public bool LibraryOnly { get; set; }
    public bool ExcludeLibrary { get; set; }
    public double? BpmMin { get; set; }
    public double? BpmMax { get; set; }
    public bool IncludeHalfDoubleTime { get; set; }
    public List<long> LibraryTrackIds { get; set; } = new();
    public List<HistoryInput> RecentHistory { get; set; } = new();
    public List<long> RecentTrackIds { get; set; } = new();
    public int? FamiliarityMix { get; set; }
    public bool UsePersonalization { get; set; } = true;
    public bool AllowRecentPlayed { get; set; }
}

public sealed class RadioRequest : RecommendationRequestBase
{
    public bool ExcludeSeeds { get; set; } = true;
}

public sealed class PlaylistExtendRequest : RecommendationRequestBase
{
    public int? Clusters { get; set; }
}

public sealed class DiscoverWeeklyRequest
{
    public List<HistoryInput> History { get; set; } = new();
    public int Limit { get; set; } = 30;
    public double Adventure { get; set; } = 0.5;
    public string? GenreFilter { get; set; }
    public bool ExcludeLibrary { get; set; } = true;
    public List<long> LibraryTrackIds { get; set; } = new();
    public List<long> RecentTrackIds { get; set; } = new();
    public int? FamiliarityMix { get; set; }
    public bool UsePersonalization { get; set; } = true;
    public bool AllowRecentPlayed { get; set; }
}

public sealed class DailyMixesRequest
{
    public List<HistoryInput> History { get; set; } = new();
    public int MixCount { get; set; } = 4;
    public int TracksPerMix { get; set; } = 10;
    public double Adventure { get; set; } = 0.5;
    public string? GenreFilter { get; set; }
    public List<long> LibraryTrackIds { get; set; } = new();
    public List<long> RecentTrackIds { get; set; } = new();
    public int? FamiliarityMix { get; set; }
    public bool LibraryOnly { get; set; }
    public bool UsePersonalization { get; set; } = true;
    public bool AllowRecentPlayed { get; set; }
}

public sealed class RecommendationItem
{
    public long TrackId { get; init; }
    public string? RecordingMbid { get; init; }
    public string? Isrc { get; init; }
    public long ArtistId { get; init; }
    public string ArtistName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public int? ReleaseYear { get; init; }
    public double Popularity { get; init; }
    public string? Tags { get; init; }
    public double Score { get; set; }
    public int MatchPercent { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal double RawScore { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal double BaseScore { get; init; }
    public bool InLibrary { get; init; }
    public string Reason { get; init; } = "radio";
    public double? Bpm { get; set; }
    public string? BpmSource { get; set; }
    public string? BpmMatchKind { get; set; }
}

public sealed class BpmFilterSummaryDto
{
    public double MinBpm { get; init; }
    public double MaxBpm { get; init; }
    public bool IncludeHalfDoubleTime { get; init; }
    public int CandidatesScanned { get; init; }
    public int CandidatesWithBpm { get; init; }
    public int MatchedCount { get; init; }
    public int CacheHits { get; init; }
    public string? Note { get; init; }
}

public sealed record PathStep
{
    public long TrackId { get; init; }
    public string? RecordingMbid { get; init; }
    public string? Isrc { get; init; }
    public string ArtistName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public double Distance { get; init; }
}

public sealed class PathResponse
{
    public List<PathStep> Path { get; init; } = new();
    public double TotalDistance { get; init; }
    public long ElapsedMs { get; init; }
}

public sealed class DailyMixResult
{
    public string Name { get; init; } = string.Empty;
    public int Cluster { get; init; }
    public int Count => Items.Count;
    public List<RecommendationItem> Items { get; init; } = new();
}

public sealed class RecommendationResponse
{
    public string Mode { get; init; } = string.Empty;
    public ModelInfo Model { get; init; } = default!;
    public string? SeedMethod { get; init; }
    public long? SeedTrackId { get; init; }
    public int Count { get; init; }
    public int? Clusters { get; init; }
    public int FamiliarityMix { get; init; }
    public int InLibraryCount { get; init; }
    public int DiscoveryCount { get; init; }
    public string? MixNote { get; init; }
    public List<RecommendationItem> Items { get; init; } = new();
    public List<DailyMixResult> Mixes { get; init; } = new();
    public BpmFilterSummaryDto? BpmFilter { get; init; }
    public List<string> Warnings { get; init; } = new();
    public long ElapsedMs { get; init; }
}

public sealed class ResolveResponse
{
    public bool Found { get; init; }
    public string Method { get; init; } = "none";
    public TrackDetail? Track { get; init; }
    public ArtistDetail? Artist { get; init; }
    public ModelInfo? Model { get; init; }
}

public sealed class TrackDetail
{
    public long TrackId { get; init; }
    public string? RecordingMbid { get; init; }
    public string? Isrc { get; init; }
    public long ArtistId { get; init; }
    public string ArtistName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string NormKey { get; init; } = string.Empty;
    public int? ReleaseYear { get; init; }
    public double Popularity { get; init; }
    public string? Tags { get; init; }

    public static TrackDetail From(TrackRecord record) => new()
    {
        TrackId = record.TrackId,
        RecordingMbid = record.RecordingMbid,
        Isrc = record.Isrc,
        ArtistId = record.ArtistId,
        ArtistName = record.ArtistName,
        Title = record.Title,
        NormKey = record.NormKey,
        ReleaseYear = record.ReleaseYear,
        Popularity = record.Popularity,
        Tags = record.Tags,
    };
}

public sealed class ArtistDetail
{
    public long ArtistId { get; init; }
    public string? ArtistMbid { get; init; }
    public string Name { get; init; } = string.Empty;
    public string NormName { get; init; } = string.Empty;
    public double Popularity { get; init; }

    public static ArtistDetail From(ArtistRecord record) => new()
    {
        ArtistId = record.ArtistId,
        ArtistMbid = record.ArtistMbid,
        Name = record.Name,
        NormName = record.NormName,
        Popularity = record.Popularity,
    };
}

public sealed class UpdateCheckResponse
{
    public bool UpdateAvailable { get; init; }
    public string Tier { get; init; } = "lite";
    public string Channel { get; init; } = "stable";
    public ModelInfo Current { get; init; } = default!;
    public ModelManifestEntry? Remote { get; init; }
    public string ManifestUrl { get; init; } = string.Empty;
    public string? ResolvedUrl { get; init; }
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class UpdateApplyRequest
{
    public string? ManifestUrl { get; set; }
    public string? Tier { get; set; }
    public string? Channel { get; set; }
    public bool Force { get; set; }
}

public sealed class UpdateApplyResponse
{
    public bool Updated { get; init; }
    public string Message { get; init; } = string.Empty;
    public ModelInfo? Current { get; init; }
    public ModelInfo? Previous { get; init; }
    public string? Sha256 { get; init; }
    public long ElapsedMs { get; init; }
}

public sealed class ModelStatusResponse
{
    public ModelInfo Model { get; init; } = default!;
    public string? ManifestUrl { get; init; }
    public string ModelsRoot { get; init; } = string.Empty;
    public string Tier { get; init; } = "lite";
    public string Channel { get; init; } = "stable";
}

public sealed class HealthResponse
{
    public string Status { get; init; } = "ok";
    public ModelInfo Model { get; init; } = default!;
    public long UptimeSeconds { get; init; }
}


public sealed class DownloaderTestRequest
{
    public string Provider { get; set; } = "melodybridge";
    public string Url { get; set; } = string.Empty;
}

public sealed class PlaylistCreateRequest
{
    public string Name { get; set; } = "New playlist";
    public List<long> TrackIds { get; set; } = new();
    public string? Format { get; set; }
    public string? Target { get; set; }
}

public sealed class SmartShuffleRequest
{
    public string PlaylistId { get; set; } = string.Empty;
    public int InsertEvery { get; set; } = 3;
    public int? FamiliarityMix { get; set; }
    public bool PrefetchMissing { get; set; }
    public bool PreviewOnly { get; set; }
    public string? Name { get; set; }
}

public sealed class SmartShuffleTrack
{
    public string? ServerId { get; init; }
    public long? TrackId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Source { get; init; } = "original";
    public bool InLibrary { get; init; }
}

public sealed class SmartShuffleResult
{
    public string PlaylistId { get; init; } = string.Empty;
    public string PlaylistName { get; init; } = string.Empty;
    public string? OriginalPlaylistId { get; init; }
    public bool PreviewOnly { get; init; }
    public bool Created { get; init; }
    public int OriginalCount { get; init; }
    public int AddedCount { get; init; }
    public int MissingCount { get; init; }
    public int DownloadQueued { get; init; }
    public IReadOnlyList<string> DownloadJobIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<SmartShuffleTrack> Tracks { get; init; } = Array.Empty<SmartShuffleTrack>();
    public IReadOnlyList<SmartShuffleTrack> Missing { get; init; } = Array.Empty<SmartShuffleTrack>();
}

public sealed class DownloadEnqueueRequest
{
    public long? TrackId { get; set; }
    public string? Mbid { get; set; }
    public string? Isrc { get; set; }
    public string Artist { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int? DurationSeconds { get; set; }
    public string? Format { get; set; }
    public string? Target { get; set; }
    public string? TargetPlaylist { get; set; }
}

public sealed class UpdateProgressResponse
{
    public bool Running { get; init; }
    public string State { get; init; } = "idle";
    public string Stage { get; init; } = "idle";
    public int Percent { get; init; }
    public long BytesDownloaded { get; init; }
    public long? TotalBytes { get; init; }
    public string? Tier { get; init; }
    public string? Channel { get; init; }
    public string? Version { get; init; }
    public string? Message { get; init; }
    public string? Error { get; init; }
    public bool CanPause { get; init; }
    public bool CanResume { get; init; }
    public bool CanCancel { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}
