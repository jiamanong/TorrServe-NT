using System;
using System.Collections.Generic;
using System.Text;

namespace TorrServe.Core.Utilities;

/// <summary>
/// W10.28-rf1: minimal byte-mode QR encoder (error correction M, versions 1-4)
/// for the tray widget's "Show QR code" section. Mirrors the macOS
/// <c>QRCodeGenerator</c> (CIFilter.qrCodeGenerator, correctionLevel "M") and
/// returns the module matrix without the quiet zone (true = dark).
/// </summary>
public static class QrCodeGenerator
{
    private sealed record VersionInfo(int Version, int Size, int DataCodewords, int EcCodewordsPerBlock, int BlockCount);

    private static readonly VersionInfo[] VersionTable =
    {
        new(1, 21, 16, 10, 1),
        new(2, 25, 28, 16, 1),
        new(3, 29, 44, 26, 1),
        new(4, 33, 64, 18, 2),
    };

    private static readonly byte[] ExpTable = new byte[512];
    private static readonly byte[] LogTable = new byte[256];

    static QrCodeGenerator()
    {
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            ExpTable[i] = (byte)x;
            LogTable[x] = (byte)i;
            x <<= 1;
            if (x >= 256) x ^= 0x11D;
        }
        for (var i = 255; i < 512; i++) ExpTable[i] = ExpTable[i - 255];
    }

    /// <summary>Returns the QR module matrix (row-major, true = dark), or null.</summary>
    public static bool[,]? Encode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var bytes = Encoding.UTF8.GetBytes(text);

        VersionInfo? info = null;
        foreach (var candidate in VersionTable)
        {
            if (bytes.Length <= candidate.DataCodewords - 2)
            {
                info = candidate;
                break;
            }
        }
        if (info is null) return null;

        var codewords = BuildCodewords(bytes, info);
        var size = info.Size;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        void SetFunc(int x, int y, bool dark)
        {
            if (x < 0 || y < 0 || x >= size || y >= size) return;
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }

        // Timing patterns (drawn before the finders, which overwrite their ends).
        for (var i = 0; i < size; i++)
        {
            SetFunc(6, i, i % 2 == 0);
            SetFunc(i, 6, i % 2 == 0);
        }

        // Finder patterns with their 1-module separators.
        void DrawFinder(int cx, int cy)
        {
            for (var dy = -4; dy <= 4; dy++)
            for (var dx = -4; dx <= 4; dx++)
            {
                var x = cx + dx;
                var y = cy + dy;
                if (x < 0 || x >= size || y < 0 || y >= size) continue;
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunc(x, y, dist != 2 && dist != 4);
            }
        }
        DrawFinder(3, 3);
        DrawFinder(size - 4, 3);
        DrawFinder(3, size - 4);

        // Alignment pattern (versions 2-4 have one, centered at size - 7).
        if (info.Version >= 2)
        {
            var center = size - 7;
            for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
            {
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunc(center + dx, center + dy, dist != 1);
            }
        }

        // Reserve format info cells (drawn again after masking).
        DrawFormatBits(0);

        // Place codeword bits in the two-column zig-zag.
        var bitIndex = 0;
        var totalBits = codewords.Length * 8;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y, x] && bitIndex < totalBits)
                    {
                        modules[y, x] = GetBit(codewords[bitIndex >> 3], 7 - (bitIndex & 7));
                        bitIndex++;
                    }
                }
            }
        }

        // Pick the lowest-penalty mask.
        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            ApplyMask(modules, isFunction, size, mask);
            DrawFormatBits(mask);
            var penalty = ComputePenalty(modules, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
            }
            ApplyMask(modules, isFunction, size, mask);
        }
        ApplyMask(modules, isFunction, size, bestMask);
        DrawFormatBits(bestMask);
        return modules;

        void DrawFormatBits(int mask)
        {
            // Error correction level M format bits = 0b00.
            var data = mask;
            var rem = data;
            for (var i = 0; i < 10; i++)
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            var bits = ((data << 10) | rem) ^ 0x5412;

            for (var i = 0; i <= 5; i++) SetFunc(8, i, GetBit(bits, i));
            SetFunc(8, 7, GetBit(bits, 6));
            SetFunc(8, 8, GetBit(bits, 7));
            SetFunc(7, 8, GetBit(bits, 8));
            for (var i = 9; i < 15; i++) SetFunc(14 - i, 8, GetBit(bits, i));

            for (var i = 0; i < 8; i++) SetFunc(size - 1 - i, 8, GetBit(bits, i));
            for (var i = 8; i < 15; i++) SetFunc(8, size - 15 + i, GetBit(bits, i));
            SetFunc(8, size - 8, true); // always dark
        }
    }

    private static byte[] BuildCodewords(byte[] bytes, VersionInfo info)
    {
        var bits = new List<bool>(info.DataCodewords * 8);
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, bytes.Length, 8);
        foreach (var b in bytes) AppendBits(bits, b, 8);

        var capacityBits = info.DataCodewords * 8;
        for (var i = 0; i < 4 && bits.Count < capacityBits; i++) bits.Add(false);
        while (bits.Count % 8 != 0) bits.Add(false);
        var pad = 0xEC;
        while (bits.Count < capacityBits)
        {
            AppendBits(bits, pad, 8);
            pad = pad == 0xEC ? 0x11 : 0xEC;
        }

        var data = new byte[info.DataCodewords];
        for (var i = 0; i < data.Length; i++)
        {
            var value = 0;
            for (var j = 0; j < 8; j++)
                value = (value << 1) | (bits[i * 8 + j] ? 1 : 0);
            data[i] = (byte)value;
        }

        var blockDataLen = info.DataCodewords / info.BlockCount;
        var blockData = new byte[info.BlockCount][];
        var blockEc = new byte[info.BlockCount][];
        for (var b = 0; b < info.BlockCount; b++)
        {
            blockData[b] = new byte[blockDataLen];
            Array.Copy(data, b * blockDataLen, blockData[b], 0, blockDataLen);
            blockEc[b] = ReedSolomon(blockData[b], info.EcCodewordsPerBlock);
        }

        var result = new byte[info.DataCodewords + info.EcCodewordsPerBlock * info.BlockCount];
        var pos = 0;
        for (var i = 0; i < blockDataLen; i++)
            for (var b = 0; b < info.BlockCount; b++)
                result[pos++] = blockData[b][i];
        for (var i = 0; i < info.EcCodewordsPerBlock; i++)
            for (var b = 0; b < info.BlockCount; b++)
                result[pos++] = blockEc[b][i];
        return result;
    }

    private static byte[] ReedSolomon(byte[] data, int ecLength)
    {
        // Generator polynomial product of (x - alpha^i), low-to-high coefficients.
        var gen = new byte[] { 1 };
        for (var i = 0; i < ecLength; i++)
        {
            var root = ExpTable[i];
            var next = new byte[gen.Length + 1];
            for (var j = 0; j < gen.Length; j++)
            {
                next[j] ^= Multiply(gen[j], root);
                next[j + 1] ^= gen[j];
            }
            gen = next;
        }

        var message = new byte[data.Length + ecLength];
        Array.Copy(data, message, data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            var factor = message[i];
            if (factor == 0) continue;
            for (var j = 0; j <= ecLength; j++)
                message[i + j] ^= Multiply(gen[ecLength - j], factor);
        }

        var ec = new byte[ecLength];
        Array.Copy(message, data.Length, ec, 0, ecLength);
        return ec;
    }

    private static byte Multiply(byte a, byte b)
        => a == 0 || b == 0 ? (byte)0 : ExpTable[LogTable[a] + LogTable[b]];

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (var i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
    }

    private static bool GetBit(int value, int index) => ((value >> index) & 1) != 0;

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            if (isFunction[y, x]) continue;
            var invert = mask switch
            {
                0 => (x + y) % 2 == 0,
                1 => y % 2 == 0,
                2 => x % 3 == 0,
                3 => (x + y) % 3 == 0,
                4 => (x / 3 + y / 2) % 2 == 0,
                5 => x * y % 2 + x * y % 3 == 0,
                6 => (x * y % 2 + x * y % 3) % 2 == 0,
                7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
                _ => false,
            };
            if (invert) modules[y, x] = !modules[y, x];
        }
    }

    private static int ComputePenalty(bool[,] modules, int size)
    {
        var penalty = 0;

        // N1: runs of 5+ same-color modules in rows and columns.
        for (var y = 0; y < size; y++)
        {
            var run = 1;
            for (var x = 1; x < size; x++)
            {
                if (modules[y, x] == modules[y, x - 1])
                {
                    run++;
                    if (run == 5) penalty += 3;
                    else if (run > 5) penalty++;
                }
                else run = 1;
            }
        }
        for (var x = 0; x < size; x++)
        {
            var run = 1;
            for (var y = 1; y < size; y++)
            {
                if (modules[y, x] == modules[y - 1, x])
                {
                    run++;
                    if (run == 5) penalty += 3;
                    else if (run > 5) penalty++;
                }
                else run = 1;
            }
        }

        // N2: 2x2 blocks of the same color.
        for (var y = 0; y < size - 1; y++)
        for (var x = 0; x < size - 1; x++)
        {
            var c = modules[y, x];
            if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
                penalty += 3;
        }

        // N3: 1:1:3:1:1 finder-like pattern with 4 light modules on one side.
        for (var y = 0; y < size; y++)
        {
            var window = 0;
            for (var x = 0; x < size; x++)
            {
                window = ((window << 1) | (modules[y, x] ? 1 : 0)) & 0x7FF;
                if (x >= 10 && (window == 0x05D || window == 0x5D0)) penalty += 40;
            }
        }
        for (var x = 0; x < size; x++)
        {
            var window = 0;
            for (var y = 0; y < size; y++)
            {
                window = ((window << 1) | (modules[y, x] ? 1 : 0)) & 0x7FF;
                if (y >= 10 && (window == 0x05D || window == 0x5D0)) penalty += 40;
            }
        }

        // N4: dark/light balance.
        var dark = 0;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
            if (modules[y, x]) dark++;
        var total = size * size;
        var percent = dark * 100.0 / total;
        penalty += (int)(Math.Abs(percent - 50) / 5) * 10;
        return penalty;
    }
}
