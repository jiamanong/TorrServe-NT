using System;
using System.Text;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

/// <summary>
/// Beta 2: built-in metadata API keys stored as obfuscated fragments in
/// <see cref="EmbeddedMetadataKeyData"/>. The obfuscation only deters casual
/// inspection of source and binary strings; it is not cryptographic
/// protection. Keys are decoded on demand (no process-wide plaintext cache),
/// temporary byte buffers are cleared, and failures degrade to null without
/// logging or throwing key material.
/// </summary>
internal sealed class EmbeddedMetadataKeyProvider : IBuiltInMetadataKeys
{
    private const byte PrintableMin = 0x21;
    private const byte PrintableMax = 0x7E;

    public string? GetApiKey(MetadataProvider provider)
    {
        var (fragments, salt) = BlobFor(provider);
        return fragments is null ? null : Decode(fragments, salt);
    }

    public bool HasApiKey(MetadataProvider provider)
    {
        var (fragments, _) = BlobFor(provider);
        return fragments is not null && HasValidShape(fragments);
    }

    private static (byte[][]? Fragments, byte Salt) BlobFor(MetadataProvider provider) => provider switch
    {
        MetadataProvider.Tmdb => (EmbeddedMetadataKeyData.TmdbFragments, EmbeddedMetadataKeyData.TmdbSalt),
        MetadataProvider.Omdb => (EmbeddedMetadataKeyData.OmdbFragments, EmbeddedMetadataKeyData.OmdbSalt),
        MetadataProvider.Kinopoisk => (EmbeddedMetadataKeyData.KinopoiskFragments, EmbeddedMetadataKeyData.KinopoiskSalt),
        _ => (null, 0),
    };

    private static bool HasValidShape(byte[][] fragments)
    {
        if (fragments.Length != EmbeddedMetadataKeyData.FragmentCount) return false;
        int total = 0;
        for (int c = 0; c < fragments.Length; c++)
        {
            if (fragments[c] is null) return false;
            total += fragments[c].Length;
        }
        if (total == 0) return false;
        int baseLength = total / EmbeddedMetadataKeyData.FragmentCount;
        int remainder = total % EmbeddedMetadataKeyData.FragmentCount;
        for (int c = 0; c < fragments.Length; c++)
        {
            if (fragments[c].Length != baseLength + (c < remainder ? 1 : 0)) return false;
        }
        return true;
    }

    private static string? Decode(byte[][] fragments, byte salt)
    {
        if (!HasValidShape(fragments)) return null;
        int total = 0;
        for (int c = 0; c < fragments.Length; c++) total += fragments[c].Length;
        var plain = new byte[total];
        try
        {
            int offset = 0;
            for (int c = 0; c < fragments.Length; c++)
            {
                var fragment = fragments[c];
                for (int j = 0; j < fragment.Length; j++)
                {
                    byte mask = EmbeddedMetadataKeyData.Mask[(j * 3 + c * 5 + salt) & 15];
                    byte transform = (byte)((j * 11 + c * 37 + salt) & 0xFF);
                    byte value = (byte)(fragment[j] ^ mask ^ transform);
                    if (value < PrintableMin || value > PrintableMax) return null;
                    plain[offset + j] = value;
                }
                offset += fragment.Length;
            }
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            Array.Clear(plain, 0, plain.Length);
        }
    }
}
