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

    private static readonly Regex RemasterRegex = new(
        @"\s*[-\u2013\u2014]\s*(?:\d{4}\s+)?(?:digital(?:ly)?\s+)?remaster(?:ed)?(?:\s+\d{4})?\s*$",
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
        text = RemasterRegex.Replace(text, " ");
        text = text.Replace("&", " and ", StringComparison.Ordinal);
        text = NonAlphaNumericRegex.Replace(text, " ");

        var tokens = text
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => !NoiseWords.Contains(token));
        return string.Join(' ', tokens);
    }

    public static string NormKey(string? artist, string? title) =>
        $"{Normalize(artist)} {Normalize(title)}".Trim();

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
