using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class JackettClientTests
{
    private const string CapsXml = "<caps><searching supportedParams=\"q\" /></caps>";
    private const string SearchXml = """
<?xml version="1.0" encoding="UTF-8"?>
<rss version="2.0" xmlns:torznab="http://torznab.com/schemas/2015/feed">
  <channel>
    <item>
      <title>Matrix 1999</title>
      <guid>guid-1</guid>
      <link>magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&amp;dn=Matrix</link>
      <jackettindexer>Rutracker</jackettindexer>
      <description>Nice release</description>
      <size>1000</size>
      <pubDate>Mon, 01 Jan 2024 00:00:00 +0000</pubDate>
      <torznab:attr name="seeders" value="12" />
      <torznab:attr name="peers" value="3" />
      <torznab:attr name="infohash" value="0123456789ABCDEF0123456789ABCDEF01234567" />
      <category>2000</category>
    </item>
  </channel>
</rss>
""";
    private const string JsonResults = """
{"Results":[{"Title":"Matrix 1999","Guid":"https://example.test/viewtopic.php?t=1","Tracker":"example","TrackerId":"example.test","CategoryDesc":"Movies/HD","Size":1099511627776,"Seeders":50,"Peers":10,"MagnetUri":"magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Matrix","InfoUrl":"https://example.test/viewtopic.php?t=1","Poster":"https://example.invalid/poster.jpg","Year":1999,"Description":"<b>Nice release</b>","PublishDate":"2024-01-01T00:00:00Z"}]}
""";

    [Fact]
    public async Task CheckAsync_WithValidTorznabCaps_Succeeds()
    {
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK, CapsXml));

        await CreateClient(handler).CheckAsync(Anonymous());

        Assert.Single(handler.RequestUris);
        Assert.Equal("/api/v2.0/indexers/all/results/torznab/api", handler.RequestUris[0].AbsolutePath);
        Assert.Equal("caps", QueryValue(handler.RequestUris[0], "t"));
        Assert.DoesNotContain("apikey", handler.RequestUris[0].Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAsync_WithHtml200_ThrowsInvalidApiResponseWithoutJsonFallback()
    {
        var handler = new StubHandler().Respond(Html(HttpStatusCode.OK));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("Invalid API response", error.Message, StringComparison.Ordinal);
        Assert.Contains("HTML", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.RequestUris);
    }

    [Fact]
    public async Task CheckAsync_WithCloudflareChallenge200_ReportsChallenge()
    {
        var handler = new StubHandler().Respond(Html(HttpStatusCode.OK,
            "<!DOCTYPE html><html><head><title>Just a moment...</title></head><body><script src=\"https://challenges.cloudflare.com/turnstile\"></script></body></html>"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("Cloudflare challenge", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithNonCapsXml_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK, "<rss><channel><title>Jackett</title></channel></rss>"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("not Torznab caps", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithEmptyCapsXml_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK, "<caps />"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("not Torznab caps", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithInvalidContentTypeForCaps_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK, CapsXml, "text/html"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("Invalid API response", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WhenTorznab404AndJsonResults_Succeeds()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, "{\"Results\":[]}"));

        await CreateClient(handler).CheckAsync(Anonymous("https://example.test"));

        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Equal("/api/v2.0/indexers/all/results/torznab/api", handler.RequestUris[0].AbsolutePath);
        Assert.Equal("/api/v2.0/indexers/all/results", handler.RequestUris[1].AbsolutePath);
        Assert.Equal("application/json", handler.AcceptHeaders[1]);
    }

    [Fact]
    public async Task CheckAsync_WhenBothEndpointsReturn404_ReportsEndpointNotFound()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Contains("Endpoint not found", error.Message, StringComparison.Ordinal);
        Assert.Contains("404", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, handler.RequestUris.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Authentication required")]
    [InlineData(HttpStatusCode.Forbidden, "Access denied")]
    [InlineData(HttpStatusCode.InternalServerError, "Server error")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate limiting")]
    public async Task CheckAsync_MapsHttpErrorsToDiagnosticMessages(HttpStatusCode status, string expected)
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(status))
            .Respond(new HttpResponseMessage(status));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Equal(status, error.StatusCode);
        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAsync_WhenTorznab401AndJsonValid_SucceedsViaJsonFallback()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.Unauthorized))
            .Respond(Json(HttpStatusCode.OK, "{\"Results\":[]}"));

        await CreateClient(handler).CheckAsync(Anonymous("https://example.test/torznab/api"));

        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Equal("/torznab/api", handler.RequestUris[0].AbsolutePath);
        Assert.Equal("/api/v2.0/indexers/all/results", handler.RequestUris[1].AbsolutePath);
    }

    [Fact]
    public async Task SearchAsync_WhenTorznab401AndJsonResults_UsesJsonFallback()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.Unauthorized))
            .Respond(Json(HttpStatusCode.OK, JsonResults));

        var results = await CreateClient(handler).SearchAsync(Anonymous("https://example.test/torznab/api"), "Matrix 1999");

        var result = Assert.Single(results);
        Assert.Equal("Matrix 1999", result.Title);
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Equal("/torznab/api", handler.RequestUris[0].AbsolutePath);
        Assert.Equal("/api/v2.0/indexers/all/results", handler.RequestUris[1].AbsolutePath);
    }

    [Fact]
    public async Task SearchAsync_WhenTorznab403AndJson404_ReportsAccessDenied()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.Forbidden))
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).SearchAsync(Anonymous(), "matrix"));

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Contains("Access denied", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WhenRequestTimesOut_PropagatesCancellation()
    {
        var handler = new StubHandler().Respond(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateClient(handler).CheckAsync(Anonymous(), cts.Token));
    }

    [Fact]
    public async Task CheckAsync_FollowsSameOriginRedirect()
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
        redirect.Headers.Location = new Uri("/caps-redirected?t=caps", UriKind.Relative);
        var handler = new StubHandler()
            .Respond(redirect)
            .Respond(Xml(HttpStatusCode.OK, CapsXml));

        await CreateClient(handler).CheckAsync(Anonymous());

        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Equal("https://example.test/caps-redirected?t=caps", handler.RequestUris[1].AbsoluteUri);
    }

    [Fact]
    public async Task CheckAsync_RejectsCrossOriginRedirect()
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
        redirect.Headers.Location = new Uri("https://other.test/api/v2.0/indexers/all/results/torznab/api?t=caps", UriKind.Absolute);
        var handler = new StubHandler().Respond(redirect);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("different server", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.RequestUris);
    }

    [Fact]
    public async Task CheckAsync_WithInvalidJsonAfter404_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, "{not-json"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("invalid Jackett JSON", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, handler.RequestUris.Count);
    }

    [Fact]
    public async Task CheckAsync_WithJsonWithoutResultsArrayAfter404_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, "{\"status\":\"ok\"}"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("Results array", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithJsonHtmlContentTypeAfter404_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, "{\"Results\":[]}", "text/html"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("Invalid API response", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithTorznabXmlErrorInvalidApiKey_ReportsAuthenticationRequired()
    {
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK,
            "<error code=\"100\" description=\"Invalid API Key\" />", "application/xml"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("Authentication required", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithJsonErrorContainingKey_RedactsKeyFromMessageAndException()
    {
        const string key = "secret123";
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, "{\"error\":\"bad key secret123\"}"));
        var config = new JackettConfiguration("https://example.test", key, AllowUnauthenticated: false, AllowHttp: false);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(config));

        Assert.Contains("***", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(key, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAsync_WithXmlErrorContainingKey_RedactsKeyFromMessageAndException()
    {
        const string key = "secret123";
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK,
            "<error code=\"900\" description=\"bad key secret123\" />", "application/xml"));
        var config = new JackettConfiguration("https://example.test", key, AllowUnauthenticated: false, AllowHttp: false);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).CheckAsync(config));

        Assert.Contains("***", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(key, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAsync_WithHttp401AndKey_DoesNotLeakKeyInError()
    {
        const string key = "secret123";
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.Unauthorized))
            .Respond(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var config = new JackettConfiguration("https://example.test", key, AllowUnauthenticated: false, AllowHttp: false);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).CheckAsync(config));

        Assert.DoesNotContain(key, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(key, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAsync_WithAnonymousEnabledAndKey_SendsKey()
    {
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK, CapsXml));
        var config = new JackettConfiguration("https://example.test", "secret-key", AllowUnauthenticated: true, AllowHttp: false);

        await CreateClient(handler).CheckAsync(config);

        Assert.Equal("secret-key", QueryValue(handler.RequestUris[0], "apikey"));
    }

    [Fact]
    public async Task CheckAsync_WithAnonymousDisabledAndNoKey_ThrowsArgumentBeforeRequest()
    {
        var handler = new StubHandler();
        var config = new JackettConfiguration("https://example.test", string.Empty, AllowUnauthenticated: false, AllowHttp: false);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => CreateClient(handler).CheckAsync(config));

        Assert.Contains("API key", error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task SearchAsync_WithAnonymousDisabledAndNoKey_ThrowsArgumentBeforeRequest()
    {
        var handler = new StubHandler();
        var config = new JackettConfiguration("https://example.test", string.Empty, AllowUnauthenticated: false, AllowHttp: false);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => CreateClient(handler).SearchAsync(config, "matrix"));

        Assert.Contains("API key", error.Message, StringComparison.Ordinal);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task CheckAsync_WithHostNotFound_ReportsHostUnreachable()
    {
        var handler = new StubHandler().Respond((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                "No such host is known.", new SocketException((int)SocketError.HostNotFound))));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("Host unreachable", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithTlsFailure_ReportsTlsError()
    {
        var handler = new StubHandler().Respond((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                "TLS handshake failed.", new AuthenticationException("invalid certificate"))));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("TLS error", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAsync_WithSslHandshakeReset_ReportsTlsError()
    {
        var handler = new StubHandler().Respond((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new SocketException((int)SocketError.ConnectionReset))));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).CheckAsync(Anonymous()));

        Assert.Contains("TLS error", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_WithValidTorznabXml_ReturnsResults()
    {
        var handler = new StubHandler().Respond(Xml(HttpStatusCode.OK, SearchXml));

        var results = await CreateClient(handler).SearchAsync(Anonymous(), "Matrix 1999");

        var result = Assert.Single(results);
        Assert.Equal("Matrix 1999", result.Title);
        Assert.Equal("Nice release", result.Summary);
        Assert.Equal("Rutracker", result.Tracker);
        Assert.Equal(1000, result.Size);
        Assert.Equal(12, result.Seeders);
        Assert.Equal(3, result.Peers);
        Assert.Contains("2000", result.Categories);
        Assert.Equal("movie", result.TorrServerCategory);
        Assert.NotNull(result.MagnetUrl);
        Assert.Null(result.DownloadUrl);
        Assert.Equal("guid-1", result.Id);
        Assert.Single(handler.RequestUris);
        Assert.Equal("/api/v2.0/indexers/all/results/torznab/api", handler.RequestUris[0].AbsolutePath);
        Assert.Equal("search", QueryValue(handler.RequestUris[0], "t"));
        Assert.Equal("Matrix 1999", QueryValue(handler.RequestUris[0], "q"));
        Assert.Equal("100", QueryValue(handler.RequestUris[0], "limit"));
    }

    [Fact]
    public async Task SearchAsync_WhenTorznab404_UsesJackettJsonFallback()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, JsonResults));

        var results = await CreateClient(handler).SearchAsync(Anonymous("https://example.test"), "Matrix 1999");

        var result = Assert.Single(results);
        Assert.Equal("Matrix 1999", result.Title);
        Assert.Equal("Nice release", result.Summary);
        Assert.Equal("example", result.Tracker);
        Assert.Equal(1099511627776, result.Size);
        Assert.Equal(50, result.Seeders);
        Assert.Equal(10, result.Peers);
        Assert.Equal("1999", result.Year);
        Assert.Equal("https://example.test/viewtopic.php?t=1", result.DetailsUrl?.AbsoluteUri);
        Assert.Equal("https://example.invalid/poster.jpg", result.PosterUrl?.AbsoluteUri);
        Assert.Contains("Movies/HD", result.Categories);
        Assert.Contains("2000", result.Categories);
        Assert.Equal("movie", result.TorrServerCategory);
        Assert.Null(result.DownloadUrl);
        Assert.NotNull(result.MagnetUrl);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", TorrentSearchIdentity.HashFromMagnet(result.MagnetUrl));
        Assert.NotNull(result.PublishedAt);
        Assert.Equal(2024, result.PublishedAt!.Value.Year);
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Equal("/api/v2.0/indexers/all/results", handler.RequestUris[1].AbsolutePath);
        Assert.Equal("Matrix 1999", QueryValue(handler.RequestUris[1], "query"));
        Assert.Equal("application/json", handler.AcceptHeaders[1]);
    }

    [Fact]
    public async Task SearchAsync_WithHtml200OnTorznab_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler().Respond(Html(HttpStatusCode.OK));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).SearchAsync(Anonymous(), "matrix"));

        Assert.Contains("Invalid API response", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.RequestUris);
    }

    [Fact]
    public async Task SearchAsync_WhenJsonFallbackReturns401_ReportsAuthenticationRequired()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateClient(handler).SearchAsync(Anonymous(), "matrix"));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Contains("Authentication required", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_WhenJsonFallbackInvalid_ThrowsInvalidApiResponse()
    {
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, "{not-json"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).SearchAsync(Anonymous(), "matrix"));

        Assert.Contains("invalid Jackett JSON", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_WhenJsonErrorContainsKey_RedactsKey()
    {
        const string key = "secret123";
        var handler = new StubHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(Json(HttpStatusCode.OK, "{\"error\":\"invalid apikey=secret123\"}"));
        var config = new JackettConfiguration("https://example.test", key, AllowUnauthenticated: false, AllowHttp: false);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => CreateClient(handler).SearchAsync(config, "matrix"));

        Assert.DoesNotContain(key, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(key, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseJackettJson_AcceptsCategoryArrayObjectsAndStringNumbers()
    {
        const string json = """
{"Results":[{"Title":"Release","MagnetUri":"magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567","Category":[2000,{"ID":5000,"Name":"TV"}],"CategoryDesc":"Movies/HD","Size":"1024","Seeders":"7","Peers":2}]}
""";

        var results = TorrentSearchResponseParser.ParseJackettJson(Encoding.UTF8.GetBytes(json));

        var result = Assert.Single(results);
        Assert.Equal(1024, result.Size);
        Assert.Equal(7, result.Seeders);
        Assert.Equal(2, result.Peers);
        Assert.Contains("2000", result.Categories);
        Assert.Contains("5000", result.Categories);
        Assert.Contains("Movies/HD", result.Categories);
    }

    [Fact]
    public void ParseJackettJson_WithNonObjectRoot_ThrowsInvalidApiResponse()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            TorrentSearchResponseParser.ParseJackettJson(Encoding.UTF8.GetBytes("[]")));

        Assert.Contains("Invalid API response", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseJackettJson_ParsesCompatibleProviderResponseShape()
    {
        const string json = """
{"Results":[{"Tracker":"example","Details":"https://example.test/details/10615","Title":"Matrix (2004) DVDRip","Size":1288490188,"PublishDate":"2009-01-03T00:00:00","Category":[2000],"CategoryDesc":"Movies","Seeders":2,"Peers":0,"MagnetUri":"magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=example","info":{"quality":480,"relased":2004,"name":"Matrix"}}]}
""";

        var results = TorrentSearchResponseParser.ParseJackettJson(Encoding.UTF8.GetBytes(json));

        var result = Assert.Single(results);
        Assert.Equal("Matrix (2004) DVDRip", result.Title);
        Assert.Equal("example", result.Tracker);
        Assert.Equal("https://example.test/details/10615", result.DetailsUrl?.AbsoluteUri);
        Assert.Equal("2004", result.Year);
        Assert.Equal("2000", Assert.Single(result.Categories, category => category.StartsWith('2')));
        Assert.Equal(1288490188, result.Size);
        Assert.Equal(2, result.Seeders);
        Assert.Equal(0, result.Peers);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", result.InfoHash);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", result.Id);
        Assert.NotNull(result.MagnetUrl);
        Assert.Equal("movie", result.TorrServerCategory);
        Assert.NotNull(result.PublishedAt);
        Assert.Equal(2009, result.PublishedAt!.Value.Year);
    }

    private static JackettClient CreateClient(StubHandler handler) =>
        new(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });

    private static JackettConfiguration Anonymous(string url = "https://example.test") =>
        new(url, string.Empty, AllowUnauthenticated: true, AllowHttp: false);

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private static HttpResponseMessage Xml(HttpStatusCode status, string body, string mediaType = "application/rss+xml") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private static HttpResponseMessage Html(HttpStatusCode status, string? body = null) =>
        new(status)
        {
            Content = new StringContent(body ?? "<!DOCTYPE html><html><body><h1>Not the API</h1></body></html>",
                Encoding.UTF8, "text/html")
        };

    private static string QueryValue(Uri uri, string key)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var partKey = Uri.UnescapeDataString(separator < 0 ? part : part[..separator]);
            if (!string.Equals(partKey, key, StringComparison.OrdinalIgnoreCase)) continue;
            return separator < 0 ? string.Empty : Uri.UnescapeDataString(part[(separator + 1)..]);
        }
        return string.Empty;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _steps = new();

        public List<Uri> RequestUris { get; } = new();
        public List<string?> AcceptHeaders { get; } = new();

        public StubHandler Respond(HttpResponseMessage response)
            => Respond((_, _) => Task.FromResult(response));

        public StubHandler Respond(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> step)
        {
            _steps.Enqueue(step);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            AcceptHeaders.Add(request.Headers.Accept.Count == 0
                ? null
                : string.Join(",", request.Headers.Accept.Select(header => header.MediaType)));
            if (_steps.Count == 0) throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
            return _steps.Dequeue()(request, cancellationToken);
        }
    }
}
