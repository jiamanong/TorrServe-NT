using System;
using System.Text.RegularExpressions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

/// <summary>
/// Normalized origin and path policy for one configured Jackett server.
/// Every request (initial URL and redirect hop) is validated against this
/// scope before it is sent, so a search-result link or redirect cannot make
/// the client contact another host, downgrade the scheme, carry userinfo or
/// switch ports. Loopback, LAN and private addresses are allowed on purpose:
/// Jackett is commonly self-hosted.
/// </summary>
public sealed class JackettRequestScope
{
    private static readonly Regex DuplicateSlashes = new(@"/{2,}", RegexOptions.Compiled);

    private JackettRequestScope(string scheme, string host, int port, string authority, string basePath, string? apiKey)
    {
        Scheme = scheme;
        Host = host;
        Port = port;
        Authority = authority;
        BasePath = basePath;
        ApiKey = apiKey;
    }

    public string Scheme { get; }
    public string Host { get; }
    public int Port { get; }
    public string Authority { get; }
    public string BasePath { get; }
    public string? ApiKey { get; }

    public static JackettRequestScope FromConfiguration(JackettConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var server = configuration.NormalizedServerUri;
        if (server is null)
        {
            var httpsRequired = configuration.UsesHttpScheme && !configuration.AllowHttp;
            var message = httpsRequired ? "Jackett address must use HTTPS." : "Enter a valid Jackett address.";
            throw TorrentAddDiagnostics.InvalidArgument(new TorrentDiagnostic(
                TorrentAddError.InvalidConfiguration,
                TorrentAddStage.Request,
                httpsRequired ? "https-required" : "invalid-address",
                message), nameof(configuration));
        }
        if (!configuration.AllowUnauthenticated && !configuration.HasApiKey)
        {
            throw TorrentAddDiagnostics.InvalidArgument(new TorrentDiagnostic(
                TorrentAddError.InvalidConfiguration,
                TorrentAddStage.Request,
                "api-key-missing",
                "Enter the Jackett API key."), nameof(configuration));
        }
        var apiKey = configuration.HasApiKey ? configuration.ApiKey.Trim() : null;
        return Create(server, apiKey, nameof(configuration));
    }

    internal static JackettRequestScope Create(Uri server, string? apiKey, string paramName)
    {
        if (server is null || !server.IsAbsoluteUri || string.IsNullOrWhiteSpace(server.Host))
            throw InvalidAddress("Enter a valid Jackett address.", "invalid-address", paramName);
        var scheme = server.Scheme.ToLowerInvariant();
        if (scheme != Uri.UriSchemeHttp && scheme != Uri.UriSchemeHttps)
            throw InvalidAddress("Enter a valid Jackett address.", "invalid-scheme", paramName);
        if (!string.IsNullOrEmpty(server.UserInfo))
            throw InvalidAddress("Jackett address must not contain a username or password.", "userinfo-not-allowed", paramName);
        var host = server.IdnHost.ToLowerInvariant();
        if (string.IsNullOrEmpty(host))
            throw InvalidAddress("Enter a valid Jackett address.", "invalid-host", paramName);
        foreach (var character in host)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
                throw InvalidAddress("Enter a valid Jackett address.", "invalid-host", paramName);
        }
        var port = server.Port;
        if (port is <= 0 or > 65535)
            throw InvalidAddress("Enter a valid Jackett address.", "invalid-port", paramName);
        string basePath;
        try
        {
            basePath = NormalizePath(server.AbsolutePath);
        }
        catch (FormatException error)
        {
            throw TorrentAddDiagnostics.InvalidArgument(new TorrentDiagnostic(
                TorrentAddError.InvalidConfiguration,
                TorrentAddStage.Request,
                error.Message,
                "Enter a valid Jackett address."), paramName);
        }
        // GetLeftPart(Authority) lowercases the host, keeps IPv6 brackets and
        // omits default ports, which is the normalized origin used on the wire.
        var authority = server.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        return new JackettRequestScope(scheme, host, port, authority, basePath, apiKey);
    }

    public bool IsSameOrigin(Uri? candidate)
    {
        if (candidate is null || !candidate.IsAbsoluteUri) return false;
        return string.Equals(candidate.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.IdnHost, Host, StringComparison.OrdinalIgnoreCase)
            && candidate.Port == Port;
    }

    /// <summary>
    /// Returns null when <paramref name="candidate"/> is an allowed http(s)
    /// URL on this origin, otherwise the typed origin-policy diagnostic.
    /// Any path on the configured origin is accepted so Jackett's /dl/&lt;indexer&gt;
    /// aliases and reverse-proxy base paths keep working; paths are still
    /// normalized and checked for traversal.
    /// </summary>
    public TorrentDiagnostic? ValidateHttpUri(Uri? candidate, TorrentAddStage stage, bool isRedirect = false)
    {
        if (candidate is null || !candidate.IsAbsoluteUri)
            return new(TorrentAddError.InvalidEndpoint, stage, "relative-url", "Jackett returned a relative or invalid URL.");
        var scheme = candidate.Scheme;
        if (!scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return new(TorrentAddError.OriginPolicy, stage, "unsupported-scheme", "Jackett returned a URL with an unsupported scheme.");
        if (!string.IsNullOrEmpty(candidate.UserInfo))
            return new(TorrentAddError.OriginPolicy, stage, "embedded-credentials", "Jackett returned a URL with embedded credentials.");
        if (!IsSameOrigin(candidate))
            return new(TorrentAddError.OriginPolicy, stage,
                isRedirect ? "cross-origin-redirect" : "cross-origin-download",
                isRedirect
                    ? "Jackett redirected to a different server."
                    : "The download link points to a different server than the configured Jackett address.");
        try
        {
            _ = NormalizePath(candidate.AbsolutePath);
        }
        catch (FormatException error)
        {
            return new(TorrentAddError.InvalidEndpoint, stage, error.Message, "Jackett returned a URL with an invalid path.");
        }
        return null;
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        if (!path.StartsWith('/')) path = "/" + path;
        if (path.Contains('\\')) throw new FormatException("path-backslash");
        foreach (var character in path)
        {
            if (char.IsControl(character)) throw new FormatException("path-control-char");
        }
        path = DuplicateSlashes.Replace(path, "/");
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            // Unescape a few layers so %2e%2e and %252e%252e both reach the
            // dot-segment check before a proxy could decode them again.
            var decoded = segment;
            for (var pass = 0; pass < 3; pass++)
            {
                var next = Uri.UnescapeDataString(decoded);
                if (string.Equals(next, decoded, StringComparison.Ordinal)) break;
                decoded = next;
            }
            if (decoded is "." or ".." || decoded.Contains('/') || decoded.Contains('\\'))
                throw new FormatException("path-traversal");
            foreach (var character in decoded)
            {
                if (char.IsControl(character)) throw new FormatException("path-control-char");
            }
        }
        if (path.Length > 1) path = path.TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    private static ArgumentException InvalidAddress(string message, string code, string paramName)
        => TorrentAddDiagnostics.InvalidArgument(new TorrentDiagnostic(
            TorrentAddError.InvalidConfiguration,
            TorrentAddStage.Request,
            code,
            message), paramName);
}
