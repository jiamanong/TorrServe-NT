using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class ImageDiskCacheTests
{
    private sealed class ImageTestClock : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now;
        public ImageTestClock(DateTimeOffset start) => _now = start;
        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
        public void Advance(TimeSpan delta) { lock (_gate) _now += delta; }
    }

    private sealed class FakeDownloader : IImageDownloader
    {
        private readonly Func<ImageRequest, CancellationToken, Task<ImageDownloadResult>> _handler;
        private int _calls;
        public FakeDownloader(Func<ImageRequest, CancellationToken, Task<ImageDownloadResult>> handler) => _handler = handler;
        public int Calls => Volatile.Read(ref _calls);
        public Task<ImageDownloadResult> DownloadAsync(ImageRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return _handler(request, cancellationToken);
        }
    }

    private static byte[] Jpeg(int seed = 0, int length = 64)
    {
        var bytes = new byte[length];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
        for (var i = 4; i < length; i++) bytes[i] = (byte)((i + seed) % 251);
        return bytes;
    }

    private static ImageDownloadResult Result(byte[] bytes, DateTimeOffset expiresAt, bool noStore = false, bool mustRevalidate = false)
        => new(bytes, "jpg", "image/jpeg", expiresAt, noStore, mustRevalidate);

    private static string Url(string name) => $"https://image.tmdb.org/t/p/w500/{name}.jpg";

    private static string[] CacheFiles(string root)
        => Directory.Exists(root)
            ? Directory.GetFiles(root).Select(p => Path.GetFileName(p) ?? string.Empty).OrderBy(n => n, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    private static ImageDiskCache NewCache(TempDirectory temp, IImageDownloader downloader, TimeProvider clock, ImageCacheOptions? options = null)
        => new(Path.Combine(temp.Path, "TorrServe NT", "TorrServer", "Library", "Cache", "Images"), downloader, clock, options);

    [Fact]
    public async Task CacheMiss_DownloadsStoresAndSecondCallHitsWithoutNetwork()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var bytes = Jpeg();
        var downloader = new FakeDownloader((_, _) => Task.FromResult(Result(bytes, now.AddHours(1))));
        var cache = NewCache(temp, downloader, clock);

        var first = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Downloaded, first.Status);
        Assert.Equal(bytes, first.Bytes);
        Assert.NotNull(first.FilePath);
        Assert.True(File.Exists(first.FilePath));
        Assert.Equal(1, downloader.Calls);
        Assert.Equal(2, CacheFiles(cache.RootDirectory).Length);
        Assert.DoesNotContain(CacheFiles(cache.RootDirectory), f => f.EndsWith(".tmp", StringComparison.Ordinal));

        var second = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Hit, second.Status);
        Assert.Equal(bytes, second.Bytes);
        Assert.Equal(1, downloader.Calls);
    }

    [Fact]
    public async Task CacheHit_ReusedAfterRestartWithoutNetwork()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var bytes = Jpeg();
        var firstCache = NewCache(temp, new FakeDownloader((_, _) => Task.FromResult(Result(bytes, now.AddHours(1)))), clock);
        await firstCache.GetImageAsync(Url("poster"));

        var restartDownloader = new FakeDownloader((_, _) => throw new InvalidOperationException("network must not be used"));
        var restarted = NewCache(temp, restartDownloader, clock);
        var result = await restarted.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Hit, result.Status);
        Assert.Equal(bytes, result.Bytes);
        Assert.Equal(0, restartDownloader.Calls);
    }

    [Fact]
    public async Task ExpiredEntry_RefreshesFromNetwork()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var firstBytes = Jpeg(1);
        var secondBytes = Jpeg(2);
        var calls = 0;
        var downloader = new FakeDownloader((_, _) =>
        {
            calls++;
            return Task.FromResult(Result(calls == 1 ? firstBytes : secondBytes, clock.GetUtcNow().AddSeconds(60)));
        });
        var cache = NewCache(temp, downloader, clock);

        var first = await cache.GetImageAsync(Url("poster"));
        Assert.Equal(firstBytes, first.Bytes);
        clock.Advance(TimeSpan.FromSeconds(61));
        var second = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Downloaded, second.Status);
        Assert.Equal(secondBytes, second.Bytes);
        Assert.Equal(2, downloader.Calls);
        var third = await cache.GetImageAsync(Url("poster"));
        Assert.Equal(ImageCacheStatus.Hit, third.Status);
        Assert.Equal(secondBytes, third.Bytes);
        Assert.Equal(2, downloader.Calls);
    }

    [Fact]
    public async Task ExpiredEntry_NetworkFailureReturnsStaleCopy()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var bytes = Jpeg();
        var calls = 0;
        var downloader = new FakeDownloader((_, _) =>
        {
            calls++;
            if (calls == 1) return Task.FromResult(Result(bytes, clock.GetUtcNow().AddSeconds(60)));
            return Task.FromException<ImageDownloadResult>(new ImageDownloadException(ImageDownloadFailure.Network, "offline"));
        });
        var cache = NewCache(temp, downloader, clock);
        await cache.GetImageAsync(Url("poster"));
        clock.Advance(TimeSpan.FromSeconds(61));

        var stale = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Stale, stale.Status);
        Assert.Equal(bytes, stale.Bytes);
        Assert.NotNull(stale.FilePath);
        Assert.Equal(2, downloader.Calls);
        Assert.Equal(2, CacheFiles(cache.RootDirectory).Length);
    }

    [Fact]
    public async Task ExpiredEntry_TransientHttpFailureUsesStale_Permanent404DeletesIt()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var bytes = Jpeg();
        var calls = 0;
        var downloader = new FakeDownloader((_, _) =>
        {
            calls++;
            if (calls == 1) return Task.FromResult(Result(bytes, clock.GetUtcNow().AddSeconds(60)));
            if (calls == 2) return Task.FromException<ImageDownloadResult>(new ImageDownloadException(ImageDownloadFailure.Network, "http 503", 503));
            return Task.FromException<ImageDownloadResult>(new ImageDownloadException(ImageDownloadFailure.HttpStatus, "http 404", 404));
        });
        var cache = NewCache(temp, downloader, clock);
        await cache.GetImageAsync(Url("poster"));
        clock.Advance(TimeSpan.FromSeconds(61));

        var stale = await cache.GetImageAsync(Url("poster"));
        Assert.Equal(ImageCacheStatus.Stale, stale.Status);
        Assert.Equal(bytes, stale.Bytes);

        var missing = await cache.GetImageAsync(Url("poster"));
        Assert.Equal(ImageCacheStatus.Unavailable, missing.Status);
        Assert.False(missing.HasImage);
        Assert.Empty(CacheFiles(cache.RootDirectory));
    }

    [Fact]
    public async Task MustRevalidateEntry_DoesNotUseStaleOnNetworkFailure()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var bytes = Jpeg();
        var calls = 0;
        var downloader = new FakeDownloader((_, _) =>
        {
            calls++;
            if (calls == 1) return Task.FromResult(Result(bytes, clock.GetUtcNow().AddSeconds(60), mustRevalidate: true));
            return Task.FromException<ImageDownloadResult>(new ImageDownloadException(ImageDownloadFailure.Network, "offline"));
        });
        var cache = NewCache(temp, downloader, clock);
        await cache.GetImageAsync(Url("poster"));
        clock.Advance(TimeSpan.FromSeconds(61));

        var result = await cache.GetImageAsync(Url("poster"));
        Assert.Equal(ImageCacheStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task CorruptImageEntry_IsDeletedAndRefetched()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var firstBytes = Jpeg(1);
        var secondBytes = Jpeg(2);
        var calls = 0;
        var downloader = new FakeDownloader((_, _) =>
        {
            calls++;
            return Task.FromResult(Result(calls == 1 ? firstBytes : secondBytes, clock.GetUtcNow().AddHours(1)));
        });
        var cache = NewCache(temp, downloader, clock);
        var first = await cache.GetImageAsync(Url("poster"));
        var imagePath = first.FilePath!;
        await File.WriteAllBytesAsync(imagePath, Encoding.UTF8.GetBytes("corrupted bytes"));

        var second = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Downloaded, second.Status);
        Assert.Equal(secondBytes, second.Bytes);
        Assert.Equal(2, downloader.Calls);
        Assert.Equal(secondBytes, await File.ReadAllBytesAsync(imagePath));
        var third = await cache.GetImageAsync(Url("poster"));
        Assert.Equal(ImageCacheStatus.Hit, third.Status);
        Assert.Equal(2, downloader.Calls);
    }

    [Fact]
    public async Task CorruptMetadataWithPathTraversal_DoesNotTouchOutsideFile()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var cache = NewCache(temp, new FakeDownloader((_, _) => Task.FromResult(Result(Jpeg(), now.AddHours(1)))), clock);
        Assert.True(ImageCachePolicy.TryCreateRequest(Url("poster"), out var request));
        Directory.CreateDirectory(cache.RootDirectory);
        var outside = Path.Combine(temp.Path, "sentinel.jpg");
        var sentinel = Encoding.UTF8.GetBytes("outside sentinel bytes");
        await File.WriteAllBytesAsync(outside, sentinel);
        var metaPath = Path.Combine(cache.RootDirectory, request.CacheKey + ".meta.json");
        var fakeMeta = new
        {
            version = 1,
            key = request.CacheKey,
            fileName = "../sentinel.jpg",
            contentType = "image/jpeg",
            bytes = sentinel.Length,
            sha256 = Convert.ToHexString(SHA256.HashData(sentinel)).ToLowerInvariant(),
            storedAtUtc = now,
            expiresAtUtc = now.AddHours(1),
            lastAccessedAtUtc = now,
            mustRevalidate = false
        };
        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(fakeMeta));
        var downloader = new FakeDownloader((_, _) => Task.FromResult(Result(Jpeg(), now.AddHours(1))));
        cache = NewCache(temp, downloader, clock);

        var result = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Downloaded, result.Status);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(outside));
        Assert.Equal(1, downloader.Calls);
    }

    [Fact]
    public async Task CancelledDownload_DoesNotPersistPartialOrReadyFiles()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloader = new FakeDownloader(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Result(Jpeg(), now.AddHours(1));
        });
        var cache = NewCache(temp, downloader, clock);
        using var cts = new CancellationTokenSource();

        var pending = cache.GetImageAsync(Url("poster"), cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Task.Delay(50);
        Assert.Empty(CacheFiles(cache.RootDirectory));
    }

    [Fact]
    public async Task ConcurrentRequests_ForSameUrl_DownloadOnceAndShareResult()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bytes = Jpeg();
        var downloader = new FakeDownloader(async (_, ct) =>
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return Result(bytes, now.AddHours(1));
        });
        var cache = NewCache(temp, downloader, clock);

        var tasks = Enumerable.Range(0, 8).Select(_ => cache.GetImageAsync(Url("poster"))).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(ImageCacheStatus.Downloaded, r.Status));
        Assert.All(results, r => Assert.Equal(bytes, r.Bytes));
        Assert.Equal(1, downloader.Calls);
        Assert.Equal(2, CacheFiles(cache.RootDirectory).Length);
    }

    [Fact]
    public async Task CancellingOneWaiter_DoesNotCancelSharedDownload()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bytes = Jpeg();
        var downloader = new FakeDownloader(async (_, ct) =>
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return Result(bytes, now.AddHours(1));
        });
        var cache = NewCache(temp, downloader, clock);

        using var cts = new CancellationTokenSource();
        var first = cache.GetImageAsync(Url("poster"), cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = cache.GetImageAsync(Url("poster"));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.SetResult();

        var result = await second;
        Assert.Equal(ImageCacheStatus.Downloaded, result.Status);
        Assert.Equal(bytes, result.Bytes);
        Assert.Equal(1, downloader.Calls);
    }

    [Fact]
    public async Task OversizedOrUnsupportedDownload_IsNotCached()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var options = new ImageCacheOptions { MaxEntryBytes = 16, MaxTotalBytes = 1024, MaxEntries = 4 };
        var downloader = new FakeDownloader((_, _) => Task.FromResult(Result(Jpeg(length: 64), now.AddHours(1))));
        var cache = NewCache(temp, downloader, clock, options);

        var result = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Unavailable, result.Status);
        Assert.Empty(CacheFiles(cache.RootDirectory));
    }

    [Fact]
    public async Task FakeImageBytes_FromDownloader_AreRejectedWithoutCachePoisoning()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var downloader = new FakeDownloader((_, _) =>
            Task.FromResult(new ImageDownloadResult(Encoding.UTF8.GetBytes("<html>not an image</html>"), "jpg", "image/jpeg", now.AddHours(1), false, false)));
        var cache = NewCache(temp, downloader, clock);

        var result = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Unavailable, result.Status);
        Assert.Empty(CacheFiles(cache.RootDirectory));
    }

    [Fact]
    public async Task Http404_OnMiss_DoesNotCreateFakeImageAndDoesNotCache()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var downloader = new FakeDownloader((_, _) =>
            Task.FromException<ImageDownloadResult>(new ImageDownloadException(ImageDownloadFailure.HttpStatus, "http 404", 404)));
        var cache = NewCache(temp, downloader, clock);

        var first = await cache.GetImageAsync(Url("missing"));
        var second = await cache.GetImageAsync(Url("missing"));

        Assert.Equal(ImageCacheStatus.Unavailable, first.Status);
        Assert.Equal(ImageCacheStatus.Unavailable, second.Status);
        Assert.Equal(2, downloader.Calls);
        Assert.Empty(CacheFiles(cache.RootDirectory));
    }

    [Fact]
    public async Task NoStoreResponse_IsReturnedButNeverWritten()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var bytes = Jpeg();
        var downloader = new FakeDownloader((_, _) =>
            Task.FromResult(Result(bytes, now, noStore: true)));
        var cache = NewCache(temp, downloader, clock);

        var first = await cache.GetImageAsync(Url("poster"));
        var second = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Downloaded, first.Status);
        Assert.Equal(bytes, first.Bytes);
        Assert.Null(first.FilePath);
        Assert.Equal(2, downloader.Calls);
        Assert.Empty(CacheFiles(cache.RootDirectory));
    }

    [Fact]
    public async Task Eviction_EnforcesTotalSizeWithLru_AndLeavesForeignFilesUntouched()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var seed = 0;
        var downloader = new FakeDownloader((_, _) =>
        {
            seed++;
            return Task.FromResult(Result(Jpeg(seed), clock.GetUtcNow().AddHours(1)));
        });
        var unbounded = NewCache(temp, downloader, clock);
        var first = await unbounded.GetImageAsync(Url("a"));
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = await unbounded.GetImageAsync(Url("b"));
        await File.WriteAllTextAsync(Path.Combine(unbounded.RootDirectory, "foreign.txt"), "keep me");
        var outside = Path.Combine(temp.Path, "outside.txt");
        await File.WriteAllTextAsync(outside, "keep outside");
        var root = unbounded.RootDirectory;
        var measured = Directory.GetFiles(root)
            .Where(p => Path.GetFileName(p) != "foreign.txt")
            .Sum(p => new FileInfo(p).Length);
        // Touch A so B becomes the LRU entry.
        clock.Advance(TimeSpan.FromSeconds(1));
        await unbounded.GetImageAsync(Url("a"));

        var bounded = NewCache(temp, downloader, clock, new ImageCacheOptions
        {
            MaxEntryBytes = 256,
            MaxTotalBytes = measured + 8,
            MaxEntries = 16,
        });
        var third = await bounded.GetImageAsync(Url("c"));

        Assert.Equal(ImageCacheStatus.Downloaded, third.Status);
        var files = CacheFiles(root);
        Assert.Contains(files, f => f.Contains(requestKey("a"), StringComparison.Ordinal));
        Assert.Contains(files, f => f.Contains(requestKey("c"), StringComparison.Ordinal));
        Assert.DoesNotContain(files, f => f.Contains(requestKey("b"), StringComparison.Ordinal));
        Assert.Contains("foreign.txt", files);
        Assert.Equal("keep outside", await File.ReadAllTextAsync(outside));
        var total = Directory.GetFiles(root)
            .Where(p => Path.GetFileName(p) != "foreign.txt")
            .Sum(p => new FileInfo(p).Length);
        Assert.True(total <= measured + 8, $"total={total} limit={measured + 8}");
    }

    private static string requestKey(string name)
    {
        Assert.True(ImageCachePolicy.TryCreateRequest(Url(name), out var request));
        return request.CacheKey;
    }

    [Fact]
    public async Task Eviction_EnforcesMaxEntryCount()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var seed = 0;
        var downloader = new FakeDownloader((_, _) =>
        {
            seed++;
            return Task.FromResult(Result(Jpeg(seed), clock.GetUtcNow().AddHours(1)));
        });
        var cache = NewCache(temp, downloader, clock, new ImageCacheOptions
        {
            MaxEntryBytes = 4096,
            MaxTotalBytes = 1024 * 1024,
            MaxEntries = 2,
        });
        await cache.GetImageAsync(Url("a"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetImageAsync(Url("b"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetImageAsync(Url("c"));

        var files = CacheFiles(cache.RootDirectory);
        Assert.Equal(4, files.Length);
        Assert.DoesNotContain(files, f => f.Contains(requestKey("a"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartupRecovery_RemovesTempAndOrphanCacheFiles_KeepsForeignFiles()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new ImageTestClock(now);
        var cache = NewCache(temp, new FakeDownloader((_, _) => Task.FromResult(Result(Jpeg(), now.AddHours(1)))), clock);
        Directory.CreateDirectory(cache.RootDirectory);
        var key = new string('a', 64);
        var tempFile = Path.Combine(cache.RootDirectory, key + "." + new string('b', 32) + ".tmp");
        var orphan = Path.Combine(cache.RootDirectory, key + ".jpg");
        var orphanMeta = Path.Combine(cache.RootDirectory, key + ".meta.json");
        var foreign = Path.Combine(cache.RootDirectory, "keep.dat");
        await File.WriteAllBytesAsync(tempFile, Jpeg());
        await File.WriteAllBytesAsync(orphan, Jpeg());
        await File.WriteAllTextAsync(orphanMeta, "{ broken json");
        await File.WriteAllTextAsync(foreign, "foreign");

        var result = await cache.GetImageAsync(Url("poster"));

        Assert.Equal(ImageCacheStatus.Downloaded, result.Status);
        var files = CacheFiles(cache.RootDirectory);
        Assert.DoesNotContain(Path.GetFileName(tempFile), files);
        Assert.DoesNotContain(Path.GetFileName(orphan), files);
        Assert.DoesNotContain(Path.GetFileName(orphanMeta), files);
        Assert.Contains("keep.dat", files);
        Assert.Equal("foreign", await File.ReadAllTextAsync(foreign));
    }

    [Fact]
    public async Task IneligibleUrl_ReturnsNotEligibleWithoutDownloader()
    {
        using var temp = new TempDirectory();
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var downloader = new FakeDownloader((_, _) => throw new InvalidOperationException("must not download"));
        var cache = NewCache(temp, downloader, new ImageTestClock(now));

        var result = await cache.GetImageAsync("https://example.invalid/poster.jpg");

        Assert.Equal(ImageCacheStatus.NotEligible, result.Status);
        Assert.Equal(0, downloader.Calls);
    }
}
