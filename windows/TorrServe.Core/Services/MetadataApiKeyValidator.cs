using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

public sealed class MetadataApiKeyValidator(HttpClient httpClient) : IMetadataApiKeyValidator
{
    public async Task<MetadataApiKeyValidationResult> ValidateAsync(
        MetadataProvider provider, string apiKey, CancellationToken cancellationToken = default)
    {
        if (provider == MetadataProvider.Anilist) return MetadataApiKeyValidationResult.Valid;
        apiKey = apiKey.Trim();
        if (apiKey.Length == 0) return MetadataApiKeyValidationResult.Invalid;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var request = CreateRequest(provider, apiKey);
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (provider == MetadataProvider.Omdb)
                return await ValidateOmdbResponseAsync(response, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return MetadataApiKeyValidationResult.Valid;
            return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? MetadataApiKeyValidationResult.Invalid : MetadataApiKeyValidationResult.Unavailable;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return MetadataApiKeyValidationResult.Unavailable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return MetadataApiKeyValidationResult.Unavailable;
        }
    }

    private static HttpRequestMessage CreateRequest(MetadataProvider provider, string apiKey)
    {
        Uri uri = provider switch
        {
            MetadataProvider.Tmdb => WithQuery("https://api.themoviedb.org/3/authentication", ("api_key", apiKey)),
            MetadataProvider.Omdb => WithQuery("https://www.omdbapi.com/", ("apikey", apiKey), ("i", "tt0133093"), ("r", "json")),
            MetadataProvider.Kinopoisk => new Uri("https://kinopoiskapiunofficial.tech/api/v2.2/films/301"),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/json");
        if (provider == MetadataProvider.Kinopoisk) request.Headers.TryAddWithoutValidation("X-API-KEY", apiKey);
        return request;
    }

    private static Uri WithQuery(string endpoint, params (string Key, string Value)[] pairs)
        => new(endpoint + "?" + string.Join('&', pairs.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))));

    private static async Task<MetadataApiKeyValidationResult> ValidateOmdbResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        OmdbValidationEnvelope? envelope;
        try
        {
            envelope = await response.Content.ReadFromJsonAsync<OmdbValidationEnvelope>(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException) { return MetadataApiKeyValidationResult.Unavailable; }
        if (envelope is null) return MetadataApiKeyValidationResult.Unavailable;
        if (string.Equals(envelope.Response, "True", StringComparison.OrdinalIgnoreCase)) return MetadataApiKeyValidationResult.Valid;
        var error = envelope.Error?.ToLowerInvariant() ?? "";
        if (error.Contains("invalid api key", StringComparison.Ordinal) || error.Contains("no api key", StringComparison.Ordinal)
            || error.Contains("api key is invalid", StringComparison.Ordinal) || error.Contains("not activated", StringComparison.Ordinal))
            return MetadataApiKeyValidationResult.Invalid;
        if (error.Contains("limit", StringComparison.Ordinal) || error.Contains("too many requests", StringComparison.Ordinal))
            return MetadataApiKeyValidationResult.RateLimited;
        return response.IsSuccessStatusCode ? MetadataApiKeyValidationResult.Valid : MetadataApiKeyValidationResult.Unavailable;
    }

    private sealed record OmdbValidationEnvelope(
        [property: System.Text.Json.Serialization.JsonPropertyName("Response")] string? Response,
        [property: System.Text.Json.Serialization.JsonPropertyName("Error")] string? Error);
}
