using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class TmdbSecureDnsResolverTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public int Requests;
        public HttpRequestMessage? LastRequest;
        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            LastRequest = request;
            return _handler(request, cancellationToken);
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan delta) => Now += delta;
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body) };

    private static string AResponse(string host, params (string Ip, int Ttl)[] records)
    {
        var answer = string.Join(",", records.Select(record =>
            $"{{\"name\":\"{host}.\",\"type\":1,\"TTL\":{record.Ttl},\"data\":\"{record.Ip}\"}}"));
        return $"{{\"Status\":0,\"TC\":false,\"Answer\":[{answer}]}}";
    }

    private static TmdbSecureDnsResolver Resolver(StubHandler handler, FakeTimeProvider? clock = null, TimeSpan? timeout = null)
        => new(new HttpClient(handler), clock, timeout ?? TimeSpan.FromSeconds(4));

    [Fact]
    public async Task ResolveAsync_ValidResponse_UsesFixedDohRequestAndCachesWithinTtl()
    {
        var call = 0;
        var handler = new StubHandler((_, _) =>
        {
            call++;
            var ip = call == 1 ? "18.164.52.39" : "18.164.52.40";
            return Task.FromResult(Json(AResponse("api.themoviedb.org", (ip, 60))));
        });
        var clock = new FakeTimeProvider();
        var resolver = Resolver(handler, clock);

        var first = await resolver.ResolveAsync("api.themoviedb.org");

        Assert.Equal("api.themoviedb.org", first.Host);
        Assert.Equal(new[] { IPAddress.Parse("18.164.52.39") }, first.Addresses.ToArray());
        Assert.Equal(60, first.TtlSeconds);
        Assert.Equal(clock.Now.AddSeconds(60), first.ExpiresAtUtc);
        var request = handler.LastRequest!;
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://dns.google/resolve", request.RequestUri!.GetLeftPart(UriPartial.Path));
        Assert.Equal("dns.google", request.RequestUri.Host);
        Assert.Contains("application/dns-json", request.Headers.Accept.ToString());
        var query = Uri.UnescapeDataString(request.RequestUri.Query);
        Assert.Contains("name=api.themoviedb.org", query);
        Assert.Contains("type=A", query);
        Assert.Contains("edns_client_subnet=0.0.0.0/0", query);
        Assert.DoesNotContain("api_key", query, StringComparison.OrdinalIgnoreCase);

        clock.Advance(TimeSpan.FromSeconds(59));
        var cached = await resolver.ResolveAsync("api.themoviedb.org");
        Assert.Equal(first.Addresses, cached.Addresses);
        Assert.Equal(1, handler.Requests);

        clock.Advance(TimeSpan.FromSeconds(2));
        var second = await resolver.ResolveAsync("api.themoviedb.org");
        Assert.Equal(2, handler.Requests);
        Assert.Equal(IPAddress.Parse("18.164.52.40"), second.Addresses[0]);
        Assert.NotEqual(first.ExpiresAtUtc, second.ExpiresAtUtc);
    }

    [Fact]
    public async Task ResolveAsync_ExpiredEntry_RefetchesFromDoh()
    {
        var call = 0;
        var handler = new StubHandler((_, _) =>
        {
            call++;
            var ip = call == 1 ? "18.164.52.39" : "18.164.52.40";
            return Task.FromResult(Json(AResponse("api.themoviedb.org", (ip, 30))));
        });
        var clock = new FakeTimeProvider();
        var resolver = Resolver(handler, clock);

        var first = await resolver.ResolveAsync("api.themoviedb.org");
        clock.Advance(TimeSpan.FromSeconds(31));
        var second = await resolver.ResolveAsync("api.themoviedb.org");

        Assert.Equal(2, handler.Requests);
        Assert.Equal(IPAddress.Parse("18.164.52.39"), first.Addresses[0]);
        Assert.Equal(IPAddress.Parse("18.164.52.40"), second.Addresses[0]);
    }

    [Fact]
    public async Task ResolveAsync_CapsTtlAndDoesNotCacheZeroTtl()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(AResponse("api.themoviedb.org", ("18.164.52.39", 9999)))));
        var clock = new FakeTimeProvider();
        var resolver = Resolver(handler, clock);
        var capped = await resolver.ResolveAsync("api.themoviedb.org");
        Assert.Equal(TmdbSecureDnsPolicy.MaxTtlSeconds, capped.TtlSeconds);
        Assert.Equal(clock.Now.AddSeconds(300), capped.ExpiresAtUtc);

        var zeroHandler = new StubHandler((_, _) => Task.FromResult(Json(AResponse("image.tmdb.org", ("18.164.52.39", 0)))));
        var zeroResolver = Resolver(zeroHandler, clock);
        var first = await zeroResolver.ResolveAsync("image.tmdb.org");
        var second = await zeroResolver.ResolveAsync("image.tmdb.org");
        Assert.Equal(0, first.TtlSeconds);
        Assert.Equal(first.ExpiresAtUtc, clock.Now);
        Assert.Equal(2, zeroHandler.Requests);
        Assert.Equal(first.Addresses, second.Addresses);
    }

    [Fact]
    public async Task ResolveAsync_MixedTtls_UsesMinimumAndReturnsDistinctPublicAddresses()
    {
        var body = "{\"Status\":0,\"Answer\":[" +
            "{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":120,\"data\":\"18.164.52.39\"}," +
            "{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":45,\"data\":\"18.164.52.40\"}," +
            "{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":10,\"data\":\"18.164.52.39\"}," +
            "{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":10,\"data\":\"10.0.0.5\"}]}";
        var handler = new StubHandler((_, _) => Task.FromResult(Json(body)));
        var resolution = await Resolver(handler).ResolveAsync("api.themoviedb.org");

        Assert.Equal(45, resolution.TtlSeconds);
        Assert.Equal(new[] { IPAddress.Parse("18.164.52.39"), IPAddress.Parse("18.164.52.40") }, resolution.Addresses.ToArray());
    }

    [Fact]
    public async Task ResolveAsync_CnameChain_ResolvesFinalCanonicalAddress()
    {
        var body = "{\"Status\":0,\"Answer\":[" +
            "{\"name\":\"api.themoviedb.org.\",\"type\":5,\"TTL\":120,\"data\":\"edge1.themoviedb.org.\"}," +
            "{\"name\":\"edge1.themoviedb.org.\",\"type\":5,\"TTL\":60,\"data\":\"edge2.themoviedb.org.\"}," +
            "{\"name\":\"edge2.themoviedb.org.\",\"type\":1,\"TTL\":30,\"data\":\"18.164.52.39\"}," +
            "{\"name\":\"api.themoviedb.org.\",\"type\":28,\"TTL\":60,\"data\":\"2606:4700::1\"}]}";
        var handler = new StubHandler((_, _) => Task.FromResult(Json(body)));

        var resolution = await Resolver(handler).ResolveAsync("api.themoviedb.org");

        Assert.Equal(new[] { IPAddress.Parse("18.164.52.39") }, resolution.Addresses.ToArray());
        Assert.Equal(30, resolution.TtlSeconds);
    }

    [Fact]
    public async Task ResolveAsync_RejectsUnsafeOrMalformedAnswers()
    {
        using var cts = new CancellationTokenSource();
        var cases = new (string Name, string Body, TmdbSecureDnsFailure Failure)[]
        {
            ("cname-loop", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":5,\"TTL\":60,\"data\":\"a.example.com.\"},{\"name\":\"a.example.com.\",\"type\":5,\"TTL\":60,\"data\":\"api.themoviedb.org.\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("cname-deep", BuildDeepCnameBody(), TmdbSecureDnsFailure.MalformedResponse),
            ("cname-unrelated", "{\"Status\":0,\"Answer\":[{\"name\":\"other.example.com.\",\"type\":5,\"TTL\":60,\"data\":\"x.example.com.\"},{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":60,\"data\":\"18.164.52.39\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("a-unrelated", "{\"Status\":0,\"Answer\":[{\"name\":\"evil.example.com.\",\"type\":1,\"TTL\":60,\"data\":\"18.164.52.39\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("cname-duplicate", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":5,\"TTL\":60,\"data\":\"a.example.com.\"},{\"name\":\"api.themoviedb.org.\",\"type\":5,\"TTL\":60,\"data\":\"b.example.com.\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("a-bad-ip", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":60,\"data\":\"999.1.1.1\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("a-short-ip", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":60,\"data\":\"1.2.3\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("a-leading-zero", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":60,\"data\":\"01.2.3.4\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("a-negative-ttl", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":-1,\"data\":\"18.164.52.39\"}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("a-missing-data", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":60}]}", TmdbSecureDnsFailure.MalformedResponse),
            ("bad-json", "not json", TmdbSecureDnsFailure.MalformedResponse),
            ("empty-body", "", TmdbSecureDnsFailure.MalformedResponse),
            ("not-object", "[]", TmdbSecureDnsFailure.MalformedResponse),
            ("missing-status", "{\"Answer\":[]}", TmdbSecureDnsFailure.MalformedResponse),
            ("answer-not-array", "{\"Status\":0,\"Answer\":{}}", TmdbSecureDnsFailure.MalformedResponse),
            ("answer-entry-not-object", "{\"Status\":0,\"Answer\":[1]}", TmdbSecureDnsFailure.MalformedResponse),
            ("empty-answer", "{\"Status\":0,\"Answer\":[]}", TmdbSecureDnsFailure.NoPublicAddress),
            ("only-aaaa", "{\"Status\":0,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":28,\"TTL\":60,\"data\":\"2606:4700::1\"}]}", TmdbSecureDnsFailure.NoPublicAddress),
            ("status-nxdomain", "{\"Status\":3}", TmdbSecureDnsFailure.NxDomain),
            ("status-servfail", "{\"Status\":2}", TmdbSecureDnsFailure.ServerFailure),
            ("status-refused", "{\"Status\":5}", TmdbSecureDnsFailure.Refused),
            ("status-other", "{\"Status\":4}", TmdbSecureDnsFailure.ServerFailure),
            ("truncated", "{\"Status\":0,\"TC\":true,\"Answer\":[{\"name\":\"api.themoviedb.org.\",\"type\":1,\"TTL\":60,\"data\":\"18.164.52.39\"}]}", TmdbSecureDnsFailure.Truncated),
        };

        foreach (var (name, body, failure) in cases)
        {
            var handler = new StubHandler((_, _) => Task.FromResult(Json(body)));
            var resolver = Resolver(handler);
            var ex = await Assert.ThrowsAsync<TmdbSecureDnsException>(() => resolver.ResolveAsync("api.themoviedb.org").AsTask());
            Assert.True(failure == ex.Failure, $"{name}: expected {failure}, got {ex.Failure} ({ex.Message})");
        }
    }

    private static string BuildDeepCnameBody()
    {
        var parts = new List<string>
        {
            "{\"name\":\"api.themoviedb.org.\",\"type\":5,\"TTL\":60,\"data\":\"c0.example.com.\"}",
        };
        for (var i = 0; i < TmdbSecureDnsPolicy.MaxCnameDepth + 1; i++)
        {
            var next = i == TmdbSecureDnsPolicy.MaxCnameDepth ? "cend.example.com." : $"c{i + 1}.example.com.";
            parts.Add($"{{\"name\":\"c{i}.example.com.\",\"type\":5,\"TTL\":60,\"data\":\"{next}\"}}");
        }
        parts.Add("{\"name\":\"cend.example.com.\",\"type\":1,\"TTL\":60,\"data\":\"18.164.52.39\"}");
        return $"{{\"Status\":0,\"Answer\":[{string.Join(",", parts)}]}}";
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    public async Task ResolveAsync_NonPublicIpv4Only_IsRejected(string ip)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(AResponse("api.themoviedb.org", (ip, 60)))));
        var ex = await Assert.ThrowsAsync<TmdbSecureDnsException>(() => Resolver(handler).ResolveAsync("api.themoviedb.org").AsTask());
        Assert.Equal(TmdbSecureDnsFailure.NoPublicAddress, ex.Failure);
    }

    [Fact]
    public async Task ResolveAsync_IneligibleHosts_AreRejectedBeforeAnyHttp()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(AResponse("api.themoviedb.org", ("18.164.52.39", 60)))));
        var resolver = Resolver(handler);
        foreach (var host in new[] { "example.com", "www.omdbapi.com", "api.themoviedb.org.evil.test", "sub.api.themoviedb.org", "" })
        {
            var ex = await Assert.ThrowsAsync<TmdbSecureDnsException>(() => resolver.ResolveAsync(host).AsTask());
            Assert.Equal(TmdbSecureDnsFailure.NotEligible, ex.Failure);
        }
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task ResolveAsync_ImageHost_IsEligibleAndCachedSeparately()
    {
        var handler = new StubHandler((request, _) =>
        {
            var host = request.RequestUri!.Query.Contains("image.tmdb.org") ? "image.tmdb.org" : "api.themoviedb.org";
            return Task.FromResult(Json(AResponse(host, (host == "image.tmdb.org" ? "18.164.52.41" : "18.164.52.40", 60))));
        });
        var resolver = Resolver(handler, new FakeTimeProvider());

        var api = await resolver.ResolveAsync("api.themoviedb.org");
        var image = await resolver.ResolveAsync("image.tmdb.org");
        await resolver.ResolveAsync("api.themoviedb.org");

        Assert.Equal(2, handler.Requests);
        Assert.Equal(IPAddress.Parse("18.164.52.40"), api.Addresses[0]);
        Assert.Equal(IPAddress.Parse("18.164.52.41"), image.Addresses[0]);
    }

    [Fact]
    public async Task ResolveAsync_RejectsOversizeAndNon200Responses()
    {
        var huge = new string(' ', TmdbSecureDnsPolicy.MaxDohResponseBytes + 1);
        var handler = new StubHandler((_, _) => Task.FromResult(Json(huge)));
        var ex = await Assert.ThrowsAsync<TmdbSecureDnsException>(() => Resolver(handler).ResolveAsync("api.themoviedb.org").AsTask());
        Assert.Equal(TmdbSecureDnsFailure.TooLarge, ex.Failure);

        var status = new StubHandler((_, _) => Task.FromResult(Json(AResponse("api.themoviedb.org", ("18.164.52.39", 60)), HttpStatusCode.BadGateway)));
        var statusEx = await Assert.ThrowsAsync<TmdbSecureDnsException>(() => Resolver(status).ResolveAsync("api.themoviedb.org").AsTask());
        Assert.Equal(TmdbSecureDnsFailure.StatusError, statusEx.Failure);
    }

    [Fact]
    public async Task ResolveAsync_NetworkFailureAndTimeout_AreClassified()
    {
        var network = new StubHandler((_, _) => throw new HttpRequestException("dns.google unreachable"));
        var networkEx = await Assert.ThrowsAsync<TmdbSecureDnsException>(() => Resolver(network).ResolveAsync("api.themoviedb.org").AsTask());
        Assert.Equal(TmdbSecureDnsFailure.Network, networkEx.Failure);

        var timeout = new StubHandler(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Json("{}"); });
        var timeoutEx = await Assert.ThrowsAsync<TmdbSecureDnsException>(() =>
            Resolver(timeout, timeout: TimeSpan.FromMilliseconds(120)).ResolveAsync("api.themoviedb.org").AsTask());
        Assert.Equal(TmdbSecureDnsFailure.Timeout, timeoutEx.Failure);
    }

    [Fact]
    public async Task ResolveAsync_CoalescesConcurrentLookupsForSameHost()
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler((_, _) => { entered.TrySetResult(); return release.Task; });
        var resolver = Resolver(handler);

        var first = resolver.ResolveAsync("api.themoviedb.org").AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = resolver.ResolveAsync("api.themoviedb.org").AsTask();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        release.SetResult(Json(AResponse("api.themoviedb.org", ("18.164.52.39", 60))));
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, handler.Requests);
        Assert.Equal(results[0].Addresses, results[1].Addresses);
    }

    [Fact]
    public async Task ResolveAsync_CancelledCaller_DoesNotCancelSharedLookup()
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler((_, _) => { entered.TrySetResult(); return release.Task; });
        var resolver = Resolver(handler);
        using var cts = new CancellationTokenSource();

        var cancelled = resolver.ResolveAsync("api.themoviedb.org", cts.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shared = resolver.ResolveAsync("api.themoviedb.org").AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        release.SetResult(Json(AResponse("api.themoviedb.org", ("18.164.52.39", 60))));

        var result = await shared;
        Assert.Equal(IPAddress.Parse("18.164.52.39"), result.Addresses[0]);
        Assert.Equal(1, handler.Requests);
    }
}
