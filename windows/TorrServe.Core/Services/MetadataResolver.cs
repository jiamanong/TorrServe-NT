using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services.BackendLog;

namespace TorrServe.Core.Services;

public sealed class MetadataResolver
{
    private readonly MediaTitleCandidateGenerator _candidateGenerator;
    private readonly IReadOnlyDictionary<MetadataProvider, IMetadataProviderClient> _clients;
    private readonly IMetadataCache _cache;
    private readonly IBackendLogger _logger;

    /// <summary>
    /// True iff at least one provider client is registered. Callers
    /// (e.g. <c>LibraryViewModel</c>) gate per-hash resolution on this
    /// to avoid scheduling work that would always return
    /// <see cref="MetadataResolutionStatus.Unavailable"/> and poison
    /// the in-memory retry-after map. W08 ships with zero registered
    /// providers because <see cref="IMetadataConfigurationProvider"/>
    /// is W09 scope; once the settings page lands, real TMDB/OMDB/etc.
    /// keys populate this dictionary and resolution resumes.
    /// </summary>
    public bool HasConfiguredProviders => _clients.Count > 0;


    public MetadataResolver(
        IEnumerable<IMetadataProviderClient> clients,
        IMetadataCache cache,
        MediaTitleCandidateGenerator? candidateGenerator = null,
        IBackendLogger? logger = null)
    {
        _candidateGenerator = candidateGenerator ?? new MediaTitleCandidateGenerator();
        _clients = clients.ToDictionary(client => client.Provider);
        _cache = cache;
        _logger = logger ?? NullBackendLogger.Instance;
    }

    public async Task<MetadataResolutionResult> ResolveAsync(
        IReadOnlyList<string> sourceValues,
        MetadataProvider provider,
        string language,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var titleCandidates = _candidateGenerator.Candidates(sourceValues, provider, language);
        if (titleCandidates.Count == 0)
            return new MetadataResolutionResult(MetadataResolutionStatus.NotFound);
        if (!_clients.TryGetValue(provider, out var client))
            return new MetadataResolutionResult(MetadataResolutionStatus.Unavailable);

        var primary = titleCandidates[0];
        var cacheKey = CacheKey(titleCandidates, provider, language);
        if (forceRefresh)
            await _cache.RemoveAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        else
        {
            var cached = await _cache.GetAsync(cacheKey, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
                return cached.Value is null
                    ? new MetadataResolutionResult(MetadataResolutionStatus.NotFound)
                    : new MetadataResolutionResult(MetadataResolutionStatus.Resolved,
                        new ResolvedMediaMetadata(primary.ParsedName, cached.Value));
        }

        try
        {
            CandidateMatch? selected = null;
            foreach (var query in QueryCandidates(titleCandidates, provider))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parsed = query.Candidate.ParsedName;
                var searchQuery = parsed with { Kind = query.Kind };
                var results = await client.SearchAsync(searchQuery, language, cancellationToken).ConfigureAwait(false);
                var best = BestResult(results, parsed);
                if (best is null) continue;
                var ranking = ResultRanking.For(best, parsed);
                if (!IsAcceptable(best, ranking, parsed, provider)) continue;

                var match = new CandidateMatch(best, parsed,
                    new CandidateRanking(ranking.Title, ranking.Year, ranking.Kind, query.Candidate.Confidence, ranking.Popularity));
                if (selected is null || match.Ranking.CompareTo(selected.Ranking) > 0) selected = match;

                var yearMatches = parsed.Year is null || best.ReleaseYear == parsed.Year;
                if (ranking.Title == 3 && yearMatches && (provider == MetadataProvider.Anilist || best.Kind == parsed.Kind))
                    break;
            }

            if (selected is null)
            {
                await _cache.SetAsync(cacheKey, null, cancellationToken).ConfigureAwait(false);
                return new MetadataResolutionResult(MetadataResolutionStatus.NotFound);
            }

            var metadata = await client.GetDetailsAsync(selected.Result.Id, selected.Result.Kind, language, cancellationToken).ConfigureAwait(false);
            if (metadata is null)
            {
                await _cache.SetAsync(cacheKey, null, cancellationToken).ConfigureAwait(false);
                return new MetadataResolutionResult(MetadataResolutionStatus.NotFound);
            }
            await _cache.SetAsync(cacheKey, metadata, cancellationToken).ConfigureAwait(false);
            return new MetadataResolutionResult(MetadataResolutionStatus.Resolved,
                new ResolvedMediaMetadata(selected.ParsedName, metadata));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning("MetadataResolver", $"metadata resolution failed provider={provider} error={ex.GetType().Name}", ex);
            return new MetadataResolutionResult(MetadataResolutionStatus.Unavailable);
        }
    }

