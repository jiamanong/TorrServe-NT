using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using TorrServe.Core.Services;
using TorrServe.Windows.Composition;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

public sealed class ImageCachePolicyTests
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
        public int Calls;
        public string? Host;
        public ValueTask<TmdbDnsResolution> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            Host = host;
            return ValueTask.FromResult(new TmdbDnsResolution(host, new[] { IPAddress.Parse("18.164.52.39") }, 60, DateTimeOffset.UtcNow.AddSeconds(60)));
        }
    }

    private sealed class ImageTestClock : TimeProvider
    {
        private DateTimeOffset _now;
        public ImageTestClock(DateTimeOffset start) => _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static byte[] Jpeg(int length = 32)
    {
        var bytes = new byte[length];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
        for (var i = 4; i < length; i++) bytes[i] = (byte)(i % 251);
        return bytes;
    }

    private static HttpResponseMessage Binary(byte[] bytes, string? contentType = "image/jpeg")
    {
        var content = new ByteArrayContent(bytes);
        if (contentType is not null) content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Theory]
    [InlineData("https://image.tmdb.org/t/p/w500/poster.jpg", true)]
    [InlineData("https://m.media-amazon.com/images/M/poster.jpg", true)]
    [InlineData("https://ia.media-imdb.com/images/poster.jpg", true)]
    [InlineData("https://kinopoiskapiunofficial.tech/images/posters/poster.jpg", true)]
    [InlineData("https://st.kp.yandex.net/images/poster.jpg", true)]
    [InlineData("https://avatars.mds.yandex.net/poster.jpg", true)]
    [InlineData("https://s4.anilist.co/file/anilistcdn/poster.jpg", true)]
    [InlineData("https://IMAGE.TMDB.ORG/t/p/w500/poster.jpg", true)]
    [InlineData("http://image.tmdb.org/t/p/w500/poster.jpg", false)]
    [InlineData("https://user:pass@image.tmdb.org/t/p/w500/poster.jpg", false)]
    [InlineData("https://image.tmdb.org:8443/t/p/w500/poster.jpg", false)]
    [InlineData("https://image.tmdb.org.evil.test/poster.jpg", false)]
    [InlineData("https://sub.image.tmdb.org/poster.jpg", false)]
    [InlineData("https://example.invalid/poster.jpg", false)]
    [InlineData("https://localhost/poster.jpg", false)]
    [InlineData("https://127.0.0.1/poster.jpg", false)]
    [InlineData("file:///C:/poster.jpg", false)]
    [InlineData("/relative/poster.jpg", false)]
    [InlineData("", false)]
    [InlineData("not a url", false)]
    public void UrlEligibility_OnlyAllowlistedHttpsImageHosts(string url, bool expected)
    {
        var ok = ImageCachePolicy.TryCreateRequest(url, out var request);
        Assert.Equal(expected, ok);
        if (expected)
        {
            Assert.Equal(443, request.Uri.Port);
            Assert.Equal(64, request.CacheKey.Length);
            Assert.Matches("^[a-f0-9]{64}$", request.CacheKey);
        }
    }

    [Fact]
    public void CacheKey_IsStableDigest_IgnoresCaseAndFragment_KeepsQuery()
    {
        Assert.True(ImageCachePolicy.TryCreateRequest("https://IMAGE.TMDB.ORG/t/p/w500/Poster.jpg?x=1#frag", out var a));
        Assert.True(ImageCachePolicy.TryCreateRequest("https://image.tmdb.org/t/p/w500/Poster.jpg?x=1", out var b));
        Assert.True(ImageCachePolicy.TryCreateRequest("https://image.tmdb.org/t/p/w500/poster.jpg?x=1", out var c));
        Assert.True(ImageCachePolicy.TryCreateRequest("https://image.tmdb.org/t/p/w500/Poster.jpg?x=2", out var d));
        Assert.Equal(a.CacheKey, b.CacheKey);
        Assert.NotEqual(a.CacheKey, c.CacheKey);
        Assert.NotEqual(a.CacheKey, d.CacheKey);
        Assert.DoesNotContain("tmdb", a.CacheKey, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0 }, "jpg", "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, "png", "image/png")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0 }, "gif", "image/gif")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50, 0 }, "webp", "image/webp")]
    public void Sniff_RecognizesRasterMagic(byte[] bytes, string extension, string contentType)
    {
        Assert.True(ImageCachePolicy.TryClassifyImageBytes(bytes, out var ext, out var type));
        Assert.Equal(extension, ext);
        Assert.Equal(contentType, type);
    }

    [Theory]
    [InlineData("<html>not an image</html>")]
    [InlineData("")]
    [InlineData("RIFFxxxxWAVE")]
    public void Sniff_RejectsNonImageAndUnsupportedFormats(string text)
    {
        Assert.False(ImageCachePolicy.TryClassifyImageBytes(System.Text.Encoding.UTF8.GetBytes(text), out _, out _));
    }

    [Theory]
    [InlineData("image/jpeg", true)]
    [InlineData("image/png", true)]
    [InlineData("image/webp", true)]
    [InlineData("application/octet-stream", true)]
    [InlineData("binary/octet-stream", true)]
    [InlineData(null, true)]
    [InlineData("text/html", false)]
    [InlineData("application/json", false)]
    [InlineData("image/svg+xml", true)]
    public void ContentTypeHeader_IsOnlyCoarselyValidated(string? contentType, bool expected)
        => Assert.Equal(expected, ImageCachePolicy.IsAllowedContentType(contentType));

    private static ImageHttpDownloader Downloader(
        StubHandler tmdb,
        StubHandler other,
        ImageTestClock? clock = null,
        int maxBytes = ImageCachePolicy.MaxImageBytes)
    {
        var tmdbClient = new TmdbImageClient(new HttpClient(tmdb) { Timeout = Timeout.InfiniteTimeSpan });
        var otherClient = new HttpClient(other) { Timeout = Timeout.InfiniteTimeSpan };
        return new ImageHttpDownloader(tmdbClient, otherClient, clock, TimeSpan.FromSeconds(5), maxBytes);
    }

    private static ImageRequest Request(string url)
    {
        Assert.True(ImageCachePolicy.TryCreateRequest(url, out var request));
        return request;
    }

    [Fact]
    public async Task TmdbImage_GoesThroughSecureDnsFallbackPipeline()
    {
        var normal = new StubHandler((_, _) => throw new HttpRequestException("dns failed", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)));
        var pinned = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var resolver = new FakeResolver();
        var handler = new TmdbSecureDnsHttpHandler(resolver, _ => pinned) { InnerHandler = normal };
        var tmdbClient = new TmdbImageClient(new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan });
        var other = new StubHandler((_, _) => throw new InvalidOperationException("other host must not be used"));
        var downloader = new ImageHttpDownloader(tmdbClient, new HttpClient(other) { Timeout = Timeout.InfiniteTimeSpan });

        var result = await downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/poster.jpg"));

        Assert.Equal("jpg", result.Extension);
        Assert.Equal("image/jpeg", result.ContentType);
        Assert.Equal(Jpeg().Length, result.Bytes.Length);
        Assert.Equal(1, normal.Requests);
        Assert.Equal(1, pinned.Requests);
        Assert.Equal(1, resolver.Calls);
        Assert.Equal("image.tmdb.org", resolver.Host);
        Assert.Equal(0, other.Requests);
        Assert.Contains("TorrServeNT-Windows", pinned.Seen[0].Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task OtherHost_UsesNormalHttpsClientOnly()
    {
        var tmdb = new StubHandler((_, _) => throw new InvalidOperationException("tmdb must not be used"));
        var other = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var downloader = Downloader(tmdb, other);

        var result = await downloader.DownloadAsync(Request("https://m.media-amazon.com/images/M/poster.jpg"));

        Assert.Equal(32, result.Bytes.Length);
        Assert.Equal(0, tmdb.Requests);
        Assert.Equal(1, other.Requests);
    }

    [Fact]
    public async Task WrongContentType_IsRejectedEvenWithImageBytes()
    {
        var tmdb = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg(), "text/html")));
        var other = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var downloader = Downloader(tmdb, other);

        var ex = await Assert.ThrowsAsync<ImageDownloadException>(() => downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/poster.jpg")));
        Assert.Equal(ImageDownloadFailure.UnsupportedContent, ex.Failure);
    }

    [Fact]
    public async Task NonImageBytes_AreRejectedEvenWithImageContentType()
    {
        var tmdb = new StubHandler((_, _) => Task.FromResult(Binary(System.Text.Encoding.UTF8.GetBytes("<html>fake</html>"), "image/jpeg")));
        var other = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var downloader = Downloader(tmdb, other);

        var ex = await Assert.ThrowsAsync<ImageDownloadException>(() => downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/poster.jpg")));
        Assert.Equal(ImageDownloadFailure.UnsupportedContent, ex.Failure);
    }

    [Fact]
    public async Task DeclaredAndStreamedOversize_AreRejected()
    {
        var big = Jpeg(64);
        var declaredResponse = Binary(big);
        declaredResponse.Content.Headers.ContentLength = 64;
        var declaredHandler = new StubHandler((_, _) => Task.FromResult(declaredResponse));
        var other = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var declaredDownloader = Downloader(declaredHandler, other, maxBytes: 16);

        var declaredEx = await Assert.ThrowsAsync<ImageDownloadException>(
            () => declaredDownloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/poster.jpg")));
        Assert.Equal(ImageDownloadFailure.TooLarge, declaredEx.Failure);

        var streamedHandler = new StubHandler((_, _) =>
        {
            var response = Binary(big);
            response.Content.Headers.ContentLength = null;
            return Task.FromResult(response);
        });
        var streamedDownloader = Downloader(streamedHandler, other, maxBytes: 16);
        var streamedEx = await Assert.ThrowsAsync<ImageDownloadException>(
            () => streamedDownloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/poster.jpg")));
        Assert.Equal(ImageDownloadFailure.TooLarge, streamedEx.Failure);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, ImageDownloadFailure.HttpStatus, true)]
    [InlineData(HttpStatusCode.Forbidden, ImageDownloadFailure.HttpStatus, true)]
    [InlineData(HttpStatusCode.InternalServerError, ImageDownloadFailure.Network, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ImageDownloadFailure.Network, false)]
    [InlineData(HttpStatusCode.TooManyRequests, ImageDownloadFailure.Network, false)]
    public async Task HttpStatus_ClassifiedPermanentVsTransient(HttpStatusCode status, ImageDownloadFailure expectedFailure, bool expectedPermanent)
    {
        var tmdb = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        var other = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var downloader = Downloader(tmdb, other);

        var ex = await Assert.ThrowsAsync<ImageDownloadException>(
            () => downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/poster.jpg")));
        Assert.Equal(expectedFailure, ex.Failure);
        Assert.Equal(expectedPermanent, ex.IsPermanentHttpFailure);
    }

    [Fact]
    public async Task Redirect_IsRejectedNotFollowed()
    {
        var tmdb = new StubHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://evil.test/poster.jpg");
            return Task.FromResult(response);
        });
        var other = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var downloader = Downloader(tmdb, other);

        var ex = await Assert.ThrowsAsync<ImageDownloadException>(
            () => downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/poster.jpg")));
        Assert.True(ex.IsPermanentHttpFailure);
        Assert.Equal(1, tmdb.Requests);
    }

    [Fact]
    public async Task CacheHeaders_DriveExpiryAndNoStore()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        HttpResponseMessage Response(Action<HttpResponseMessage> configure)
        {
            var response = Binary(Jpeg());
            configure(response);
            return response;
        }

        var current = Response(_ => { });
        var tmdb = new StubHandler((_, _) => Task.FromResult(current));
        var other = new StubHandler((_, _) => Task.FromResult(Binary(Jpeg())));
        var downloader = Downloader(tmdb, other, clock);

        var maxAge = Response(r => r.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { MaxAge = TimeSpan.FromSeconds(60) });
        tmdb = new StubHandler((_, _) => Task.FromResult(maxAge));
        downloader = Downloader(tmdb, other, clock);
        var maxAgeResult = await downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/a.jpg"));
        Assert.Equal(now.AddSeconds(60), maxAgeResult.ExpiresAtUtc);
        Assert.False(maxAgeResult.NoStore);

        var noStore = Response(r => r.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true });
        tmdb = new StubHandler((_, _) => Task.FromResult(noStore));
        downloader = Downloader(tmdb, other, clock);
        var noStoreResult = await downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/b.jpg"));
        Assert.True(noStoreResult.NoStore);

        var noCache = Response(r => r.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true });
        tmdb = new StubHandler((_, _) => Task.FromResult(noCache));
        downloader = Downloader(tmdb, other, clock);
        var noCacheResult = await downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/c.jpg"));
        Assert.Equal(now, noCacheResult.ExpiresAtUtc);

        var defaultResult = await Downloader(new StubHandler((_, _) => Task.FromResult(Response(_ => { }))), other, clock)
            .DownloadAsync(Request("https://image.tmdb.org/t/p/w500/d.jpg"));
        Assert.Equal(now + ImageCachePolicy.DefaultTtl, defaultResult.ExpiresAtUtc);

        var capped = Response(r => r.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { MaxAge = TimeSpan.FromDays(365) });
        tmdb = new StubHandler((_, _) => Task.FromResult(capped));
        downloader = Downloader(tmdb, other, clock);
        var cappedResult = await downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/e.jpg"));
        Assert.Equal(now + ImageCachePolicy.MaxTtl, cappedResult.ExpiresAtUtc);

        var expires = Response(r =>
        {
            r.Headers.Date = now;
            r.Content.Headers.Expires = now.AddSeconds(30);
        });
        tmdb = new StubHandler((_, _) => Task.FromResult(expires));
        downloader = Downloader(tmdb, other, clock);
        var expiresResult = await downloader.DownloadAsync(Request("https://image.tmdb.org/t/p/w500/f.jpg"));
        Assert.Equal(now.AddSeconds(30), expiresResult.ExpiresAtUtc);
    }

    [Fact]
    public void StoragePaths_ImagesCacheDirectory_IsUnderCleanBreakCache()
    {
        var fakeLocal = Path.Combine(Path.GetTempPath(), "TorrServe.Tests", "FakeLocalAppData", Guid.NewGuid().ToString("N"));
        var layout = StoragePaths.Resolve(fakeLocal);
        var expected = Path.Combine(layout.RootDirectory, "TorrServer", "Library", "Cache", "Images");
        Assert.Equal(expected, layout.ImagesCacheDirectory);
    }

    [Fact]
    public void DiRegistration_WiresImageCacheAndOnlyTmdbImageClientUsesSecureDns()
    {
        var services = new ServiceCollection();
        AppServices.Register(services);

        var imageCache = Assert.Single(services, d => d.ServiceType == typeof(ImageDiskCache));
        Assert.Equal(ServiceLifetime.Singleton, imageCache.Lifetime);
        var cacheInterface = Assert.Single(services, d => d.ServiceType == typeof(IImageCache));
        Assert.Equal(ServiceLifetime.Singleton, cacheInterface.Lifetime);
        var downloader = Assert.Single(services, d => d.ServiceType == typeof(IImageDownloader));
        Assert.Equal(ServiceLifetime.Singleton, downloader.Lifetime);
        var tmdbImage = Assert.Single(services, d => d.ServiceType == typeof(TmdbImageClient));
        Assert.NotNull(tmdbImage.ImplementationFactory);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(TmdbSecureDnsHttpHandler));
        // Existing metadata provider registrations stay untouched.
        Assert.Equal(4, services.Count(d => d.ServiceType == typeof(TorrServe.Core.Abstractions.IMetadataProviderClient)));
    }
}
