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
using TorrServe.Core.Services.TorrentMetainfo;
using TorrServe.Windows.Services;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

public sealed class OfflineDownloadContentVerificationTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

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

    private static OfflineDownloadRequest RequestFor(
        string destinationDir, TorrentFixture fixture, int fileIndex, bool includeTorrentPath = true)
    {
        var file = fixture.Metadata.Files[fileIndex];
        var destinationPath = Path.Combine(destinationDir, SafeFileName.BuildFileName(file.Index + 1, Path.GetFileName(file.FullPath)));
        return new OfflineDownloadRequest(
            new Uri($"http://127.0.0.1:9/stream/{file.Index + 1}"),
            destinationPath,
            file.Length,
            new OfflineMediaInfo(fixture.Metadata.InfoHash, "Title", null, IsSeries: false, TorrentHash: fixture.Metadata.InfoHash),
            HasExpectedLength: true,
            TorrentFilePath: includeTorrentPath ? file.FullPath : null);
    }

    private static HttpResponseMessage OkResponse(byte[] payload)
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

    private static HttpClient ClientReturning(Func<byte[]> payloadFactory)
        => new(new StubHandler((_, _) => Task.FromResult(OkResponse(payloadFactory()))));

    [Fact]
    public async Task RunDownload_StrictVerifiableFile_CompletesVerified()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        await metadataStore.SaveAsync(fixture.TorrentBytes);
        var request = RequestFor(dir.Path, fixture, 0);
        var store = new FakeStore();
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore);

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => store.History.Count == 1 && coordinator.Rows.Any(row => row.Status == OfflineDownloadStatus.Completed));

        var record = store.History[0];
        Assert.Equal(OfflineContentVerification.Verified, record.ContentVerification);
        Assert.True(record.ContentVerified);
        Assert.Equal(20000, record.VerifiedFileLength);
        Assert.NotNull(record.VerifiedLastWriteTimeUtcTicks);
        Assert.Equal("single.bin", record.TorrentFilePath);
        Assert.Null(store.Checkpoint);
        Assert.True(File.Exists(request.DestinationPath));
        Assert.Equal(fixture.FileData[0], await File.ReadAllBytesAsync(request.DestinationPath));
        var row = coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Completed);
        Assert.Equal(OfflineContentVerification.Verified, row.ContentVerification);
    }

    [Fact]
    public async Task RunDownload_CorruptedPiece_FailsClosed_DeletesPartial_ThenRetryVerifies()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        await metadataStore.SaveAsync(fixture.TorrentBytes);
        var corrupt = (byte[])fixture.FileData[0].Clone();
        corrupt[5] ^= 0xFF;
        var attempt = 0;
        var client = new HttpClient(new StubHandler((_, _) =>
        {
            attempt++;
            var payload = attempt == 1 ? corrupt : fixture.FileData[0];
            return Task.FromResult(OkResponse((byte[])payload.Clone()));
        }));
        var request = RequestFor(dir.Path, fixture, 0);
        var store = new FakeStore();
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), client, new FakeSettings(), metadataStore);

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => coordinator.Rows.Any(row => row.Status == OfflineDownloadStatus.Failed && row.Error is not null));

        Assert.Empty(store.History);
        Assert.Null(store.Checkpoint);
        Assert.False(File.Exists(request.PartialFilePath));
        Assert.False(File.Exists(request.DestinationPath));
        var failedRow = coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Failed);
        Assert.Equal(OfflineContentVerification.Failed, failedRow.ContentVerification);

        await coordinator.RetryAsync(request.DestinationPath);
        await WaitUntilAsync(() => store.History.Count == 1 && coordinator.Rows.Any(row => row.Status == OfflineDownloadStatus.Completed));
        Assert.Equal(2, attempt);
        Assert.Equal(OfflineContentVerification.Verified, store.History[0].ContentVerification);
        Assert.Equal(fixture.FileData[0], await File.ReadAllBytesAsync(request.DestinationPath));
    }

    [Fact]
    public async Task RunDownload_BoundaryFile_CompletesUnverified()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildMulti("F02-multi-two", "two",
            new FixtureFileSpec("b_part.bin", 8000),
            new FixtureFileSpec("a_part.bin", 22000));
        await metadataStore.SaveAsync(fixture.TorrentBytes);
        var index = fixture.FullPaths.ToList().IndexOf("two/a_part.bin");
        var request = RequestFor(dir.Path, fixture, index);
        var store = new FakeStore();
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[index]), new FakeSettings(), metadataStore);

        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => store.History.Count == 1 && coordinator.Rows.Any(row => row.Status == OfflineDownloadStatus.Completed));

        Assert.Equal(OfflineContentVerification.Unverified, store.History[0].ContentVerification);
        Assert.False(store.History[0].ContentVerified);
        Assert.Null(store.History[0].VerifiedFileLength);
        Assert.True(File.Exists(request.DestinationPath));
    }

    [Fact]
    public async Task RunDownload_MissingMetadataOrLegacyRequest_CompletesUnverified()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);

        var requestMissingMetadata = RequestFor(dir.Path, fixture, 0);
        var store = new FakeStore();
        using (var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore))
        {
            await coordinator.EnqueueAsync(requestMissingMetadata);
            await WaitUntilAsync(() => store.History.Count == 1);
            Assert.Equal(OfflineContentVerification.Unverified, store.History[0].ContentVerification);
        }

        await metadataStore.SaveAsync(fixture.TorrentBytes);
        var legacyRequest = RequestFor(dir.Path, fixture, 0, includeTorrentPath: false)
            with { DestinationPath = Path.Combine(dir.Path, "legacy", SafeFileName.BuildFileName(1, "single.bin")) };
        var legacyStore = new FakeStore();
        using (var coordinator = new OfflineDownloadCoordinator(
            legacyStore, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore))
        {
            await coordinator.EnqueueAsync(legacyRequest);
            await WaitUntilAsync(() => legacyStore.History.Count == 1);
            Assert.Equal(OfflineContentVerification.Unverified, legacyStore.History[0].ContentVerification);
        }
    }

    [Fact]
    public async Task RunDownload_WithoutMetadataStore_CompletesUnverified()
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var request = RequestFor(dir.Path, fixture, 0);
        var store = new FakeStore();
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore: null);
        await coordinator.EnqueueAsync(request);
        await WaitUntilAsync(() => store.History.Count == 1);
        Assert.Equal(OfflineContentVerification.Unverified, store.History[0].ContentVerification);
    }

    [Fact]
    public async Task Reconcile_LegacyFinalizedCheckpointWithMetadata_RevalidatesToVerified()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        await metadataStore.SaveAsync(fixture.TorrentBytes);
        var request = RequestFor(dir.Path, fixture, 0);
        await File.WriteAllBytesAsync(request.DestinationPath, fixture.FileData[0]);
        var store = new FakeStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request,
                new OfflineDownloadStreamIdentity(20000, "\"etag\""),
                BytesWritten: 20000,
                StreamFinalized: true),
        };
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore);
        await WaitUntilAsync(() => store.History.Count == 1 && coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
        Assert.Equal(OfflineContentVerification.Verified, store.History[0].ContentVerification);
        Assert.Null(store.Checkpoint);
        Assert.Equal(OfflineContentVerification.Verified, coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Completed).ContentVerification);
    }

    [Fact]
    public async Task Reconcile_FinalizedPartialWithMetadata_MovesAndCompletesVerified()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        await metadataStore.SaveAsync(fixture.TorrentBytes);
        var request = RequestFor(dir.Path, fixture, 0);
        await File.WriteAllBytesAsync(request.PartialFilePath, fixture.FileData[0]);
        var store = new FakeStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request,
                new OfflineDownloadStreamIdentity(20000, "\"etag\""),
                BytesWritten: 20000,
                StreamFinalized: true),
        };
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore);
        await WaitUntilAsync(() => store.History.Count == 1 && coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
        Assert.Equal(OfflineContentVerification.Verified, store.History[0].ContentVerification);
        Assert.True(store.History[0].ContentVerified);
        Assert.True(File.Exists(request.DestinationPath));
        Assert.False(File.Exists(request.PartialFilePath));
        Assert.Equal(OfflineContentVerification.Verified, coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Completed).ContentVerification);
    }

    [Fact]
    public async Task Reconcile_StaleVerifiedMarkerOnCorruptPartial_IsFailedNotPromoted()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        await metadataStore.SaveAsync(fixture.TorrentBytes);
        var request = RequestFor(dir.Path, fixture, 0);
        var corrupt = (byte[])fixture.FileData[0].Clone();
        corrupt[17000] ^= 0x01;
        await File.WriteAllBytesAsync(request.PartialFilePath, corrupt);
        var store = new FakeStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request,
                new OfflineDownloadStreamIdentity(20000, "\"etag\""),
                BytesWritten: 20000,
                StreamFinalized: true,
                ContentVerification: OfflineContentVerification.Verified,
                VerifiedFileLength: 20000,
                VerifiedLastWriteTimeUtcTicks: 123),
        };
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore);
        await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Failed));
        Assert.Empty(store.History);
        Assert.False(File.Exists(request.DestinationPath));
        Assert.Equal(OfflineContentVerification.Failed, coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Failed).ContentVerification);
    }

    [Fact]
    public async Task Reconcile_StaleVerifiedMarkerWithoutMetadata_BecomesUnverified()
    {
        using var dir = new TempDirectory();
        var metadataStore = new TorrentMetadataStore(Path.Combine(dir.Path, "Torrents"));
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var request = RequestFor(dir.Path, fixture, 0);
        await File.WriteAllBytesAsync(request.PartialFilePath, fixture.FileData[0]);
        var store = new FakeStore
        {
            Checkpoint = new OfflineDownloadCheckpoint(
                request,
                new OfflineDownloadStreamIdentity(20000, "\"etag\""),
                BytesWritten: 20000,
                StreamFinalized: true,
                ContentVerification: OfflineContentVerification.Verified,
                VerifiedFileLength: 20000,
                VerifiedLastWriteTimeUtcTicks: 123),
        };
        using var coordinator = new OfflineDownloadCoordinator(
            store, new FakeClient(), ClientReturning(() => fixture.FileData[0]), new FakeSettings(), metadataStore);
        await WaitUntilAsync(() => store.History.Count == 1);
        Assert.Equal(OfflineContentVerification.Unverified, store.History[0].ContentVerification);
        Assert.False(store.History[0].ContentVerified);
        Assert.True(File.Exists(request.DestinationPath));
    }

    [Fact]
    public async Task HistoryImport_FileChangedAfterVerified_IsDowngradedToUnverified()
    {
        using var dir = new TempDirectory();
        var historyPath = Path.Combine(dir.Path, "offline-history.json");
        var store = new JsonOfflineDownloadStore(
            Path.Combine(dir.Path, "offline-queue.json"),
            Path.Combine(dir.Path, "offline-checkpoint.json"),
            historyPath);
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var destination = Path.Combine(dir.Path, "1_single.bin");
        await File.WriteAllBytesAsync(destination, fixture.FileData[0]);
        var info = new FileInfo(destination);
        var record = new OfflineDownloadRecord(
            new Uri("http://127.0.0.1:9/stream/1"),
            destination,
            20000,
            DateTimeOffset.UtcNow,
            new OfflineMediaInfo(fixture.Metadata.InfoHash, "Title", null, false, fixture.Metadata.InfoHash),
            TorrentFilePath: "single.bin",
            ContentVerification: OfflineContentVerification.Verified,
            VerifiedFileLength: 20000,
            VerifiedLastWriteTimeUtcTicks: info.LastWriteTimeUtc.Ticks);
        await store.AppendHistoryAsync(record);

        using (var coordinator = new OfflineDownloadCoordinator(store, new FakeClient(), new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))), new FakeSettings()))
        {
            await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
            Assert.Equal(OfflineContentVerification.Verified, coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Completed).ContentVerification);
        }

        // Same-length byte change followed by new coordinator (restart).
        var modified = (byte[])fixture.FileData[0].Clone();
        modified[100] ^= 0x7F;
        await File.WriteAllBytesAsync(destination, modified);
        var store2 = new JsonOfflineDownloadStore(
            Path.Combine(dir.Path, "offline-queue.json"),
            Path.Combine(dir.Path, "offline-checkpoint.json"),
            historyPath);
        using (var coordinator = new OfflineDownloadCoordinator(store2, new FakeClient(), new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))), new FakeSettings()))
        {
            await WaitUntilAsync(() => coordinator.Rows.Any(r => r.Status == OfflineDownloadStatus.Completed));
            Assert.Equal(OfflineContentVerification.Unverified, coordinator.Rows.Single(r => r.Status == OfflineDownloadStatus.Completed).ContentVerification);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class FakeStore : IOfflineDownloadStore
    {
        public List<OfflineDownloadRequest> Queue { get; } = new();
        public OfflineDownloadCheckpoint? Checkpoint { get; set; }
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

    private sealed class FakeSettings : IAppSettingsStore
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

    private sealed class FakeClient : ITorrServerClient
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
