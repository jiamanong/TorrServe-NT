using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class TmdbSecureDnsHandlerTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public int Requests;
        public List<HttpRequestMessage> Seen { get; } = new();
        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Seen.Add(request);
            return _handler(request, cancellationToken);
        }
    }

    private sealed class FakeResolver : ITmdbSecureDnsResolver
    {
        private readonly Func<string, CancellationToken, ValueTask<TmdbDnsResolution>> _handler;
        public int Calls;
        public string? LastHost;
        public FakeResolver(Func<string, CancellationToken, ValueTask<TmdbDnsResolution>> handler) => _handler = handler;
        public static FakeResolver Success(params string[] ips) => new((host, _) =>
            ValueTask.FromResult(new TmdbDnsResolution(host, ips.Select(IPAddress.Parse).ToArray(), 60, DateTimeOffset.UtcNow.AddSeconds(60))));
        public static FakeResolver Fail(TmdbSecureDnsFailure failure = TmdbSecureDnsFailure.NoPublicAddress) => new((_, _) =>
            ValueTask.FromException<TmdbDnsResolution>(new TmdbSecureDnsException(failure, "resolver failure")));
        public ValueTask<TmdbDnsResolution> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            LastHost = host;
            cancellationToken.ThrowIfCancellationRequested();
            return _handler(host, cancellationToken);
        }
    }

    private static HttpResponseMessage Ok(string body = "ok", string mediaType = "application/json")
        => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType) };

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private sealed class Pipeline : IDisposable
    {
        public required HttpClient Client { get; init; }
        public required StubHandler Inner { get; init; }
        public required FakeResolver Resolver { get; init; }
        public required DelegatingHandler Handler { get; init; }
        public void Dispose() => Client.Dispose();
    }

    private sealed class PinnedAwareHandler : HttpMessageHandler
    {
        public List<IReadOnlyList<IPAddress>> Addresses { get; } = new();
        public List<HttpRequestMessage> Requests { get; } = new();
        public int Calls;
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public PinnedAwareHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Requests.Add(request);
            return _handler(request, cancellationToken);
        }
        public IReadOnlyList<IPAddress> LastAddresses { get; set; } = Array.Empty<IPAddress>();
    }

    private static (Pipeline Pipeline, PinnedAwareHandler Pinned, StubHandler Inner, FakeResolver Resolver) BuildPipeline(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> normal,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> pinned,
        FakeResolver? resolver = null,
        long maxResponseBytes = TmdbSecureDnsPolicy.MaxResponseBytes)
    {
        var inner = new StubHandler(normal);
        var pinnedHandler = new PinnedAwareHandler(pinned);
        var fakeResolver = resolver ?? FakeResolver.Success("18.164.52.39");
        var handler = new TmdbSecureDnsHttpHandler(
            fakeResolver,
            addresses =>
            {
                pinnedHandler.Addresses.Add(addresses);
                return pinnedHandler;
            },
            maxResponseBytes)
        {
            InnerHandler = inner,
        };
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        return (new Pipeline { Client = client, Inner = inner, Resolver = fakeResolver, Handler = handler }, pinnedHandler, inner, fakeResolver);
    }

    private static HttpRequestMessage Get(string url) => new(HttpMethod.Get, new Uri(url));

    [Theory]
    [InlineData("http://api.themoviedb.org/3/search/movie", "GET")]
    [InlineData("https://api.themoviedb.org:8443/3/search/movie", "GET")]
    [InlineData("https://www.omdbapi.com/?i=tt0133093", "GET")]
    [InlineData("https://kinopoiskapiunofficial.tech/api/v2.2/films/1", "GET")]
    [InlineData("https://graphql.anilist.co", "GET")]
    [InlineData("https://api.themoviedb.org.evil.test/3/search/movie", "GET")]
    [InlineData("https://sub.api.themoviedb.org/3/search/movie", "GET")]
    [InlineData("https://user:pass@api.themoviedb.org/3/search/movie", "GET")]
    [InlineData("https://api.themoviedb.org/3/search/movie", "POST")]
    [InlineData("https://image.tmdb.org/t/p/w500/a.jpg", "POST")]
    public async Task IneligibleRequests_PassThroughWithoutResolverOrFallback(string url, string method)
    {
        var (pipeline, pinned, inner, resolver) = BuildPipeline(
            (_, _) => Task.FromResult(Ok("normal")),
            (_, _) => Task.FromResult(Ok("pinned")));
        using var _ = pipeline;
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(url));

        using var response = await pipeline.Client.SendAsync(request);

        Assert.Equal("normal", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, inner.Requests);
        Assert.Equal(0, pinned.Calls);
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task EligibleRequests_NormalSuccess_NeverCallResolver()
    {
        foreach (var url in new[]
                 {
                     "https://api.themoviedb.org/3/search/movie?api_key=secret",
                     "https://api.themoviedb.org:443/3/movie/1",
                     "https://image.tmdb.org/t/p/w500/poster.jpg",
                 })
        {
            var (pipeline, pinned, inner, resolver) = BuildPipeline(
                (_, _) => Task.FromResult(Ok("normal")),
                (_, _) => Task.FromResult(Ok("pinned")));
            using var _ = pipeline;
            using var response = await pipeline.Client.SendAsync(Get(url));
            Assert.Equal("normal", await response.Content.ReadAsStringAsync());
            Assert.Equal(1, inner.Requests);
            Assert.Equal(0, pinned.Calls);
            Assert.Equal(0, resolver.Calls);
        }
    }

    [Fact]
    public async Task DnsFailure_ResolvesViaDoHAndRetriesOnceOnPinnedConnection()
    {
        var original = new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound));
        var (pipeline, pinned, inner, resolver) = BuildPipeline(
            (_, _) => Task.FromException<HttpResponseMessage>(original),
            (request, _) =>
            {
                Assert.Equal("api.themoviedb.org", request.RequestUri!.Host);
                Assert.Equal("application/json", request.Headers.Accept.ToString());
                return Task.FromResult(Ok("fallback"));
            },
            FakeResolver.Success("18.164.52.39", "18.164.52.40"));
        using var _ = pipeline;
        using var request = Get("https://api.themoviedb.org/3/search/movie?api_key=secret");
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await pipeline.Client.SendAsync(request);

        Assert.Equal("fallback", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, inner.Requests);
        Assert.Equal(1, pinned.Calls);
        Assert.Equal(1, resolver.Calls);
        Assert.Equal("api.themoviedb.org", resolver.LastHost);
        Assert.Equal(new[] { IPAddress.Parse("18.164.52.39"), IPAddress.Parse("18.164.52.40") }, pinned.Addresses[0].ToArray());
        Assert.Contains("api_key=secret", pinned.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task ImageHostFallback_ResolvesImageTmdbOrgAndReturnsPayload()
    {
        var (pipeline, pinned, inner, resolver) = BuildPipeline(
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound))),
            (_, _) => Task.FromResult(Ok("poster-bytes", "image/jpeg")),
            FakeResolver.Success("18.164.52.42"));
        using var _ = pipeline;

        using var response = await pipeline.Client.SendAsync(Get("https://image.tmdb.org/t/p/w500/poster.jpg"));

        Assert.Equal("poster-bytes", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, inner.Requests);
        Assert.Equal(1, pinned.Calls);
        Assert.Equal(1, resolver.Calls);
        Assert.Equal("image.tmdb.org", resolver.LastHost);
    }

    [Fact]
    public async Task Fallback_TriggersForConnectionTimeoutAndConnectionLostClasses()
    {
        var cases = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[]
        {
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.NameResolutionError, "dns")),
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.ConnectionError, "connect")),
            (_, _) => Task.FromException<HttpResponseMessage>(new IOException("connection reset")),
            (_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("connect timeout")),
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("socket", new SocketException((int)SocketError.TimedOut))),
        };
        foreach (var normal in cases)
        {
            var (pipeline, pinned, inner, resolver) = BuildPipeline(normal, (_, _) => Task.FromResult(Ok("recovered")));
            using var _ = pipeline;
            using var response = await pipeline.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1"));
            Assert.Equal("recovered", await response.Content.ReadAsStringAsync());
            Assert.Equal(1, inner.Requests);
            Assert.Equal(1, pinned.Calls);
            Assert.Equal(1, resolver.Calls);
        }
    }

    [Fact]
    public async Task TlsProtocolAndNonTransportFailures_DoNotActivateFallback()
    {
        var errors = new Exception[]
        {
            new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"),
            new HttpRequestException(HttpRequestError.HttpProtocolError, "protocol"),
            new HttpRequestException(HttpRequestError.ProxyTunnelError, "proxy"),
            new AuthenticationException("bad certificate"),
            new InvalidOperationException("unexpected"),
        };
        foreach (var original in errors)
        {
            var (pipeline, pinned, inner, resolver) = BuildPipeline(
                (_, _) => Task.FromException<HttpResponseMessage>(original),
                (_, _) => Task.FromResult(Ok("pinned")));
            using var _ = pipeline;

            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1")));

            Assert.Same(original, thrown);
            Assert.Equal(0, resolver.Calls);
            Assert.Equal(0, pinned.Calls);
        }
    }

    [Fact]
    public async Task CancelledRequest_DoesNotFallbackOrSwallowCancellation()
    {
        using var cts = new CancellationTokenSource();
        var (pipeline, pinned, inner, resolver) = BuildPipeline(
            (_, ct) =>
            {
                cts.Cancel();
                return Task.FromException<HttpResponseMessage>(new OperationCanceledException(ct));
            },
            (_, _) => Task.FromResult(Ok("pinned")));
        using var _ = pipeline;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipeline.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1"), cts.Token));
        Assert.Equal(0, resolver.Calls);
        Assert.Equal(0, pinned.Calls);
    }

    [Fact]
    public async Task ResolverOrPinnedFailure_ReturnsOriginalErrorWithoutExtraRetries()
    {
        var original = new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound));
        var (resolverFail, pinned1, inner1, resolver1) = BuildPipeline(
            (_, _) => Task.FromException<HttpResponseMessage>(original),
            (_, _) => Task.FromResult(Ok("pinned")),
            FakeResolver.Fail(TmdbSecureDnsFailure.NxDomain));
        using var scopeResolverFail = resolverFail;
        var thrown1 = await Assert.ThrowsAsync<HttpRequestException>(() =>
            resolverFail.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1")));
        Assert.Same(original, thrown1);
        Assert.Equal(1, inner1.Requests);
        Assert.Equal(1, resolver1.Calls);
        Assert.Equal(0, pinned1.Calls);

        var (pinnedFail, pinned2, inner2, resolver2) = BuildPipeline(
            (_, _) => Task.FromException<HttpResponseMessage>(original),
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("connect refused")));
        using var scopePinnedFail = pinnedFail;
        var thrown2 = await Assert.ThrowsAsync<HttpRequestException>(() =>
            pinnedFail.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1")));
        Assert.Same(original, thrown2);
        Assert.Equal(1, inner2.Requests);
        Assert.Equal(1, resolver2.Calls);
        Assert.Equal(1, pinned2.Calls);
    }

    [Fact]
    public async Task CrossHostRedirects_AreRejectedOnNormalAndPinnedPaths()
    {
        var (normalRedirect, pinned1, inner1, resolver1) = BuildPipeline(
            (_, _) => Task.FromResult(Redirect("https://evil.example/steal")),
            (_, _) => Task.FromResult(Ok("pinned")));
        using var scopeNormalRedirect = normalRedirect;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            normalRedirect.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1")));
        Assert.Contains("cross-host redirect", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, inner1.Requests);
        Assert.Equal(0, resolver1.Calls);
        Assert.Equal(0, pinned1.Calls);

        var (pinnedRedirect, pinned2, inner2, resolver2) = BuildPipeline(
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound))),
            (_, _) => Task.FromResult(Redirect("https://evil.example/steal")));
        using var scopePinnedRedirect = pinnedRedirect;
        var ex2 = await Assert.ThrowsAsync<HttpRequestException>(() =>
            pinnedRedirect.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1")));
        Assert.Contains("cross-host redirect", ex2.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, inner2.Requests);
        Assert.Equal(1, resolver2.Calls);
        Assert.Equal(1, pinned2.Calls);
    }

    [Fact]
    public async Task SameHostRedirect_IsNotFollowedAndReturnedToCaller()
    {
        var (pipeline, pinned, inner, resolver) = BuildPipeline(
            (_, _) => Task.FromResult(Redirect("/3/movie/2")),
            (_, _) => Task.FromResult(Ok("pinned")));
        using var _ = pipeline;

        using var response = await pipeline.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1"));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(1, inner.Requests);
        Assert.Equal(0, resolver.Calls);
        Assert.Equal(0, pinned.Calls);
    }

    [Fact]
    public async Task ResponseSizeCap_RejectsDeclaredAndStreamedOversizeResponses()
    {
        Assert.Equal(8 * 1024 * 1024, TmdbSecureDnsPolicy.MaxResponseBytes);

        var declared = new ByteArrayContent(new byte[17]);
        declared.Headers.ContentLength = 17;
        var (pipeline, _, _, _) = BuildPipeline(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = declared }),
            (_, _) => Task.FromResult(Ok("pinned")),
            maxResponseBytes: 16);
        using var _ = pipeline;
        var declaredError = await Record.ExceptionAsync(async () =>
        {
            using var response = await pipeline.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1"));
            await response.Content.ReadAsByteArrayAsync();
        });
        Assert.NotNull(declaredError);
        Assert.Contains("exceeded", AllMessages(declaredError), StringComparison.OrdinalIgnoreCase);

        var streamed = new ByteArrayContent(new byte[17]);
        streamed.Headers.ContentLength = null;
        var (pipeline2, _, _, _) = BuildPipeline(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = streamed }),
            (_, _) => Task.FromResult(Ok("pinned")),
            maxResponseBytes: 16);
        using var _2 = pipeline2;
        var streamedError = await Record.ExceptionAsync(async () =>
        {
            using var response = await pipeline2.Client.SendAsync(
                Get("https://api.themoviedb.org/3/movie/1"), HttpCompletionOption.ResponseHeadersRead);
            await response.Content.ReadAsByteArrayAsync();
        });
        Assert.NotNull(streamedError);
        Assert.Contains("exceeded", AllMessages(streamedError), StringComparison.OrdinalIgnoreCase);

        var exact = new ByteArrayContent(new byte[16]);
        var (pipeline3, _, _, _) = BuildPipeline(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = exact }),
            (_, _) => Task.FromResult(Ok("pinned")),
            maxResponseBytes: 16);
        using var _3 = pipeline3;
        using var okResponse = await pipeline3.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1"));
        Assert.Equal(16, (await okResponse.Content.ReadAsByteArrayAsync()).Length);
    }

    private static string AllMessages(Exception? exception)
    {
        var builder = new System.Text.StringBuilder();
        for (var current = exception; current is not null; current = current.InnerException)
            builder.Append(current.Message).Append(' ');
        return builder.ToString();
    }

    [Fact]
    public async Task IneligibleResponses_AreNotCappedOrRedirectChecked()
    {
        var (pipeline, pinned, inner, resolver) = BuildPipeline(
            (_, _) => Task.FromResult(Redirect("https://evil.example/x")),
            (_, _) => Task.FromResult(Ok("pinned")));
        using var _ = pipeline;
        using var response = await pipeline.Client.SendAsync(Get("https://www.omdbapi.com/?i=tt0133093"));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(1, inner.Requests);
        Assert.Equal(0, resolver.Calls);
        Assert.Equal(0, pinned.Calls);
    }

    [Fact]
    public async Task CancellationDuringResolver_PropagatesOperationCanceled()
    {
        var resolver = new FakeResolver(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var (pipeline, pinned, inner, _) = BuildPipeline(
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound))),
            (_, _) => Task.FromResult(Ok("pinned")),
            resolver);
        using var _ = pipeline;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pipeline.Client.SendAsync(Get("https://api.themoviedb.org/3/movie/1"), cts.Token));
        Assert.Equal(1, inner.Requests);
        Assert.Equal(0, pinned.Calls);
    }

    [Fact]
    public async Task PinnedHandler_ConnectsToResolvedIpWithTlsSniAndValidatesCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=api.themoviedb.org", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var serverCert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var sni = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var server = Task.Run(async () =>
        {
            try
            {
                using var tcp = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (_, hostName) =>
                        {
                            sni.TrySetResult(hostName);
                            return serverCert;
                        },
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    });
                }
                catch (Exception)
                {
                    // The client is expected to reject this untrusted certificate.
                }
            }
            catch (Exception ex)
            {
                sni.TrySetException(ex);
            }
        });

        using var handler = TmdbSecureDnsTransport.CreatePinnedHandler(new[] { IPAddress.Loopback });
        Assert.True(handler.UseProxy);
        Assert.NotNull(handler.Proxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        handler.Proxy = null;
        handler.UseProxy = false;
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync($"https://api.themoviedb.org:{port}/test"));

        Assert.Equal("api.themoviedb.org", await sni.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(ex.InnerException);
        listener.Stop();
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void DohTransport_UsesPinnedDnsGoogleDefaultsAndCertificateValidationDefaults()
    {
        using var handler = TmdbSecureDnsTransport.CreateDohHandler();
        Assert.True(handler.UseProxy);
        Assert.NotNull(handler.Proxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        using var client = TmdbSecureDnsTransport.CreateDohClient();
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Equal(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4") }, TmdbSecureDnsPolicy.DohPinnedAddresses.ToArray());
        Assert.Equal("https://dns.google/resolve", TmdbSecureDnsPolicy.DohEndpoint.ToString());
    }

    private sealed class FakeConfigurationProvider : IMetadataConfigurationProvider
    {
        public ValueTask<MetadataProviderConfiguration?> GetConfigurationAsync(MetadataProvider provider, CancellationToken cancellationToken = default)
            => new(provider == MetadataProvider.Tmdb
                ? new MetadataProviderConfiguration(new Uri("https://api.themoviedb.org/3/"), "test-api-key")
                : null);
    }

    [Fact]
    public async Task TmdbClient_SearchAndPosterUrl_WorkThroughFallbackPipeline()
    {
        var original = new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound));
        var (pipeline, pinned, inner, resolver) = BuildPipeline(
            (_, _) => Task.FromException<HttpResponseMessage>(original),
            (request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("search/movie", StringComparison.Ordinal))
                {
                    const string json = "{\"results\":[{\"id\":550,\"title\":\"Fight Club\",\"release_date\":\"1999-10-15\",\"poster_path\":\"/poster.jpg\",\"overview\":\"desc\",\"vote_average\":8.4}]}";
                    return Task.FromResult(Ok(json));
                }
                return Task.FromResult(Ok("{\"id\":550,\"title\":\"Fight Club\",\"genres\":[],\"overview\":\"desc\",\"release_date\":\"1999-10-15\"}"));
            },
            FakeResolver.Success("18.164.52.39"));
        using var _ = pipeline;
        var tmdb = new TmdbClient(pipeline.Client, new FakeConfigurationProvider());

        var results = await tmdb.SearchAsync(new ParsedMediaName("Fight Club", 1999, MediaKind.Movie, null, null), "en-US");

        var result = Assert.Single(results);
        Assert.Equal("550", result.Id);
        Assert.Equal("Fight Club", result.LocalizedTitle);
        Assert.Equal("https://image.tmdb.org/t/p/w500/poster.jpg", result.PosterUrl?.ToString());
        Assert.Equal(1, inner.Requests);
        Assert.Equal(1, pinned.Calls);
        Assert.Equal(1, resolver.Calls);
        Assert.Contains("api_key=test-api-key", pinned.Requests[0].RequestUri!.Query);
        Assert.True(TmdbSecureDnsPolicy.IsEligibleHost(result.PosterUrl!.Host));
    }
}