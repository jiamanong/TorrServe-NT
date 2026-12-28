using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// Regression: the Kinopoisk base URI already ends with /api/v2.2/, so client
/// requests must append films/... rather than repeating api/v2.2/films.
/// </summary>
public sealed class KinopoiskRequestPathTests
{
    private static readonly Uri KinopoiskBaseUri = new("https://kinopoiskapiunofficial.tech/api/v2.2/");

    [Fact]
    public async Task SearchAndDetails_UseSingleApiVersionPrefix()
    {
        const string searchJson =
            "{\"items\":[{\"kinopoiskId\":7954692,\"nameRu\":\"Трудно быть богом\",\"nameEn\":null," +
            "\"nameOriginal\":null,\"ratingKinopoisk\":7.0,\"ratingImdb\":null,\"year\":2026," +
            "\"type\":\"TV_SERIES\",\"posterUrl\":\"https://example.invalid/poster.jpg\"}]}";
        const string detailsJson =
            "{\"kinopoiskId\":7954692,\"nameRu\":\"Трудно быть богом\",\"nameEn\":null,\"nameOriginal\":null," +
            "\"posterUrl\":\"https://example.invalid/poster.jpg\",\"coverUrl\":null,\"ratingKinopoisk\":7.0," +
            "\"ratingImdb\":null,\"year\":2026,\"filmLength\":null,\"description\":\"description\"," +
            "\"shortDescription\":\"short\",\"type\":\"TV_SERIES\",\"genres\":[{\"genre\":\"фантастика\"}]}";

        var handler = new RecordingHandler(searchJson, detailsJson);
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new KinopoiskClient(http, new StubConfigurationProvider());

        var results = await client.SearchAsync(
            new ParsedMediaName("Трудно быть богом", 2026, MediaKind.Movie, null, null),
            "ru-RU");

        Assert.Single(results);
        Assert.Equal(MediaKind.Tv, results[0].Kind);
        Assert.Equal("Трудно быть богом", results[0].LocalizedTitle);
        Assert.Equal("https://kinopoiskapiunofficial.tech/api/v2.2/films", handler.RequestUris[0].GetLeftPart(UriPartial.Path));
        Assert.Contains("keyword=", handler.RequestUris[0].Query, StringComparison.Ordinal);
        Assert.Contains("yearFrom=2026", handler.RequestUris[0].Query, StringComparison.Ordinal);
        Assert.Contains("yearTo=2026", handler.RequestUris[0].Query, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/v2.2/api/v2.2/", handler.RequestUris[0].AbsoluteUri, StringComparison.Ordinal);

        var metadata = await client.GetDetailsAsync("7954692", MediaKind.Tv, "ru-RU");

        Assert.NotNull(metadata);
        Assert.Equal(MetadataProvider.Kinopoisk, metadata!.Provider);
        Assert.Equal("Трудно быть богом", metadata.LocalizedTitle);
        Assert.Equal("https://kinopoiskapiunofficial.tech/api/v2.2/films/7954692", handler.RequestUris[1].GetLeftPart(UriPartial.Path));
        Assert.DoesNotContain("/api/v2.2/api/v2.2/", handler.RequestUris[1].AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal(2, handler.ApiKeyHeaders.Count);
        Assert.All(handler.ApiKeyHeaders, value => Assert.Equal("test-key", value));
    }

    private sealed class StubConfigurationProvider : IMetadataConfigurationProvider
    {
        public ValueTask<MetadataProviderConfiguration?> GetConfigurationAsync(
            MetadataProvider provider,
            CancellationToken cancellationToken = default)
            => new(new MetadataProviderConfiguration(KinopoiskBaseUri, "test-key"));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new();

        public RecordingHandler(params string[] responses)
        {
            foreach (var response in responses) _responses.Enqueue(response);
        }

        public List<Uri> RequestUris { get; } = new();

        public List<string> ApiKeyHeaders { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            ApiKeyHeaders.Add(request.Headers.TryGetValues("X-API-KEY", out var values)
                ? string.Join(",", values)
                : string.Empty);
            var json = _responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
