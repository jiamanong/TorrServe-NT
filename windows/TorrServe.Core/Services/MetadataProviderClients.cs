using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public enum MetadataProviderErrorKind { NotConfigured, InvalidRequest, InvalidResponse, HttpStatus, DecodingFailed, Api }

public sealed class MetadataProviderException : Exception
{
    public MetadataProviderException(MetadataProvider provider, MetadataProviderErrorKind kind, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        Provider = provider;
        Kind = kind;
        StatusCode = statusCode;
    }

    public MetadataProvider Provider { get; }
    public MetadataProviderErrorKind Kind { get; }
    public int? StatusCode { get; }
}

internal static class MetadataHttpTransport
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public static async Task<T> GetAsync<T>(
        HttpClient client,
        HttpRequestMessage request,
        MetadataProvider provider,
        HttpTimeoutPolicy timeoutPolicy,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(client, request, provider, cancellationToken).ConfigureAwait(false);
        // Headers just arrived; reset idle so the body-read phase starts a fresh window.
        timeoutPolicy.ResetIdle();
        await using var rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        // ReadFromJsonAsync streams the body internally without a callback hook for idle timers,
        // so it would consume the whole 12/15s budget even for slow but healthy responses. Use
        // an explicit deserialize over a wrapping stream that resets the idle timer on each read.
        var idleAwareStream = timeoutPolicy.WrapStream(rawStream);
        try
        {
            return (await JsonSerializer.DeserializeAsync<T>(idleAwareStream, JsonOptions, cancellationToken).ConfigureAwait(false))
                ?? throw new MetadataProviderException(provider, MetadataProviderErrorKind.InvalidResponse,
                    $"{DisplayName(provider)} returned an empty response.");
        }
        catch (JsonException error)
        {
            throw new MetadataProviderException(provider, MetadataProviderErrorKind.DecodingFailed,
                $"Could not decode the {DisplayName(provider)} response.", inner: error);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpRequestMessage request, MetadataProvider provider, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            throw new MetadataProviderException(provider, MetadataProviderErrorKind.Api,
                $"The {DisplayName(provider)} connection failed.", inner: error);
        }
        if (response.IsSuccessStatusCode) return response;
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new MetadataProviderException(provider, MetadataProviderErrorKind.HttpStatus,
            $"{DisplayName(provider)} returned HTTP {status}.", status);
    }

    public static Uri AppendPath(Uri baseUri, string path)
        => new(baseUri.AbsoluteUri.TrimEnd('/') + "/" + path.TrimStart('/'));

    public static Uri WithQuery(Uri baseUri, string? path, IEnumerable<KeyValuePair<string, string?>> query)
    {
        var target = path is null ? baseUri : AppendPath(baseUri, path);
        var parameters = string.Join('&', query.Select(item =>
            $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value ?? "")}"));
        var builder = new UriBuilder(target) { Query = parameters };
        return builder.Uri;
    }

    public static string DisplayName(MetadataProvider provider) => provider switch
    {
        MetadataProvider.Tmdb => "TMDB",
        MetadataProvider.Omdb => "OMDb",
        MetadataProvider.Kinopoisk => "Кинопоиск",
        MetadataProvider.Anilist => "AniList",
        _ => provider.ToString()
    };

    public static Uri? Image(string? value, string size)
        => string.IsNullOrWhiteSpace(value) ? null
            : Uri.TryCreate($"https://image.tmdb.org/t/p/{size}{value}", UriKind.Absolute, out var uri) ? uri : null;

    public static Uri? ParseUri(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;

    public static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class TmdbClient : IMetadataProviderClient
{
    private readonly HttpClient _httpClient;
    private readonly IMetadataConfigurationProvider _configuration;
    public MetadataProvider Provider => MetadataProvider.Tmdb;

    public TmdbClient(HttpClient httpClient, IMetadataConfigurationProvider configuration)
        => (_httpClient, _configuration) = (httpClient, configuration);

    public async Task<IReadOnlyList<MediaSearchResult>> SearchAsync(
        ParsedMediaName query, string language, CancellationToken cancellationToken = default)
    {
        var config = await RequireConfigurationAsync(cancellationToken).ConfigureAwait(false);
        var parameters = new List<KeyValuePair<string, string?>>
        {
            new("query", query.Title), new("include_adult", "false"), new("language", language), new("page", "1"),
            new("api_key", config.ApiKey)
        };
        if (query.Year is not null)
            parameters.Add(new(query.Kind == MediaKind.Movie ? "primary_release_year" : "first_air_date_year", query.Year.Value.ToString(CultureInfo.InvariantCulture)));
        var path = query.Kind == MediaKind.Movie ? "search/movie" : "search/tv";
        var request = new HttpRequestMessage(HttpMethod.Get, MetadataHttpTransport.WithQuery(config.ApiBaseUri, path, parameters));
        request.Headers.Accept.ParseAdd("application/json");
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);
        var envelope = await MetadataHttpTransport.GetAsync<TmdbSearchEnvelope>(_httpClient, request, Provider, timeout, timeout.Token).ConfigureAwait(false);
        return envelope.Results.Select(result => result.ToSearchResult(query.Kind)).ToArray();
    }

    public async Task<MediaMetadata?> GetDetailsAsync(
        string id, MediaKind kind, string language, CancellationToken cancellationToken = default)
    {
        if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new MetadataProviderException(Provider, MetadataProviderErrorKind.InvalidRequest, "TMDB media ID is invalid.");
        var config = await RequireConfigurationAsync(cancellationToken).ConfigureAwait(false);
        var path = $"{(kind == MediaKind.Movie ? "movie" : "tv")}/{Uri.EscapeDataString(id)}";
        var request = new HttpRequestMessage(HttpMethod.Get, MetadataHttpTransport.WithQuery(config.ApiBaseUri, path,
        [new("language", language), new("api_key", config.ApiKey)]));
        request.Headers.Accept.ParseAdd("application/json");
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);
        if (kind == MediaKind.Movie)
        {
            var movie = await MetadataHttpTransport.GetAsync<TmdbMovieDetails>(_httpClient, request, Provider, timeout, timeout.Token).ConfigureAwait(false);
            return movie.ToMetadata();
        }
        var tv = await MetadataHttpTransport.GetAsync<TmdbTvDetails>(_httpClient, request, Provider, timeout, timeout.Token).ConfigureAwait(false);
        return tv.ToMetadata();
    }

    private async ValueTask<MetadataProviderConfiguration> RequireConfigurationAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configuration = await _configuration.GetConfigurationAsync(Provider, cancellationToken).ConfigureAwait(false);
        return configuration is { } && !string.IsNullOrWhiteSpace(configuration.ApiKey)
            ? configuration
            : throw new MetadataProviderException(Provider, MetadataProviderErrorKind.NotConfigured, "TMDB API key is not configured.");
    }

    private sealed record TmdbSearchEnvelope([property: JsonPropertyName("results")] List<TmdbSearchItem> Results);
    private sealed record TmdbSearchItem(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("original_title")] string? OriginalTitle,
        [property: JsonPropertyName("original_name")] string? OriginalName,
        [property: JsonPropertyName("release_date")] string? ReleaseDate,
        [property: JsonPropertyName("first_air_date")] string? FirstAirDate,
        [property: JsonPropertyName("poster_path")] string? PosterPath,
        [property: JsonPropertyName("backdrop_path")] string? BackdropPath,
        [property: JsonPropertyName("overview")] string? Overview,
        [property: JsonPropertyName("vote_average")] double? VoteAverage,
        [property: JsonPropertyName("popularity")] double? Popularity)
    {
        public MediaSearchResult ToSearchResult(MediaKind kind) => new(
            Id.ToString(CultureInfo.InvariantCulture), MetadataProvider.Tmdb, kind,
            Title ?? Name ?? OriginalTitle ?? OriginalName ?? "",
            OriginalTitle ?? OriginalName ?? Title ?? Name ?? "", ReleaseDate ?? FirstAirDate,
            MetadataHttpTransport.Image(PosterPath, "w500"), MetadataHttpTransport.Image(BackdropPath, "w1280"),
            Overview ?? "", VoteAverage ?? 0, Popularity ?? 0);
    }

    private sealed record TmdbGenre([property: JsonPropertyName("id")] int Id, [property: JsonPropertyName("name")] string Name);
    private sealed record TmdbMovieDetails(
        [property: JsonPropertyName("id")] int Id, [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("original_title")] string OriginalTitle, [property: JsonPropertyName("overview")] string? Overview,
        [property: JsonPropertyName("genres")] List<TmdbGenre> Genres, [property: JsonPropertyName("runtime")] int? Runtime,
        [property: JsonPropertyName("release_date")] string? ReleaseDate, [property: JsonPropertyName("vote_average")] double? VoteAverage,
        [property: JsonPropertyName("poster_path")] string? PosterPath, [property: JsonPropertyName("backdrop_path")] string? BackdropPath)
    {
        public MediaMetadata ToMetadata() => new(Id.ToString(CultureInfo.InvariantCulture), MetadataProvider.Tmdb, MediaKind.Movie,
            Title, OriginalTitle, Overview ?? "", Genres.Select(genre => genre.Name).ToArray(), Runtime, ReleaseDate,
            VoteAverage ?? 0, MetadataHttpTransport.Image(PosterPath, "w500"), MetadataHttpTransport.Image(BackdropPath, "w1280"));
    }

    private sealed record TmdbTvDetails(
        [property: JsonPropertyName("id")] int Id, [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("original_name")] string OriginalName, [property: JsonPropertyName("overview")] string? Overview,
        [property: JsonPropertyName("genres")] List<TmdbGenre> Genres, [property: JsonPropertyName("episode_run_time")] List<int>? EpisodeRunTime,
        [property: JsonPropertyName("first_air_date")] string? FirstAirDate, [property: JsonPropertyName("vote_average")] double? VoteAverage,
        [property: JsonPropertyName("poster_path")] string? PosterPath, [property: JsonPropertyName("backdrop_path")] string? BackdropPath)
    {
        public MediaMetadata ToMetadata() => new(Id.ToString(CultureInfo.InvariantCulture), MetadataProvider.Tmdb, MediaKind.Tv,
            Name, OriginalName, Overview ?? "", Genres.Select(genre => genre.Name).ToArray(), EpisodeRunTime?.FirstOrDefault(), FirstAirDate,
            VoteAverage ?? 0, MetadataHttpTransport.Image(PosterPath, "w500"), MetadataHttpTransport.Image(BackdropPath, "w1280"));
    }
}

