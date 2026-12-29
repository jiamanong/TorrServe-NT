using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services;

/// <summary>
/// PM-043 fixed policy for the poster/image disk cache. Only https URLs on
/// the known metadata image hosts are cached; cache keys are SHA-256 digests
/// of a normalized URL so no URL text ever reaches the file system.
/// </summary>
public static class ImageCachePolicy
{
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public const long MaxTotalCacheBytes = 128L * 1024 * 1024;
    public const int MaxEntries = 2048;

    public static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(7);
    public static readonly TimeSpan MaxTtl = TimeSpan.FromDays(30);

    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        TmdbSecureDnsPolicy.ImageHost, // image.tmdb.org (Phase 2 fallback pipeline)
        "m.media-amazon.com",          // OMDb / IMDb posters
        "ia.media-imdb.com",
        "kinopoiskapiunofficial.tech", // Kinopoisk API posters
        "st.kp.yandex.net",
        "avatars.mds.yandex.net",
    };

    private static readonly string[] AllowedHostSuffixes =
    {
        ".anilist.co",
    };

    public static bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (AllowedHosts.Contains(normalized)) return true;
        foreach (var suffix in AllowedHostSuffixes)
            if (normalized.EndsWith(suffix, StringComparison.Ordinal)) return true;
        return false;
    }

    public static bool TryCreateRequest(string? url, out ImageRequest request)
    {
        request = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        if (trimmed.Length > 2048) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Port != 443) return false;
        var host = uri.Host.ToLowerInvariant();
        if (!IsAllowedHost(host)) return false;

        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        // Fragments are client-side only; keep the path and query in the key
        // because different TMDB sizes/params are different images.
        var normalized = $"https://{host}{path}{uri.Query}";
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var cleanUri)) return false;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        request = new ImageRequest(cleanUri, host, normalized, key);
        return true;
    }

    /// <summary>Content sniffing for the raster poster formats TMDB and other providers serve.</summary>
    public static bool TryClassifyImageBytes(ReadOnlySpan<byte> bytes, out string extension, out string contentType)
    {
        extension = string.Empty;
        contentType = string.Empty;
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            extension = "jpg";
            contentType = "image/jpeg";
            return true;
        }
        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes.Length >= png.Length && bytes[..png.Length].SequenceEqual(png))
        {
            extension = "png";
            contentType = "image/png";
            return true;
        }
        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8'
            && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a')
        {
            extension = "gif";
            contentType = "image/gif";
            return true;
        }
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
        {
            extension = "webp";
            contentType = "image/webp";
            return true;
        }
        return false;
    }

    /// <summary>
    /// Coarse header validation; the actual format is always sniffed from the
    /// bytes. Missing Content-Type is allowed, HTML/JSON/text is not.
    /// </summary>
    public static bool IsAllowedContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return true;
        var value = contentType.Trim();
        return value.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || value.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || value.Equals("binary/octet-stream", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record ImageRequest(Uri Uri, string Host, string NormalizedUrl, string CacheKey);

public enum ImageCacheStatus
{
    Hit,
    Downloaded,
    Stale,
    Unavailable,
    NotEligible,
}

public sealed record ImageCacheResult(
    ImageCacheStatus Status,
    byte[]? Bytes,
    string? FilePath,
    string? ContentType)
{
    public bool HasImage => Bytes is { Length: > 0 } || !string.IsNullOrEmpty(FilePath);
}

public interface IImageCache
{
    Task<ImageCacheResult> GetImageAsync(string? url, CancellationToken cancellationToken = default);
}
