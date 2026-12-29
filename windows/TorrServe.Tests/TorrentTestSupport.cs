using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using TorrServe.Core.Services.TorrentMetainfo;

namespace TorrServe.Tests;

/// <summary>Minimal bencode encoder for building synthetic test torrents.</summary>
internal static class BencodeTest
{
    public static byte[] Int(long value)
        => Encoding.ASCII.GetBytes("i" + value.ToString(CultureInfo.InvariantCulture) + "e");

    public static byte[] Str(string value) => Str(Encoding.UTF8.GetBytes(value));

    public static byte[] Str(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + ":");
        var result = new byte[header.Length + bytes.Length];
        Buffer.BlockCopy(header, 0, result, 0, header.Length);
        Buffer.BlockCopy(bytes, 0, result, header.Length, bytes.Length);
        return result;
    }

    public static byte[] List(params byte[][] items)
        => Concat(Encoding.ASCII.GetBytes("l"), items.SelectMany(item => item).ToArray(), Encoding.ASCII.GetBytes("e"));

    public static byte[] Dict(params (string Key, byte[] Value)[] pairs)
        => DictBytes(pairs.Select(pair => (Encoding.UTF8.GetBytes(pair.Key), pair.Value)).ToArray());

    public static byte[] DictBytes(params (byte[] Key, byte[] Value)[] pairs)
    {
        var ordered = pairs.OrderBy(pair => pair.Key, ByteArrayComparer.Instance).ToArray();
        var parts = new List<byte[]> { Encoding.ASCII.GetBytes("d") };
        foreach (var pair in ordered)
        {
            parts.Add(Str(pair.Key));
            parts.Add(pair.Value);
        }
        parts.Add(Encoding.ASCII.GetBytes("e"));
        return parts.SelectMany(part => part).ToArray();
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var length = parts.Sum(part => part.Length);
        var result = new byte[length];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var length = Math.Min(x.Length, y.Length);
            for (var i = 0; i < length; i++)
            {
                var diff = x[i].CompareTo(y[i]);
                if (diff != 0) return diff;
            }
            return x.Length.CompareTo(y.Length);
        }
    }
}

internal sealed record FixtureFileSpec(string RelativePath, int Length, bool IsPadding = false);

internal sealed class TorrentFixture
{
    public required string FixtureId { get; init; }
    public required string RootName { get; init; }
    public required bool IsSingleFile { get; init; }
    public required int PieceLength { get; init; }
    public required byte[] TorrentBytes { get; init; }
    public required byte[] StreamBytes { get; init; }
    public required byte[][] FileData { get; init; }
    public required string[] FullPaths { get; init; }
    public TorrentMetainfo Metadata { get; private set; } = null!;
    public void Parse() => Metadata = TorrentMetainfo.Parse(TorrentBytes);
}

internal static class TorrentFixtureBuilder
{
    public const int PieceLength = 16384;