    public static MediaSearchResult? BestResult(IEnumerable<MediaSearchResult> results, ParsedMediaName parsed)
        => results.OrderByDescending(result => ResultRanking.For(result, parsed)).FirstOrDefault();

    private static bool IsAcceptable(
        MediaSearchResult result, ResultRanking ranking, ParsedMediaName parsed, MetadataProvider provider)
    {
        if (provider != MetadataProvider.Anilist) return true;
        if (ranking.Title != 3) return false;
        return parsed.Year is null || result.ReleaseYear == parsed.Year;
    }

    private static IReadOnlyList<(MediaTitleCandidate Candidate, MediaKind Kind)> QueryCandidates(
        IReadOnlyList<MediaTitleCandidate> candidates, MetadataProvider provider)
    {
        if (provider == MetadataProvider.Anilist)
            return candidates.Take(2).Select(candidate => (candidate, candidate.ParsedName.Kind)).ToArray();
        var primary = candidates.Take(4).Select(candidate => (candidate, candidate.ParsedName.Kind));
        var fallback = candidates.Take(2).Select(candidate =>
            (candidate, candidate.ParsedName.Kind == MediaKind.Movie ? MediaKind.Tv : MediaKind.Movie));
        return primary.Concat(fallback).ToArray();
    }

    private static string CacheKey(IReadOnlyList<MediaTitleCandidate> candidates, MetadataProvider provider, string language)
    {
        var values = candidates.Select(candidate =>
        {
            var parsed = candidate.ParsedName;
            return $"{NormalizeTitle(parsed.Title)}:{parsed.Year?.ToString(CultureInfo.InvariantCulture) ?? "-"}:{KindCode(parsed.Kind)}";
        });
        return $"v2|{ProviderCode(provider)}|{language}|{string.Join('|', values)}";
    }

    private static string NormalizeTitle(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append(char.ToLowerInvariant(character));
        return Regex.Replace(builder.ToString(), @"[^\p{L}\p{N}]+", " ").Trim();
    }

    private static string ProviderCode(MetadataProvider provider) => provider switch
    {
        MetadataProvider.Tmdb => "tmdb", MetadataProvider.Omdb => "omdb",
        MetadataProvider.Kinopoisk => "kinopoisk", MetadataProvider.Anilist => "anilist", _ => provider.ToString().ToLowerInvariant()
    };

    private static string KindCode(MediaKind kind) => kind == MediaKind.Movie ? "movie" : "tv";

    private sealed record CandidateMatch(MediaSearchResult Result, ParsedMediaName ParsedName, CandidateRanking Ranking);

    private readonly record struct ResultRanking(double Title, int Year, int Kind, double Popularity) : IComparable<ResultRanking>
    {
        public static ResultRanking For(MediaSearchResult result, ParsedMediaName parsed)
            => new(Math.Max(TitleMatch(result.LocalizedTitle, parsed.Title), TitleMatch(result.OriginalTitle, parsed.Title)),
                parsed.Year is null ? 0 : result.ReleaseYear == parsed.Year ? 1 : 0,
                result.Kind == parsed.Kind ? 1 : 0, result.Popularity);

        public int CompareTo(ResultRanking other)
        {
            var value = Title.CompareTo(other.Title);
            if (value != 0) return value;
            value = Year.CompareTo(other.Year);
            if (value != 0) return value;
            value = Kind.CompareTo(other.Kind);
            return value != 0 ? value : Popularity.CompareTo(other.Popularity);
        }
    }

    private readonly record struct CandidateRanking(double Title, int Year, int Kind, int Confidence, double Popularity)
        : IComparable<CandidateRanking>
    {
        public int CompareTo(CandidateRanking other)
        {
            var value = Title.CompareTo(other.Title);
            if (value != 0) return value;
            value = Year.CompareTo(other.Year);
            if (value != 0) return value;
            value = Kind.CompareTo(other.Kind);
            if (value != 0) return value;
            value = Confidence.CompareTo(other.Confidence);
            return value != 0 ? value : Popularity.CompareTo(other.Popularity);
        }
    }

    private static double TitleMatch(string candidate, string requested)
    {
        var left = NormalizeTitle(candidate);
        var right = NormalizeTitle(requested);
        if (left.Length == 0 || right.Length == 0) return 0;
        if (left == right) return 3;
        if (left.Contains(right, StringComparison.Ordinal) || right.Contains(left, StringComparison.Ordinal)) return 2;
        var leftTokens = left.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var rightTokens = right.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var unionCount = leftTokens.Union(rightTokens).Count();
        return unionCount == 0 ? 0 : (double)leftTokens.Intersect(rightTokens).Count() / unionCount;
    }
}
