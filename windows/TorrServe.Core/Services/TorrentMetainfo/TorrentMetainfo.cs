using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace TorrServe.Core.Services.TorrentMetainfo;

public sealed class TorrentMetainfoFormatException : Exception
{
    public TorrentMetainfoFormatException(string reasonCode) : base(reasonCode)
    {
        ReasonCode = reasonCode;
    }

    public string ReasonCode { get; }
}

public sealed record TorrentMetainfoFile(
    int Index,
    string RelativePath,
    string FullPath,
    long Length,
    long Offset,
    bool IsPadding);

/// <summary>
/// Parsed BitTorrent v1 metainfo. v2/hybrid torrents are rejected so the
/// verified path never mixes SHA-1 piece hashes with v2 piece layers.
/// Offsets are cumulative over every info.files entry including BEP-47
/// padding files, matching TorrServer's stream layout.
/// </summary>
public sealed class TorrentMetainfo
{
    public const int MaxTorrentBytes = 64 * 1024 * 1024;
    private const long MaxPieceLength = 1L << 30;

    private TorrentMetainfo(
        string infoHash,
        string name,
        long pieceLength,
        long totalLength,
        IReadOnlyList<TorrentMetainfoFile> files,
        byte[] pieces)
    {
        InfoHash = infoHash;
        Name = name;
        PieceLength = pieceLength;
        TotalLength = totalLength;
        Files = files;
        Pieces = pieces;
    }

    public string InfoHash { get; }
    public string Name { get; }
    public long PieceLength { get; }
    public long TotalLength { get; }
    public IReadOnlyList<TorrentMetainfoFile> Files { get; }
    public byte[] Pieces { get; }
    public int PieceCount => Pieces.Length / 20;

    public ReadOnlySpan<byte> PieceHash(int index)
        => Pieces.AsSpan(index * 20, 20);

