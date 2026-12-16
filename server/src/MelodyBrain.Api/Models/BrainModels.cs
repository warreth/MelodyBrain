using System.Text.Json.Serialization;
using MelodyBrain.Api.Engine;

namespace MelodyBrain.Api.Models;

public sealed class BundleMeta
{
    [JsonPropertyName("format_version")]
    public int FormatVersion { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = "unknown";

    [JsonPropertyName("tier")]
    public string Tier { get; set; } = "lite";

    [JsonPropertyName("dims")]
    public int Dims { get; set; }

    [JsonPropertyName("tracks")]
    public int Tracks { get; set; }

    [JsonPropertyName("artists")]
    public int Artists { get; set; }

    [JsonPropertyName("built_at")]
    public DateTimeOffset? BuiltAt { get; set; }

    [JsonPropertyName("metric")]
    public string Metric { get; set; } = "cos";

    [JsonPropertyName("dtype")]
    public string Dtype { get; set; } = "i8";

    [JsonPropertyName("connectivity")]
    public int Connectivity { get; set; } = 16;

    [JsonPropertyName("expansion_add")]
    public int ExpansionAdd { get; set; } = 128;

    [JsonPropertyName("expansion_search")]
    public int ExpansionSearch { get; set; } = 64;

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }
}

public sealed class ManifestDocument
{
    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }

    [JsonPropertyName("models")]
    public Dictionary<string, ModelManifestEntry> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ModelManifestEntry
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "unknown";

    [JsonPropertyName("tracks")]
    public int Tracks { get; set; }

    [JsonPropertyName("artists")]
    public int Artists { get; set; }

    [JsonPropertyName("dims")]
    public int Dims { get; set; }

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

public sealed record TrackRecord(
    long TrackId,
    string? RecordingMbid,
    string? Isrc,
    long ArtistId,
    string ArtistName,
    string Title,
    string NormKey,
    int? ReleaseYear,
    double Popularity,
    string? Tags,
    double ArtistPopularity,
    double? Bpm = null,
    double? BpmConf = null);

public sealed record ArtistRecord(
    long ArtistId,
    string? ArtistMbid,
    string Name,
    string NormName,
    double Popularity);

public sealed record SearchHit(ulong Key, float Distance);

public sealed record ModelInfo(
    string Version,
    string Tier,
    int Tracks,
    int Artists,
    int Dims,
    long BundleBytes,
    DateTimeOffset? BuiltAt,
    string? Sha256,
    [property: JsonIgnore] string Path)
{
    public static ModelInfo FromSnapshot(BrainSnapshot snapshot)
    {
        return new ModelInfo(
            snapshot.Meta.Version,
            snapshot.Meta.Tier,
            snapshot.Meta.Tracks,
            snapshot.Meta.Artists,
            snapshot.Meta.Dims,
            snapshot.BundleBytes,
            snapshot.Meta.BuiltAt,
            snapshot.Meta.Sha256,
            snapshot.RootPath);
    }
}

public sealed record ResolvedSeed(
    TrackRecord? Track,
    ArtistRecord? Artist,
    sbyte[] Vector,
    string Method);
