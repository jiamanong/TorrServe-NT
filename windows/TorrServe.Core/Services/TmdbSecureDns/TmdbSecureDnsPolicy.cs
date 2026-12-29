using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace TorrServe.Core.Services;

/// <summary>
/// PM-042 fixed policy for the TMDB Secure DNS fallback. Only the two TMDB
/// hosts the application actually uses are eligible; no arbitrary host can be
/// resolved through the DoH resolver and no system DNS/proxy configuration is
/// modified.
/// </summary>
public static class TmdbSecureDnsPolicy
{
    public const string ApiHost = "api.themoviedb.org";
    public const string ImageHost = "image.tmdb.org";
    public const string DohHost = "dns.google";

    public static readonly Uri DohEndpoint = new("https://dns.google/resolve");
    public static readonly IReadOnlyList<IPAddress> DohPinnedAddresses =
        new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4") };

    public const int MaxDohResponseBytes = 16 * 1024;
    public const int MaxResponseBytes = 8 * 1024 * 1024;
    public const int MaxTtlSeconds = 300;
    public const int MaxCnameDepth = 8;

    public static readonly TimeSpan DohTimeout = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan FallbackConnectTimeout = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> EligibleHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ApiHost,
        ImageHost,
    };

    public static bool IsEligibleHost(string? host)
        => !string.IsNullOrEmpty(host) && EligibleHosts.Contains(host);

    /// <summary>
    /// Eligible requests only: HTTPS GET to the default 443 port, no user
    /// info, and one of the two fixed TMDB hosts.
    /// </summary>
    public static bool TryGetEligibleHost(Uri? uri, HttpMethod? method, out string host)
    {
        host = string.Empty;
        if (uri is null || method != HttpMethod.Get) return false;
        if (!uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Port != 443) return false;
        if (!IsEligibleHost(uri.Host)) return false;
        host = uri.Host.ToLowerInvariant();
        return true;
    }

    /// <summary>
    /// Classifies transport failures that may activate the fallback:
    /// DNS/name resolution, connect, timeout and connection-lost. TLS and
    /// proxy-tunnel failures are deliberately excluded so a certificate or
    /// proxy problem is never worked around.
    /// </summary>
    public static bool IsFallbackEligibleException(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        if (exception is OperationCanceledException) return true; // internal connect timeout
        if (exception is IOException) return true;
        if (exception is SocketException socket) return IsFallbackEligibleSocketError(socket.SocketErrorCode);
        if (exception is HttpRequestException http)
        {
            if (http.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
                return true;
            if (http.InnerException is SocketException innerSocket)
                return IsFallbackEligibleSocketError(innerSocket.SocketErrorCode);
            if (http.InnerException is IOException or TimeoutException) return true;
        }
        return false;
    }

    public static bool IsFallbackEligibleSocketError(SocketError error) => error is
        SocketError.HostNotFound or
        SocketError.TryAgain or
        SocketError.NoData or
        SocketError.NoRecovery or
        SocketError.TimedOut or
        SocketError.ConnectionRefused or
        SocketError.ConnectionReset or
        SocketError.ConnectionAborted or
        SocketError.NetworkUnreachable or
        SocketError.HostUnreachable or
        SocketError.NetworkDown or
        SocketError.HostDown or
        SocketError.NetworkReset or
        SocketError.AddressNotAvailable;

    /// <summary>Strict dotted-quad IPv4 parse; rejects shorthand and leading zeros.</summary>
    public static bool TryParseCanonicalIPv4(string? text, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrEmpty(text)) return false;
        var parts = text.Split('.');
        if (parts.Length != 4) return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.Length > 3) return false;
            if (part.Length > 1 && part[0] == '0') return false;
            foreach (var c in part)
                if (c is < '0' or > '9') return false;
        }
        if (!IPAddress.TryParse(text, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork) return false;
        address = parsed;
        return true;
    }

    /// <summary>
    /// True only for globally routable IPv4 addresses. Loopback, private,
    /// link-local, CGNAT, documentation/benchmark, multicast and reserved
    /// ranges are refused so a poisoned DNS answer cannot redirect TMDB
    /// traffic to a local or non-public peer.
    /// </summary>
    public static bool IsPublicIPv4Address(IPAddress? address)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4) return false;
        var a = bytes[0];
        var b = bytes[1];
        var c = bytes[2];
        if (a == 0) return false;                                  // 0.0.0.0/8
        if (a == 10) return false;                                 // 10.0.0.0/8
        if (a == 100 && b >= 64 && b <= 127) return false;         // 100.64.0.0/10 CGNAT
        if (a == 127) return false;                                // loopback
        if (a == 169 && b == 254) return false;                    // link-local
        if (a == 172 && b >= 16 && b <= 31) return false;          // 172.16.0.0/12
        if (a == 192 && b == 0 && c == 0) return false;            // 192.0.0.0/24
        if (a == 192 && b == 0 && c == 2) return false;            // TEST-NET-1
        if (a == 192 && b == 88 && c == 99) return false;          // 6to4 relay anycast
        if (a == 192 && b == 168) return false;                    // home/private
        if (a == 198 && (b == 18 || b == 19)) return false;        // 198.18.0.0/15 benchmark
        if (a == 198 && b == 51 && c == 100) return false;         // TEST-NET-2
        if (a == 203 && b == 0 && c == 113) return false;          // TEST-NET-3
        if (a >= 224) return false;                                // multicast + reserved + broadcast
        return true;
    }

    /// <summary>Normalizes a DNS owner/CNAME name; rejects malformed names.</summary>
    public static string? NormalizeDnsName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var name = value.Trim();
        if (name.EndsWith('.')) name = name[..^1];
        if (name.Length == 0 || name.Length > 253) return null;
        foreach (var label in name.Split('.'))
        {
            if (label.Length == 0 || label.Length > 63) return null;
            if (label[0] == '-' || label[^1] == '-') return null;
            foreach (var c in label)
            {
                var valid = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-';
                if (!valid) return null;
            }
        }
        return name.ToLowerInvariant();
    }

    public static int ClampTtl(int ttlSeconds)
        => ttlSeconds < 0 ? 0 : Math.Min(ttlSeconds, MaxTtlSeconds);
}
