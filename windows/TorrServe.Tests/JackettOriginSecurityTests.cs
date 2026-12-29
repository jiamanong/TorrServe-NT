using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using TorrServe.Core.Services.TorrentMetainfo;
using Xunit;

namespace TorrServe.Tests;

public sealed class JackettOriginSecurityTests
{
    private const string Btih = "0123456789abcdef0123456789abcdef01234567";

    private static JackettConfiguration Anonymous(string url = "https://example.test", bool allowHttp = false)
        => new(url, string.Empty, AllowUnauthenticated: true, AllowHttp: allowHttp);

    private static JackettConfiguration WithKey(string url, string key, bool allowHttp = false)
        => new(url, key, AllowUnauthenticated: false, AllowHttp: allowHttp);

    private static JackettClient Client(RecordingHandler handler)
        => new(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });

    private static TorrentSearchResult ResultWithDownloadUrl(string url)
        => new("id-1", "Matrix", string.Empty, "indexer", new Uri(url, UriKind.Absolute), null, null, null,
            1000, 12, 3, ["2000"], null, string.Empty, string.Empty);

    private static TorrentSearchResult ResultWithMagnet(string magnet)
        => new("id-1", "Matrix", string.Empty, "indexer", null, new Uri(magnet, UriKind.Absolute), null, null,
            1000, 12, 3, ["2000"], null, Btih, string.Empty);

    private static HttpResponseMessage Torrent(byte[] bytes)
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/x-bittorrent") }
            }
        };

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Text(HttpStatusCode status, string body, string mediaType)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private static HttpResponseMessage Xml(HttpStatusCode status, string body, string mediaType = "application/rss+xml")
        => new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private static TorrentDiagnostic DiagnosticOf(Exception exception)
    {
        Assert.True(TorrentAddDiagnostics.TryGet(exception, out var diagnostic), $"missing diagnostic: {exception}");
        return diagnostic;
    }

    [Fact]
    public async Task DownloadAsync_RejectsCrossOriginInitialUrl_BeforeAnyRequest()
    {
        var handler = new RecordingHandler();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(Anonymous("https://jackett.example.test:9117"),
                ResultWithDownloadUrl("https://evil.example.test/file.torrent")));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.OriginPolicy, diagnostic.Error);
        Assert.Equal(TorrentAddStage.Download, diagnostic.Stage);
        Assert.Equal("cross-origin-download", diagnostic.Code);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain("evil", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadAsync_RejectsDifferentPortAndSchemeDowngrade()
    {
        var handler = new RecordingHandler();
        var config = Anonymous("https://example.test");

        var portError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(config, ResultWithDownloadUrl("https://example.test:8443/dl/x")));
        Assert.Equal(TorrentAddError.OriginPolicy, DiagnosticOf(portError).Error);

        var schemeError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(config, ResultWithDownloadUrl("http://example.test/dl/x")));
        Assert.Equal(TorrentAddError.OriginPolicy, DiagnosticOf(schemeError).Error);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_RejectsEmbeddedCredentialsInResultUrl()
    {
        var handler = new RecordingHandler();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://user:pass@example.test/dl/x")));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.OriginPolicy, diagnostic.Error);
        Assert.Equal("embedded-credentials", diagnostic.Code);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain("pass", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadAsync_AllowsSameOriginDlAliasAndReverseProxyPaths()
    {
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);

        // Reverse-proxy base path stays on origin and keeps the /dl/<indexer> alias.
        var proxied = new RecordingHandler().Respond(Torrent(fixture.TorrentBytes));
        var proxiedPayload = await Client(proxied).DownloadAsync(
            Anonymous("https://example.test/jackett"),
            ResultWithDownloadUrl("https://example.test/jackett/dl/rutracker/?path=abc"));
        Assert.Null(proxiedPayload.Magnet);
        Assert.Equal(fixture.TorrentBytes, proxiedPayload.Torrent);
        Assert.EndsWith(".torrent", proxiedPayload.FileName, StringComparison.Ordinal);
        Assert.Equal("https://example.test/jackett/dl/rutracker/?path=abc", proxied.Requests[0].Uri.AbsoluteUri);
        Assert.Equal(fixture.Metadata.InfoHash, TorrentMetainfo.Parse(proxiedPayload.Torrent!).InfoHash);

        // A same-origin /dl path without the proxy prefix is also accepted.
        var direct = new RecordingHandler().Respond(Torrent(fixture.TorrentBytes));
        var directPayload = await Client(direct).DownloadAsync(
            Anonymous("https://example.test/jackett"),
            ResultWithDownloadUrl("https://example.test/dl/nyaa/x.torrent"));
        Assert.Equal(fixture.TorrentBytes, directPayload.Torrent);
        Assert.Single(direct.Requests);
    }

    [Fact]
    public async Task DownloadAsync_AllowsLoopbackAndPrivateOrigins()
    {
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);

        foreach (var origin in new[] { "http://127.0.0.1:19117", "http://10.0.0.5:9117" })
        {
            var handler = new RecordingHandler().Respond(Torrent(fixture.TorrentBytes));
            var payload = await Client(handler).DownloadAsync(
                Anonymous(origin, allowHttp: true),
                ResultWithDownloadUrl(origin + "/dl/x"));
            Assert.Equal(fixture.TorrentBytes, payload.Torrent);
            Assert.Single(handler.Requests);
        }
    }

    [Fact]
    public async Task DownloadAsync_FollowsSameOriginRedirect()
    {
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var handler = new RecordingHandler()
            .Respond(Redirect("/dl/other?index=1"))
            .Respond(Torrent(fixture.TorrentBytes));

        var payload = await Client(handler).DownloadAsync(
            Anonymous("https://example.test"),
            ResultWithDownloadUrl("https://example.test/dl/first"));

        Assert.Equal(fixture.TorrentBytes, payload.Torrent);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://example.test/dl/other?index=1", handler.Requests[1].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task DownloadAsync_RejectsRedirectToForeignHost_WithoutSecondRequest()
    {
        var handler = new RecordingHandler().Respond(Redirect("https://other.test/file.torrent"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.OriginPolicy, diagnostic.Error);
        Assert.Equal("cross-origin-redirect", diagnostic.Code);
        Assert.Contains("different server", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_RejectsProtocolRelativeForeignRedirectAndPortChange()
    {
        var protocolRelative = new RecordingHandler().Respond(Redirect("//evil.test/file.torrent"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(protocolRelative).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Equal("cross-origin-redirect", DiagnosticOf(error).Code);
        Assert.Single(protocolRelative.Requests);

        var portChange = new RecordingHandler().Respond(Redirect("https://example.test:8443/file.torrent"));
        var portError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(portChange).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Equal("cross-origin-redirect", DiagnosticOf(portError).Code);
        Assert.Single(portChange.Requests);
    }

    [Fact]
    public async Task DownloadAsync_RejectsRedirectWithUserInfoOrUnsupportedScheme()
    {
        var credentials = new RecordingHandler().Respond(Redirect("https://user:pass@example.test/file.torrent"));
        var credentialsError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(credentials).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Equal("embedded-credentials", DiagnosticOf(credentialsError).Code);
        Assert.Single(credentials.Requests);

        var scheme = new RecordingHandler().Respond(Redirect("ftp://example.test/file.torrent"));
        var schemeError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(scheme).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Equal("unsupported-scheme", DiagnosticOf(schemeError).Code);
        Assert.Single(scheme.Requests);
    }

    [Fact]
    public async Task DownloadAsync_MagnetRedirect_AllowedOnlyWithValidBtih()
    {
        var magnet = $"magnet:?xt=urn:btih:{Btih}&dn=Matrix";
        var allowed = new RecordingHandler().Respond(Redirect(magnet));
        var payload = await Client(allowed).DownloadAsync(Anonymous("https://example.test"),
            ResultWithDownloadUrl("https://example.test/dl/x"));
        Assert.True(payload.IsMagnet);
        Assert.Equal(magnet, payload.Magnet);
        Assert.Null(payload.Torrent);
        Assert.Single(allowed.Requests);

        var unsafeMagnet = new RecordingHandler().Respond(Redirect("magnet:?dn=no-hash"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(unsafeMagnet).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.OriginPolicy, diagnostic.Error);
        Assert.Equal("magnet-redirect-rejected", diagnostic.Code);
        Assert.Single(unsafeMagnet.Requests);
    }

    [Fact]
    public async Task DownloadAsync_RedirectLoop_IsCapped()
    {
        var handler = new RecordingHandler();
        for (var i = 0; i < 10; i++) handler.Respond(Redirect("/loop"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/start")));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.ResourceLimit, diagnostic.Error);
        Assert.Equal("redirect-limit", diagnostic.Code);
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task DownloadAsync_DoesNotForwardApiKeyToDownloadRequest()
    {
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var handler = new RecordingHandler().Respond(Torrent(fixture.TorrentBytes));

        await Client(handler).DownloadAsync(
            WithKey("https://example.test", "secret-key"),
            ResultWithDownloadUrl("https://example.test/dl/x?path=abc"));

        var request = Assert.Single(handler.Requests);
        Assert.DoesNotContain("secret-key", request.Uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apikey", request.Uri.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Null(request.AuthorizationHeader);
    }

    [Fact]
    public async Task DownloadAsync_HtmlAndCloudflareResponses_AreRejected()
    {
        var html = new RecordingHandler().Respond(Text(HttpStatusCode.OK,
            "<!DOCTYPE html><html><body>login</body></html>", "text/html"));
        var htmlError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(html).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Contains("Invalid API response", htmlError.Message, StringComparison.Ordinal);
        Assert.Contains("HTML", htmlError.Message, StringComparison.Ordinal);
        Assert.Equal(TorrentAddError.Http, DiagnosticOf(htmlError).Error);

        var challenge = new RecordingHandler().Respond(Text(HttpStatusCode.OK,
            "<!DOCTYPE html><html><head><title>Just a moment...</title></head><body><script src=\"https://challenges.cloudflare.com/x\"></script></body></html>",
            "text/html"));
        var challengeError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(challenge).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Contains("Cloudflare challenge", challengeError.Message, StringComparison.Ordinal);
        Assert.Equal("cloudflare-challenge", DiagnosticOf(challengeError).Code);
    }

    [Fact]
    public async Task DownloadAsync_ValidatesBencodePayload_WithTypedErrors()
    {
        var malformed = new RecordingHandler().Respond(Torrent(Encoding.ASCII.GetBytes("d4:infod4:name1:x")));
        var malformedError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(malformed).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        var malformedDiagnostic = DiagnosticOf(malformedError);
        Assert.Equal(TorrentAddError.MalformedBencode, malformedDiagnostic.Error);
        Assert.Equal(TorrentAddStage.Validate, malformedDiagnostic.Stage);

        var missingFields = new RecordingHandler().Respond(Torrent(BencodeTest.Dict(("info", BencodeTest.Dict(("name", BencodeTest.Str("x")))))));
        var missingFieldsError = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(missingFields).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Equal(TorrentAddError.InvalidMetadata, DiagnosticOf(missingFieldsError).Error);

        var v2Info = BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])),
            ("meta version", BencodeTest.Int(2)));
        var v2 = new RecordingHandler().Respond(Torrent(BencodeTest.Dict(("info", v2Info))));
        var v2Error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(v2).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        var v2Diagnostic = DiagnosticOf(v2Error);
        Assert.Equal(TorrentAddError.Unsupported, v2Diagnostic.Error);
        Assert.Equal(TorrentAddStage.Validate, v2Diagnostic.Stage);
    }

    [Fact]
    public async Task DownloadAsync_OversizedPayload_RejectedAsResourceLimit()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        response.Content.Headers.ContentLength = 8_000_001;
        var handler = new RecordingHandler().Respond(response);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.ResourceLimit, diagnostic.Error);
        Assert.Equal("response-too-large", diagnostic.Code);
        Assert.Contains("too large", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadAsync_BodyMagnet_AcceptedOnlyWithValidBtih()
    {
        var magnet = $"magnet:?xt=urn:btih:{Btih}&dn=Matrix";
        var allowed = new RecordingHandler().Respond(Text(HttpStatusCode.OK, magnet, "text/plain"));
        var payload = await Client(allowed).DownloadAsync(Anonymous("https://example.test"),
            ResultWithDownloadUrl("https://example.test/dl/x"));
        Assert.True(payload.IsMagnet);
        Assert.Equal(magnet, payload.Magnet);

        var rejected = new RecordingHandler().Respond(Text(HttpStatusCode.OK, "magnet:?dn=no-hash", "text/plain"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(rejected).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));
        Assert.Equal("unsafe-magnet", DiagnosticOf(error).Code);
    }

    [Fact]
    public async Task DownloadAsync_DirectMagnetResult_ReturnsPayloadWithoutRequest()
    {
        var handler = new RecordingHandler();
        var magnet = $"magnet:?xt=urn:btih:{Btih}&dn=Matrix";

        var payload = await Client(handler).DownloadAsync(Anonymous("https://example.test"), ResultWithMagnet(magnet));

        Assert.True(payload.IsMagnet);
        Assert.Equal(magnet, payload.Magnet);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_HttpAuthenticationFailure_ReportsAuthDiagnostic()
    {
        var handler = new RecordingHandler().Respond(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client(handler).DownloadAsync(Anonymous("https://example.test"),
                ResultWithDownloadUrl("https://example.test/dl/x")));

        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.Authentication, diagnostic.Error);
        Assert.Equal(TorrentAddStage.Download, diagnostic.Stage);
        Assert.Equal(401, diagnostic.HttpStatus);
        Assert.Contains("Authentication required", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_RejectsConfiguredAddressWithEmbeddedCredentials()
    {
        var error = Assert.Throws<ArgumentException>(() => JackettEndpointResolver.Resolve(
            WithKey("https://user:hunter2@example.test/", "secret")));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.InvalidConfiguration, diagnostic.Error);
        Assert.Equal("userinfo-not-allowed", diagnostic.Code);
        Assert.DoesNotContain("hunter2", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(WithKey("https://user:hunter2@example.test/", "secret").IsComplete);
    }

    [Fact]
    public async Task CheckAsync_ConfiguredAddressWithEmbeddedCredentials_MakesNoRequest()
    {
        var handler = new RecordingHandler();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Client(handler).CheckAsync(WithKey("https://user:hunter2@example.test/", "secret")));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Resolve_NormalizesOriginAndScopeChecks()
    {
        var endpoints = JackettEndpointResolver.Resolve(WithKey("HTTPS://Example.TEST:443/jackett/", "secret"));

        Assert.Equal("https://example.test/jackett/api/v2.0/indexers/all/results/torznab/api", endpoints.Torznab.AbsoluteUri);
        Assert.Equal("https://example.test", endpoints.Scope.Authority);
        Assert.Equal("/jackett", endpoints.Scope.BasePath);
        Assert.Equal(443, endpoints.Scope.Port);
        Assert.True(endpoints.Scope.IsSameOrigin(new Uri("https://example.test/other/path")));
        Assert.False(endpoints.Scope.IsSameOrigin(new Uri("http://example.test/other/path")));
        Assert.False(endpoints.Scope.IsSameOrigin(new Uri("https://example.test:8443/other/path")));
        Assert.False(endpoints.Scope.IsSameOrigin(new Uri("https://other.test/other/path")));
        Assert.Null(endpoints.Scope.ValidateHttpUri(new Uri("https://example.test:443/dl/indexer/x"), TorrentAddStage.Download));
        Assert.Equal("cross-origin-download",
            endpoints.Scope.ValidateHttpUri(new Uri("https://example.test.evil.test/dl/x"), TorrentAddStage.Download)?.Code);
        Assert.Equal("path-traversal",
            endpoints.Scope.ValidateHttpUri(new Uri("https://example.test/dl/a%2fb"), TorrentAddStage.Download)?.Code);
        Assert.Equal("path-traversal",
            endpoints.Scope.ValidateHttpUri(new Uri("https://example.test/dl/%252e%252e/x"), TorrentAddStage.Download)?.Code);
        Assert.Equal("path-control-char",
            endpoints.Scope.ValidateHttpUri(new Uri("https://example.test/dl/a%2500b"), TorrentAddStage.Download)?.Code);
    }

    [Fact]
    public async Task CheckAsync_CrossOriginRedirect_CarriesTypedDiagnostic()
    {
        var handler = new RecordingHandler().Respond(Redirect("https://other.test/api/v2.0/indexers/all/results/torznab/api?t=caps"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).CheckAsync(Anonymous()));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.OriginPolicy, diagnostic.Error);
        Assert.Equal("cross-origin-redirect", diagnostic.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CheckAsync_TransportErrors_CarryTypedDiagnosticsWithoutTextParsing()
    {
        var dnsHandler = new RecordingHandler().Respond((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                "Invalid API Key secret123", new SocketException((int)SocketError.HostNotFound))));
        var dnsError = await Assert.ThrowsAsync<HttpRequestException>(() => Client(dnsHandler).CheckAsync(Anonymous()));
        var dns = DiagnosticOf(dnsError);
        Assert.Equal(TorrentAddError.Dns, dns.Error);
        Assert.Equal("dns", dns.Code);
        Assert.Contains("Host unreachable", dnsError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret123", dnsError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret123", dnsError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Invalid API Key", dnsError.ToString(), StringComparison.OrdinalIgnoreCase);

        var tlsHandler = new RecordingHandler().Respond((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                "No such host is known.", new System.Security.Authentication.AuthenticationException("cert"))));
        var tlsError = await Assert.ThrowsAsync<HttpRequestException>(() => Client(tlsHandler).CheckAsync(Anonymous()));
        Assert.Equal("tls", DiagnosticOf(tlsError).Code);
        Assert.Contains("TLS error", tlsError.Message, StringComparison.Ordinal);

        var timeoutHandler = new RecordingHandler().Respond((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("ok", new TimeoutException())));
        var timeoutError = await Assert.ThrowsAsync<HttpRequestException>(() => Client(timeoutHandler).CheckAsync(Anonymous()));
        var timeout = DiagnosticOf(timeoutError);
        Assert.Equal(TorrentAddError.Timeout, timeout.Error);
        Assert.Equal("timeout", timeout.Code);
    }

    [Fact]
    public async Task CheckAsync_HttpAndServerErrors_CarryTypedDiagnostics()
    {
        var notFound = new RecordingHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound))
            .Respond(new HttpResponseMessage(HttpStatusCode.NotFound));
        var notFoundError = await Assert.ThrowsAsync<HttpRequestException>(() => Client(notFound).CheckAsync(Anonymous()));
        Assert.Equal(TorrentAddError.InvalidEndpoint, DiagnosticOf(notFoundError).Error);

        var serverError = new RecordingHandler()
            .Respond(new HttpResponseMessage(HttpStatusCode.InternalServerError))
            .Respond(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var serverException = await Assert.ThrowsAsync<HttpRequestException>(() => Client(serverError).CheckAsync(Anonymous()));
        Assert.Equal(TorrentAddError.Http, DiagnosticOf(serverException).Error);
        Assert.Equal(500, DiagnosticOf(serverException).HttpStatus);

        var invalidKey = new RecordingHandler().Respond(Xml(HttpStatusCode.OK,
            "<error code=\"100\" description=\"Invalid API Key\" />", "application/xml"));
        var keyError = await Assert.ThrowsAsync<InvalidDataException>(() => Client(invalidKey).CheckAsync(Anonymous()));
        var keyDiagnostic = DiagnosticOf(keyError);
        Assert.Equal(TorrentAddError.Authentication, keyDiagnostic.Error);
        Assert.Contains("Authentication required", keyError.Message, StringComparison.Ordinal);

        var cloudflare = new RecordingHandler().Respond(Text(HttpStatusCode.OK,
            "<!DOCTYPE html><html><head><title>Just a moment...</title></head><body><script src=\"https://challenges.cloudflare.com/x\"></script></body></html>",
            "text/html"));
        var cloudflareError = await Assert.ThrowsAsync<InvalidDataException>(() => Client(cloudflare).CheckAsync(Anonymous()));
        var cloudflareDiagnostic = DiagnosticOf(cloudflareError);
        Assert.Equal(TorrentAddError.Http, cloudflareDiagnostic.Error);
        Assert.Equal("cloudflare-challenge", cloudflareDiagnostic.Code);
    }

    [Fact]
    public async Task CheckAsync_UserCancellation_PropagatesWithoutDiagnostic()
    {
        var handler = new RecordingHandler().Respond(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler).CheckAsync(Anonymous(), cts.Token));

        Assert.False(TorrentAddDiagnostics.TryGet(error, out _));
    }

    [Fact]
    public async Task CheckAsync_RejectsRedirectToDifferentPort()
    {
        var handler = new RecordingHandler()
            .Respond(Redirect("https://example.test:8443/caps?t=caps"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).CheckAsync(Anonymous()));

        Assert.Equal("cross-origin-redirect", DiagnosticOf(error).Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_RelativeResultUrl_RejectedBeforeRequest()
    {
        var handler = new RecordingHandler();
        var result = new TorrentSearchResult("id-1", "Matrix", string.Empty, "indexer",
            new Uri("/dl/relative", UriKind.Relative), null, null, null, 1000, 12, 3, ["2000"], null, string.Empty, string.Empty);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Client(handler).DownloadAsync(Anonymous("https://example.test"), result));

        var diagnostic = DiagnosticOf(error);
        Assert.Equal(TorrentAddError.InvalidEndpoint, diagnostic.Error);
        Assert.Equal("relative-download-url", diagnostic.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CheckAsync_ServerErrorDescription_RedactsUserInfoAndQuerySecrets()
    {
        var handler = new RecordingHandler().Respond(Xml(HttpStatusCode.OK,
            "<error code=\"500\" description=\"failed at https://user:hunter2@example.test/dl/x?token=abc123&passkey=zzz\" />",
            "application/xml"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).CheckAsync(Anonymous()));

        Assert.DoesNotContain("hunter2", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("zzz", error.Message, StringComparison.OrdinalIgnoreCase);
        var diagnostic = DiagnosticOf(error);
        Assert.DoesNotContain("hunter2", diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", diagnostic.DescribeForLog(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hunter2", diagnostic.DescribeForLog(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed record CapturedRequest(Uri Uri, string? AuthorizationHeader);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _steps = new();
        public List<CapturedRequest> Requests { get; } = new();

        public RecordingHandler Respond(HttpResponseMessage response)
            => Respond((_, _) => Task.FromResult(response));

        public RecordingHandler Respond(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> step)
        {
            _steps.Enqueue(step);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(request.RequestUri!, request.Headers.Authorization?.ToString()));
            if (_steps.Count == 0) throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
            return _steps.Dequeue()(request, cancellationToken);
        }
    }
}