    public static bool IsValidInfoHashHex(string? value)
    {
        if (value is null || value.Length != 40) return false;
        foreach (var c in value)
        {
            var hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    public static TorrentMetainfo Parse(byte[] torrentBytes)
    {
        if (torrentBytes is null || torrentBytes.Length == 0)
            throw new TorrentMetainfoFormatException("empty-torrent");
        if (torrentBytes.Length > MaxTorrentBytes)
            throw new TorrentMetainfoFormatException("torrent-too-large");
        var root = BencodeParser.Parse(torrentBytes, MaxTorrentBytes);
        if (root.Kind != BencodeKind.Dictionary)
            throw new TorrentMetainfoFormatException("root-not-dict");
        if (!root.TryGet("info", out var info) || info.Kind != BencodeKind.Dictionary)
            throw new TorrentMetainfoFormatException("info-missing");
        // v2 / hybrid markers: reject instead of silently falling back to v1.
        if (root.TryGet("piece layers", out _))
            throw new TorrentMetainfoFormatException("v2-or-hybrid-piece-layers");
        if (info.TryGet("file tree", out _) || info.TryGet("pieces root", out _))
            throw new TorrentMetainfoFormatException("v2-or-hybrid-info");
        if (info.TryGet("meta version", out var metaVersion))
        {
            if (metaVersion.Kind != BencodeKind.Integer)
                throw new TorrentMetainfoFormatException("meta-version-invalid");
            if (metaVersion.Integer != 1)
                throw new TorrentMetainfoFormatException("v2-or-hybrid-meta-version");
        }

        var name = DecodeComponent(RequireString(info, "name"), "name");
        var pieceLength = RequireInteger(info, "piece length");
        if (pieceLength <= 0 || pieceLength > MaxPieceLength)
            throw new TorrentMetainfoFormatException("piece-length-invalid");

        var piecesValue = RequireString(info, "pieces");
        if (piecesValue.Length % 20 != 0)
            throw new TorrentMetainfoFormatException("pieces-length-invalid");

        var files = new List<TorrentMetainfoFile>();
        var hasLength = info.TryGet("length", out var lengthValue);
        var hasFiles = info.TryGet("files", out var filesValue);
        if (hasLength == hasFiles)
            throw new TorrentMetainfoFormatException("ambiguous-file-layout");

        long totalLength = 0;
        if (hasLength)
        {
            if (lengthValue.Kind != BencodeKind.Integer || lengthValue.Integer < 0)
                throw new TorrentMetainfoFormatException("length-invalid");
            files.Add(new TorrentMetainfoFile(0, name, name, lengthValue.Integer, 0, IsPadding: false));
            totalLength = lengthValue.Integer;
        }
        else
        {
            if (filesValue.Kind != BencodeKind.List || filesValue.Items.Count == 0)
                throw new TorrentMetainfoFormatException("files-invalid");
            var index = 0;
            foreach (var item in filesValue.Items)
            {
                if (item.Kind != BencodeKind.Dictionary)
                    throw new TorrentMetainfoFormatException("file-entry-invalid");
                var fileLength = RequireInteger(item, "length");
                if (fileLength < 0)
                    throw new TorrentMetainfoFormatException("file-length-invalid");
                if (!item.TryGet("path", out var pathValue) || pathValue.Kind != BencodeKind.List || pathValue.Items.Count == 0)
                    throw new TorrentMetainfoFormatException("file-path-invalid");
                var components = new List<string>(pathValue.Items.Count);
                foreach (var componentValue in pathValue.Items)
                {
                    if (componentValue.Kind != BencodeKind.ByteString)
                        throw new TorrentMetainfoFormatException("file-path-component-invalid");
                    components.Add(DecodeComponent(componentValue.Bytes, "path"));
                }
                var isPadding = false;
                if (item.TryGet("attr", out var attrValue))
                {
                    if (attrValue.Kind != BencodeKind.ByteString)
                        throw new TorrentMetainfoFormatException("file-attr-invalid");
                    var attr = DecodeUtf8(attrValue.Bytes, "attr");
                    isPadding = attr.IndexOf('p') >= 0;
                }
                var relative = string.Join("/", components);
                var fullPath = name + "/" + relative;
                if (totalLength > long.MaxValue - fileLength)
                    throw new TorrentMetainfoFormatException("length-overflow");
                files.Add(new TorrentMetainfoFile(index, relative, fullPath, fileLength, totalLength, isPadding));
                totalLength += fileLength;
                index++;
            }
        }

        var expectedPieceCount = totalLength == 0
            ? 0
            : (totalLength / pieceLength) + (totalLength % pieceLength == 0 ? 0 : 1);
        if (piecesValue.Length / 20 != expectedPieceCount)
            throw new TorrentMetainfoFormatException("pieces-count-mismatch");

        // Fail closed on Windows case/NFC collisions: two metadata files that
        // could resolve to the same path must never yield an ambiguous match.
        var normalizedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            // Windows also ignores trailing dots/spaces, so "a.bin" and "a.bin."
            // resolve to the same file and must fail closed as a collision.
            var key = file.FullPath.Normalize(NormalizationForm.FormC).TrimEnd(' ', '.');
            if (!normalizedPaths.Add(key))
                throw new TorrentMetainfoFormatException("duplicate-file-path");
        }

        var infoHash = Convert.ToHexString(
            SHA1.HashData(torrentBytes.AsSpan(info.Start, info.End - info.Start))).ToLowerInvariant();
        return new TorrentMetainfo(infoHash, name, pieceLength, totalLength, files, piecesValue);
    }

    private static BencodeValue Require(BencodeValue dict, string key)
    {
        if (dict.Kind != BencodeKind.Dictionary || !dict.TryGet(key, out var value))
            throw new TorrentMetainfoFormatException("missing-" + key.Replace(' ', '-'));
        return value;
    }

    private static long RequireInteger(BencodeValue dict, string key)
    {
        var value = Require(dict, key);
        if (value.Kind != BencodeKind.Integer)
            throw new TorrentMetainfoFormatException("invalid-" + key.Replace(' ', '-'));
        return value.Integer;
    }

    private static byte[] RequireString(BencodeValue dict, string key)
    {
        var value = Require(dict, key);
        if (value.Kind != BencodeKind.ByteString)
            throw new TorrentMetainfoFormatException("invalid-" + key.Replace(' ', '-'));
        return value.Bytes;
    }

    private static string DecodeComponent(byte[] bytes, string what)
    {
        if (bytes.Length == 0) throw new TorrentMetainfoFormatException(what + "-empty");
        var text = DecodeUtf8(bytes, what);
        if (text.Length == 0 || text is "." or ".."
            || text.Contains('/') || text.Contains('\\') || text.Contains('\0'))
            throw new TorrentMetainfoFormatException(what + "-invalid");
        foreach (var c in text)
        {
            if (char.IsControl(c))
                throw new TorrentMetainfoFormatException(what + "-control-char");
        }
        return text;
    }

    private static string DecodeUtf8(byte[] bytes, string what)
    {
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new TorrentMetainfoFormatException(what + "-invalid-utf8");
        }
    }
}
