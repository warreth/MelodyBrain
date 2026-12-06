namespace MelodyBrain.Api.Connectors;

public sealed record ConnectionTestResult(
    bool Ok,
    string Provider,
    string Message,
    string? Version = null);

public sealed record PlaylistTrackDto(
    string ServerId,
    long? TrackId,
    string Title,
    string Artist,
    string Album,
    string? Isrc,
    string? RecordingMbid,
    bool InLibrary = true);

public sealed record PlaylistSummaryDto(
    string Id,
    string Name,
    int TrackCount,
    string Provider,
    string? ServerId = null,
    DateTimeOffset? UpdatedAt = null);

public sealed record PlaylistDetailDto(
    string Id,
    string Name,
    string Provider,
    IReadOnlyList<PlaylistTrackDto> Tracks,
    string? ServerId = null);