    // Expected info-hashes of the R-25 A0 fixture set.
    // Matching them proves the in-test builder reproduces those fixtures.
    public static readonly IReadOnlyDictionary<string, string> ExpectedInfoHashes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["F01-single"] = "f8b437e21eb6ca09f114227e63d7601d9141b82e",
            ["F02-multi-two"] = "3d5df57e235502d2ba6339b32762d9a0682345e2",
            ["F03-multi-three"] = "86de57d964761f21cc08c77f3dba05da1f38e04d",
            ["F04-start-boundary"] = "0404c53ad5adf52862fae31b2ba85baca7bf4d68",
            ["F05-end-boundary"] = "ebd2edbc23541db289d0518fa5d6b2536708a945",
            ["F06-inside-both"] = "d78253e5126361de6d98bb03e9465a787f4c026e",
            ["F07-padding"] = "3ba4d47a342de1408049ddd1431996cbf4fae86f",
            ["F08-last-partial"] = "c5b72966d265412dc9e00316f919dff5b66c2ccc",
            ["F09-empty"] = "1ccfe9d0cb1f9e6dcd0309b5d749d68f8cb10dd3",
            ["F10-same-name-dirs"] = "f91db6ed0b8bdb89e0df0a7cd85c16d9b1f0c728",
        };

    public static byte[] DetBytes(string seed, int length)
    {
        if (length == 0) return Array.Empty<byte>();
        var result = new byte[length];
        var offset = 0;
        var counter = 0;
        while (offset < length)
        {
            var block = SHA256.HashData(Encoding.UTF8.GetBytes($"{seed}:{counter}"));
            var copy = Math.Min(block.Length, length - offset);
            Buffer.BlockCopy(block, 0, result, offset, copy);
            offset += copy;
            counter++;
        }
        return result;
    }

    public static TorrentFixture BuildSingle(string fixtureId, string name, int length)
        => Build(fixtureId, rootName: name, isSingleFile: true,
            new[] { new FixtureFileSpec(name, length) });

    public static TorrentFixture BuildMulti(string fixtureId, string rootName, params FixtureFileSpec[] files)
        => Build(fixtureId, rootName, isSingleFile: false, files);

    public static TorrentFixture Build(string fixtureId, string rootName, bool isSingleFile, IReadOnlyList<FixtureFileSpec> files)
    {
        var data = new byte[files.Count][];
        var streamParts = new List<byte[]>();
        for (var i = 0; i < files.Count; i++)
        {
            var spec = files[i];
            data[i] = spec.IsPadding ? new byte[spec.Length] : DetBytes($"{fixtureId}:{spec.RelativePath}", spec.Length);
            streamParts.Add(data[i]);
        }
        var stream = BencodeTest.Concat(streamParts.ToArray());
        var pieceHashes = new List<byte>();
        for (var offset = 0; offset < stream.Length; offset += PieceLength)
        {
            var length = Math.Min(PieceLength, stream.Length - offset);
            pieceHashes.AddRange(SHA1.HashData(stream.AsSpan(offset, length)));
        }

        byte[] infoBytes;
        if (isSingleFile)
        {
            infoBytes = BencodeTest.Dict(
                ("length", BencodeTest.Int(files[0].Length)),
                ("name", BencodeTest.Str(rootName)),
                ("piece length", BencodeTest.Int(PieceLength)),
                ("pieces", BencodeTest.Str(pieceHashes.ToArray())));
        }
        else
        {
            var fileEntries = new List<byte[]>();
            foreach (var spec in files)
            {
                var components = spec.RelativePath.Split('/').Select(BencodeTest.Str).ToArray();
                var entries = new List<(string, byte[])>
                {
                    ("length", BencodeTest.Int(spec.Length)),
                    ("path", BencodeTest.List(components)),
                };
                if (spec.IsPadding) entries.Add(("attr", BencodeTest.Str("p")));
                fileEntries.Add(BencodeTest.Dict(entries.ToArray()));
            }
            infoBytes = BencodeTest.Dict(
                ("files", BencodeTest.List(fileEntries.ToArray())),
                ("name", BencodeTest.Str(rootName)),
                ("piece length", BencodeTest.Int(PieceLength)),
                ("pieces", BencodeTest.Str(pieceHashes.ToArray())));
        }
        var torrentBytes = BencodeTest.Dict(("info", infoBytes));
        var fullPaths = isSingleFile
            ? new[] { rootName }
            : files.Select(spec => rootName + "/" + spec.RelativePath).ToArray();
        var fixture = new TorrentFixture
        {
            FixtureId = fixtureId,
            RootName = rootName,
            IsSingleFile = isSingleFile,
            PieceLength = PieceLength,
            TorrentBytes = torrentBytes,
            StreamBytes = stream,
            FileData = data,
            FullPaths = fullPaths,
        };
        fixture.Parse();
        return fixture;
    }

    public static TorrentFixture BuildSingleFromData(string fixtureId, string name, byte[] data, int pieceLength)
    {
        var pieceHashes = new List<byte>();
        for (var offset = 0; offset < data.Length; offset += pieceLength)
        {
            var length = Math.Min(pieceLength, data.Length - offset);
            pieceHashes.AddRange(SHA1.HashData(data.AsSpan(offset, length)));
        }
        var infoBytes = BencodeTest.Dict(
            ("length", BencodeTest.Int(data.Length)),
            ("name", BencodeTest.Str(name)),
            ("piece length", BencodeTest.Int(pieceLength)),
            ("pieces", BencodeTest.Str(pieceHashes.ToArray())));
        var fixture = new TorrentFixture
        {
            FixtureId = fixtureId,
            RootName = name,
            IsSingleFile = true,
            PieceLength = pieceLength,
            TorrentBytes = BencodeTest.Dict(("info", infoBytes)),
            StreamBytes = data,
            FileData = new[] { data },
            FullPaths = new[] { name },
        };
        fixture.Parse();
        return fixture;
    }

    public static IReadOnlyList<TorrentFixture> CreatePhaseA0Fixtures()
    {
        var fixtures = new List<TorrentFixture>
        {
            BuildSingle("F01-single", "single.bin", 20000),
            BuildMulti("F02-multi-two", "two",
                new FixtureFileSpec("b_part.bin", 8000),
                new FixtureFileSpec("a_part.bin", 22000)),
            BuildMulti("F03-multi-three", "three",
                new FixtureFileSpec("zz_large.bin", 30000),
                new FixtureFileSpec("aa_small.bin", 5000),
                new FixtureFileSpec("mm_mid.bin", 12000)),
            BuildMulti("F04-start-boundary", "start-boundary",
                new FixtureFileSpec("z_lead.bin", 16384),
                new FixtureFileSpec("a_target.bin", 20000)),
            BuildMulti("F05-end-boundary", "end-boundary",
                new FixtureFileSpec("m_target.bin", 32768),
                new FixtureFileSpec("a_tail.bin", 10000)),
            BuildMulti("F06-inside-both", "inside-both",
                new FixtureFileSpec("z_lead.bin", 8000),
                new FixtureFileSpec("m_middle.bin", 12000),
                new FixtureFileSpec("a_tail.bin", 10000)),
            BuildMulti("F07-padding", "padding",
                new FixtureFileSpec("z_a.bin", 10000),
                new FixtureFileSpec(".pad/6384", 6384, IsPadding: true),
                new FixtureFileSpec("a_b.bin", 20000)),
            BuildMulti("F08-last-partial", "last-partial",
                new FixtureFileSpec("z_first.bin", 16384),
                new FixtureFileSpec("a_second.bin", 10000)),
            BuildMulti("F09-empty", "empty",
                new FixtureFileSpec("z_a.bin", 4000),
                new FixtureFileSpec("m_empty.bin", 0),
                new FixtureFileSpec("a_b.bin", 5000)),
            BuildMulti("F10-same-name-dirs", "samename",
                new FixtureFileSpec("dir2/episode.mkv", 7000),
                new FixtureFileSpec("dir1/episode.mkv", 5000),
                new FixtureFileSpec("dir3/episode.mkv", 3000)),
        };
        return fixtures;
    }
}