public sealed class OmdbClient : IMetadataProviderClient
{
    private readonly HttpClient _httpClient;
    private readonly IMetadataConfigurationProvider _configuration;
    public MetadataProvider Provider => MetadataProvider.Omdb;

    public OmdbClient(HttpClient httpClient, IMetadataConfigurationProvider configuration)
        => (_httpClient, _configuration) = (httpClient, configuration);

    public async Task<IReadOnlyList<MediaSearchResult>> SearchAsync(
        ParsedMediaName query, string language, CancellationToken cancellationToken = default)
    {
        var config = await RequireConfigurationAsync(cancellationToken).ConfigureAwait(false);
        var parameters = new List<KeyValuePair<string, string?>>
        {
            new("s", query.Title), new("type", query.Kind == MediaKind.Movie ? "movie" : "series"), new("page", "1"),
            new("r", "json"), new("apikey", config.ApiKey)
        };
        if (query.Year is not null) parameters.Add(new("y", query.Year.Value.ToString(CultureInfo.InvariantCulture)));
        using var request = new HttpRequestMessage(HttpMethod.Get, MetadataHttpTransport.WithQuery(config.ApiBaseUri, null, parameters));
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);
        var response = await MetadataHttpTransport.GetAsync<OmdbSearchResponse>(_httpClient, request, Provider, timeout, timeout.Token).ConfigureAwait(false);
        if (!response.Succeeded)
        {
            if (response.Error?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true) return [];
            throw new MetadataProviderException(Provider, MetadataProviderErrorKind.Api, response.Error ?? "OMDb search failed.");
        }
        return (response.Results ?? []).Select(item => new MediaSearchResult(
            item.ImdbId, Provider, item.Type.ToMediaKind(query.Kind), item.Title, item.Title, item.Year,
            ParsePoster(item.Poster), null, "", 0, 0)).ToArray();
    }

    public async Task<MediaMetadata?> GetDetailsAsync(
        string id, MediaKind kind, string language, CancellationToken cancellationToken = default)
    {
        var config = await RequireConfigurationAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, MetadataHttpTransport.WithQuery(config.ApiBaseUri, null,
        [new("i", id), new("plot", "full"), new("r", "json"), new("apikey", config.ApiKey)]));
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);
        var response = await MetadataHttpTransport.GetAsync<OmdbDetailsResponse>(_httpClient, request, Provider, timeout, timeout.Token).ConfigureAwait(false);
        if (!response.Succeeded)
            throw new MetadataProviderException(Provider, MetadataProviderErrorKind.Api, response.Error ?? "OMDb details request failed.");
        return new MediaMetadata(response.ImdbId ?? id, Provider, response.Type.ToMediaKind(kind),
            MetadataHttpTransport.Normalize(response.Title) ?? "", MetadataHttpTransport.Normalize(response.Title) ?? "",
            MetadataHttpTransport.Normalize(response.Plot) ?? "", SplitGenres(response.Genre), ParseRuntime(response.Runtime),
            MetadataHttpTransport.Normalize(response.Released) ?? MetadataHttpTransport.Normalize(response.Year),
            double.TryParse(response.ImdbRating, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) ? rating : 0,
            ParsePoster(response.Poster), null);
    }

    private async ValueTask<MetadataProviderConfiguration> RequireConfigurationAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configuration = await _configuration.GetConfigurationAsync(Provider, cancellationToken).ConfigureAwait(false);
        return configuration is { } && !string.IsNullOrWhiteSpace(configuration.ApiKey)
            ? configuration
            : throw new MetadataProviderException(Provider, MetadataProviderErrorKind.NotConfigured, "OMDb API key is not configured.");
    }

    private static Uri? ParsePoster(string? value)
        => string.IsNullOrWhiteSpace(value) || string.Equals(value, "N/A", StringComparison.OrdinalIgnoreCase)
            ? null : MetadataHttpTransport.ParseUri(value);
    private static int? ParseRuntime(string? value)
        => int.TryParse(Regex.Match(value ?? "", @"\d+").Value, out var runtime) ? runtime : null;
    private static IReadOnlyList<string> SplitGenres(string? value)
        => string.IsNullOrWhiteSpace(value) ? [] : value.Split(',').Select(item => item.Trim()).Where(item => item.Length > 0).ToArray();

    private sealed record OmdbSearchResponse(
        [property: JsonPropertyName("Search")] List<OmdbSearchItem>? Results,
        [property: JsonPropertyName("Response")] string Response,
        [property: JsonPropertyName("Error")] string? Error)
    {
        public bool Succeeded => string.Equals(Response, "True", StringComparison.OrdinalIgnoreCase);
    }
    private sealed record OmdbSearchItem(
        [property: JsonPropertyName("Title")] string Title,
        [property: JsonPropertyName("Year")] string Year,
        [property: JsonPropertyName("imdbID")] string ImdbId,
        [property: JsonPropertyName("Type")] string Type,
        [property: JsonPropertyName("Poster")] string? Poster);
    private sealed record OmdbDetailsResponse(
        [property: JsonPropertyName("Title")] string? Title,
        [property: JsonPropertyName("Year")] string? Year,
        [property: JsonPropertyName("Released")] string? Released,
        [property: JsonPropertyName("Runtime")] string? Runtime,
        [property: JsonPropertyName("Genre")] string? Genre,
        [property: JsonPropertyName("Plot")] string? Plot,
        [property: JsonPropertyName("Poster")] string? Poster,
        [property: JsonPropertyName("imdbRating")] string? ImdbRating,
        [property: JsonPropertyName("imdbID")] string? ImdbId,
        [property: JsonPropertyName("Type")] string? Type,
        [property: JsonPropertyName("Response")] string Response,
        [property: JsonPropertyName("Error")] string? Error)
    {
        public bool Succeeded => string.Equals(Response, "True", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class KinopoiskClient : IMetadataProviderClient
{
    private readonly HttpClient _httpClient;
    private readonly IMetadataConfigurationProvider _configuration;
    public MetadataProvider Provider => MetadataProvider.Kinopoisk;

    public KinopoiskClient(HttpClient httpClient, IMetadataConfigurationProvider configuration)
        => (_httpClient, _configuration) = (httpClient, configuration);

    public async Task<IReadOnlyList<MediaSearchResult>> SearchAsync(
        ParsedMediaName query, string language, CancellationToken cancellationToken = default)
    {
        var configuration = await RequireConfigurationAsync(cancellationToken).ConfigureAwait(false);
        var parameters = new List<KeyValuePair<string, string?>>
        {
            new("keyword", query.Title), new("page", "1")
        };
        if (query.Year is not null)
        {
            parameters.Add(new("yearFrom", query.Year.Value.ToString(CultureInfo.InvariantCulture)));
            parameters.Add(new("yearTo", query.Year.Value.ToString(CultureInfo.InvariantCulture)));
        }
        using var request = new HttpRequestMessage(HttpMethod.Get,
            MetadataHttpTransport.WithQuery(configuration.ApiBaseUri, "api/v2.2/films", parameters));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-API-KEY", configuration.ApiKey);
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);
        var response = await MetadataHttpTransport.GetAsync<KinopoiskSearchResponse>(_httpClient, request, Provider, timeout, timeout.Token).ConfigureAwait(false);
        return response.Items.Select(item => item.ToSearchResult(language, query.Kind)).ToArray();
    }

    public async Task<MediaMetadata?> GetDetailsAsync(
        string id, MediaKind kind, string language, CancellationToken cancellationToken = default)
    {
        if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new MetadataProviderException(Provider, MetadataProviderErrorKind.InvalidRequest, "Kinopoisk ID is invalid.");
        var configuration = await RequireConfigurationAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            MetadataHttpTransport.AppendPath(configuration.ApiBaseUri, $"api/v2.2/films/{Uri.EscapeDataString(id)}"));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-API-KEY", configuration.ApiKey);
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan, cancellationToken);
        var response = await MetadataHttpTransport.GetAsync<KinopoiskFilmResponse>(_httpClient, request, Provider, timeout, timeout.Token).ConfigureAwait(false);
        return response.ToMetadata(language, kind);
    }

    private async ValueTask<MetadataProviderConfiguration> RequireConfigurationAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configuration = await _configuration.GetConfigurationAsync(Provider, cancellationToken).ConfigureAwait(false);
        return configuration is { } && !string.IsNullOrWhiteSpace(configuration.ApiKey)
            ? configuration
            : throw new MetadataProviderException(Provider, MetadataProviderErrorKind.NotConfigured, "Kinopoisk API key is not configured.");
    }

    private sealed record KinopoiskSearchResponse([property: JsonPropertyName("items")] List<KinopoiskSearchItem> Items);
    private sealed record KinopoiskSearchItem(
        [property: JsonPropertyName("kinopoiskId")] int KinopoiskId,
        [property: JsonPropertyName("nameRu")] string? NameRu,
        [property: JsonPropertyName("nameEn")] string? NameEn,
        [property: JsonPropertyName("nameOriginal")] string? NameOriginal,
        [property: JsonPropertyName("ratingKinopoisk")] double? RatingKinopoisk,
        [property: JsonPropertyName("ratingImdb")] double? RatingImdb,
        [property: JsonPropertyName("year")] int? Year,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("posterUrl")] string? PosterUrl)
    {
        public MediaSearchResult ToSearchResult(string language, MediaKind fallbackKind)
        {
            var localized = LocalizedTitle(language);
            var rating = RatingKinopoisk ?? RatingImdb ?? 0;
            return new MediaSearchResult(KinopoiskId.ToString(CultureInfo.InvariantCulture), MetadataProvider.Kinopoisk,
                Type.ToMediaKind(fallbackKind), localized, MetadataHttpTransport.Normalize(NameOriginal)
                    ?? MetadataHttpTransport.Normalize(NameEn) ?? MetadataHttpTransport.Normalize(NameRu) ?? "",
                Year?.ToString(CultureInfo.InvariantCulture), MetadataHttpTransport.ParseUri(PosterUrl), null, "", rating, rating);
        }

        private string LocalizedTitle(string language)
            => language.StartsWith("ru", StringComparison.OrdinalIgnoreCase)
                ? MetadataHttpTransport.Normalize(NameRu) ?? MetadataHttpTransport.Normalize(NameEn) ?? MetadataHttpTransport.Normalize(NameOriginal) ?? ""
                : MetadataHttpTransport.Normalize(NameEn) ?? MetadataHttpTransport.Normalize(NameOriginal) ?? MetadataHttpTransport.Normalize(NameRu) ?? "";
    }

    private sealed record KinopoiskFilmResponse(
        [property: JsonPropertyName("kinopoiskId")] int KinopoiskId,
        [property: JsonPropertyName("nameRu")] string? NameRu,
        [property: JsonPropertyName("nameEn")] string? NameEn,
        [property: JsonPropertyName("nameOriginal")] string? NameOriginal,
        [property: JsonPropertyName("posterUrl")] string? PosterUrl,
        [property: JsonPropertyName("coverUrl")] string? CoverUrl,
        [property: JsonPropertyName("ratingKinopoisk")] double? RatingKinopoisk,
        [property: JsonPropertyName("ratingImdb")] double? RatingImdb,
        [property: JsonPropertyName("year")] int? Year,
        [property: JsonPropertyName("filmLength")] int? FilmLength,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("shortDescription")] string? ShortDescription,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("genres")] List<KinopoiskGenre> Genres)
    {
        public MediaMetadata ToMetadata(string language, MediaKind fallbackKind)
        {
            var localized = language.StartsWith("ru", StringComparison.OrdinalIgnoreCase)
                ? MetadataHttpTransport.Normalize(NameRu) ?? MetadataHttpTransport.Normalize(NameEn) ?? MetadataHttpTransport.Normalize(NameOriginal) ?? ""
                : MetadataHttpTransport.Normalize(NameEn) ?? MetadataHttpTransport.Normalize(NameOriginal) ?? MetadataHttpTransport.Normalize(NameRu) ?? "";
            return new MediaMetadata(KinopoiskId.ToString(CultureInfo.InvariantCulture), MetadataProvider.Kinopoisk,
                Type.ToMediaKind(fallbackKind), localized, MetadataHttpTransport.Normalize(NameOriginal)
                    ?? MetadataHttpTransport.Normalize(NameEn) ?? MetadataHttpTransport.Normalize(NameRu) ?? "",
                MetadataHttpTransport.Normalize(Description) ?? MetadataHttpTransport.Normalize(ShortDescription) ?? "",
                Genres.Select(genre => genre.Genre).ToArray(), FilmLength, Year?.ToString(CultureInfo.InvariantCulture),
                RatingKinopoisk ?? RatingImdb ?? 0, MetadataHttpTransport.ParseUri(PosterUrl), MetadataHttpTransport.ParseUri(CoverUrl));
        }
    }
    private sealed record KinopoiskGenre([property: JsonPropertyName("genre")] string Genre);
}

