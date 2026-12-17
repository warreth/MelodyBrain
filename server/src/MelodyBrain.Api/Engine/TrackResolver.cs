using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Engine;

public sealed class TrackResolver
{
    public ResolvedSeed? Resolve(BrainSnapshot snapshot, SeedInput seed, bool allowArtistFallback = true)
    {
        TrackRecord? track = null;
        string method = "none";

        if (seed.TrackId is >= 0)
        {
            track = snapshot.GetTrack(seed.TrackId.Value);
            method = "track_id";
        }
        if (track is null && !string.IsNullOrWhiteSpace(seed.Mbid))
        {
            track = snapshot.GetTrackByMbid(seed.Mbid.Trim());
            method = "recording_mbid";
        }
        if (track is null && !string.IsNullOrWhiteSpace(seed.Isrc))
        {
            track = snapshot.GetTrackByIsrc(seed.Isrc.Trim());
            method = "isrc";
        }

        var artist = seed.Artist?.Trim();
        var title = seed.Title?.Trim();
        var query = seed.Query?.Trim();
        var normalizedArtist = !string.IsNullOrWhiteSpace(artist) ? TextNormalizer.Normalize(artist) : string.Empty;
        var primaryArtist = !string.IsNullOrWhiteSpace(artist) ? TextNormalizer.PrimaryArtistKey(artist) : string.Empty;
        var hasDistinctPrimary = primaryArtist.Length > 0
            && !string.Equals(primaryArtist, normalizedArtist, StringComparison.Ordinal);
        if (track is null && !string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
        {
            track = snapshot.FindTrackByNormKey(TextNormalizer.NormKey(artist, title));
            method = "norm_key";
            if (track is null && hasDistinctPrimary)
            {
                track = snapshot.FindTrackByNormKey(TextNormalizer.NormKey(primaryArtist, title));
                method = "norm_key";
            }
        }
        if (track is null && !string.IsNullOrWhiteSpace(query))
        {
            track = snapshot.FindTrackByNormKey(TextNormalizer.Normalize(query));
            method = "norm_key";
            if (track is null && !string.IsNullOrWhiteSpace(artist))
            {
                track = snapshot.FindTrackByNormKey(TextNormalizer.NormKey(artist, query));
                method = "norm_key";
                if (track is null && hasDistinctPrimary)
                {
                    track = snapshot.FindTrackByNormKey(TextNormalizer.NormKey(primaryArtist, query));
                    method = "norm_key";
                }
            }
        }
        var matchText = string.Join(
            ' ',
            new[] { artist, title, query }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (track is null)
        {
            var match = TextNormalizer.BuildFtsMatch(matchText);
            if (match is not null)
            {
                track = snapshot.SearchTracksFts(match, 1).FirstOrDefault();
                method = "fts";
            }
        }
        if (track is null && hasDistinctPrimary && !string.IsNullOrWhiteSpace(title))
        {
            var primaryMatch = TextNormalizer.BuildFtsMatch($"{primaryArtist} {title}");
            if (primaryMatch is not null)
            {
                track = snapshot.SearchTracksFts(primaryMatch, 1).FirstOrDefault();
                method = "fts";
            }
        }
        if (track is null)
        {
            var prefix = TextNormalizer.BuildFtsPrefixMatch(matchText);
            if (prefix is not null)
            {
                track = snapshot.SearchTracksFts(prefix, 3).FirstOrDefault();
                method = "fts_prefix";
            }
        }
        if (track is null && !string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
        {
            track = FindFuzzyTrack(snapshot, artist, title);
            if (track is null && hasDistinctPrimary)
            {
                track = FindFuzzyTrack(snapshot, primaryArtist, title);
            }
            method = "fuzzy";
        }

        if (track is not null)
        {
            var vector = snapshot.GetTrackVector(track.TrackId);
            if (vector is not null)
            {
                return new ResolvedSeed(track, null, vector, method);
            }

            var trackArtist = snapshot.GetArtist(track.ArtistId);
            var artistVector = trackArtist is null ? null : snapshot.GetArtistVector(trackArtist.ArtistId);
            if (artistVector is not null)
            {
                return new ResolvedSeed(track, trackArtist, artistVector, "artist_vector");
            }
            return null;
        }

        if (!allowArtistFallback)
        {
            return null;
        }

        var fallbackName = !string.IsNullOrWhiteSpace(artist) ? artist : query;
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            return null;
        }

        var fallbackArtist = snapshot.FindArtist(fallbackName);
        if (fallbackArtist is null && hasDistinctPrimary)
        {
            fallbackArtist = snapshot.FindArtist(primaryArtist);
        }
        if (fallbackArtist is null)
        {
            return null;
        }
        var fallbackVector = snapshot.GetArtistVector(fallbackArtist.ArtistId);
        return fallbackVector is null
            ? null
            : new ResolvedSeed(null, fallbackArtist, fallbackVector, "artist_fallback");
    }

    private static TrackRecord? FindFuzzyTrack(BrainSnapshot snapshot, string artist, string title)
    {
        var normalizedTitle = TextNormalizer.Normalize(title);
        if (normalizedTitle.Length < 4)
        {
            return null;
        }

        TrackRecord? best = null;
        var bestDistance = 3;
        foreach (var candidate in snapshot.FindTracksByArtist(artist, 400))
        {
            var distance = TextNormalizer.EditDistance(
                normalizedTitle,
                TextNormalizer.Normalize(candidate.Title),
                2);
            if (distance > 2)
            {
                continue;
            }
            if (distance < bestDistance
                || (distance == bestDistance && (best is null || candidate.Popularity > best.Popularity)))
            {
                best = candidate;
                bestDistance = distance;
            }
        }
        return best;
    }
}
