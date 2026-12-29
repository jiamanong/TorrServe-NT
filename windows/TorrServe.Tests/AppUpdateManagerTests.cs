using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Windows.Services.AppUpdates;
using Xunit;

namespace TorrServe.Tests;

public sealed class AppUpdateManagerTests
{
    private const string ZipUrl = "https://github.com/jiamanong/TorrServe-NT/releases/download/v1.0.0-beta.5/TorrServe-NT-1.0.0-beta.5-win-x64.zip";
    private const string ChecksumUrl = "https://github.com/jiamanong/TorrServe-NT/releases/download/v1.0.0-beta.5/TorrServe-NT-1.0.0-beta.5-win-x64.zip.sha256";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public List<HttpRequestMessage> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return _handler(request, cancellationToken);
        }
    }

    private sealed class ThrowingContent : HttpContent
    {
        private readonly byte[] _head;
        public ThrowingContent(byte[] head) => _head = head;
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_head);
            await stream.FlushAsync();
            throw new IOException("connection reset");
        }
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] BuildZip(string prefix, IEnumerable<(string Name, byte[] Content)> entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(prefix + name);
                using var output = entry.Open();
                output.Write(content);
            }
        }
        return stream.ToArray();
    }

    private static byte[] BuildValidZip(string version, string? omit = null, params (string Name, byte[] Content)[] extra)
    {
        var entries = new List<(string Name, byte[] Content)>();
        foreach (var required in AppUpdateArchivePolicy.RequiredFiles)
        {
            var name = required.Replace('\\', '/');
            if (omit is not null && string.Equals(name, omit, StringComparison.OrdinalIgnoreCase)) continue;
            entries.Add((name, Encoding.UTF8.GetBytes("stub:" + name)));
        }
        entries.Add(("README.md", Encoding.UTF8.GetBytes("readme")));
        entries.AddRange(extra);
        return BuildZip(AppUpdateArchivePolicy.PackageName(AppSemanticVersion.Parse(version)) + "/", entries);
    }

    private static AppUpdateRelease ReleaseFor(string version, byte[] zipBytes, string? checksumText = null, string? assetDigest = null, long? declaredSize = null)
    {
        var parsed = AppSemanticVersion.Parse(version);
        var checksumBytes = Encoding.UTF8.GetBytes(checksumText ?? $"{Sha256Hex(zipBytes)}  {AppUpdateArchivePolicy.ZipName(parsed)}\n");
        return new AppUpdateRelease(
            Tag: "v" + version,
            Version: parsed,
            Title: "TorrServe NT " + version,
            ReleaseNotes: "Notes for " + version,
            HtmlUrl: new Uri($"https://github.com/jiamanong/TorrServe-NT/releases/tag/v{version}"),
            IsPrerelease: parsed.IsPrerelease,
            PublishedAt: DateTimeOffset.UtcNow,
            ZipAsset: new AppUpdateAsset(AppUpdateArchivePolicy.ZipName(parsed), new Uri(ZipUrl), declaredSize ?? zipBytes.Length, assetDigest),
            ChecksumAsset: new AppUpdateAsset(AppUpdateArchivePolicy.ChecksumName(parsed), new Uri(ChecksumUrl), checksumBytes.Length, null));
    }

    private static AppUpdateManager Manager(TempDirectory dir, HttpMessageHandler handler, Func<string, long>? freeSpace = null, Action<string, AppSemanticVersion>? validate = null, bool defaultValidator = false)
    {
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return new AppUpdateManager(
            client,
            dir.Combine("updates"),
            freeSpace ?? (_ => long.MaxValue),
            defaultValidator ? null : (validate ?? ((_, _) => { })));
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;
        public InlineProgress(Action<T> report) => _report = report;
        public void Report(T value) => _report(value);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string FeedJson(string tag, bool prerelease = true)
    {
        var version = tag.TrimStart('v');
        return $$"""
        [{
          "tag_name": "{{tag}}",
          "name": "TorrServe NT {{version}}",
          "body": "Changes in {{version}}",
          "html_url": "https://github.com/jiamanong/TorrServe-NT/releases/tag/{{tag}}",
          "draft": false,
          "prerelease": {{(prerelease ? "true" : "false")}},
          "assets": [
            { "name": "TorrServe-NT-{{version}}-win-x64.zip", "browser_download_url": "https://github.com/jiamanong/TorrServe-NT/releases/download/{{tag}}/TorrServe-NT-{{version}}-win-x64.zip", "size": 1024 },
            { "name": "TorrServe-NT-{{version}}-win-x64.zip.sha256", "browser_download_url": "https://github.com/jiamanong/TorrServe-NT/releases/download/{{tag}}/TorrServe-NT-{{version}}-win-x64.zip.sha256", "size": 100 }
          ]
        }]
        """;
    }

    [Fact]
    public async Task CheckForUpdateAsync_UsesOfficialApiAndParsesRelease()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, FeedJson("v1.0.0-beta.5"))));
        var manager = Manager(dir, handler);

        var release = await manager.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4"));

        Assert.NotNull(release);
        Assert.Equal("1.0.0-beta.5", release!.Version.ToString());
        var request = Assert.Single(handler.Requests);
        Assert.Equal("api.github.com", request.RequestUri!.Host);
        Assert.Equal("https", request.RequestUri.Scheme);
        Assert.Contains("application/vnd.github+json", request.Headers.Accept.ToString());
        Assert.Contains("TorrServeNT", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task CheckForUpdateAsync_HttpErrorAndRateLimit_AreClassified()
    {
        using var dir = new TempDirectory();
        var serverError = Manager(dir, new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))));
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => serverError.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.ApiUnavailable, ex.Kind);

        var limited = Manager(dir, new StubHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            return Task.FromResult(response);
        }));
        var rate = await Assert.ThrowsAsync<AppUpdateException>(() => limited.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.RateLimited, rate.Kind);

        var tooMany = Manager(dir, new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests))));
        var many = await Assert.ThrowsAsync<AppUpdateException>(() => tooMany.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.RateLimited, many.Kind);
    }

    [Fact]
    public async Task CheckForUpdateAsync_NetworkAndCancellation_AreHandled()
    {
        using var dir = new TempDirectory();
        var offline = Manager(dir, new StubHandler((_, _) => throw new HttpRequestException("dns failure")));
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => offline.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.Network, ex.Kind);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = Manager(dir, new StubHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "[]"));
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelled.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4"), cts.Token));
    }

    [Fact]
    public async Task CheckForUpdateAsync_RedirectToDisallowedHost_IsRejected()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example/releases.json");
                return Task.FromResult(redirect);
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "[]"));
        });
        var manager = Manager(dir, handler);
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.InvalidFeed, ex.Kind);
    }

    [Fact]
    public async Task CheckForUpdateAsync_RedirectLoop_IsCapped()
    {
        using var dir = new TempDirectory();
        var handler = new StubHandler((request, _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = request.RequestUri;
            return Task.FromResult(redirect);
        });
        var manager = Manager(dir, handler);
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.InvalidFeed, ex.Kind);
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task CheckForUpdateAsync_OversizeFeed_IsRejected()
    {
        using var dir = new TempDirectory();
        var huge = "[" + new string(' ', 2 * 1024 * 1024 + 10) + "]";
        var manager = Manager(dir, new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, huge))));
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.CheckForUpdateAsync(AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.InvalidFeed, ex.Kind);
    }

    [Fact]
    public async Task DownloadAndStageAsync_ValidArchive_StagesWithoutExecuting()
    {
        using var dir = new TempDirectory();
        var zip = BuildValidZip("1.0.0-beta.5");
        var release = ReleaseFor("1.0.0-beta.5", zip);
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith(".sha256", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{Sha256Hex(zip)}  {AppUpdateArchivePolicy.ZipName(release.Version)}\n"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
        });
        var manager = Manager(dir, handler);
        var progress = new List<AppUpdateProgress>();

        var staged = await manager.DownloadAndStageAsync(release, new InlineProgress<AppUpdateProgress>(progress.Add));

        var validated = Directory.Exists(staged.PayloadDirectory)
            && File.Exists(Path.Combine(staged.PayloadDirectory, "TorrServe.Windows.exe"))
            && File.Exists(Path.Combine(staged.PayloadDirectory, "Views", "SettingsPage.xbf"))
            && File.Exists(staged.ZipPath)
            && !File.Exists(Path.Combine(staged.PayloadDirectory, "publish"));
        Assert.True(validated);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith(".sha256"));
        Assert.All(handler.Requests, r => Assert.Contains("TorrServeNT", r.Headers.UserAgent.ToString()));
        Assert.True(progress.Count > 0);
    }

    [Fact]
    public async Task DownloadAndStageAsync_ChecksumMismatch_DiscardsStaging()
    {
        using var dir = new TempDirectory();
        var zip = BuildValidZip("1.0.0-beta.5");
        var release = ReleaseFor("1.0.0-beta.5", zip, checksumText: new string('0', 64) + $"  {AppUpdateArchivePolicy.ZipName(AppSemanticVersion.Parse("1.0.0-beta.5"))}\n");
        var handler = new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{new string('0', 64)}  {AppUpdateArchivePolicy.ZipName(release.Version)}\n") })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) }));
        var manager = Manager(dir, handler);

        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.DownloadAndStageAsync(release));

        Assert.Equal(AppUpdateErrorKind.ChecksumMismatch, ex.Kind);
        Assert.False(Directory.Exists(dir.Combine("updates", "staging")) && Directory.EnumerateFileSystemEntries(dir.Combine("updates", "staging")).Any());
    }

    [Fact]
    public async Task DownloadAndStageAsync_AssetDigestDisagreement_IsRejected()
    {
        using var dir = new TempDirectory();
        var zip = BuildValidZip("1.0.0-beta.5");
        var release = ReleaseFor("1.0.0-beta.5", zip, assetDigest: "sha256:" + new string('a', 64));
        var handler = new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Sha256Hex(zip)}  {AppUpdateArchivePolicy.ZipName(release.Version)}\n") })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) }));
        var manager = Manager(dir, handler);

        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.DownloadAndStageAsync(release));
        Assert.Equal(AppUpdateErrorKind.ChecksumMismatch, ex.Kind);
    }

    [Fact]
    public async Task DownloadAndStageAsync_IncompleteOrDroppedStream_IsDownloadInterrupted()
    {
        using var dir = new TempDirectory();
        var zip = BuildValidZip("1.0.0-beta.5");
        var release = ReleaseFor("1.0.0-beta.5", zip);
        var shortHandler = new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Sha256Hex(zip)}  {AppUpdateArchivePolicy.ZipName(release.Version)}\n") })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip[..(zip.Length / 2)]) }));
        var manager = Manager(dir, shortHandler);
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.DownloadAndStageAsync(release));
        Assert.Equal(AppUpdateErrorKind.DownloadInterrupted, ex.Kind);

        var dropHandler = new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Sha256Hex(zip)}  {AppUpdateArchivePolicy.ZipName(release.Version)}\n") })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ThrowingContent(zip[..10]) }));
        var dropManager = Manager(dir, dropHandler);
        var drop = await Assert.ThrowsAsync<AppUpdateException>(() => dropManager.DownloadAndStageAsync(release));
        Assert.Equal(AppUpdateErrorKind.DownloadInterrupted, drop.Kind);
    }

    [Fact]
    public async Task DownloadAndStageAsync_InsufficientSpaceAndOversizeAsset_AreRejectedBeforeDownload()
    {
        using var dir = new TempDirectory();
        var zip = BuildValidZip("1.0.0-beta.5");
        var release = ReleaseFor("1.0.0-beta.5", zip);
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("no request expected"));
        var noSpace = Manager(dir, handler, freeSpace: _ => 0);
        var space = await Assert.ThrowsAsync<AppUpdateException>(() => noSpace.DownloadAndStageAsync(release));
        Assert.Equal(AppUpdateErrorKind.InsufficientSpace, space.Kind);

        var huge = ReleaseFor("1.0.0-beta.5", zip, declaredSize: AppUpdateArchivePolicy.MaxZipBytes + 1);
        var manager = Manager(dir, handler);
        var oversize = await Assert.ThrowsAsync<AppUpdateException>(() => manager.DownloadAndStageAsync(huge));
        Assert.Equal(AppUpdateErrorKind.InvalidFeed, oversize.Kind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DownloadAndStageAsync_CorruptZipWithMatchingChecksum_IsInvalidArchive()
    {
        using var dir = new TempDirectory();
        var corrupt = Encoding.UTF8.GetBytes("not a zip archive");
        var release = ReleaseFor("1.0.0-beta.5", corrupt);
        var handler = new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Sha256Hex(corrupt)}  {AppUpdateArchivePolicy.ZipName(release.Version)}\n") })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt) }));
        var manager = Manager(dir, handler);

        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.DownloadAndStageAsync(release));
        Assert.Equal(AppUpdateErrorKind.InvalidArchive, ex.Kind);
    }

    [Fact]
    public async Task DownloadAndStageAsync_DefaultExecutableValidator_RejectsNonPeStub()
    {
        using var dir = new TempDirectory();
        var zip = BuildValidZip("1.0.0-beta.5");
        var release = ReleaseFor("1.0.0-beta.5", zip);
        var handler = new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Sha256Hex(zip)}  {AppUpdateArchivePolicy.ZipName(release.Version)}\n") })
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) }));
        var manager = Manager(dir, handler, defaultValidator: true);

        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => manager.DownloadAndStageAsync(release));
        Assert.Equal(AppUpdateErrorKind.InvalidArchive, ex.Kind);
    }

    [Theory]
    [InlineData("ABCdef0123456789abcDEF0123456789abcdef0123456789ABCDEF0123456789  package.zip", true)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789 *package.zip", true)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789  other.zip", false)]
    [InlineData("sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789  package.zip", false)]
    [InlineData("", false)]
    [InlineData("not-a-hash  package.zip", false)]
    public void ParseChecksumFile_ValidatesHashAndArchiveName(string content, bool valid)
    {
        if (valid)
        {
            var parsed = AppUpdateManager.ParseChecksumFile(content, "package.zip");
            Assert.Equal(64, parsed.Length);
            Assert.Equal(parsed.ToLowerInvariant(), parsed);
        }
        else
        {
            var ex = Assert.Throws<AppUpdateException>(() => AppUpdateManager.ParseChecksumFile(content, "package.zip"));
            Assert.Equal(AppUpdateErrorKind.ChecksumMismatch, ex.Kind);
        }
    }

    [Fact]
    public void ValidateAssetDigest_CrossChecksSha256DigestWhenPresent()
    {
        var hash = new string('b', 64);
        AppUpdateManager.ValidateAssetDigest(null, hash);
        AppUpdateManager.ValidateAssetDigest("sha256:" + hash.ToUpperInvariant(), hash);
        Assert.Equal(AppUpdateErrorKind.ChecksumMismatch,
            Assert.Throws<AppUpdateException>(() => AppUpdateManager.ValidateAssetDigest("sha512:" + hash, hash)).Kind);
        Assert.Equal(AppUpdateErrorKind.ChecksumMismatch,
            Assert.Throws<AppUpdateException>(() => AppUpdateManager.ValidateAssetDigest("sha256:" + new string('c', 64), hash)).Kind);
    }

    [Theory]
    [InlineData("missing-required")]
    [InlineData("wrong-prefix")]
    [InlineData("traversal")]
    [InlineData("backslash")]
    [InlineData("symlink")]
    [InlineData("pdb")]
    [InlineData("envfile")]
    [InlineData("duplicate")]
    [InlineData("empty")]
    public async Task Extractor_RejectsUnsafeArchives(string scenario)
    {
        using var dir = new TempDirectory();
        var version = AppSemanticVersion.Parse("1.0.0-beta.5");
        var prefix = AppUpdateArchivePolicy.PackageName(version) + "/";
        byte[] zip;
        switch (scenario)
        {
            case "missing-required":
                zip = BuildValidZip("1.0.0-beta.5", omit: "TorrServe.Windows.pri");
                break;
            case "wrong-prefix":
                zip = BuildZip("OtherFolder/", AppUpdateArchivePolicy.RequiredFiles.Select(f => (f.Replace('\\', '/'), new byte[] { 1 })));
                break;
            case "traversal":
                zip = BuildZip(prefix, AppUpdateArchivePolicy.RequiredFiles.Select(f => (f.Replace('\\', '/'), new byte[] { 1 }))
                    .Append(("../evil.txt", new byte[] { 2 })));
                break;
            case "backslash":
                zip = BuildValidZip("1.0.0-beta.5", extra: ("Views\\Extra.xbf", new byte[] { 1 }));
                break;
            case "symlink":
                zip = BuildSymlinkZip(prefix);
                break;
            case "pdb":
                zip = BuildValidZip("1.0.0-beta.5", extra: ("TorrServe.Windows.pdb", new byte[] { 1 }));
                break;
            case "envfile":
                zip = BuildValidZip("1.0.0-beta.5", extra: (".env.local", new byte[] { 1 }));
                break;
            case "duplicate":
                zip = BuildDuplicateZip(prefix);
                break;
            default:
                zip = BuildZip(prefix, Array.Empty<(string, byte[])>());
                break;
        }
        var zipPath = dir.Combine("archive.zip");
        await File.WriteAllBytesAsync(zipPath, zip);

        var ex = await Assert.ThrowsAsync<AppUpdateException>(() =>
            AppUpdateArchiveExtractor.ExtractValidatedAsync(zipPath, dir.Combine("payload"), version));
        Assert.Equal(AppUpdateErrorKind.InvalidArchive, ex.Kind);
    }

    private static byte[] BuildSymlinkZip(string prefix)
    {
        var entries = AppUpdateArchivePolicy.RequiredFiles.Select(f => (f.Replace('\\', '/'), new byte[] { 1 })).ToList();
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var output = archive.CreateEntry(prefix + name).Open();
                output.Write(content);
            }
            var link = archive.CreateEntry(prefix + "link");
            link.ExternalAttributes = unchecked((int)(0xA000u << 16));
            using var linkOutput = link.Open();
            linkOutput.Write(new byte[] { 1 });
        }
        return stream.ToArray();
    }

    private static byte[] BuildDuplicateZip(string prefix)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var required in AppUpdateArchivePolicy.RequiredFiles)
            {
                var name = required.Replace('\\', '/');
                using var output = archive.CreateEntry(prefix + name).Open();
                output.Write(new byte[] { 1 });
            }
            using (var duplicate = archive.CreateEntry(prefix + "README.md").Open()) duplicate.Write(new byte[] { 1 });
            using (var duplicate2 = archive.CreateEntry(prefix + "README.md").Open()) duplicate2.Write(new byte[] { 2 });
        }
        return stream.ToArray();
    }
}
