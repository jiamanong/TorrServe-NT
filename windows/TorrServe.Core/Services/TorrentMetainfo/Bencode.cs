using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TorrServe.Core.Services.TorrentMetainfo;

/// <summary>
/// Strict, bounded bencode reader. Rejects malformed lexemes, integer
/// overflow, duplicate dictionary keys, excessive nesting and trailing bytes
/// so a hostile or truncated .torrent fails closed instead of producing a
/// partially trusted metadata tree.
/// </summary>
internal sealed class BencodeParser
{
    private const int MaxDepth = 64;
    private const int MaxNodes = 1_000_000;
    private const int MaxIntegerDigits = 19;
    private const int MaxLengthDigits = 10;

    private readonly byte[] _data;
    private int _pos;
    private int _nodes;

    private BencodeParser(byte[] data) => _data = data;

    public static BencodeValue Parse(byte[] data, int maxBytes = TorrentMetainfo.MaxTorrentBytes)
    {
        if (data is null || data.Length == 0)
            throw new TorrentMetainfoFormatException("empty-bencode");
        if (maxBytes > 0 && data.Length > maxBytes)
            throw new TorrentMetainfoFormatException("torrent-too-large");
        var parser = new BencodeParser(data);
        var value = parser.ReadValue(0);
        if (parser._pos != data.Length)
            throw new TorrentMetainfoFormatException("trailing-bytes");
        return value;
    }

    private BencodeValue ReadValue(int depth)
    {
        if (depth > MaxDepth) throw new TorrentMetainfoFormatException("depth-exceeded");
        if (_pos >= _data.Length) throw new TorrentMetainfoFormatException("unexpected-eof");
        if (++_nodes > MaxNodes) throw new TorrentMetainfoFormatException("node-limit-exceeded");
        var marker = _data[_pos];
        return marker switch
        {
            (byte)'i' => ReadInteger(),
            (byte)'l' => ReadList(depth),
            (byte)'d' => ReadDictionary(depth),
            >= (byte)'0' and <= (byte)'9' => ReadByteString(),
            _ => throw new TorrentMetainfoFormatException("invalid-token"),
        };
    }

    private BencodeValue ReadInteger()
    {
        var start = _pos;
        _pos++; // 'i'
        var numberStart = _pos;
        var negative = false;
        if (_pos < _data.Length && _data[_pos] == (byte)'-')
        {
            negative = true;
            _pos++;
        }
        var digitsStart = _pos;
        while (_pos < _data.Length && _data[_pos] >= (byte)'0' && _data[_pos] <= (byte)'9')
        {
            _pos++;
            if (_pos - digitsStart > MaxIntegerDigits)
                throw new TorrentMetainfoFormatException("integer-overflow");
        }
        var digits = _pos - digitsStart;
        if (digits == 0) throw new TorrentMetainfoFormatException("integer-empty");
        if (_pos >= _data.Length || _data[_pos] != (byte)'e')
            throw new TorrentMetainfoFormatException("integer-unterminated");
        if (digits > 1 && _data[digitsStart] == (byte)'0')
            throw new TorrentMetainfoFormatException("integer-leading-zero");
        if (negative && digits == 1 && _data[digitsStart] == (byte)'0')
            throw new TorrentMetainfoFormatException("integer-negative-zero");
        var text = Encoding.ASCII.GetString(_data, numberStart, _pos - numberStart);
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw new TorrentMetainfoFormatException("integer-overflow");
        _pos++; // 'e'
        return BencodeValue.FromInteger(value, start, _pos);
    }

    private BencodeValue ReadByteString()
    {
        var start = _pos;
        var digitsStart = _pos;
        while (_pos < _data.Length && _data[_pos] >= (byte)'0' && _data[_pos] <= (byte)'9')
        {
            _pos++;
            if (_pos - digitsStart > MaxLengthDigits)
                throw new TorrentMetainfoFormatException("string-length-overflow");
        }
        var digits = _pos - digitsStart;
        if (digits == 0 || _pos >= _data.Length || _data[_pos] != (byte)':')
            throw new TorrentMetainfoFormatException("string-length-invalid");
        if (digits > 1 && _data[digitsStart] == (byte)'0')
            throw new TorrentMetainfoFormatException("string-length-leading-zero");
        var lengthText = Encoding.ASCII.GetString(_data, digitsStart, digits);
        if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
            throw new TorrentMetainfoFormatException("string-length-overflow");
        _pos++; // ':'
        if (length < 0 || length > _data.Length - _pos)
            throw new TorrentMetainfoFormatException("string-truncated");
        var bytes = new byte[length];
        Buffer.BlockCopy(_data, _pos, bytes, 0, length);
        _pos += length;
        return BencodeValue.FromByteString(bytes, start, _pos);
    }