public sealed class AniListClient : IMetadataProviderClient
{
    private const string Endpoint = "https://graphql.anilist.co";
    private const string SearchQuery = "query SearchAnime($search: String!) { Page(page: 1, perPage: 10) { media(search: $search, type: ANIME, isAdult: false) { id title { romaji english native } synonyms format description(asHtml: false) startDate { year month day } duration coverImage { extraLarge large medium } bannerImage genres averageScore popularity } } }";
    private const string DetailsQuery = "query AnimeDetails($id: Int!) { Media(id: $id, type: ANIME) { id title { romaji english native } synonyms format description(asHtml: false) startDate { year month day } duration coverImage { extraLarge large medium } bannerImage genres averageScore popularity } }";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _httpClient;
    public MetadataProvider Provider => MetadataProvider.Anilist;

    public AniListClient(HttpClient httpClient) => _httpClient = httpClient;

    public async Task<IReadOnlyList<MediaSearchResult>> SearchAsync(
        ParsedMediaName query, string language, CancellationToken cancellationToken = default)
    {
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan, cancellationToken);
        var data = await RequestAsync<AniListSearchData>(SearchQuery, new { search = query.Title }, timeout).ConfigureAwait(false);
        return (data.Page.Media ?? []).Select(media => media.ToSearchResult(query.Title, language)).ToArray();
    }

    public async Task<MediaMetadata?> GetDetailsAsync(
        string id, MediaKind kind, string language, CancellationToken cancellationToken = default)
    {
        if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var mediaId))
            throw new MetadataProviderException(Provider, MetadataProviderErrorKind.InvalidRequest, "AniList media ID is invalid.");
        using var timeout = HttpTimeoutPolicy.Start(_httpClient, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan, cancellationToken);
        var data = await RequestAsync<AniListDetailsData>(DetailsQuery, new { id = mediaId }, timeout).ConfigureAwait(false);
        return data.Media.ToMetadata(language);
    }

    private async Task<T> RequestAsync<T>(string query, object variables, HttpTimeoutPolicy timeout)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { query, variables })
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("TorrServe-Windows");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new MetadataProviderException(Provider, MetadataProviderErrorKind.HttpStatus,
                $"AniList returned HTTP {status}.", status);
        }
        // Headers just arrived; reset idle so the body-read phase starts a fresh window.
        timeout.ResetIdle();
        await using var rawStream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var envelope = await JsonSerializer.DeserializeAsync<AniListEnvelope<T>>(timeout.WrapStream(rawStream), JsonOptions, timeout.Token).ConfigureAwait(false)
            ?? throw new MetadataProviderException(Provider, MetadataProviderErrorKind.InvalidResponse, "AniList returned an empty response.");
        return envelope.Data ?? throw new MetadataProviderException(Provider, MetadataProviderErrorKind.Api,
            envelope.Errors?.FirstOrDefault()?.Message ?? "AniList returned an empty response.");
    }

    private sealed record AniListEnvelope<T>([property: JsonPropertyName("data")] T? Data, [property: JsonPropertyName("errors")] List<AniListGraphQlError>? Errors);
    private sealed record AniListGraphQlError([property: JsonPropertyName("message")] string Message);
    private sealed record AniListSearchData([property: JsonPropertyName("Page")] AniListMediaPage Page);
    private sealed record AniListDetailsData([property: JsonPropertyName("Media")] AniListMedia Media);
    private sealed record AniListMediaPage([property: JsonPropertyName("media")] List<AniListMedia>? Media);
    private sealed record AniListTitle(
        [property: JsonPropertyName("romaji")] string? Romaji,
        [property: JsonPropertyName("english")] string? English,
        [property: JsonPropertyName("native")] string? Native);
    private sealed record AniListFuzzyDate(
        [property: JsonPropertyName("year")] int? Year,
        [property: JsonPropertyName("month")] int? Month,
        [property: JsonPropertyName("day")] int? Day)
    {
        public string? Formatted => Year is null ? null : Month is null ? $"{Year:0000}"
            : Day is null ? $"{Year:0000}-{Month:00}" : $"{Year:0000}-{Month:00}-{Day:00}";
    }
    private sealed record AniListCover(
        [property: JsonPropertyName("extraLarge")] Uri? ExtraLarge,
        [property: JsonPropertyName("large")] Uri? Large,
        [property: JsonPropertyName("medium")] Uri? Medium)
    {
        public Uri? Best => ExtraLarge ?? Large ?? Medium;
    }
    private sealed record AniListMedia(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("title")] AniListTitle Title,
        [property: JsonPropertyName("synonyms")] List<string>? Synonyms,
        [property: JsonPropertyName("format")] string? Format,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("startDate")] AniListFuzzyDate? StartDate,
        [property: JsonPropertyName("duration")] int? Duration,
        [property: JsonPropertyName("coverImage")] AniListCover? CoverImage,
        [property: JsonPropertyName("bannerImage")] Uri? BannerImage,
        [property: JsonPropertyName("genres")] List<string>? Genres,
        [property: JsonPropertyName("averageScore")] int? AverageScore,
        [property: JsonPropertyName("popularity")] int? Popularity)
    {
        private MediaKind Kind => string.Equals(Format, "MOVIE", StringComparison.Ordinal) ? MediaKind.Movie : MediaKind.Tv;
        private string PreferredTitle(string language) => language.StartsWith("en", StringComparison.OrdinalIgnoreCase)
            || language.StartsWith("ru", StringComparison.OrdinalIgnoreCase)
                ? English ?? Romaji ?? Native ?? "" : Romaji ?? English ?? Native ?? "";
        private string? English => Title.English;
        private string? Romaji => Title.Romaji;
        private string? Native => Title.Native;

        public MediaSearchResult ToSearchResult(string query, string language)
        {
            var titles = new[] { English, Romaji, Native }.Where(value => !string.IsNullOrWhiteSpace(value))
                .Cast<string>().Concat(Synonyms ?? []).ToArray();
            var normalizedQuery = NormalizeTitle(query);
            var matching = titles.FirstOrDefault(value => NormalizeTitle(value) == normalizedQuery)
                ?? titles.FirstOrDefault(value => NormalizeTitle(value).Contains(normalizedQuery, StringComparison.Ordinal)
                    || normalizedQuery.Contains(NormalizeTitle(value), StringComparison.Ordinal))
                ?? PreferredTitle(language);
            return new MediaSearchResult(Id.ToString(CultureInfo.InvariantCulture), MetadataProvider.Anilist, Kind,
                matching, Romaji ?? Native ?? English ?? query, StartDate?.Formatted, CoverImage?.Best, BannerImage,
                PlainText(Description), (AverageScore ?? 0) / 10d, Popularity ?? 0);
        }

        public MediaMetadata ToMetadata(string language)
            => new(Id.ToString(CultureInfo.InvariantCulture), MetadataProvider.Anilist, Kind,
                PreferredTitle(language), Romaji ?? Native ?? English ?? "", PlainText(Description), Genres ?? [],
                Duration, StartDate?.Formatted, (AverageScore ?? 0) / 10d, CoverImage?.Best, BannerImage);
    }

    private static string NormalizeTitle(string value)
        => Regex.Replace(value.Normalize(NormalizationForm.FormD).Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark).Aggregate(new System.Text.StringBuilder(), (builder, character) => builder.Append(char.ToLowerInvariant(character))).ToString(),
            @"[^\p{L}\p{N}]+", " ").Trim();

    private static string PlainText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        value = Regex.Replace(value, @"(?i)<br\s*/?>", "\n");
        value = Regex.Replace(value, @"<[^>]+>", " ");
        value = WebUtility.HtmlDecode(value);
        value = Regex.Replace(value, @"[*_~]{1,2}", "");
        value = Regex.Replace(value, @"[ \t]+", " ");
        return Regex.Replace(value, @"\n{3,}", "\n\n").Trim();
    }
}

internal static class MetadataProviderTypeExtensions
{
    public static MediaKind ToMediaKind(this string? value, MediaKind fallback)
        => value?.ToLowerInvariant() switch
        {
            "movie" or "film" or "video" => MediaKind.Movie,
            "series" or "tv_show" or "tv_series" or "mini_series" => MediaKind.Tv,
            _ => fallback
        };
}
