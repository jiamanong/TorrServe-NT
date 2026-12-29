using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// PM-006/PM-023: download hardening regression for the shared binary manager:
/// release/tag agreement, digest and size limits, download-host allowlist and
/// redirect cap, PE x64 validation, checksum mismatch, binary version probe,
/// and the stable-older-release discovery filters used by Downgrade MatriX.
/// All network traffic is answered by an in-memory stub handler.
/// </summary>
public sealed class TorrServerBinaryManagerHardeningTests
{
    private const string AssetName = "TorrServer-windows-amd64.exe";
    private const string ValidDigest =
        "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly Uri AllowedAssetUri =
        new("https://github.com/YouROK/TorrServer/releases/download/MatriX.140/TorrServer-windows-amd64.exe");

    [Fact]
    public async Task DownloadVersion_TagMismatch_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson("MatriX.140")));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.141"));

        Assert.Contains("different TorrServer release", error.Message);
        Assert.DoesNotContain(handler.Requests, uri => uri.Host == "github.com");
    }

    [Fact]
    public async Task DownloadVersion_InvalidVersionTag_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson("nightly-build")));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("nightly-build"));

        Assert.Contains("invalid version tag", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_MissingWindowsAsset_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson("MatriX.140", assetName: "TorrServer-darwin-amd64")));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<FileNotFoundException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains(AssetName, error.Message);
    }

    [Fact]
    public async Task DownloadVersion_TooSmallAsset_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson("MatriX.140", size: 16)));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("unexpectedly small", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_TooLargeAsset_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson("MatriX.140", size: 200L * 1024 * 1024 + 1)));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("too large", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("md5:abc")]
    [InlineData("sha256:short")]
    public async Task DownloadVersion_InvalidDigest_IsRejected(string? digest)
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson("MatriX.140", digest: digest)));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("valid SHA-256 digest", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_DisallowedHost_IsRejectedBeforeDownload()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson(
            "MatriX.140", assetUrl: "https://evil.example/TorrServer-windows-amd64.exe")));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("download URL is not allowed", error.Message);
        Assert.All(handler.Requests, uri => Assert.Equal("api.github.com", uri.Host));
    }

    [Fact]
    public async Task DownloadVersion_InsecureHttpAssetUrl_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => Json(ReleaseJson(
            "MatriX.140", assetUrl: "http://github.com/YouROK/TorrServer/releases/download/MatriX.140/TorrServer-windows-amd64.exe")));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("download URL is not allowed", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_RedirectCap_IsEnforced()
    {
        using var dir = new TempDirectory();
        var next = new Uri("https://github.com/YouROK/TorrServer/releases/download/MatriX.140/next.exe");
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com") return Json(ReleaseJson("MatriX.140"));
            return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = next } };
        });
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("redirected too many times", error.Message);
        Assert.Equal(6, handler.Requests.Count(uri => uri.Host == "github.com"));
    }

    [Fact]
    public async Task DownloadVersion_RedirectToDisallowedHost_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com") return Json(ReleaseJson("MatriX.140"));
            return new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://evil.example/file.exe") },
            };
        });
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("download URL is not allowed", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_NonPeBody_IsRejected()
    {
        using var dir = new TempDirectory();
        var body = new byte[256];
        Array.Fill(body, (byte)'A');
        var manager = CreateDownloadManager(dir, body, Sha256Digest(body));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("not a Windows executable", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_WrongArchitecture_IsRejected()
    {
        using var dir = new TempDirectory();
        var body = FakePe(machine: 0x014c);
        var manager = CreateDownloadManager(dir, body, Sha256Digest(body));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("not a Windows x64 build", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_ChecksumMismatch_IsRejected()
    {
        using var dir = new TempDirectory();
        var body = FakePe(machine: 0x8664);
        var wrongDigest = Sha256Digest(Encoding.ASCII.GetBytes("different bytes"));
        var manager = CreateDownloadManager(dir, body, wrongDigest);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("checksum does not match", error.Message);
    }

    [Fact]
    public async Task DownloadVersion_ProbedBinaryVersionMismatch_IsRejected()
    {
        var wherePath = Path.Combine(Environment.SystemDirectory, "where.exe");
        Assert.True(File.Exists(wherePath), wherePath);
        var body = await File.ReadAllBytesAsync(wherePath);
        using var dir = new TempDirectory();
        var manager = CreateDownloadManager(dir, body, Sha256Digest(body));

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadVersionAsync("MatriX.140"));

        Assert.Contains("did not match its release tag", error.Message);
    }

    [Fact]
    public async Task GetDowngrades_FiltersDraftPrereleaseNewerSmallAndMissingAsset_AndSorts()
    {
        using var dir = new TempDirectory();
        var installed = dir.Combine("torrserver-150.bat");
        File.WriteAllText(installed, "@echo off\r\necho MatriX.150\r\n");
        var releases = "[" + string.Join(",", new[]
        {
            ReleaseJson("MatriX.160", size: 64),
            ReleaseJson("MatriX.150", size: 64),
            ReleaseJson("MatriX.145", size: 64),
            ReleaseJson("MatriX.140", size: 64),
            ReleaseJson("MatriX.140", size: 64),
            ReleaseJson("MatriX.130", size: 64, prerelease: true),
            ReleaseJson("MatriX.120", size: 64, draft: true),
            ReleaseJson("MatriX.110", size: 32),
            ReleaseJson("MatriX.100", size: 64, assetName: "TorrServer-darwin-amd64"),
        }) + "]";
        var handler = new StubHandler(_ => Json(releases));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var result = await manager.GetDowngradesAsync(installed);

        Assert.Equal(["MatriX.145", "MatriX.140"], result.Select(item => item.Version).ToArray());
        Assert.Equal(["MatriX.145", "MatriX.140"], result.Select(item => item.TagName).ToArray());
    }

    [Fact]
    public async Task GetDowngrades_WhenInstalledVersionUnavailable_ReturnsEmptyWithoutNetwork()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler(_ => throw new InvalidOperationException("no request expected"));
        var manager = new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));

        var result = await manager.GetDowngradesAsync(dir.Combine("missing.exe"));

        Assert.Empty(result);
        Assert.Empty(handler.Requests);
    }

    private static TorrServerBinaryManager CreateDownloadManager(
        TempDirectory dir, byte[] body, string digest)
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
                return Json(ReleaseJson("MatriX.140", size: body.Length, digest: digest));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        });
        return new TorrServerBinaryManager(new HttpClient(handler), dir.Combine("versions"));
    }

    private static string ReleaseJson(
        string tag,
        string? assetUrl = null,
        long size = 256,
        string? digest = ValidDigest,
        bool draft = false,
        bool prerelease = false,
        string assetName = AssetName)
    {
        var payload = new Dictionary<string, object?>
        {
            ["tag_name"] = tag,
            ["html_url"] = $"https://github.com/YouROK/TorrServer/releases/tag/{tag}",
            ["draft"] = draft,
            ["prerelease"] = prerelease,
            ["assets"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = assetName,
                    ["browser_download_url"] = assetUrl ?? AllowedAssetUri.AbsoluteUri,
                    ["size"] = size,
                    ["digest"] = digest,
                },
            },
        };
        return JsonSerializer.Serialize(payload);
    }

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string Sha256Digest(byte[] data)
        => "sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] FakePe(ushort machine, int length = 256)
    {
        var bytes = new byte[length];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(64).CopyTo(bytes, 0x3c);
        bytes[64] = (byte)'P';
        bytes[65] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(bytes, 68);
        return bytes;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(_handler(request));
        }
    }
}
