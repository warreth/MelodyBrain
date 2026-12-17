using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MelodyBrain.Api.Engine;

public static class TextNormalizer
{
    private static readonly Regex BracketRegex = new(
        @"[\(\[\{].*?[\)\]\}]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FeaturingRegex = new(
        @"\b(feat|featuring|ft)\b\.?\s+.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ArtistParenFeaturingRegex = new(
        @"[\(\[\{][^\)\]\}]*\b(feat|ft|featuring|with|remix|prod)\b[^\)\]\}]*[\)\]\}]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ArtistFeaturingRegex = new(
        @"(?<=\S)\s+\b(feat|featuring|ft|with)\b\.?\s+.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> MultiArtistNames = new(StringComparer.Ordinal)
    {
        "above and beyond",
        "blood sweat and tears",
        "bob marley and the wailers",
        "chase and status",
        "crosby stills and nash",
        "earth wind and fire",
        "echo and the bunnymen",
        "florence and the machine",
        "hall and oates",
        "hootie and the blowfish",
        "kc and the sunshine band",
        "marky mark and the funky bunch",
        "mumford and sons",
        "simon and garfunkel",
        "sly and the family stone",
        "tears for fears",
        "the mamas and the papas",
        "tyler the creator",
    };

    private static readonly Regex RemasterRegex = new(
        @"(?:\s+-\s*(?:(?:\d{4}\s+)?(?:digital(?:ly)?\s+)?remaster(?:ed)?(?:\s+\d{4})?|radio\s+edit|club\s+mix|extended\s+(?:mix|version)|original\s+mix|vip\s+(?:mix|remix)|single\s+version|album\s+version|acoustic(?:\s+version)?|live(?:\s+version)?|explicit|clean|edit|mono|stereo))\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SoundtrackSuffixRegex = new(
        @"\s+-\s*from\s+.+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ApostropheRegex = new(
        @"[\u2018\u2019\u02bc`´]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DashRegex = new(
        @"[\u2010-\u2015\u2212]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex NonAlphaNumericRegex = new(
        @"[^a-z0-9]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FtsTokenRegex = new(
        @"[^\w]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> NoiseWords = new(StringComparer.Ordinal)
    {
        "remaster", "remastered", "deluxe", "edition", "explicit",
        "mono", "stereo", "single", "album", "version",
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var withoutDiacritics = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                withoutDiacritics.Append(character);
            }
        }

        var text = withoutDiacritics.ToString().ToLowerInvariant();
        text = ApostropheRegex.Replace(text, "'");
        text = DashRegex.Replace(text, "-");
        text = BracketRegex.Replace(text, " ");
        text = FeaturingRegex.Replace(text, " ");
        text = SoundtrackSuffixRegex.Replace(text, " ");
        for (var i = 0; i < 2; i++)
        {
            var stripped = RemasterRegex.Replace(text, " ");
            if (string.Equals(stripped, text, StringComparison.Ordinal))
            {
                break;
            }
            text = stripped;
        }
        text = text.Replace("&", " and ", StringComparison.Ordinal);
        text = NonAlphaNumericRegex.Replace(text, " ");

        var tokens = text
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => !NoiseWords.Contains(token));
        return string.Join(' ', tokens);
    }

    public static string NormKey(string? artist, string? title) =>
        $"{Normalize(artist)} {Normalize(title)}".Trim();

    public static string PrimaryArtistKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = ArtistParenFeaturingRegex.Replace(value, " ");
        text = ArtistFeaturingRegex.Replace(text, " ");
        var normalized = Normalize(text);
        if (MultiArtistNames.Contains(normalized))
        {
            return normalized;
        }
        if (text.Contains(','))
        {
            text = text.Split(',')[0];
        }
        else if (text.Contains(" & ", StringComparison.Ordinal))
        {
            text = text.Split(" & ", 2, StringSplitOptions.None)[0];
        }
        else
        {
            var collaboration = Regex.Match(
                text,
                @"\s+[xX]\s+",
                RegexOptions.CultureInvariant);
            if (collaboration.Success)
            {
                text = text[..collaboration.Index];
            }
        }
        return Normalize(text);
    }

    public static int EditDistance(string? left, string? right, int maxDistance)
    {
        var a = left ?? string.Empty;
        var b = right ?? string.Empty;
        if (Math.Abs(a.Length - b.Length) > maxDistance)
        {
            return maxDistance + 1;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var index = 0; index <= b.Length; index++)
        {
            previous[index] = index;
        }
        for (var row = 1; row <= a.Length; row++)
        {
            current[0] = row;
            var rowMinimum = current[0];
            for (var column = 1; column <= b.Length; column++)
            {
                var cost = a[row - 1] == b[column - 1] ? 0 : 1;
                current[column] = Math.Min(
                    Math.Min(previous[column] + 1, current[column - 1] + 1),
                    previous[column - 1] + cost);
                rowMinimum = Math.Min(rowMinimum, current[column]);
            }
            if (rowMinimum > maxDistance)
            {
                return maxDistance + 1;
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    public static string? BuildFtsMatch(string? value)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0)
        {
            return null;
        }

        var tokens = normalized
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => "\"" + FtsTokenRegex.Replace(token, " ") + "\"")
            .Where(token => token.Length > 2);
        var match = string.Join(' ', tokens);
        return match.Length == 0 ? null : match;
    }

    public static string? BuildFtsPrefixMatch(string? value, int minLastTokenLength = 3)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0)
        {
            return null;
        }

        var tokens = normalized
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => FtsTokenRegex.Replace(token, " ").Trim())
            .Where(token => token.Length > 2)
            .ToList();
        if (tokens.Count == 0)
        {
            return null;
        }

        var last = tokens[^1];
        if (last.Length < minLastTokenLength)
        {
            return null;
        }
        var head = tokens
            .Take(tokens.Count - 1)
            .Select(token => "\"" + token + "\"");
        return string.Join(' ', head.Append(last + "*"));
    }

    public static bool MatchesGenre(string? tags, string? genreFilter)
    {
        if (string.IsNullOrWhiteSpace(genreFilter))
        {
            return true;
        }

        var tagSet = (tags ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Normalize)
            .Where(tag => tag.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (tagSet.Count == 0)
        {
            return false;
        }

        var filters = genreFilter
            .Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Normalize)
            .Where(filter => filter.Length > 0);
        return filters.Any(filter => tagSet.Any(tag => tag == filter || tag.Contains(filter, StringComparison.Ordinal)));
    }
}
