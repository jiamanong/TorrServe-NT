using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// F-02 / N-01: destination ownership and collision handling in the offline
/// coordinator. All stores/handlers are in-process fakes and every file lives
/// in a per-test temp directory; no TorrServer, TV or network is involved.
/// </summary>
public sealed class OfflineDownloadCoordinatorSafetyTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task EnqueueAsync_WhenDestinationExistsOnDisk_UsesSuffixAndLeavesExistingFileUntouched()
    {
        using var dir = new TempDirectory();
        var baseName = SafeFileName.BuildFileName(7, "Фильм: Часть 2.mkv");
        var existing = dir.Combine(baseName);
        File.WriteAllText(existing, "user data");

        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, CreateFailingClient());
        var request = CreateRequest(dir.Path, 7, "Фильм: Часть 2.mkv");

        var snapshot = await coordinator.EnqueueAsync(request);

        var expected = dir.Combine(SafeFileName.WithCollisionSuffix(baseName, 2));
        Assert.Equal(expected, snapshot.Request?.DestinationPath);
        Assert.Equal("user data", File.ReadAllText(existing));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);
        Assert.DoesNotContain(
            Directory.GetFileSystemEntries(dir.Path),
            entry => entry.EndsWith(SafeFileName.PartialFileSuffix, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            coordinator.Rows,
            row => row.Status == OfflineDownloadStatus.Failed && row.Request?.DestinationPath == expected);
    }

    [Fact]
    public async Task EnqueueAsync_WhenFailedRowHasPartial_KeepsFailedRowAndPartial_AndUsesSuffix()
    {
        using var dir = new TempDirectory();
        var baseName = SafeFileName.BuildFileName(7, "movie.mkv");
        var basePath = dir.Combine(baseName);
        var partial = basePath + SafeFileName.PartialFileSuffix;
        var baseRequest = CreateRequest(dir.Path, 7, "movie.mkv", expectedLength: 100);
        // Reconciling a checkpoint whose partial is missing yields a Failed row.
        var store = new FakeOfflineStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                baseRequest, new OfflineDownloadStreamIdentity(100, "\"etag\""), BytesWritten: 50),
        };
        using var coordinator = CreateCoordinator(store, CreateFailingClient());
        await WaitUntilAsync(() => coordinator.Rows.Count == 1 && coordinator.Rows[0].Status == OfflineDownloadStatus.Failed);
        // The resumable partial that Failed row's checkpoint still owns.
        File.WriteAllBytes(partial, new byte[50]);

        var snapshot = await coordinator.EnqueueAsync(baseRequest);

        var suffixed = dir.Combine(SafeFileName.WithCollisionSuffix(baseName, 2));
        Assert.Equal(suffixed, snapshot.Request?.DestinationPath);
        Assert.True(File.Exists(partial));
        Assert.Equal(50, new FileInfo(partial).Length);
        Assert.Contains(
            coordinator.Rows,
            row => row.Status == OfflineDownloadStatus.Failed
                && row.Request?.DestinationPath == basePath
                && row.Error != null);
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);
        Assert.Contains(
            coordinator.Rows,
            row => row.Request?.DestinationPath == suffixed);
    }

    [Fact]
    public async Task QueuedDownload_WhenDestinationAppearsBeforeStart_FailsClosedWithoutTouchingIt()
    {
        using var dir = new TempDirectory();
        var requestA = CreateRequest(dir.Path, 1, "a.mkv");
        var requestB = CreateRequest(dir.Path, 2, "b.mkv");
        var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new HttpClient(new StubHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri == requestA.SourceUrl)
            {
                startedA.TrySetResult();
                await releaseA.Task.WaitAsync(ct);
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, client);

        await coordinator.EnqueueAsync(requestA);
        await startedA.Task.WaitAsync(WaitTimeout);
        var snapshotB = await coordinator.EnqueueAsync(requestB);
        Assert.Equal(requestB.DestinationPath, snapshotB.Request?.DestinationPath);
        File.WriteAllText(requestB.DestinationPath, "appeared later");

        releaseA.SetResult();

        await WaitUntilAsync(() => coordinator.Rows.Any(
            row => row.Request?.DestinationPath == requestB.DestinationPath && row.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);
        Assert.Equal("appeared later", File.ReadAllText(requestB.DestinationPath));
        Assert.False(File.Exists(requestB.PartialFilePath));
        Assert.Contains(
            coordinator.Rows,
            row => row.Request?.DestinationPath == requestB.DestinationPath
                && row.Error != null
                && row.Error.Contains("already exists", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunDownload_WhenDestinationAppearsBeforePromotion_DoesNotOverwrite_AndKeepsPartial()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 3, "c.mkv", expectedLength: 4);
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new StreamContent(new SideEffectStream(
                payload, () => File.WriteAllText(request.DestinationPath, "external")));
            content.Headers.TryAddWithoutValidation("Content-Length", "4");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
            return Task.FromResult(response);
        });
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        var snapshot = await coordinator.EnqueueAsync(request);
        Assert.Equal(request.DestinationPath, snapshot.Request?.DestinationPath);

        await WaitUntilAsync(() => coordinator.Rows.Any(row => row.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.Equal("external", File.ReadAllText(request.DestinationPath));
        Assert.True(File.Exists(request.PartialFilePath));
        Assert.Equal(payload.Length, new FileInfo(request.PartialFilePath).Length);
        Assert.NotNull(store.Checkpoint);
        Assert.False(store.Checkpoint!.StreamFinalized);
        Assert.DoesNotContain(store.History, record => record.DestinationPath == request.DestinationPath);
    }

    [Fact]
    public async Task EnqueueAsync_ConcurrentRequestsForSameFile_ShareOneDestinationAndOneAttempt()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 9, "same.mkv");
        var attempts = 0;
        // Hold the first attempt open until both enqueues have returned;
        // otherwise its immediate 503 can mark the row Failed before the
        // second enqueue enters the lock, and that enqueue starts a retry.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new HttpClient(new StubHttpMessageHandler(async (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, client);

        OfflineDownloadSnapshot[] results;
        try
        {
            results = await Task.WhenAll(
                Task.Run(() => coordinator.EnqueueAsync(request)),
                Task.Run(() => coordinator.EnqueueAsync(request)));
        }
        finally
        {
            gate.TrySetResult();
        }

        Assert.All(results, snapshot => Assert.Equal(request.DestinationPath, snapshot.Request?.DestinationPath));
        Assert.Single(coordinator.Rows, row => row.Request?.DestinationPath == request.DestinationPath);
        Assert.DoesNotContain(coordinator.Rows, row => row.Request?.DestinationPath != request.DestinationPath);
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);
        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task RunDownload_Http200Complete_StreamsFileAndPersistsFinalizedMarkerBeforeCompletion()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 10, "happy.mkv", expectedLength: 4);
        var payload = new byte[] { 1, 2, 3, 4 };
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(CreateOkResponse(payload)));
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.Equal(payload, File.ReadAllBytes(request.DestinationPath));
        Assert.False(File.Exists(request.PartialFilePath));
        var history = Assert.Single(store.History);
        Assert.Equal(request.DestinationPath, history.DestinationPath);
        var finalized = store.CheckpointWrites.Single(c => c is { StreamFinalized: true });
        Assert.Equal(4, finalized!.BytesWritten);
        Assert.Equal(4, finalized.StreamIdentity.ContentLength);
        Assert.Null(store.Checkpoint);
    }

    [Fact]
    public async Task RunDownload_Http206Resume_AppendsRangeAndCompletes()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 11, "resume.mkv", expectedLength: 4);
        File.WriteAllBytes(request.PartialFilePath, new byte[] { 1, 2 });
        var store = new FakeOfflineStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request, new OfflineDownloadStreamIdentity(4, "\"etag\""), BytesWritten: 2),
        };
        var sawRange = false;
        var sawIfRange = false;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            sawRange = req.Headers.Range?.Ranges.Any(r => r.From == 2 && r.To is null) == true;
            sawIfRange = req.Headers.TryGetValues("If-Range", out var values) && values.Contains("\"etag\"");
            var content = new ByteArrayContent(new byte[] { 3, 4 });
            content.Headers.TryAddWithoutValidation("Content-Range", "bytes 2-3/4");
            content.Headers.TryAddWithoutValidation("Content-Length", "2");
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
            return Task.FromResult(response);
        });
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Paused));
        await coordinator.ResumeAsync(request.DestinationPath);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.True(sawRange);
        Assert.True(sawIfRange);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(request.DestinationPath));
        Assert.Single(store.History);
        Assert.Null(store.Checkpoint);
    }

    [Fact]
    public async Task RunDownload_PrematureEof_FailsKeepsPartialAndNeverPublishes()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 12, "eof.mkv", expectedLength: 4);
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new StreamContent(new MemoryStream(new byte[] { 1, 2 }));
            content.Headers.TryAddWithoutValidation("Content-Length", "4");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
            return Task.FromResult(response);
        });
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        var row = coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Failed);
        Assert.NotNull(row.Error);
        Assert.False(File.Exists(request.DestinationPath));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(request.PartialFilePath));
        Assert.NotNull(store.Checkpoint);
        Assert.False(store.Checkpoint!.StreamFinalized);
        Assert.Equal(2, store.Checkpoint.BytesWritten);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task RunDownload_EmptyResponse_FailsWithoutPublishing()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 13, "empty.mkv", expectedLength: 4);
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new ByteArrayContent(Array.Empty<byte>());
            content.Headers.ContentLength = 4;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
            return Task.FromResult(response);
        });
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.False(File.Exists(request.DestinationPath));
        Assert.False(File.Exists(request.PartialFilePath));
        Assert.Null(store.Checkpoint);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task RunDownload_ExtraBytes_FailsAndLeavesUnfinalizedCheckpointWithoutPublishing()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 14, "extra.mkv", expectedLength: 4);
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new StreamContent(new FixedChunkStream(new byte[] { 1, 2, 3, 4, 5 }, maxChunk: 4));
            content.Headers.TryAddWithoutValidation("Content-Length", "4");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
            return Task.FromResult(response);
        });
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.False(File.Exists(request.DestinationPath));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(request.PartialFilePath));
        Assert.NotNull(store.Checkpoint);
        Assert.False(store.Checkpoint!.StreamFinalized);
        Assert.Equal(4, store.Checkpoint.BytesWritten);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task RunDownload_ReadError_FailsAndKeepsPartial()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 15, "read-error.mkv", expectedLength: 4);
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new StreamContent(new SideEffectStream(
                new byte[] { 1, 2 }, () => throw new IOException("read failed")));
            content.Headers.TryAddWithoutValidation("Content-Length", "4");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
            return Task.FromResult(response);
        });
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        var row = coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Failed);
        Assert.Contains("read failed", row.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(request.DestinationPath));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(request.PartialFilePath));
        Assert.NotNull(store.Checkpoint);
        Assert.False(store.Checkpoint!.StreamFinalized);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task RunDownload_WhenPartialPathCannotBeOpened_FailsWithoutTouchingPath()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 16, "write-error.mkv", expectedLength: 4);
        Directory.CreateDirectory(request.PartialFilePath);
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(CreateOkResponse(new byte[] { 1, 2, 3, 4 })));
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.True(Directory.Exists(request.PartialFilePath));
        Assert.False(File.Exists(request.DestinationPath));
        Assert.Null(store.Checkpoint);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task CancelAsync_WhileReadingBody_CleansOwnedPartial()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 17, "cancel.mkv", expectedLength: 4);
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new StreamContent(new BlockingReadStream());
            content.Headers.TryAddWithoutValidation("Content-Length", "4");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
            return Task.FromResult(response);
        });
        var store = new FakeOfflineStore();
        using var coordinator = CreateCoordinator(store, new HttpClient(handler));

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => File.Exists(request.PartialFilePath));
        await coordinator.CancelAsync(request.DestinationPath);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Cancelled));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.False(File.Exists(request.PartialFilePath));
        Assert.False(File.Exists(request.DestinationPath));
        Assert.Null(store.Checkpoint);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task Startup_FullLengthPartialWithoutFinalizationMarker_FailsAndKeepsPartial()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 20, "unfinalized.mkv", expectedLength: 4);
        File.WriteAllBytes(request.PartialFilePath, new byte[] { 1, 2, 3, 4 });
        var store = new FakeOfflineStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request, new OfflineDownloadStreamIdentity(4, "\"etag\""), BytesWritten: 4),
        };
        using var coordinator = CreateCoordinator(store, CreateFailingClient());

        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        var row = coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Failed);
        Assert.NotNull(row.Error);
        Assert.False(File.Exists(request.DestinationPath));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(request.PartialFilePath));
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task Startup_FullLengthPartialWithFinalizationMarker_CompletesAndPublishes()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 21, "finalized.mkv", expectedLength: 4);
        var payload = new byte[] { 1, 2, 3, 4 };
        File.WriteAllBytes(request.PartialFilePath, payload);
        var store = new FakeOfflineStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request, new OfflineDownloadStreamIdentity(4, "\"etag\""), BytesWritten: 4, StreamFinalized: true),
        };
        using var coordinator = CreateCoordinator(store, CreateFailingClient());

        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.Equal(payload, File.ReadAllBytes(request.DestinationPath));
        Assert.False(File.Exists(request.PartialFilePath));
        Assert.Single(store.History);
        Assert.Null(store.Checkpoint);
    }

    [Fact]
    public async Task Startup_MatchingDestinationWithoutFinalizationMarker_IsNotMarkedCompleted()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 22, "foreign.mkv", expectedLength: 4);
        var payload = new byte[] { 9, 8, 7, 6 };
        File.WriteAllBytes(request.DestinationPath, payload);
        var store = new FakeOfflineStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request, new OfflineDownloadStreamIdentity(4, "\"etag\""), BytesWritten: 4),
        };
        using var coordinator = CreateCoordinator(store, CreateFailingClient());

        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.Equal(payload, File.ReadAllBytes(request.DestinationPath));
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task Startup_MatchingDestinationWithFinalizationMarker_CompletesWithoutTouchingFile()
    {
        using var dir = new TempDirectory();
        var request = CreateRequest(dir.Path, 23, "moved.mkv", expectedLength: 4);
        var payload = new byte[] { 1, 2, 3, 4 };
        File.WriteAllBytes(request.DestinationPath, payload);
        var store = new FakeOfflineStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request, new OfflineDownloadStreamIdentity(4, "\"etag\""), BytesWritten: 4, StreamFinalized: true),
        };
        using var coordinator = CreateCoordinator(store, CreateFailingClient());

        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
        await WaitUntilAsync(() => !coordinator.HasActiveDownload);

        Assert.Equal(payload, File.ReadAllBytes(request.DestinationPath));
        Assert.Single(store.History);
        Assert.Null(store.Checkpoint);
    }

    private static HttpResponseMessage CreateOkResponse(byte[] payload)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        };
        response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
        response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
        response.Content.Headers.TryAddWithoutValidation("Content-Length", payload.Length.ToString());
        return response;
    }

    private static OfflineDownloadRequest CreateRequest(string destinationDir, int fileId, string displayName, long expectedLength = 4)
    {
        var destinationPath = Path.Combine(destinationDir, SafeFileName.BuildFileName(fileId, displayName));
        return new OfflineDownloadRequest(
            new Uri($"http://127.0.0.1:9/stream/{fileId}"),
            destinationPath,
            expectedLength,
            new OfflineMediaInfo("hash", "Title", null, IsSeries: false, TorrentHash: "hash"));
    }

    private static HttpClient CreateFailingClient()
        => new(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));

    private static OfflineDownloadCoordinator CreateCoordinator(
        FakeOfflineStore store, HttpClient client, FakeSettingsStore? settings = null)
        => new(store, new FakeTorrServerClient(), client, settings ?? new FakeSettingsStore());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > WaitTimeout)
                throw new TimeoutException("Condition was not met within the wait timeout.");
            await Task.Delay(10);
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class SideEffectStream(byte[] data, Action onEnd) : Stream
    {
        private int _position;
        private bool _ended;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadCore(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => ReadCore(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(ReadCore(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(ReadCore(buffer.AsSpan(offset, count)));

        private int ReadCore(Span<byte> buffer)
        {
            if (_position < data.Length)
            {
                var count = Math.Min(buffer.Length, data.Length - _position);
                data.AsSpan(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }
            if (!_ended)
            {
                _ended = true;
                onEnd();
            }
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FixedChunkStream(byte[] data, int maxChunk) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadCore(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => ReadCore(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(ReadCore(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(ReadCore(buffer.AsSpan(offset, count)));

        private int ReadCore(Span<byte> buffer)
        {
            if (_position >= data.Length) return 0;
            var count = Math.Min(Math.Min(buffer.Length, maxChunk), data.Length - _position);
            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeOfflineStore : IOfflineDownloadStore
    {
        public List<OfflineDownloadRequest> Queue { get; } = new();
        public OfflineDownloadCheckpoint? Checkpoint { get; set; }
        public List<OfflineDownloadCheckpoint?> CheckpointWrites { get; } = new();
        public List<OfflineDownloadRecord> History { get; } = new();

        public Task<IReadOnlyList<OfflineDownloadRequest>> LoadQueueAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OfflineDownloadRequest>>(Queue.ToArray());

        public Task SaveQueueAsync(IReadOnlyList<OfflineDownloadRequest> queue, CancellationToken cancellationToken = default)
        {
            Queue.Clear();
            Queue.AddRange(queue);
            return Task.CompletedTask;
        }

        public Task<OfflineDownloadCheckpoint?> LoadCheckpointAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Checkpoint);

        public Task SaveCheckpointAsync(OfflineDownloadCheckpoint? checkpoint, CancellationToken cancellationToken = default)
        {
            CheckpointWrites.Add(checkpoint);
            Checkpoint = checkpoint;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OfflineDownloadRecord>> LoadHistoryAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OfflineDownloadRecord>>(History.ToArray());

        public Task AppendHistoryAsync(OfflineDownloadRecord record, CancellationToken cancellationToken = default)
        {
            History.Add(record);
            return Task.CompletedTask;
        }

        public Task SaveHistoryAsync(IReadOnlyList<OfflineDownloadRecord> records, CancellationToken cancellationToken = default)
        {
            History.Clear();
            History.AddRange(records);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSettingsStore : IAppSettingsStore
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public ValueTask<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_values.TryGetValue(key, out var value) && value is T typed)
                return new ValueTask<T?>(typed);
            return new ValueTask<T?>(default(T));
        }

        public ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            _values[key] = value;
            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _values.Remove(key);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeTorrServerClient : ITorrServerClient
    {
        public Task<IReadOnlyList<NativeTorrent>> ListTorrentsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NativeTorrent> GetTorrentAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NativeTorrent> AddMagnetAsync(string magnet, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveTorrentAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DropTorrentCacheAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TorrServerCacheState> GetCacheStateAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TorrServerSettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateSettingsAsync(TorrServerSettingsSnapshot current, TorrServerSettingsDraft draft, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<NativeTorrent>> UploadTorrentAsync(Stream torrent, string fileName, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateMetadataAsync(string hash, string title, string poster, string category, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Uri? GetStreamUri(NativeTorrent torrent, TorrentFile file) => throw new NotSupportedException();
        public Task<Stream> OpenStreamAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PreloadAsync(string torrentHash, int fileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CheckHealthAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TorrentViewedFile>> GetViewedFilesAsync(string torrentHash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long?> GetStatReadDataBytesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