    private BencodeValue ReadList(int depth)
    {
        var start = _pos;
        _pos++; // 'l'
        var items = new List<BencodeValue>();
        while (true)
        {
            if (_pos >= _data.Length) throw new TorrentMetainfoFormatException("list-unterminated");
            if (_data[_pos] == (byte)'e')
            {
                _pos++;
                return BencodeValue.FromList(items, start, _pos);
            }
            items.Add(ReadValue(depth + 1));
        }
    }

    private BencodeValue ReadDictionary(int depth)
    {
        var start = _pos;
        _pos++; // 'd'
        var pairs = new List<KeyValuePair<byte[], BencodeValue>>();
        byte[]? previousKey = null;
        while (true)
        {
            if (_pos >= _data.Length) throw new TorrentMetainfoFormatException("dict-unterminated");
            if (_data[_pos] == (byte)'e')
            {
                _pos++;
                return BencodeValue.FromDictionary(pairs, start, _pos);
            }
            if (_data[_pos] < (byte)'0' || _data[_pos] > (byte)'9')
                throw new TorrentMetainfoFormatException("dict-key-not-string");
            var keyValue = ReadByteString();
            var key = keyValue.Bytes;
            // BEP 3: dictionary keys are sorted bytewise and unique.
            if (previousKey is not null)
            {
                var order = CompareBytes(previousKey, key);
                if (order == 0) throw new TorrentMetainfoFormatException("duplicate-dict-key");
                if (order > 0) throw new TorrentMetainfoFormatException("unsorted-dict-key");
            }
            previousKey = key;
            var value = ReadValue(depth + 1);
            pairs.Add(new KeyValuePair<byte[], BencodeValue>(key, value));
        }
    }

    private static int CompareBytes(byte[] left, byte[] right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            var diff = left[i].CompareTo(right[i]);
            if (diff != 0) return diff;
        }
        return left.Length.CompareTo(right.Length);
    }
}

internal enum BencodeKind
{
    Integer,
    ByteString,
    List,
    Dictionary,
}

internal sealed class BencodeValue
{
    private BencodeValue(BencodeKind kind, int start, int end, long integer, byte[] bytes,
        IReadOnlyList<BencodeValue>? items, IReadOnlyList<KeyValuePair<byte[], BencodeValue>>? pairs)
    {
        Kind = kind;
        Start = start;
        End = end;
        Integer = integer;
        Bytes = bytes;
        Items = items ?? Array.Empty<BencodeValue>();
        Pairs = pairs ?? Array.Empty<KeyValuePair<byte[], BencodeValue>>();
    }

    public BencodeKind Kind { get; }
    public int Start { get; }
    public int End { get; }
    public long Integer { get; }
    public byte[] Bytes { get; }
    public IReadOnlyList<BencodeValue> Items { get; }
    public IReadOnlyList<KeyValuePair<byte[], BencodeValue>> Pairs { get; }

    public static BencodeValue FromInteger(long value, int start, int end)
        => new(BencodeKind.Integer, start, end, value, Array.Empty<byte>(), null, null);

    public static BencodeValue FromByteString(byte[] bytes, int start, int end)
        => new(BencodeKind.ByteString, start, end, 0, bytes, null, null);

    public static BencodeValue FromList(IReadOnlyList<BencodeValue> items, int start, int end)
        => new(BencodeKind.List, start, end, 0, Array.Empty<byte>(), items, null);

    public static BencodeValue FromDictionary(IReadOnlyList<KeyValuePair<byte[], BencodeValue>> pairs, int start, int end)
        => new(BencodeKind.Dictionary, start, end, 0, Array.Empty<byte>(), null, pairs);

    public bool TryGet(string asciiKey, out BencodeValue value)
    {
        foreach (var pair in Pairs)
        {
            if (pair.Key.Length == asciiKey.Length)
            {
                var matches = true;
                for (var i = 0; i < pair.Key.Length; i++)
                {
                    if (pair.Key[i] != (byte)asciiKey[i])
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches)
                {
                    value = pair.Value;
                    return true;
                }
            }
        }
        value = null!;
        return false;
    }
}
