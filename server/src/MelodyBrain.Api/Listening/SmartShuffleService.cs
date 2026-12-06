using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed class SmartShuffleService
{
    private readonly AppConfigStore _config;
    private readonly RecommendationService _recommendations;
    private readonly DownloadQueue _downloads;
    private readonly ILogger<SmartShuffleService> _logger;

    public SmartShuffleService(
        AppConfigStore config,
        RecommendationService recommendations,
        DownloadQueue downloads,
        ILogger<SmartShuffleService> logger)
    {
        _config = config;
        _recommendations = recommendations;
        _downloads = downloads;
        _logger = logger;
    }

    public static List<SmartShuffleTrack> Shuffle(
        IReadOnlyList<SmartShuffleTrack> tracks,
        Random? random = null)
    {
        var generator = random ?? Random.Shared;
        var groups = tracks
            .GroupBy(track => ArtistKey(track.Artist))
            .ToDictionary(group => group.Key, group => group.ToList());
        var result = new List<SmartShuffleTrack>(tracks.Count);
        var previous = string.Empty;
        while (groups.Count > 0)
        {
            var candidates = groups
                .Where(item => item.Key != previous)
                .ToList();
            if (candidates.Count == 0)
            {
                candidates = groups.ToList();
            }
            var largest = candidates.Max(item => item.Value.Count);
            var pool = candidates.Where(item => item.Value.Count == largest).ToList();
            var chosen = pool[generator.Next(pool.Count)];
            var track = chosen.Value[0];
            chosen.Value.RemoveAt(0);
            if (chosen.Value.Count == 0)
            {
                groups.Remove(chosen.Key);
            }
            result.Add(track);
            previous = chosen.Key;
        }
        return result;
    }

    public static List<SmartShuffleTrack> Interleave(
        IReadOnlyList<SmartShuffleTrack> original,
        IReadOnlyList<SmartShuffleTrack> recommendations,
        int insertEvery)
    {
        var every = Math.Clamp(insertEvery, 1, 20);
        var result = new List<SmartShuffleTrack>(original.Count + recommendations.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var deferred = new List<SmartShuffleTrack>();
        var recIndex = 0;
        string previous = string.Empty;
        for (var index = 0; index < original.Count; index++)
        {
            var track = original[index];
            if (track.ServerId is not null && used.Contains(track.ServerId))
            {
                continue;
            }
            if (ArtistKey(track.Artist) == previous && result.Count > 0)
            {
                var replacement = original.Skip(index + 1)
                    .FirstOrDefault(item =>
                        item.ServerId is not null
                        && !used.Contains(item.ServerId)
                        && ArtistKey(item.Artist) != previous);
                if (replacement is not null)
                {
                    deferred.Add(track);
                    track = replacement;
                }
            }
            if (track.ServerId is not null && !used.Add(track.ServerId))
            {
                continue;
            }
            result.Add(track);
            previous = ArtistKey(track.Artist);
            if ((index + 1) % every == 0)
            {
                SmartShuffleTrack? inserted = null;
                while (recIndex < recommendations.Count)
                {
                    var candidate = recommendations[recIndex++];
                    if (candidate.ServerId is null || !used.Add(candidate.ServerId))
                    {
                        continue;
                    }
                    if (ArtistKey(candidate.Artist) == previous)
                    {
                        continue;
                    }
                    inserted = candidate;
                    break;
                }
                if (inserted is not null)
                {
                    result.Add(inserted);
                    previous = ArtistKey(inserted.Artist);
                }
            }
        }
        foreach (var track in deferred)
        {
            if (track.ServerId is not null && !used.Add(track.ServerId))
            {
                continue;
            }
            result.Add(track);
        }
        foreach (var recommendation in recommendations.Skip(recIndex))
        {
            if (recommendation.ServerId is null || !used.Add(recommendation.ServerId))
            {
                continue;
            }
            result.Add(recommendation);
        }
        return result;
    }

    private static string ArtistKey(string artist) =>
        TextNormalizer.PrimaryArtistKey(artist);
}
