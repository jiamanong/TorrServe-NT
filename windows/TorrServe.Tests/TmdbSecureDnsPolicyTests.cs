using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.DependencyInjection;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Services;
using TorrServe.Windows.Composition;
using Xunit;

namespace TorrServe.Tests;

public sealed class TmdbSecureDnsPolicyTests
{
    [Theory]
    [InlineData("https://api.themoviedb.org/3/search/movie", "GET", true)]
    [InlineData("https://api.themoviedb.org:443/3/search/movie", "GET", true)]
    [InlineData("https://image.tmdb.org/t/p/w500/poster.jpg", "GET", true)]
    [InlineData("http://api.themoviedb.org/3/search/movie", "GET", false)]
    [InlineData("https://api.themoviedb.org:8443/3/search/movie", "GET", false)]
    [InlineData("https://api.themoviedb.org/3/search/movie", "POST", false)]
    [InlineData("https://api.themoviedb.org/3/search/movie", "HEAD", false)]
    [InlineData("https://user:pass@api.themoviedb.org/3/search/movie", "GET", false)]
    [InlineData("https://user@api.themoviedb.org/3/search/movie", "GET", false)]
    [InlineData("https://www.omdbapi.com/?i=tt0133093", "GET", false)]
    [InlineData("https://kinopoiskapiunofficial.tech/api/v2.2/films/1", "GET", false)]
    [InlineData("https://graphql.anilist.co", "GET", false)]
    [InlineData("https://api.github.com/repos/jiamanong/TorrServe-NT/releases", "GET", false)]
    [InlineData("https://api.themoviedb.org.evil.test/3/search/movie", "GET", false)]
    [InlineData("https://sub.api.themoviedb.org/3/search/movie", "GET", false)]
    [InlineData("https://api.themoviedb.org./3/search/movie", "GET", false)]
    public void EligibilityMatrix_OnlyFixedTmdbHostsHttpsGet443WithoutUserInfo(string url, string method, bool expected)
    {
        var result = TmdbSecureDnsPolicy.TryGetEligibleHost(new Uri(url), new HttpMethod(method), out var host);
        Assert.Equal(expected, result);
        if (expected) Assert.Contains(host, new[] { "api.themoviedb.org", "image.tmdb.org" });
        else Assert.Equal(string.Empty, host);
        Assert.Equal(expected, TmdbSecureDnsPolicy.TryGetEligibleHost(new Uri(url), new HttpMethod(method), out _));
    }

