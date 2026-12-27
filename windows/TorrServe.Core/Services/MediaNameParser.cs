using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public interface IMediaNameParser
{
    ParsedMediaName Parse(string value);
}

public sealed class MediaNameParser : IMediaNameParser
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly string[] EpisodePatterns =
    [
        @"\bS(\d{1,2})[\s._-]*E(\d{1,3})\b",
        @"\b(\d{1,2})x(\d{1,3})\b"
    ];
    private static readonly Regex SeasonPattern = new(@"\b(?:S|Season[\s._-]*)(\d{1,2})\b", IgnoreCase);
    private static readonly Regex YearPattern = new(@"\b(19\d{2}|20\d{2})\b", RegexOptions.CultureInvariant);
    private static readonly Regex TechnicalPattern = new(
        @"\b(?:2160p|1440p|1080p|720p|576p|480p|4K|UHD|HDR10\+?|HDR|DV|DoVi|REMUX|BluRay|BDRip|BRRip|WEB[ ._-]?(?:DL|Rip)|HDTV|DVDRip|x26[45]|h26[45]|HEVC|AVC|AV1|AAC|AC3|EAC3|DTS(?:-HD)?|Atmos|TrueHD|FLAC|MULTI|DUAL|PROPER|REPACK|EXTENDED|UNRATED|COMPLETE)\b",
        IgnoreCase | RegexOptions.CultureInvariant);

    public ParsedMediaName Parse(string value)
    {
        var normalized = Normalize(MediaFilename.TitleSource(value));
        Match? episodeMatch = null;
        foreach (var pattern in EpisodePatterns)
        {
            var match = Regex.Match(normalized, pattern, IgnoreCase);
            if (match.Success) { episodeMatch = match; break; }
        }

        var season = episodeMatch is not null
            ? int.Parse(episodeMatch.Groups[1].Value, CultureInfo.InvariantCulture)
            : ParseFirstInt(SeasonPattern, normalized);
        int? episode = episodeMatch is not null
            ? int.Parse(episodeMatch.Groups[2].Value, CultureInfo.InvariantCulture) : null;
        var years = YearPattern.Matches(normalized);
        int? year = years.Count == 0 ? null : int.Parse(years[^1].Groups[1].Value, CultureInfo.InvariantCulture);

        var cutLocations = new List<int>();
        if (years.Count > 0) cutLocations.Add(years[^1].Index);
        if (episodeMatch is not null) cutLocations.Add(episodeMatch.Index);
        var seasonMatch = SeasonPattern.Match(normalized);
        if (seasonMatch.Success) cutLocations.Add(seasonMatch.Index);
        var technicalMatch = TechnicalPattern.Match(normalized);
        if (technicalMatch.Success) cutLocations.Add(technicalMatch.Index);

        var titleEnd = cutLocations.Count == 0 ? normalized.Length : cutLocations.Min();
        var title = CleanupTitle(normalized[..titleEnd]);
        if (title.Length == 0) title = CleanupTitle(normalized);
        return new ParsedMediaName(title.Length == 0 ? "Unknown" : title, year,
            season is not null || episode is not null ? MediaKind.Tv : MediaKind.Movie, season, episode);
    }

    private static string Normalize(string value)
    {
        value = Regex.Replace(value, @"[._+]", " ");
        value = Regex.Replace(value, @"[\[\]{}()]", " ");
        return Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static string CleanupTitle(string value)
    {
        value = Regex.Replace(value, @"\b(?:the)?piratebay\b", " ", IgnoreCase);
        value = Regex.Replace(value, @"\s+", " ");
        return value.Trim(' ', '\t', '\r', '\n', '-', '\u2013', '\u2014');
    }

    private static int? ParseFirstInt(Regex pattern, string value)
        => pattern.Match(value) is { Success: true } match
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
}

public static class MediaFilename
{
    private static readonly HashSet<string> RemovableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".webm", ".ts", ".m2ts", ".torrent"
    };

    // S1.2: shared positive allowlist for the system-handler launch path.
    // Same set as RemovableExtensions minus .torrent — a torrent file is never
    // a video to play. Consumers (ExplicitPathVideoPlayerLauncher) gate on this
    // AFTER the deny-list of dangerous extensions, so double-extension tricks
    // (foo.mp4.exe, foo.mp4.lnk) still get blocked.
    public static readonly IReadOnlySet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".webm", ".ts", ".m2ts"
    };

    public static string TitleSource(string value)
    {
        var normalized = value.Replace('\\', '/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        var extension = Path.GetExtension(name);
        return RemovableExtensions.Contains(extension) ? name[..^extension.Length] : value;
    }
}

