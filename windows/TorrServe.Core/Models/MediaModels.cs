namespace TorrServe.Core.Models;

public enum MetadataProvider
{
    // W09.5: explicit "no provider" sentinel used to tag a hash-wide
    // 24-hour backoff written when every provider in the fan-out
    // returned NotFound (no provider was unavailable). Lets
    // ClearRetryAfterForProvider distinguish "the last unavailable
    // provider was X" (per-provider clear only) from "no provider
    // was unavailable" (cleared when ANY provider config changes).
    None = 0,
    Tmdb,
    Omdb,
    Kinopoisk,
    Anilist,
}
public enum MediaKind { Movie, Tv }
public enum MetadataSourceMode { Disabled, Omdb, Kinopoisk, Tmdb, Combined }
public enum MetadataApiKeyMode { BuiltIn, Custom }
public enum MetadataApiKeyValidationResult { Valid, Invalid, RateLimited, Unavailable }
public enum OverviewTranslationMode { Automatic, Original }

public sealed record ParsedMediaName(string Title, int? Year, MediaKind Kind, int? Season, int? Episode);
public sealed record MediaTitleCandidate(ParsedMediaName ParsedName, int Confidence);

public sealed record MediaSearchResult(
    string Id,
    MetadataProvider Provider,
    MediaKind Kind,
    string LocalizedTitle,
    string OriginalTitle,
    string? ReleaseDate,
    Uri? PosterUrl,
    Uri? BackdropUrl,
    string Overview,
    double Rating,
    double Popularity)
{
    public int? ReleaseYear
    {
        get
        {
            if (ReleaseDate is null) return null;
            var match = System.Text.RegularExpressions.Regex.Match(ReleaseDate, @"(?<!\d)(19\d{2}|20\d{2}|2099)(?!\d)");
            return match.Success && int.TryParse(match.Value, out var year) ? year : null;
        }
    }
}

public sealed record MediaMetadata(
    string Id,
    MetadataProvider Provider,
    MediaKind Kind,
    string LocalizedTitle,
    string OriginalTitle,
    string Overview,
    IReadOnlyList<string> Genres,
    int? RuntimeMinutes,
    string? ReleaseDate,
    double Rating,
    Uri? PosterUrl,
    Uri? BackdropUrl);

public sealed record LibraryMetadata(
    string Title,
    string PosterUrl,
    string Summary,
    string Source,
    string? SourceUrl = null,
    int? TmdbId = null,
    MetadataProvider? MetadataProvider = null,
    string? MetadataProviderId = null,
    MediaKind? MediaKind = null,
    string BackdropUrl = "",
    IReadOnlyList<string>? Genres = null,
    int? RuntimeMinutes = null,
    string? ReleaseDate = null,
    double? Rating = null,
    string OriginalTitle = "",
    string LocalizedTitle = "",
    int? Season = null,
    int? Episode = null,
    string? MetadataLanguage = null)
{
    public string DisplayTitle => string.IsNullOrEmpty(LocalizedTitle) ? Title : LocalizedTitle;

    public LibraryMetadata Merge(ResolvedMediaMetadata resolved, string language)
    {
        var metadata = resolved.Metadata;
        return this with
        {
            Title = string.IsNullOrEmpty(metadata.LocalizedTitle) ? Title : metadata.LocalizedTitle,
            PosterUrl = metadata.PosterUrl?.AbsoluteUri ?? PosterUrl,
            Summary = string.IsNullOrEmpty(metadata.Overview) ? Summary : metadata.Overview,
            Source = metadata.Provider switch
            {
                global::TorrServe.Core.Models.MetadataProvider.Tmdb => "TMDB",
                global::TorrServe.Core.Models.MetadataProvider.Omdb => "OMDb",
                global::TorrServe.Core.Models.MetadataProvider.Kinopoisk => "Кинопоиск",
                global::TorrServe.Core.Models.MetadataProvider.Anilist => "AniList",
                _ => metadata.Provider.ToString()
            },
            SourceUrl = MetadataProviderUrls.Source(metadata.Provider, metadata.Id, metadata.Kind),
            TmdbId = metadata.Provider == global::TorrServe.Core.Models.MetadataProvider.Tmdb
                && int.TryParse(metadata.Id, out var id) ? id : null,
            MetadataProvider = metadata.Provider,
            MetadataProviderId = metadata.Id,
            MediaKind = metadata.Kind,
            BackdropUrl = metadata.BackdropUrl?.AbsoluteUri ?? "",
            Genres = metadata.Genres,
            RuntimeMinutes = metadata.RuntimeMinutes,
            ReleaseDate = metadata.ReleaseDate,
            Rating = metadata.Rating,
            OriginalTitle = metadata.OriginalTitle,
            LocalizedTitle = metadata.LocalizedTitle,
            Season = resolved.ParsedName.Season,
            Episode = resolved.ParsedName.Episode,
            MetadataLanguage = language
        };
    }
}

