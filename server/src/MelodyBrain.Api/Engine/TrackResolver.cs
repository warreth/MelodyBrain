using System.Text.RegularExpressions;
using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Engine;

public sealed class TrackResolver
{
    private static readonly Regex ArtistSplitRegex = new(
        @"\s*(?:,|;|/|\bfeat\.?\b|\bft\.?\b|\bwith\b|&|\bx\b|\+)\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RemixSuffixRegex = new(
        @"(?:\s*[\-\u2013\u2014]\s*|\s*[\(\[])(?<artists>[^\)\]]+?)\s+(?:remix|edit|flip|bootleg|rework|vip|mix|version)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FeaturedTitleRegex = new(
        @"(?:[\(\[]\s*(?:feat\.?|ft\.?)\s+(?<artists>[^\)\]]+?)[\)\]]|\b(?:feat\.?|ft\.?)\s+(?<artists>[^-\(\[]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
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

        var extraArtists = CollectAdditionalArtists(artist, seed.Artists, title);
        if (track is null && extraArtists.Count > 0 && !string.IsNullOrWhiteSpace(title))
        {
            foreach (var altArtist in extraArtists)
            {
                track = snapshot.FindTrackByNormKey(TextNormalizer.NormKey(altArtist, title));
                if (track is not null)
                {
                    method = "norm_key";
                    break;
                }
            }
            if (track is null)
            {
                foreach (var altArtist in extraArtists)
                {
                    var altMatch = TextNormalizer.BuildFtsMatch($"{altArtist} {title}");
                    if (altMatch is not null)
                    {
                        track = snapshot.SearchTracksFts(altMatch, 1).FirstOrDefault();
                        if (track is not null)
                        {
                            method = "fts";
                            break;
                        }
                    }
                }
            }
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
        if (fallbackArtist is not null)
        {
            var foundVec = snapshot.GetArtistVector(fallbackArtist.ArtistId);
            if (foundVec is not null)
            {
                return new ResolvedSeed(null, fallbackArtist, foundVec, "artist_fallback");
            }
        }

        foreach (var altArtist in extraArtists)
        {
            var altFound = snapshot.FindArtist(altArtist);
            if (altFound is null)
            {
                continue;
            }
            var altVec = snapshot.GetArtistVector(altFound.ArtistId);
            if (altVec is not null)
            {
                return new ResolvedSeed(null, altFound, altVec, "artist_fallback");
            }
        }

        return null;
    }

    private static List<string> CollectAdditionalArtists(string? primaryArtist, IReadOnlyList<string>? artists, string? title)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(primaryArtist))
        {
            seen.Add(TextNormalizer.Normalize(primaryArtist));
        }

        var result = new List<string>();
        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }
            var trimmed = raw.Trim().Trim('-', '(', ')', '[', ']', ',', ';');
            if (trimmed.Length < 2)
            {
                return;
            }
            var norm = TextNormalizer.Normalize(trimmed);
            if (norm.Length >= 2 && seen.Add(norm))
            {
                result.Add(trimmed);
            }
        }

        if (artists is { Count: > 0 })
        {
            foreach (var entry in artists)
            {
                TryAdd(entry);
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    foreach (var part in ArtistSplitRegex.Split(entry))
                    {
                        TryAdd(part);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(primaryArtist))
        {
            foreach (var part in ArtistSplitRegex.Split(primaryArtist))
            {
                TryAdd(part);
            }
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            foreach (Match m in RemixSuffixRegex.Matches(title))
            {
                var raw = m.Groups["artists"].Value;
                TryAdd(raw);
                foreach (var part in ArtistSplitRegex.Split(raw))
                {
                    TryAdd(part);
                }
            }
            foreach (Match m in FeaturedTitleRegex.Matches(title))
            {
                var raw = m.Groups["artists"].Value;
                foreach (var part in ArtistSplitRegex.Split(raw))
                {
                    TryAdd(part);
                }
            }
        }

        return result;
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