    [Theory]
    [InlineData("18.164.52.39", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.10.10", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.0.0.1", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("192.88.99.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.19.255.255", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("240.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    public void PublicIPv4Matrix_OnlyGloballyRoutableAddressesAreAccepted(string text, bool expected)
    {
        Assert.True(IPAddress.TryParse(text, out var address));
        Assert.Equal(expected, TmdbSecureDnsPolicy.IsPublicIPv4Address(address));
        Assert.False(TmdbSecureDnsPolicy.IsPublicIPv4Address(IPAddress.IPv6Loopback));
        Assert.False(TmdbSecureDnsPolicy.IsPublicIPv4Address(IPAddress.Parse("2606:4700:4700::1111")));
    }

    [Theory]
    [InlineData("18.164.52.39", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.2.3", false)]
    [InlineData("01.2.3.4", false)]
    [InlineData("1.2.3.256", false)]
    [InlineData("1.2.3.4 ", false)]
    [InlineData(" 1.2.3.4", false)]
    [InlineData("::1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void CanonicalIPv4_ParsesOnlyStrictDottedQuad(string? text, bool expected)
    {
        Assert.Equal(expected, TmdbSecureDnsPolicy.TryParseCanonicalIPv4(text, out var address));
        if (expected) Assert.Equal(IPAddress.Parse(text!), address);
    }

    [Fact]
    public void FallbackEligibleExceptions_IncludeOnlyDnsConnectTimeoutAndConnectionLost()
    {
        using var live = new CancellationTokenSource();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.True(TmdbSecureDnsPolicy.IsFallbackEligibleException(new HttpRequestException(HttpRequestError.NameResolutionError, "dns"), live.Token));
        Assert.True(TmdbSecureDnsPolicy.IsFallbackEligibleException(new HttpRequestException(HttpRequestError.ConnectionError, "connect"), live.Token));
        Assert.True(TmdbSecureDnsPolicy.IsFallbackEligibleException(new SocketException((int)SocketError.HostNotFound), live.Token));
        Assert.True(TmdbSecureDnsPolicy.IsFallbackEligibleException(new SocketException((int)SocketError.TimedOut), live.Token));
        Assert.True(TmdbSecureDnsPolicy.IsFallbackEligibleException(new IOException("connection reset"), live.Token));
        Assert.True(TmdbSecureDnsPolicy.IsFallbackEligibleException(new TaskCanceledException("internal connect timeout"), live.Token));

        Assert.False(TmdbSecureDnsPolicy.IsFallbackEligibleException(new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"), live.Token));
        Assert.False(TmdbSecureDnsPolicy.IsFallbackEligibleException(new HttpRequestException(HttpRequestError.ProxyTunnelError, "proxy"), live.Token));
        Assert.False(TmdbSecureDnsPolicy.IsFallbackEligibleException(new HttpRequestException(HttpRequestError.HttpProtocolError, "protocol"), live.Token));
        Assert.False(TmdbSecureDnsPolicy.IsFallbackEligibleException(new AuthenticationException("cert"), live.Token));
        Assert.False(TmdbSecureDnsPolicy.IsFallbackEligibleException(new InvalidOperationException("other"), live.Token));
        Assert.False(TmdbSecureDnsPolicy.IsFallbackEligibleException(new HttpRequestException(HttpRequestError.NameResolutionError, "dns"), cancelled.Token));
        Assert.False(TmdbSecureDnsPolicy.IsFallbackEligibleException(new OperationCanceledException(cancelled.Token), cancelled.Token));
    }

    [Theory]
    [InlineData("api.themoviedb.org.", "api.themoviedb.org")]
    [InlineData("API.TheMovieDB.org", "api.themoviedb.org")]
    [InlineData("edge1.themoviedb.org", "edge1.themoviedb.org")]
    public void NormalizeDnsName_AcceptsHostnames(string input, string expected)
        => Assert.Equal(expected, TmdbSecureDnsPolicy.NormalizeDnsName(input));

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("a..b")]
    [InlineData("-bad.example.com")]
    [InlineData("bad-.example.com")]
    [InlineData("bad_host.example.com")]
    [InlineData("bad host.example.com")]
    public void NormalizeDnsName_RejectsMalformedNames(string input)
        => Assert.Null(TmdbSecureDnsPolicy.NormalizeDnsName(input));

    [Fact]
    public void PolicyConstants_MatchPhase2Contract()
    {
        Assert.Equal(new Uri("https://dns.google/resolve"), TmdbSecureDnsPolicy.DohEndpoint);
        Assert.Equal("https://dns.google/resolve", TmdbSecureDnsPolicy.DohEndpoint.ToString());
        Assert.Equal(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4") }, TmdbSecureDnsPolicy.DohPinnedAddresses.ToArray());
        Assert.Equal(16 * 1024, TmdbSecureDnsPolicy.MaxDohResponseBytes);
        Assert.Equal(8 * 1024 * 1024, TmdbSecureDnsPolicy.MaxResponseBytes);
        Assert.Equal(300, TmdbSecureDnsPolicy.MaxTtlSeconds);
        Assert.Equal(TimeSpan.FromSeconds(4), TmdbSecureDnsPolicy.DohTimeout);
        Assert.True(TmdbSecureDnsPolicy.IsEligibleHost("api.themoviedb.org"));
        Assert.True(TmdbSecureDnsPolicy.IsEligibleHost("IMAGE.TMDB.ORG"));
        Assert.False(TmdbSecureDnsPolicy.IsEligibleHost("dns.google"));
        Assert.False(TmdbSecureDnsPolicy.IsEligibleHost("github.com"));
        Assert.Equal(300, TmdbSecureDnsPolicy.ClampTtl(999));
        Assert.Equal(60, TmdbSecureDnsPolicy.ClampTtl(60));
        Assert.Equal(0, TmdbSecureDnsPolicy.ClampTtl(-5));
    }

    [Fact]
    public void DiRegistration_WiresSecureDnsOnlyIntoTheTmdbMetadataClient()
    {
        var services = new ServiceCollection();
        AppServices.Register(services);

        var resolverDescriptor = Assert.Single(services, d => d.ServiceType == typeof(TmdbSecureDnsResolver));
        Assert.Equal(ServiceLifetime.Singleton, resolverDescriptor.Lifetime);
        Assert.NotNull(resolverDescriptor.ImplementationFactory);

        var metadataClients = services.Where(d => d.ServiceType == typeof(IMetadataProviderClient)).ToList();
        Assert.Equal(4, metadataClients.Count);
        Assert.All(metadataClients, d => Assert.NotNull(d.ImplementationFactory));
        // Exactly one provider (TMDB) is wired through the explicit AppServices
        // factory; the other three keep the stock typed-client registration.
        Assert.Single(metadataClients, d =>
            d.ImplementationFactory?.Method.DeclaringType?.FullName?.Contains("AppServices", StringComparison.Ordinal) == true);
        var nonTmdbFactories = metadataClients.Count(d =>
            d.ImplementationFactory?.Method.DeclaringType?.FullName?.Contains("HttpClientBuilderExtensions", StringComparison.Ordinal) == true);
        Assert.Equal(3, nonTmdbFactories);

        var tmdbDescriptor = Assert.Single(services, d => d.ServiceType == typeof(TmdbClient));
        Assert.NotNull(tmdbDescriptor.ImplementationFactory);
        Assert.Contains(services, d => d.ServiceType == typeof(IMetadataApiKeyValidator));
        // The handler is attached to the TmdbClient named pipeline, not
        // registered as a global handler or as a primary handler replacement.
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(TmdbSecureDnsHttpHandler));
    }
}