public static class MetadataProviderUrls
{
    public static string? Source(MetadataProvider provider, string id, MediaKind kind)
    {
        var escapedId = Uri.EscapeDataString(id);
        var pathKind = kind == MediaKind.Movie ? "movie" : "tv";
        return provider switch
        {
            MetadataProvider.Tmdb => $"https://www.themoviedb.org/{pathKind}/{escapedId}",
            MetadataProvider.Omdb => $"https://www.imdb.com/title/{escapedId}",
            MetadataProvider.Kinopoisk => $"https://www.kinopoisk.ru/film/{escapedId}/",
            MetadataProvider.Anilist => $"https://anilist.co/anime/{escapedId}",
            _ => null
        };
    }
}

public sealed record ResolvedMediaMetadata(ParsedMediaName ParsedName, MediaMetadata Metadata);

public enum MetadataResolutionStatus { Resolved, NotFound, Unavailable }
public sealed record MetadataResolutionResult(MetadataResolutionStatus Status, ResolvedMediaMetadata? Value = null);

public enum TorrentSearchMode { TorrentSearch, Jackett, Combined }
public enum TorrentSearchProvider { Knaben, TorrentsCsv, Rutor, Nyaa, Yts }

public sealed record TorrentSearchResult(
    string Id,
    string Title,
    string Summary,
    string Tracker,
    Uri? DownloadUrl,
    Uri? MagnetUrl,
    Uri? PosterUrl,
    Uri? DetailsUrl,
    long Size,
    int Seeders,
    int Peers,
    IReadOnlyList<string> Categories,
    DateTimeOffset? PublishedAt,
    string InfoHash,
    string Year)
{
    public Uri? BestDownloadUrl => MagnetUrl ?? DownloadUrl;
    public string TorrServerCategory => Categories.Any(category => category.StartsWith('2')) ? "movie"
        : Categories.Any(category => category.StartsWith('5')) ? "tv" : "other";
}

public sealed record TorrentSearchSourceOutcome(string Name, IReadOnlyList<TorrentSearchResult> Results, string? Error);

public sealed record JackettConfiguration(
    string ServerUrl,
    string ApiKey,
    bool AllowUnauthenticated = false,
    bool AllowHttp = true)
{
    public Uri? NormalizedServerUri
    {
        get
        {
            var value = ServerUrl.Trim().TrimEnd('/');
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host)) return null;
            if (uri.Scheme == Uri.UriSchemeHttps) return uri;
            return AllowHttp && uri.Scheme == Uri.UriSchemeHttp ? uri : null;
        }
    }

    public bool UsesHttpScheme => Uri.TryCreate(ServerUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttp && !string.IsNullOrWhiteSpace(uri.Host);

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    public bool IsComplete => NormalizedServerUri is not null && (AllowUnauthenticated || HasApiKey);
}
