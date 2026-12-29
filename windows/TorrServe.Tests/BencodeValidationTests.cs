using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using TorrServe.Core.Services;
using TorrServe.Core.Services.TorrentMetainfo;
using Xunit;

namespace TorrServe.Tests;

public sealed class BencodeValidationTests
{
    private static byte[] ValidInfo(int length = 4)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++) data[i] = (byte)(i + 1);
        return BencodeTest.Dict(
            ("length", BencodeTest.Int(length)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(SHA1.HashData(data))));
    }

    [Fact]
    public void Validate_AcceptsValidV1SingleAndMultiFileTorrents()
    {
        var fixtures = TorrentFixtureBuilder.CreatePhaseA0Fixtures();
        foreach (var fixture in fixtures)
        {
            var result = TorrentFileValidator.Validate(fixture.TorrentBytes);
            Assert.True(result.IsValid, $"{fixture.FixtureId}: {result.Code} {result.Message}");
            Assert.Null(result.Error);
            Assert.NotNull(result.Metadata);
            Assert.Equal(fixture.Metadata.InfoHash, result.Metadata!.InfoHash);
            Assert.Equal(fixture.Metadata.TotalLength, result.Metadata.TotalLength);
            Assert.Equal(fixture.Metadata.Files.Count, result.Metadata.Files.Count);
        }
    }

    [Fact]
    public void Validate_ComputesInfoHashFromRawInfoBytes_NotFromRootDict()
    {
        var info = ValidInfo(4);
        var torrent = BencodeTest.Dict(
            ("announce", BencodeTest.Str("https://tracker.example.test/announce")),
            ("comment", BencodeTest.Str("extra root metadata")),
            ("info", info));

        var result = TorrentFileValidator.Validate(torrent);

        Assert.True(result.IsValid, result.Message);
        var expected = Convert.ToHexString(SHA1.HashData(info)).ToLowerInvariant();
        Assert.Equal(expected, result.Metadata!.InfoHash);
        Assert.Equal(expected, TorrentMetainfo.Parse(torrent).InfoHash);
    }

    [Fact]
    public void Validate_RejectsUnsortedDictionaryKeys()
    {
        var info = ValidInfo(4);
        // Keys "info" then "announce" are not in bytewise ascending order.
        var unsorted = BencodeTest.Concat(
            Encoding.ASCII.GetBytes("d"),
            BencodeTest.Str("info"), info,
            BencodeTest.Str("announce"), BencodeTest.Str("x"),
            Encoding.ASCII.GetBytes("e"));

        var parseError = Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(unsorted));
        Assert.Equal("unsorted-dict-key", parseError.ReasonCode);

        var result = TorrentFileValidator.Validate(unsorted);
        Assert.False(result.IsValid);
        Assert.Equal(TorrentAddError.MalformedBencode, result.Error);
        Assert.Equal("unsorted-dict-key", result.Code);
    }

    [Fact]
    public void Validate_RejectsDuplicateDictionaryKeys()
    {
        var duplicate = Encoding.ASCII.GetBytes("d4:infod4:name1:a4:name1:aee");

        var parseError = Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(duplicate));
        Assert.Equal("duplicate-dict-key", parseError.ReasonCode);
        var result = TorrentFileValidator.Validate(duplicate);
        Assert.Equal(TorrentAddError.MalformedBencode, result.Error);
        Assert.Equal("duplicate-dict-key", result.Code);
    }

    [Theory]
    [InlineData("d4:infoi01ee", "integer-leading-zero")]
    [InlineData("d4:infoi-0ee", "integer-negative-zero")]
    [InlineData("d4:infoi-ee", "integer-empty")]
    [InlineData("i1ei2e", "trailing-bytes")]
    [InlineData("d4:infoi9223372036854775808ee", "integer-overflow")]
    [InlineData("d4:info01:ae", "string-length-leading-zero")]
    [InlineData("d4:info5:ab", "string-truncated")]
    [InlineData("d4:info99x", "string-length-invalid")]
    [InlineData("d4:infoi1", "integer-unterminated")]
    [InlineData("d4:info", "unexpected-eof")]
    [InlineData("d4:info e", "invalid-token")]
    [InlineData("d4:infodi1eee", "dict-key-not-string")]
    [InlineData("d4:infod1:a", "unexpected-eof")]
    [InlineData("d4:infod1:a1:be", "dict-unterminated")]
    [InlineData("4:info", "root-not-dict")]
    [InlineData("l", "list-unterminated")]
    [InlineData("i1", "integer-unterminated")]
    [InlineData("01:a", "string-length-leading-zero")]
    public void Validate_RejectsMalformedLexemesWithExpectedReason(string input, string expectedCode)
    {
        var bytes = Encoding.ASCII.GetBytes(input);

        var parseError = Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(bytes));
        Assert.Equal(expectedCode, parseError.ReasonCode);

        var result = TorrentFileValidator.Validate(bytes);
        Assert.False(result.IsValid);
        Assert.Equal(expectedCode, result.Code);
    }

    [Fact]
    public void Validate_RejectsTruncatedPrefixesOfValidTorrent()
    {
        var valid = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000).TorrentBytes;
        for (var length = 0; length < valid.Length; length++)
        {
            var prefix = valid[..length];
            Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(prefix));
            var result = TorrentFileValidator.Validate(prefix);
            Assert.False(result.IsValid, $"prefix length {length} must be rejected");
            Assert.NotNull(result.Error);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
        }
    }

    [Fact]
    public void Parse_MutatedInputs_NeverThrowUnexpectedExceptions()
    {
        var valid = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000).TorrentBytes;
        var random = new Random(1234);
        for (var iteration = 0; iteration < 400; iteration++)
        {
            var mutated = (byte[])valid.Clone();
            var mutations = 1 + random.Next(4);
            for (var i = 0; i < mutations; i++)
                mutated[random.Next(mutated.Length)] = (byte)random.Next(256);
            if (random.Next(20) == 0)
                mutated = mutated[..random.Next(mutated.Length)]; // also exercise truncation

            try
            {
                var metadata = TorrentMetainfo.Parse(mutated);
                Assert.NotNull(metadata);
                Assert.Equal(40, metadata.InfoHash.Length);
            }
            catch (TorrentMetainfoFormatException)
            {
            }

            var result = TorrentFileValidator.Validate(mutated);
            if (!result.IsValid)
            {
                Assert.NotNull(result.Error);
                Assert.NotEqual(TorrentAddError.Unexpected, result.Error);
                Assert.False(string.IsNullOrWhiteSpace(result.Message));
            }
        }
    }

    [Fact]
    public void Validate_EnforcesSizeCap()
    {
        var valid = TorrentFixtureBuilder.BuildSingle("F01-single", "single.bin", 20000).TorrentBytes;
        Assert.Equal(64 * 1024 * 1024, TorrentFileValidator.MaxTorrentBytes);

        var capped = TorrentFileValidator.Validate(valid, maxBytes: valid.Length - 1);
        Assert.False(capped.IsValid);
        Assert.Equal(TorrentAddError.ResourceLimit, capped.Error);
        Assert.Equal("torrent-too-large", capped.Code);

        var tooLarge = TorrentFileValidator.Validate(new byte[TorrentFileValidator.MaxTorrentBytes + 1]);
        Assert.False(tooLarge.IsValid);
        Assert.Equal(TorrentAddError.ResourceLimit, tooLarge.Error);
        Assert.Equal("torrent-too-large", tooLarge.Code);
    }

    [Fact]
    public void Validate_EmptyAndNull_ReportMalformed()
    {
        var empty = TorrentFileValidator.Validate(Array.Empty<byte>());
        Assert.False(empty.IsValid);
        Assert.Equal(TorrentAddError.MalformedBencode, empty.Error);
        Assert.Equal("empty-torrent", empty.Code);

        var missing = TorrentFileValidator.Validate(null);
        Assert.False(missing.IsValid);
        Assert.Equal(TorrentAddError.MalformedBencode, missing.Error);
    }

    [Fact]
    public void Validate_SemanticMetadataErrors_MapToInvalidMetadata()
    {
        var cases = new List<byte[]>
        {
            // No info dict.
            BencodeTest.Dict(("announce", BencodeTest.Str("https://tracker.example.test/a"))),
            // info has required fields but wrong pieces count (length 20000 -> 2 pieces).
            BencodeTest.Dict(("info", BencodeTest.Dict(
                ("length", BencodeTest.Int(20000)),
                ("name", BencodeTest.Str("a.bin")),
                ("piece length", BencodeTest.Int(16384)),
                ("pieces", BencodeTest.Str(new byte[20]))))),
            // piece length 0.
            BencodeTest.Dict(("info", BencodeTest.Dict(
                ("length", BencodeTest.Int(4)),
                ("name", BencodeTest.Str("a.bin")),
                ("piece length", BencodeTest.Int(0)),
                ("pieces", BencodeTest.Str(new byte[20]))))),
            // Both length and files.
            BencodeTest.Dict(("info", BencodeTest.Dict(
                ("length", BencodeTest.Int(4)),
                ("files", BencodeTest.List()),
                ("name", BencodeTest.Str("a.bin")),
                ("piece length", BencodeTest.Int(16384)),
                ("pieces", BencodeTest.Str(new byte[20]))))),
            // Case-insensitive duplicate path in multi-file mode.
            MultiFile("root",
                (new[] { "a.bin" }, 4),
                (new[] { "A.bin" }, 4)),
            // Windows ignores trailing dots/spaces; "a.bin." aliases "a.bin".
            MultiFile("root",
                (new[] { "a.bin" }, 4),
                (new[] { "a.bin." }, 4)),
        };
        foreach (var bytes in cases)
        {
            var result = TorrentFileValidator.Validate(bytes);
            Assert.False(result.IsValid);
            Assert.Equal(TorrentAddError.InvalidMetadata, result.Error);
            Assert.Equal(TorrentAddStage.Validate, TorrentAddDiagnostics.FromFormatReason(result.Code).Stage);
        }
    }

    private static byte[] MultiFile(string name, params (string[] Path, int Length)[] files)
    {
        var entries = files.Select(file => BencodeTest.Dict(
            ("length", BencodeTest.Int(file.Length)),
            ("path", BencodeTest.List(file.Path.Select(BencodeTest.Str).ToArray())))).ToArray();
        var pieces = new byte[(4 / 20 + 1) * 20];
        return BencodeTest.Dict(("info", BencodeTest.Dict(
            ("files", BencodeTest.List(entries)),
            ("name", BencodeTest.Str(name)),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(pieces)))));
    }

    [Fact]
    public void Validate_V2AndHybrid_ReportUnsupported()
    {
        var infoV2 = BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])),
            ("meta version", BencodeTest.Int(2)));
        var v2 = BencodeTest.Dict(("info", infoV2));
        var v2Result = TorrentFileValidator.Validate(v2);
        Assert.Equal(TorrentAddError.Unsupported, v2Result.Error);

        var withFileTree = BencodeTest.Dict(("info", BencodeTest.Dict(
            ("length", BencodeTest.Int(4)),
            ("name", BencodeTest.Str("a.bin")),
            ("piece length", BencodeTest.Int(16384)),
            ("pieces", BencodeTest.Str(new byte[20])),
            ("file tree", BencodeTest.Dict(("a.bin", BencodeTest.Dict()))))));
        Assert.Equal(TorrentAddError.Unsupported, TorrentFileValidator.Validate(withFileTree).Error);

        var withPieceLayers = BencodeTest.Dict(
            ("info", ValidInfo(4)),
            ("piece layers", BencodeTest.Dict(("00", BencodeTest.Str(new byte[32])))));
        Assert.Equal(TorrentAddError.Unsupported, TorrentFileValidator.Validate(withPieceLayers).Error);
    }

    [Fact]
    public void Validate_ResourceLimits_ReportResourceLimit()
    {
        var depth = BencodeTest.Concat(
            Encoding.ASCII.GetBytes(new string('l', 70)),
            Encoding.ASCII.GetBytes(new string('e', 70)));
        var depthResult = TorrentFileValidator.Validate(depth);
        Assert.NotNull(depthResult.Error);
        Assert.Equal("depth-exceeded", depthResult.Code);
        Assert.Equal(TorrentAddError.ResourceLimit, depthResult.Error);

        var lengthOverflow = Encoding.ASCII.GetBytes("9999999999:x");
        var lengthResult = TorrentFileValidator.Validate(lengthOverflow);
        Assert.Equal("string-length-overflow", lengthResult.Code);
        Assert.Equal(TorrentAddError.ResourceLimit, lengthResult.Error);
    }

    [Fact]
    public void Validate_MissingInfoUseErrorCategory_IsInvalidMetadata()
    {
        var noInfo = BencodeTest.Dict(("announce", BencodeTest.Str("https://tracker.example.test/a")));
        var parseError = Assert.Throws<TorrentMetainfoFormatException>(() => TorrentMetainfo.Parse(noInfo));
        Assert.Equal("info-missing", parseError.ReasonCode);
        var diagnostic = TorrentAddDiagnostics.FromFormatReason(parseError.ReasonCode);
        Assert.Equal(TorrentAddError.InvalidMetadata, diagnostic.Error);
    }

    [Fact]
    public void Validate_NonDictionaryRoot_IsMalformedBencode()
    {
        var listRoot = Encoding.ASCII.GetBytes("l3:abce");
        var result = TorrentFileValidator.Validate(listRoot);
        Assert.False(result.IsValid);
        Assert.Equal("root-not-dict", result.Code);
        Assert.Equal(TorrentAddError.MalformedBencode, result.Error);
    }

    [Fact]
    public async System.Threading.Tasks.Task Validate_UnsortedTorrent_IsRejectedByMetadataStore()
    {
        using var dir = new TempDirectory();
        var store = new TorrentMetadataStore(dir.Path);
        var info = ValidInfo(4);
        var unsorted = BencodeTest.Concat(
            Encoding.ASCII.GetBytes("d"),
            BencodeTest.Str("info"), info,
            BencodeTest.Str("announce"), BencodeTest.Str("x"),
            Encoding.ASCII.GetBytes("e"));

        Assert.Null(await store.SaveAsync(unsorted));
        Assert.False(Directory.Exists(dir.Path) && Directory.EnumerateFiles(dir.Path).Any());
    }
}
