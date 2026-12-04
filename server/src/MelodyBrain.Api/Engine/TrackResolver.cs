using MelodyBrain.Api.Models;

namespace MelodyBrain.Api.Engine;

public sealed class TrackResolver
{
    public ResolvedSeed? Resolve(BrainSnapshot snapshot, SeedInput seed)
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
        if (track is null && !string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
        {
            track = snapshot.FindTrackByNormKey(TextNormalizer.NormKey(artist, title));
            method = "norm_key";
        }
        if (track is null && !string.IsNullOrWhiteSpace(query))
        {
            track = snapshot.FindTrackByNormKey(TextNormalizer.Normalize(query));
            method = "norm_key";
            if (track is null && !string.IsNullOrWhiteSpace(artist))
            {
                track = snapshot.FindTrackByNormKey(TextNormalizer.NormKey(artist, query));
                method = "norm_key";
            }
        }
        if (track is null)
        {
            var matchText = string.Join(
                ' ',
                new[] { artist, title, query }.Where(value => !string.IsNullOrWhiteSpace(value)));
            var match = TextNormalizer.BuildFtsMatch(matchText);
            if (match is not null)
            {
                track = snapshot.SearchTracksFts(match, 1).FirstOrDefault();
                method = "fts";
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

        var fallbackName = !string.IsNullOrWhiteSpace(artist) ? artist : query;
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            return null;
        }

        var fallbackArtist = snapshot.FindArtist(fallbackName);
        if (fallbackArtist is null)
        {
            return null;
        }
        var fallbackVector = snapshot.GetArtistVector(fallbackArtist.ArtistId);
        return fallbackVector is null
            ? null
            : new ResolvedSeed(null, fallbackArtist, fallbackVector, "artist_fallback");
    }
}
