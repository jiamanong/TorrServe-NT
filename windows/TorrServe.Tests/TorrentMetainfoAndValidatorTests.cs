using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using TorrServe.Core.Models;
using TorrServe.Core.Services.TorrentMetainfo;
using Xunit;
using Xunit.Abstractions;

namespace TorrServe.Tests;

public sealed class TorrentMetainfoAndValidatorTests
{
    private readonly ITestOutputHelper _output;

    public TorrentMetainfoAndValidatorTests(ITestOutputHelper output) => _output = output;

    private static string WriteFile(TempDirectory dir, string name, byte[] bytes)
    {
        var path = dir.Combine(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] ValidInfoV1(int length = 4)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++) data[i] = (byte)(i + 1);
        var piece = SHA1.HashData(data);
        return BencodeTest.Dict(
            ("length", BencodeTest.Int(length)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(piece)));
    }

    [Fact]
    public void PhaseA0Fixtures_ReproduceExpectedInfoHashes()
    {
        var fixtures = TorrentFixtureBuilder.CreatePhaseA0Fixtures();
        Assert.Equal(10, fixtures.Count);
        foreach (var fixture in fixtures)
        {
            Assert.Equal(TorrentFixtureBuilder.ExpectedInfoHashes[fixture.FixtureId], fixture.Metadata.InfoHash);
        }
    }

    [Fact]
    public async Task PhaseA0Fixtures_StrictA0_VerifiesOnlyFullyCoveredFiles()
    {
        using var dir = new TempDirectory();
        var fixtures = TorrentFixtureBuilder.CreatePhaseA0Fixtures();
        var verified = 0;
        var unverified = 0;
        var failed = 0;
        foreach (var fixture in fixtures)
        {
            for (var i = 0; i < fixture.FileData.Length; i++)
            {
                var localPath = WriteFile(dir, $"{fixture.FixtureId}_{i}.bin", fixture.FileData[i]);
                var fullPath = fixture.FullPaths[i];
                var length = fixture.Metadata.Files.First(file => file.FullPath == fullPath).Length;
                var result = await TorrentContentValidator.VerifyFileAsync(
                    fixture.Metadata, fixture.Metadata.InfoHash, fullPath, length, localPath);
                switch (result.Status)
                {
                    case OfflineContentVerification.Verified: verified++; break;
                    case OfflineContentVerification.Unverified: unverified++; break;
                    case OfflineContentVerification.Failed: failed++; break;
                }
                if (fixture.Metadata.Files.First(file => file.FullPath == fullPath).IsPadding)
                {
                    Assert.Equal(OfflineContentVerification.Unverified, result.Status);
                }
            }
        }
        Assert.Equal(8, verified);
        Assert.Equal(16, unverified);
        Assert.Equal(0, failed);
    }

    [Theory]
    [InlineData("F01-single")]
    [InlineData("F04-start-boundary")]
    [InlineData("F05-end-boundary")]
    [InlineData("F07-padding")]
    [InlineData("F08-last-partial")]
    public async Task VerifiedFixtures_ReturnVerified(string fixtureId)
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.CreatePhaseA0Fixtures().First(f => f.FixtureId == fixtureId);
        for (var i = 0; i < fixture.FileData.Length; i++)
        {
            var metadataFile = fixture.Metadata.Files[i];
            if (metadataFile.IsPadding || metadataFile.Length == 0) continue;
            var localPath = WriteFile(dir, $"{fixtureId}_{i}.bin", fixture.FileData[i]);
            var result = await TorrentContentValidator.VerifyFileAsync(
                fixture.Metadata, fixture.Metadata.InfoHash, metadataFile.FullPath, metadataFile.Length, localPath);
            if (metadataFile.FullPath == "padding/z_a.bin")
            {
                Assert.Equal(OfflineContentVerification.Unverified, result.Status);
                Assert.Equal("boundary-end", result.ReasonCode);
            }
            else
            {
                Assert.Equal(OfflineContentVerification.Verified, result.Status);
                Assert.Equal("verified", result.ReasonCode);
            }
        }
    }

    [Theory]
    [InlineData("F02-multi-two")]
    [InlineData("F03-multi-three")]
    [InlineData("F06-inside-both")]
    [InlineData("F09-empty")]
    [InlineData("F10-same-name-dirs")]
    public async Task BoundaryAndPartialFixtures_AreNeverPartiallyVerified(string fixtureId)
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.CreatePhaseA0Fixtures().First(f => f.FixtureId == fixtureId);
        for (var i = 0; i < fixture.FileData.Length; i++)
        {
            var metadataFile = fixture.Metadata.Files[i];
            var localPath = WriteFile(dir, $"{fixtureId}_{i}.bin", fixture.FileData[i]);
            var result = await TorrentContentValidator.VerifyFileAsync(
                fixture.Metadata, fixture.Metadata.InfoHash, metadataFile.FullPath, metadataFile.Length, localPath);
            Assert.Equal(OfflineContentVerification.Unverified, result.Status);
            Assert.NotEqual("verified", result.ReasonCode);
        }
    }

    [Fact]
    public async Task PartialCoverage_ReportsBoundaryReason()
    {
        using var dir = new TempDirectory();
        var fixtures = TorrentFixtureBuilder.CreatePhaseA0Fixtures();
        var f02 = fixtures.First(f => f.FixtureId == "F02-multi-two");
        var aPartIndex = f02.FullPaths.ToList().IndexOf("two/a_part.bin");
        var path = WriteFile(dir, "a_part.bin", f02.FileData[aPartIndex]);
        var result = await TorrentContentValidator.VerifyFileAsync(
            f02.Metadata, f02.Metadata.InfoHash, "two/a_part.bin", 22000, path);
        Assert.Equal(OfflineContentVerification.Unverified, result.Status);
        Assert.Equal("boundary-start", result.ReasonCode);

        var f03 = fixtures.First(f => f.FixtureId == "F03-multi-three");
        var zzIndex = f03.FullPaths.ToList().IndexOf("three/zz_large.bin");
        var zzPath = WriteFile(dir, "zz_large.bin", f03.FileData[zzIndex]);
        var zzResult = await TorrentContentValidator.VerifyFileAsync(
            f03.Metadata, f03.Metadata.InfoHash, "three/zz_large.bin", 30000, zzPath);
        Assert.Equal(OfflineContentVerification.Unverified, zzResult.Status);
        Assert.Equal("boundary-end", zzResult.ReasonCode);
    }

    [Fact]
    public async Task PaddingFile_IsUnverified()
    {
        using var dir = new TempDirectory();
        var f07 = TorrentFixtureBuilder.CreatePhaseA0Fixtures().First(f => f.FixtureId == "F07-padding");
        var padIndex = f07.FullPaths.ToList().IndexOf("padding/.pad/6384");
        var path = WriteFile(dir, "pad.bin", f07.FileData[padIndex]);
        var result = await TorrentContentValidator.VerifyFileAsync(
            f07.Metadata, f07.Metadata.InfoHash, "padding/.pad/6384", 6384, path);
        Assert.Equal(OfflineContentVerification.Unverified, result.Status);
        Assert.Equal("padding-file", result.ReasonCode);
    }

    [Fact]
    public async Task EmptyFile_IsUnverified()
    {
        using var dir = new TempDirectory();
        var f09 = TorrentFixtureBuilder.CreatePhaseA0Fixtures().First(f => f.FixtureId == "F09-empty");
        var emptyIndex = f09.FullPaths.ToList().IndexOf("empty/m_empty.bin");
        var path = WriteFile(dir, "empty.bin", f09.FileData[emptyIndex]);
        var zeroLength = await TorrentContentValidator.VerifyFileAsync(
            f09.Metadata, f09.Metadata.InfoHash, "empty/m_empty.bin", 0, path);
        Assert.Equal(OfflineContentVerification.Unverified, zeroLength.Status);
    }

    [Fact]
    public async Task CorruptedPiece_IsFailed_AtExactPiece()
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var data = (byte[])fixture.FileData[0].Clone();
        data[16384 + 10] ^= 0xFF; // piece 1
        var path = WriteFile(dir, "corrupt.bin", data);
        var result = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "single.bin", 20000, path);
        Assert.Equal(OfflineContentVerification.Failed, result.Status);
        Assert.Equal("piece-mismatch", result.ReasonCode);
        Assert.Equal("piece 1", result.Detail);
    }

    [Fact]
    public async Task ZeroFilledFile_IsFailed()
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var path = WriteFile(dir, "zeros.bin", new byte[20000]);
        var result = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "single.bin", 20000, path);
        Assert.Equal(OfflineContentVerification.Failed, result.Status);
        Assert.Equal("piece-mismatch", result.ReasonCode);
    }

    [Fact]
    public async Task LocalSizeDrift_IsFailed()
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var shortData = fixture.FileData[0][..19999];
        var path = WriteFile(dir, "short.bin", shortData);
        var result = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "single.bin", 20000, path);
        Assert.Equal(OfflineContentVerification.Failed, result.Status);
        Assert.Equal("file-size-mismatch", result.ReasonCode);
    }

    [Fact]
    public async Task InfoHashMismatch_WrongPath_WrongLength_AreUnverified()
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var path = WriteFile(dir, "single.bin", fixture.FileData[0]);

        var hashMismatch = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, "0000000000000000000000000000000000000000", "single.bin", 20000, path);
        Assert.Equal(OfflineContentVerification.Unverified, hashMismatch.Status);
        Assert.Equal("info-hash-mismatch", hashMismatch.ReasonCode);

        var wrongPath = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "other.bin", 20000, path);
        Assert.Equal(OfflineContentVerification.Unverified, wrongPath.Status);
        Assert.Equal("path-not-found", wrongPath.ReasonCode);

        var caseMismatch = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "SINGLE.BIN", 20000, path);
        Assert.Equal(OfflineContentVerification.Unverified, caseMismatch.Status);
        Assert.Equal("path-case-mismatch", caseMismatch.ReasonCode);

        var wrongLength = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "single.bin", 19999, path);
        Assert.Equal(OfflineContentVerification.Unverified, wrongLength.Status);
        Assert.Equal("length-mismatch", wrongLength.ReasonCode);

        var noMetadata = await TorrentContentValidator.VerifyFileAsync(
            null, fixture.Metadata.InfoHash, "single.bin", 20000, path);
        Assert.Equal(OfflineContentVerification.Unverified, noMetadata.Status);
        Assert.Equal("metadata-missing", noMetadata.ReasonCode);

        var noPath = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, null, 20000, path);
        Assert.Equal(OfflineContentVerification.Unverified, noPath.Status);
        Assert.Equal("torrent-path-missing", noPath.ReasonCode);

        var invalidHash = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, "not-a-hash", "single.bin", 20000, path);
        Assert.Equal(OfflineContentVerification.Unverified, invalidHash.Status);
        Assert.Equal("info-hash-invalid", invalidHash.ReasonCode);
    }

    [Fact]
    public async Task MissingLocalFile_IsFailed()
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var result = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "single.bin", 20000, dir.Combine("missing.bin"));
        Assert.Equal(OfflineContentVerification.Failed, result.Status);
        Assert.Equal("file-missing", result.ReasonCode);
    }

    [Fact]
    public void MalformedBencode_IsRejected()
    {
        var valid = BencodeTest.Dict(("info", ValidInfoV1()));
        var cases = new List<byte[]>
        {
            Array.Empty<byte>(),
            Encoding.ASCII.GetBytes("x"),
            valid[..^1],
            BencodeTest.Concat(valid, BencodeTest.Int(1)),
            Encoding.ASCII.GetBytes("d4:infod4:name1:a4:name1:aee"), // duplicate dict key
            Encoding.ASCII.GetBytes("d4:info10:abcde"),
            Encoding.ASCII.GetBytes("d4:infod6:lengthi01e4:name1:a12:piece lengthi16384e6:pieces20:00000000000000000000ee"),
            Encoding.ASCII.GetBytes("d4:infod6:lengthi-0e4:name1:a12:piece lengthi16384e6:pieces20:00000000000000000000ee"),
            Encoding.ASCII.GetBytes("d4:infod6:lengthi99999999999999999999e4:name1:a12:piece lengthi16384e6:pieces20:00000000000000000000ee"),
            BencodeTest.Concat(Encoding.ASCII.GetBytes(new string('l', 70)), Encoding.ASCII.GetBytes(new string('e', 70))),
        };
        foreach (var bytes in cases)
        {
            Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(bytes));
        }
    }

    [Fact]
    public void V2AndHybridTorrents_AreRejected()
    {
        var infoV1 = ValidInfoV1();
        var infoV2 = BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])),
            ("meta version", BencodeTest.Int(2)));
        var torrentV2 = BencodeTest.Dict(("info", infoV2));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(torrentV2));

        var infoHybrid = BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])),
            ("file tree", BencodeTest.Dict(("a.bin", BencodeTest.Dict()))));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(BencodeTest.Dict(("info", infoHybrid))));

        var hybridMetaVersion = BencodeTest.Dict(("info", BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])),
            ("meta version", BencodeTest.Int(2)),
            ("file tree", BencodeTest.Dict(("a.bin", BencodeTest.Dict()))))));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(hybridMetaVersion));

        var withPieceLayers = BencodeTest.Dict(
            ("info", infoV1),
            ("piece layers", BencodeTest.Dict(("00", BencodeTest.Str(new byte[32])))));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(withPieceLayers));

        // Meta version 1 stays accepted.
        var infoV1Explicit = BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(SHA1.HashData(new byte[] { 1, 2, 3, 4 }))),
            ("meta version", BencodeTest.Int(1)));
        var parsed = TorrentMetainfo.Parse(BencodeTest.Dict(("info", infoV1Explicit)));
        Assert.Equal("a.bin", parsed.Name);
    }

    [Fact]
    public void InvalidOrAmbiguousMetadataPaths_AreRejected()
    {
        static byte[] Multi(params (string[] Path, int Length)[] files)
        {
            var entries = files.Select(f => BencodeTest.Dict(
                ("length", BencodeTest.Int(f.Length)),
                ("path", BencodeTest.List(f.Path.Select(BencodeTest.Str).ToArray())))).ToArray();
            return BencodeTest.Dict(("info", BencodeTest.Dict(
                ("files", BencodeTest.List(entries)),
                ("name", BencodeTest.Str("root")),
                ("piece length", BencodeTest.Int(16384)),
                ("pieces", BencodeTest.Str(new byte[20])))));
        }

        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(Multi((new[] { "..", "evil" }, 100))));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(Multi((new[] { "a/b" }, 100))));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(Multi((new[] { "a\\b" }, 100))));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(Multi((new[] { "a.bin" }, 100), (new[] { "a.bin" }, 200))));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(Multi((new[] { "a.bin" }, 100), (new[] { "A.bin" }, 200))));

        var fileEntry = BencodeTest.Dict(
            ("length", BencodeTest.Int(100)),
            ("path", BencodeTest.List(BencodeTest.Str(new byte[] { 0xFF, 0xFE }))));
        var filesList = BencodeTest.List(fileEntry);
        var infoDict = BencodeTest.Dict(
            ("files", filesList),
            ("name", BencodeTest.Str("root")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])));
        var invalidUtf8Path = BencodeTest.Dict(("info", infoDict));
        Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(invalidUtf8Path));
    }

    [Fact]
    public async Task Validator_IsIdempotentAndSafeForConcurrentCalls()
    {
        using var dir = new TempDirectory();
        var fixture = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000);
        var path = WriteFile(dir, "single.bin", fixture.FileData[0]);
        var tasks = Enumerable.Range(0, 8).Select(_ => TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "single.bin", 20000, path));
        var results = await Task.WhenAll(tasks);
        Assert.All(results, result =>
        {
            Assert.Equal(OfflineContentVerification.Verified, result.Status);
            Assert.Equal("verified", result.ReasonCode);
        });
    }

    [Fact]
    public async Task LargeFile_Performance_VerifiesWithinBudget()
    {
        using var dir = new TempDirectory();
        const int length = 32 * 1024 * 1024;
        const int pieceLength = 256 * 1024;
        var data = new byte[length];
        new Random(42).NextBytes(data);
        var fixture = TorrentFixtureBuilder.BuildSingleFromData("perf", "large.bin", data, pieceLength);
        var path = WriteFile(dir, "large.bin", data);
        var stopwatch = Stopwatch.StartNew();
        var result = await TorrentContentValidator.VerifyFileAsync(
            fixture.Metadata, fixture.Metadata.InfoHash, "large.bin", length, path);
        stopwatch.Stop();
        _output.WriteLine($"large-file verify: {length} bytes, {fixture.Metadata.PieceCount} pieces, {stopwatch.ElapsedMilliseconds} ms, {length / 1048576.0 / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds):0.0} MiB/s");
        Assert.Equal(OfflineContentVerification.Verified, result.Status);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"Verification took {stopwatch.Elapsed}");
    }
}
