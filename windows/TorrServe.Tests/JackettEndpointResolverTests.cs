using System;
using System.Linq;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class JackettEndpointResolverTests
{
    [Theory]
    [InlineData("https://example.test", "https://example.test/api/v2.0/indexers/all/results/torznab/api", "https://example.test/api/v2.0/indexers/all/results")]
    [InlineData("https://example.test/", "https://example.test/api/v2.0/indexers/all/results/torznab/api", "https://example.test/api/v2.0/indexers/all/results")]
    [InlineData("https://example.test/jackett", "https://example.test/jackett/api/v2.0/indexers/all/results/torznab/api", "https://example.test/jackett/api/v2.0/indexers/all/results")]
    [InlineData("https://example.test/jackett/", "https://example.test/jackett/api/v2.0/indexers/all/results/torznab/api", "https://example.test/jackett/api/v2.0/indexers/all/results")]
    [InlineData("https://example.test/api/v2.0/indexers/all/results/torznab/api", "https://example.test/api/v2.0/indexers/all/results/torznab/api", "https://example.test/api/v2.0/indexers/all/results")]
    [InlineData("https://example.test/api/v2.0/indexers/all/results/torznab/api/", "https://example.test/api/v2.0/indexers/all/results/torznab/api", "https://example.test/api/v2.0/indexers/all/results")]
    [InlineData("https://example.test/api/v2.0/indexers/rutracker/results", "https://example.test/api/v2.0/indexers/rutracker/results/torznab/api", "https://example.test/api/v2.0/indexers/rutracker/results")]
    [InlineData("https://example.test/torznab/api", "https://example.test/torznab/api", "https://example.test/api/v2.0/indexers/all/results")]
    [InlineData("https://example.test/sub/torznab/api", "https://example.test/sub/torznab/api", "https://example.test/sub/api/v2.0/indexers/all/results")]
    public void Resolve_HandlesBaseAndFullEndpointUrls(string input, string expectedTorznab, string expectedJson)
    {
        var endpoints = JackettEndpointResolver.Resolve(
            new JackettConfiguration(input, string.Empty, AllowUnauthenticated: true, AllowHttp: false));

        Assert.Equal(expectedTorznab, endpoints.Torznab.AbsoluteUri);
        Assert.Equal(expectedJson, endpoints.Json.AbsoluteUri);
        Assert.DoesNotContain("//api", endpoints.Torznab.AbsoluteUri, StringComparison.Ordinal);
        Assert.DoesNotContain("//api", endpoints.Json.AbsoluteUri, StringComparison.Ordinal);
        Assert.DoesNotContain("/torznab/api/torznab/api", endpoints.Torznab.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_WithHttpUrl_WhenHttpEnabled_ResolvesEndpoints()
    {
        var endpoints = JackettEndpointResolver.Resolve(
            new JackettConfiguration("http://127.0.0.1:9117/", "key", AllowUnauthenticated: false, AllowHttp: true));

        Assert.Equal("http://127.0.0.1:9117/api/v2.0/indexers/all/results/torznab/api", endpoints.Torznab.AbsoluteUri);
        Assert.Equal("http://127.0.0.1:9117/api/v2.0/indexers/all/results", endpoints.Json.AbsoluteUri);
    }

    [Fact]
    public void Resolve_WithHttpUrl_WhenHttpDisabled_Throws()
    {
        var error = Assert.Throws<ArgumentException>(() => JackettEndpointResolver.Resolve(
            new JackettConfiguration("http://example.test", string.Empty, AllowUnauthenticated: true, AllowHttp: false)));

        Assert.Contains("HTTPS", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_WhenAnonymousDisabledAndKeyMissing_Throws()
    {
        var error = Assert.Throws<ArgumentException>(() => JackettEndpointResolver.Resolve(
            new JackettConfiguration("https://example.test", "   ", AllowUnauthenticated: false, AllowHttp: false)));

        Assert.Contains("API key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildUris_PreserveNonApiQueryParameters_AndDoNotDuplicateSlashOrApiPath()
    {
        var endpoints = JackettEndpointResolver.Resolve(new JackettConfiguration(
            "https://example.test/jackett/?year=2024&indexer=foo", "secret-key", AllowUnauthenticated: true, AllowHttp: false));

        var uri = endpoints.BuildJsonUri(("query", "Matrix 1999"));

        Assert.Equal("https://example.test/jackett/api/v2.0/indexers/all/results", uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("2024", QueryValue(uri, "year"));
        Assert.Equal("foo", QueryValue(uri, "indexer"));
        Assert.Equal("Matrix 1999", QueryValue(uri, "query"));
        Assert.Equal("secret-key", QueryValue(uri, "apikey"));
        Assert.Equal(1, uri.Query.TrimStart('?').Split('&').Count(part => part.StartsWith("apikey=", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain("//api", uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/v2.0/indexers/all/results/api/v2.0", uri.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildTorznabUri_FromFullEndpointWithQuery_ReplacesManagedParametersAndDropsUrlApiKey()
    {
        var endpoints = JackettEndpointResolver.Resolve(new JackettConfiguration(
            "https://example.test/api/v2.0/indexers/all/results/torznab/api?t=search&q=old&apikey=URLSECRET&year=2024",
            string.Empty, AllowUnauthenticated: true, AllowHttp: false));

        var uri = endpoints.BuildTorznabUri(("t", "caps"));

        Assert.Equal("https://example.test/api/v2.0/indexers/all/results/torznab/api", uri.GetLeftPart(UriPartial.Path));
        Assert.Equal("caps", QueryValue(uri, "t"));
        Assert.Equal("2024", QueryValue(uri, "year"));
        Assert.Equal(string.Empty, QueryValue(uri, "q"));
        Assert.Equal(string.Empty, QueryValue(uri, "apikey"));
        Assert.DoesNotContain("URLSECRET", uri.Query, StringComparison.Ordinal);
        Assert.Equal(1, uri.Query.TrimStart('?').Split('&').Count(part => part.StartsWith("t=", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void BuildUris_WhenAnonymousEnabledWithoutKey_DoNotSendApiKey()
    {
        var endpoints = JackettEndpointResolver.Resolve(
            new JackettConfiguration("https://example.test", string.Empty, AllowUnauthenticated: true, AllowHttp: false));

        Assert.DoesNotContain("apikey", endpoints.BuildTorznabUri(("t", "caps")).Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apikey", endpoints.BuildJsonUri(("query", "matrix")).Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildUris_WhenAnonymousEnabledWithKey_StillSendApiKey()
    {
        var endpoints = JackettEndpointResolver.Resolve(
            new JackettConfiguration("https://example.test", "secret-key", AllowUnauthenticated: true, AllowHttp: false));

        var uri = endpoints.BuildTorznabUri(("t", "caps"));

        Assert.Equal("secret-key", QueryValue(uri, "apikey"));
    }

    [Fact]
    public void BuildUris_EscapeSpecialCharactersInApiKey()
    {
        var endpoints = JackettEndpointResolver.Resolve(
            new JackettConfiguration("https://example.test", "a b&c", AllowUnauthenticated: false, AllowHttp: false));

        var uri = endpoints.BuildJsonUri(("query", "matrix"));

        Assert.Contains("apikey=a%20b%26c", uri.Query, StringComparison.Ordinal);
        Assert.Equal("a b&c", QueryValue(uri, "apikey"));
        Assert.Equal("matrix", QueryValue(uri, "query"));
    }

    [Fact]
    public void BuildTorznabUri_KeepsLegacySavedConfigurationRequestShape()
    {
        var endpoints = JackettEndpointResolver.Resolve(
            new JackettConfiguration("http://127.0.0.1:9117/", "key", AllowUnauthenticated: false, AllowHttp: true));

        var uri = endpoints.BuildTorznabUri(("t", "caps"));

        Assert.Equal("http://127.0.0.1:9117/api/v2.0/indexers/all/results/torznab/api?apikey=key&t=caps", uri.AbsoluteUri);
    }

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
}