public sealed class MediaTitleCandidateGenerator
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private readonly IMediaNameParser _parser;

    public MediaTitleCandidateGenerator(IMediaNameParser? parser = null) => _parser = parser ?? new MediaNameParser();

    public IReadOnlyList<MediaTitleCandidate> Candidates(
        IReadOnlyList<string> sourceValues, MetadataProvider provider, string language)
    {
        var candidates = new Dictionary<string, MediaTitleCandidate>(StringComparer.Ordinal);
        for (var sourceIndex = 0; sourceIndex < sourceValues.Count; sourceIndex++)
        {
            var source = sourceValues[sourceIndex];
            if (string.IsNullOrEmpty(source)) continue;
            var sourceConfidence = Math.Max(35, 100 - sourceIndex * 20);
            foreach (var variant in Variants(source))
            {
                var parsed = _parser.Parse(variant.Value);
                if (parsed.Title == "Unknown" || parsed.Title.Length == 0) continue;
                var confidence = sourceConfidence + variant.Bonus
                    + ScriptBonus(parsed.Title, provider, language) - NoisePenalty(parsed.Title);
                var key = NormalizedKey(parsed);
                if (!candidates.TryGetValue(key, out var current) || confidence > current.Confidence)
                    candidates[key] = new MediaTitleCandidate(parsed, confidence);
            }
        }
        return candidates.Values
            .OrderByDescending(candidate => candidate.Confidence)
            .ThenBy(candidate => candidate.ParsedName.Title.Length)
            .Take(5)
            .ToArray();
    }

    private static IReadOnlyList<(string Value, int Bonus)> Variants(string source)
    {
        var year = ReleaseYear(source);
        var suffix = year is null ? "" : $" {year}";
        var prefix = TitlePrefix(source);
        var withoutParentheses = Regex.Replace(prefix, @"\([^)]*(?:\)|$)", " ");
        var withoutTrackerAnnotations = Regex.Replace(withoutParentheses, @"\[[^\]]*(?:\]|$)|\{[^\}]*(?:\}|$)", " ");
        var cleanReleaseTitle = Regex.Replace(withoutTrackerAnnotations, @"\s+[-\u2013\u2014]\s*\d{1,4}\s*$", "");
        var values = new List<(string, int)>
        {
            (prefix + suffix, 0), (withoutParentheses + suffix, 24), (cleanReleaseTitle + suffix, 36)
        };
        values.AddRange(SplitAliases(cleanReleaseTitle).Select(part => (part + suffix, 60)));
        if (!ContainsAliasSeparator(withoutParentheses))
        {
            foreach (var parenthetical in Regex.Matches(prefix, @"\(([^)]*)\)").Cast<Match>())
                values.AddRange(SplitAliases(parenthetical.Groups[1].Value).Select(part => (part + suffix, 8)));
        }
        return values.Where(item => !string.IsNullOrWhiteSpace(item.Item1)).ToArray();
    }

    private static string TitlePrefix(string source)
    {
        var filename = MediaFilename.TitleSource(source);
        var years = Regex.Matches(filename, @"\b(?:19|20)\d{2}\b", RegexOptions.CultureInvariant).Cast<Match>().ToArray();
        var technical = Regex.Match(filename,
            @"\b(?:2160p|1440p|1080p|720p|576p|480p|4K|UHD|HDR|REMUX|BluRay|BDRip|BRRip|WEB[ ._-]?(?:DL|Rip)|HDTV|DVDRip|x26[45]|h26[45]|HEVC|AVC|AV1)\b",
            IgnoreCase);
        var cut = new[] { years.LastOrDefault()?.Index, technical.Success ? technical.Index : null }
            .Where(index => index.HasValue).Select(index => index!.Value).DefaultIfEmpty(filename.Length).Min();
        return filename[..cut].Trim(' ', '\t', '\r', '\n', '_', '-', '\u2013', '\u2014');
    }

    private static int? ReleaseYear(string source)
    {
        var years = Regex.Matches(MediaFilename.TitleSource(source), @"\b(?:19|20)\d{2}\b", RegexOptions.CultureInvariant);
        return years.Count == 0 ? null : int.Parse(years[^1].Value, CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<string> SplitAliases(string value)
        => Regex.Split(value, @"\s*(?:/|\||\baka\s*)\s*", IgnoreCase)
            .Select(part => part.Trim(' ', '\t', '\r', '\n', '[', ']', '{', '}', '(', ')', '_', '-', '\u2013', '\u2014'))
            .Where(part => part.Length > 0).ToArray();

    private static bool ContainsAliasSeparator(string value)
        => value.Contains('/') || value.Contains('|') || Regex.IsMatch(value, @"\baka\b", IgnoreCase);

    private static int ScriptBonus(string title, MetadataProvider provider, string language)
    {
        var hasLatin = Regex.IsMatch(title, "[A-Za-z]", RegexOptions.CultureInvariant);
        var hasCyrillic = Regex.IsMatch(title, "[\\u0400-\\u04FF]", RegexOptions.CultureInvariant);
        return provider switch
        {
            MetadataProvider.Omdb when hasLatin && !hasCyrillic => 32,
            MetadataProvider.Omdb when hasCyrillic && !hasLatin => -12,
            MetadataProvider.Tmdb when language.StartsWith("ru", StringComparison.OrdinalIgnoreCase) && hasCyrillic && !hasLatin => 24,
            MetadataProvider.Tmdb when hasLatin && !hasCyrillic => 16,
            MetadataProvider.Kinopoisk when hasCyrillic && !hasLatin => 32,
            MetadataProvider.Kinopoisk when hasLatin && !hasCyrillic => 24,
            MetadataProvider.Anilist when hasLatin && !hasCyrillic => 32,
            MetadataProvider.Anilist when hasCyrillic && !hasLatin => -12,
            _ => 0
        };
    }

    private static int NoisePenalty(string title)
        => Math.Max(0, title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length - 6) * 4
           + (title.Contains('/') || title.Contains('|') ? 18 : 0);

    private static string NormalizedKey(ParsedMediaName parsed)
    {
        var normalized = parsed.Title.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append(char.ToLowerInvariant(character));
        return $"{builder}|{parsed.Year?.ToString(CultureInfo.InvariantCulture) ?? "-"}|{parsed.Kind.ToString().ToLowerInvariant()}";
    }
}
