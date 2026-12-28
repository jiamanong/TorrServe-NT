using System.Net;
using System.Text.RegularExpressions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

/// <summary>
/// Resolves the Jackett-compatible Torznab XML and JSON API endpoints from
/// the user-supplied server address. Accepts a plain base URL (with optional
/// reverse-proxy path) or a full Jackett-compatible endpoint URL, normalizes
/// slashes, preserves non-API query parameters and never duplicates API paths.
/// </summary>
public sealed class JackettEndpoints
{
    private readonly string? _apiKey;

    internal JackettEndpoints(
        Uri torznab,
        Uri json,
        IReadOnlyList<KeyValuePair<string, string>> preservedQuery,
        string? apiKey)
    {
        Torznab = torznab;
        Json = json;
        PreservedQuery = preservedQuery;
        _apiKey = apiKey;
    }

    public Uri Torznab { get; }
    public Uri Json { get; }
    public IReadOnlyList<KeyValuePair<string, string>> PreservedQuery { get; }

    public Uri BuildTorznabUri(params (string Key, string Value)[] operationQuery)
        => BuildUri(Torznab, operationQuery);

    public Uri BuildJsonUri(params (string Key, string Value)[] operationQuery)
        => BuildUri(Json, operationQuery);

    private Uri BuildUri(Uri endpoint, IReadOnlyList<(string Key, string Value)> operationQuery)
    {
        var query = new List<KeyValuePair<string, string>>(PreservedQuery);
        if (!string.IsNullOrEmpty(_apiKey)) query.Add(new("apikey", _apiKey));
        foreach (var pair in operationQuery)
        {
            query.RemoveAll(existing => string.Equals(existing.Key, pair.Key, StringComparison.OrdinalIgnoreCase));
            query.Add(new(pair.Key, pair.Value));
        }
        if (query.Count == 0) return endpoint;
        var builder = new UriBuilder(endpoint)
        {
            Query = string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))
        };
        return builder.Uri;
    }
}

public static partial class JackettEndpointResolver
{
    private static readonly HashSet<string> ManagedQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "apikey", "passkey", "t", "q", "limit", "query"
    };

    [GeneratedRegex(@"/{2,}")]
    private static partial Regex DuplicateSlashes();

    [GeneratedRegex(@"^(?<prefix>.*)/api/v2\.0/indexers/(?<indexer>[^/]+)/results/torznab/api$", RegexOptions.IgnoreCase)]
    private static partial Regex JackettTorznabSuffix();

    [GeneratedRegex(@"^(?<prefix>.*)/api/v2\.0/indexers/(?<indexer>[^/]+)/results$", RegexOptions.IgnoreCase)]
    private static partial Regex JackettResultsSuffix();

    [GeneratedRegex(@"^(?<prefix>.*)/torznab/api$", RegexOptions.IgnoreCase)]
    private static partial Regex RootTorznabSuffix();

    public static JackettEndpoints Resolve(JackettConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var server = configuration.NormalizedServerUri;
        if (server is null)
        {
            throw new ArgumentException(
                configuration.UsesHttpScheme && !configuration.AllowHttp
                    ? "Jackett address must use HTTPS."
                    : "Enter a valid Jackett address.",
                nameof(configuration));
        }
        if (!configuration.AllowUnauthenticated && !configuration.HasApiKey)
            throw new ArgumentException("Enter the Jackett API key.", nameof(configuration));

        var path = NormalizePath(server.AbsolutePath);
        string torznabPath;
        string jsonPath;
        if (JackettTorznabSuffix().Match(path) is { Success: true } torznabMatch)
        {
            var prefix = Prefix(torznabMatch.Groups["prefix"].Value);
            var indexer = torznabMatch.Groups["indexer"].Value;
            torznabPath = Combine(prefix, $"api/v2.0/indexers/{indexer}/results/torznab/api");
            jsonPath = Combine(prefix, $"api/v2.0/indexers/{indexer}/results");
        }
        else if (JackettResultsSuffix().Match(path) is { Success: true } resultsMatch)
        {
            var prefix = Prefix(resultsMatch.Groups["prefix"].Value);
            var indexer = resultsMatch.Groups["indexer"].Value;
            jsonPath = Combine(prefix, $"api/v2.0/indexers/{indexer}/results");
            torznabPath = jsonPath + "/torznab/api";
        }
        else if (RootTorznabSuffix().Match(path) is { Success: true } torznabRootMatch)
        {
            var prefix = Prefix(torznabRootMatch.Groups["prefix"].Value);
            torznabPath = Combine(prefix, "torznab/api");
            jsonPath = Combine(prefix, "api/v2.0/indexers/all/results");
        }
        else
        {
            var prefix = Prefix(path);
            torznabPath = Combine(prefix, "api/v2.0/indexers/all/results/torznab/api");
            jsonPath = Combine(prefix, "api/v2.0/indexers/all/results");
        }

        var authority = server.GetLeftPart(UriPartial.Authority);
        var torznab = BuildEndpointUri(authority, torznabPath);
        var json = BuildEndpointUri(authority, jsonPath);
        var preserved = ParsePreservedQuery(server.Query);
        var apiKey = configuration.HasApiKey ? configuration.ApiKey.Trim() : null;
        return new JackettEndpoints(torznab, json, preserved, apiKey);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) path = "/";
        if (!path.StartsWith('/')) path = "/" + path;
        path = DuplicateSlashes().Replace(path, "/");
        if (path.Length > 1) path = path.TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    private static string Prefix(string value)
    {
        var prefix = DuplicateSlashes().Replace(value ?? string.Empty, "/").TrimEnd('/');
        if (prefix.Length == 0) return string.Empty;
        return prefix.StartsWith('/') ? prefix : "/" + prefix;
    }

    private static string Combine(string prefix, string relative)
    {
        var left = Prefix(prefix);
        var right = relative.Trim('/');
        return (left.Length == 0 ? "/" + right : left + "/" + right);
    }

    private static Uri BuildEndpointUri(string authority, string path)
        => new(authority.TrimEnd('/') + (path.StartsWith('/') ? path : "/" + path));

    private static IReadOnlyList<KeyValuePair<string, string>> ParsePreservedQuery(string query)
    {
        var trimmed = (query ?? string.Empty).TrimStart('?');
        if (trimmed.Length == 0) return [];
        var preserved = new List<KeyValuePair<string, string>>();
        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var rawKey = separator < 0 ? part : part[..separator];
            var rawValue = separator < 0 ? string.Empty : part[(separator + 1)..];
            var key = WebUtility.UrlDecode(rawKey);
            if (key.Length == 0 || ManagedQueryKeys.Contains(key)) continue;
            preserved.Add(new(key, WebUtility.UrlDecode(rawValue)));
        }
        return preserved;
    }
}
