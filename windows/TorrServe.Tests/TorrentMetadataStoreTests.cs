using System;
using Microsoft.Extensions.DependencyInjection;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services;
using TorrServe.Core.Services.TorrentMetainfo;
using Xunit;

namespace TorrServe.Tests;

public sealed class TorrentMetadataStoreTests
{
    [Fact]
    public async Task SaveAndLoad_RoundTripsByInfoHash()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var saved = await store.SaveAsync(fixture.TorrentBytes);
        Assert.NotNull(saved);
        Assert.Equal(fixture.Metadata.InfoHash, saved!.InfoHash);
        var storedPath = store.GetPath(fixture.Metadata.InfoHash);
        Assert.True(File.Exists(storedPath));
        Assert.Equal(fixture.TorrentBytes, await File.ReadAllBytesAsync(storedPath));

        var loaded = await store.LoadAsync(fixture.Metadata.InfoHash);
        Assert.NotNull(loaded);
        Assert.Equal(fixture.Metadata.InfoHash, loaded!.InfoHash);
        Assert.Equal(fixture.Metadata.Files.Count, loaded.Files.Count);

        var loadedUpper = await store.LoadAsync(fixture.Metadata.InfoHash.ToUpperInvariant());
        Assert.NotNull(loadedUpper);
        Assert.Equal(fixture.Metadata.InfoHash, loadedUpper!.InfoHash);
    }

    [Fact]
    public async Task Save_RejectsMalformedAndV2()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        Assert.Null(await store.SaveAsync(Array.Empty<byte>()));
        Assert.Null(await store.SaveAsync(Encoding.ASCII.GetBytes("not-bencode")));
        var v2Info = BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])),
            ("meta version", BencodeTest.Int(2)));
        var v2 = BencodeTest.Dict(("info", v2Info));
        Assert.Null(await store.SaveAsync(v2));
        Assert.False(Directory.Exists(dir.Path) && Directory.EnumerateFiles(dir.Path).Any());
    }

    [Fact]
    public async Task Load_MissingOrInvalidHash_ReturnsNull()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        Assert.Null(await store.LoadAsync(null));
        Assert.Null(await store.LoadAsync("not-a-hash"));
        Assert.Null(await store.LoadAsync(new string('a', 40)));
    }

    [Fact]
    public async Task Load_CorruptFile_IsQuarantinedNotDeleted()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var hash = new string('b', 40);
        Directory.CreateDirectory(dir.Path);
        var path = store.GetPath(hash);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("corrupt"));
        var loaded = await store.LoadAsync(hash);
        Assert.Null(loaded);
        Assert.False(File.Exists(path));
        var quarantined = Directory.GetFiles(dir.Path, "*.corrupt-*");
        Assert.Single(quarantined);
        Assert.Equal(Encoding.UTF8.GetBytes("corrupt"), await File.ReadAllBytesAsync(quarantined[0]));
    }

    [Fact]
    public async Task Load_FileNamedForDifferentHash_IsQuarantined()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var f01 = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var wrongHash = new string('c', 40);
        Directory.CreateDirectory(dir.Path);
        await File.WriteAllBytesAsync(store.GetPath(wrongHash), f01.TorrentBytes);
        Assert.Null(await store.LoadAsync(wrongHash));
        Assert.Single(Directory.GetFiles(dir.Path, "*.corrupt-*"));
    }

    [Fact]
    public async Task ConcurrentSavesAndLoads_AreSerializedAndAtomic()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var saves = Enumerable.Range(0, 8).Select(_ => store.SaveAsync(fixture.TorrentBytes));
        var results = await Task.WhenAll(saves);
        Assert.All(results, result => Assert.NotNull(result));
        var loads = Enumerable.Range(0, 8).Select(_ => store.LoadAsync(fixture.Metadata.InfoHash));
        var loaded = await Task.WhenAll(loads);
        Assert.All(loaded, meta => Assert.Equal(fixture.Metadata.InfoHash, meta!.InfoHash));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseJson;
        public byte[]? RequestBody { get; private set; }

        public CapturingHandler(string responseJson) => _responseJson = responseJson;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null
                ? Array.Empty<byte>()
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0) return true;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    }

    [Fact]
    public async Task TypedHttpClientRegistration_InjectsMetadataStoreIntoProductionClient()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var handler = new CapturingHandler($"[{{\"hash\":\"{fixture.Metadata.InfoHash}\",\"file_stats\":[]}}]");
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddHttpClient<TorrServe.Core.Abstractions.ITorrServerClient, TorrServerHttpClient>(http =>
            {
                http.BaseAddress = new Uri("http://127.0.0.1:8090/");
                http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<TorrServe.Core.Abstractions.ITorrServerClient>();
        using var upload = new MemoryStream(fixture.TorrentBytes);
        var response = await client.UploadTorrentAsync(upload, "single.torrent");
        Assert.Single(response);
        Assert.Equal(fixture.TorrentBytes, await File.ReadAllBytesAsync(store.GetPath(fixture.Metadata.InfoHash)));
    }

    [Fact]
    public async Task UploadTorrentAsync_CapturesRawBytesBeforeUploadAndSendsFullPayload()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var handler = new CapturingHandler($"[{{\"hash\":\"{fixture.Metadata.InfoHash}\",\"file_stats\":[]}}]");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8090/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var client = new TorrServerHttpClient(httpClient, metadataStore: store);
        using var upload = new MemoryStream(fixture.TorrentBytes);
        var response = await client.UploadTorrentAsync(upload, "single.torrent");
        Assert.Single(response);
        Assert.Equal(fixture.Metadata.InfoHash, response[0].Hash);

        var stored = await File.ReadAllBytesAsync(store.GetPath(fixture.Metadata.InfoHash));
        Assert.Equal(fixture.TorrentBytes, stored);
        Assert.NotNull(handler.RequestBody);
        Assert.True(ContainsSequence(handler.RequestBody!, fixture.TorrentBytes), "upload body must contain the complete raw .torrent");
    }

    [Fact]
    public async Task UploadTorrentAsync_InvalidTorrent_StillUploadsButIsNotStored()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var payload = Encoding.UTF8.GetBytes("not a torrent");
        var handler = new CapturingHandler("[{\"hash\":\"\",\"file_stats\":[]}]");
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8090/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var client = new TorrServerHttpClient(httpClient, metadataStore: store);
        using var upload = new MemoryStream(payload);
        var response = await client.UploadTorrentAsync(upload, "bad.torrent");
        Assert.Single(response);
        Assert.True(ContainsSequence(handler.RequestBody!, payload));
        Assert.False(Directory.Exists(dir.Path) && Directory.EnumerateFiles(dir.Path).Any());
    }
}
