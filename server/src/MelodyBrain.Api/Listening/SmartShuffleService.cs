using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Listening;

public sealed class SmartShuffleService
{
    private readonly AppConfigStore _config;
    private readonly LibrarySyncService _library;
    private readonly RecommendationService _recommendations;
    private readonly IMusicServerFactory _servers;
    private readonly DownloadQueue _downloads;
    private readonly ILogger<SmartShuffleService> _logger;

    public SmartShuffleService(
        AppConfigStore config,
        LibrarySyncService library,
        RecommendationService recommendations,
        IMusicServerFactory servers,
        DownloadQueue downloads,
        ILogger<SmartShuffleService> logger)
    {
        _config = config;
        _library = library;
        _recommendations = recommendations;
        _servers = servers;
        _downloads = downloads;
        _logger = logger;
    }

    public async Task<SmartShuffleResult> PreviewAsync(
        SmartShuffleRequest request,
        CancellationToken cancellationToken = default)
    {
        var playlist = await _library.GetPlaylistAsync(request.PlaylistId, cancellationToken);
        var settings = _config.GetSettings();
        var insertEvery = Math.Clamp(request.InsertEvery, 1, 20);
        var familiarity = Math.Clamp(request.FamiliarityMix ?? settings.SmartShuffleFamiliarityMix, 0, 100);
        var provider = playlist.Provider;
        var map = _config.GetLibraryMap(provider);
        var byTrack = map.Values
            .Where(item => item.TrackId is not null)
            .GroupBy(item => item.TrackId!.Value)
            .ToDictionary(group => group.Key, group => group.First().ServerTrackId);
        var original = playlist.Tracks
            .Select(track => new SmartShuffleTrack
            {
                ServerId = track.ServerId,
                TrackId = track.TrackId,
                Title = track.Title,
                Artist = track.Artist,
                Source = "original",
                InLibrary = true,
            })
            .ToList();
        var originalIds = playlist.Tracks
            .Where(track => track.TrackId is not null)
            .Select(track => track.TrackId!.Value)
            .Distinct()
            .ToList();
        var recommendations = new List<RecommendationItem>();
        if (originalIds.Count > 0)
        {
            var response = _recommendations.PlaylistExtend(new PlaylistExtendRequest
            {
                Seeds = originalIds.Select(id => new SeedInput { TrackId = id }).ToList(),
                Limit = Math.Min(500, Math.Max(2, (int)Math.Ceiling(original.Count / (double)insertEvery) + 2)),
                Clusters = 3,
                Adventure = 0.5,
                FamiliarityMix = familiarity,
                UsePersonalization = true,
                ExcludeLibrary = false,
                LibraryTrackIds = _config.GetLibraryTrackIds().ToList(),
            });
            recommendations = response.Items.ToList();
        }

        var knownTracks = new HashSet<long>(_config.GetLibraryTrackIds());
        var recommendationTracks = recommendations.Select(item =>
        {
            var inLibrary = knownTracks.Contains(item.TrackId);
            return new SmartShuffleTrack
            {
                ServerId = byTrack.GetValueOrDefault(item.TrackId),
                TrackId = item.TrackId,
                Title = item.Title,
                Artist = item.ArtistName,
                Source = "recommendation",
                InLibrary = inLibrary,
            };
        }).ToList();
        var missing = recommendationTracks.Where(track => track.ServerId is null).ToList();
        var playable = recommendationTracks.Where(track => track.ServerId is not null).ToList();
        var sequence = Interleave(Shuffle(original), playable, insertEvery);
        return new SmartShuffleResult
        {
            PlaylistId = string.Empty,
            PlaylistName = string.IsNullOrWhiteSpace(request.Name)
                ? $"{playlist.Name} (Smart Shuffle)"
                : request.Name.Trim(),
            OriginalPlaylistId = playlist.Id,
            PreviewOnly = true,
            OriginalCount = original.Count,
            AddedCount = sequence.Count(track => track.Source == "recommendation"),
            MissingCount = missing.Count,
            Tracks = sequence,
            Missing = missing,
        };
    }

    public async Task<SmartShuffleResult> ApplyAsync(
        SmartShuffleRequest request,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewAsync(request, cancellationToken);
        var server = _servers.Create()
                     ?? throw new InvalidOperationException("Configure a music server first.");
        var existing = await server.GetPlaylistsAsync(cancellationToken);
        var originalId = preview.OriginalPlaylistId ?? string.Empty;
        var storedId = _config.GetSmartShufflePlaylistId(originalId);
        var match = !string.IsNullOrWhiteSpace(storedId)
            ? existing.FirstOrDefault(item =>
                string.Equals(item.Id, storedId, StringComparison.Ordinal))
            : null;
        var trackIds = preview.Tracks
            .Where(track => track.ServerId is not null)
            .Select(track => track.ServerId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        MusicPlaylist playlist;
        var created = false;
        if (match is null)
        {
            playlist = await server.CreatePlaylistAsync(
                preview.PlaylistName, trackIds, cancellationToken);
            _config.SaveSmartShufflePlaylistId(originalId, playlist.Id);
            created = true;
        }
        else
        {
            await server.UpdatePlaylistAsync(match.Id, trackIds, cancellationToken);
            playlist = match;
        }

        var jobs = new List<string>();
        if (request.PrefetchMissing)
        {
            var settings = _config.GetSettings();
            var used = _config.CountPrefetchJobsSince(StartOfTodayUtc());
            var limit = Math.Max(0, settings.AutoPrefetchDailyLimit);
            foreach (var missing in preview.Missing)
            {
                if (used >= limit || missing.TrackId is null)
                {
                    break;
                }
                var job = _downloads.Enqueue(new DownloadRequest
                {
                    RecordingMbid = null,
                    Isrc = null,
                    Artist = missing.Artist,
                    Title = missing.Title,
                    Format = settings.DownloadFormat,
                    Target = "library",
                    TargetPlaylist = "downloads",
                }, missing.TrackId, "smart_shuffle");
                jobs.Add(job.Id);
                used++;
            }
        }

        _logger.LogInformation(
            "Smart Shuffle {Action} {Playlist} with {Count} tracks for {Original}",
            created ? "created" : "updated",
            playlist.Name, trackIds.Count, preview.OriginalPlaylistId);
        return new SmartShuffleResult
        {
            PlaylistId = playlist.Id,
            PlaylistName = playlist.Name,
            OriginalPlaylistId = preview.OriginalPlaylistId,
            PreviewOnly = false,
            Created = created,
            OriginalCount = preview.OriginalCount,
            AddedCount = preview.AddedCount,
            MissingCount = preview.MissingCount,
            DownloadQueued = jobs.Count,
            DownloadJobIds = jobs,
            Tracks = preview.Tracks,
            Missing = preview.Missing,
        };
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

    private static DateTimeOffset StartOfTodayUtc()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
    }
}
