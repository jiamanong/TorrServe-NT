using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TorrServe.Core.Services.AppUpdates;

public enum AppUpdateErrorKind
{
    Network,
    ApiUnavailable,
    RateLimited,
    InvalidFeed,
    ChecksumMismatch,
    DownloadInterrupted,
    InsufficientSpace,
    InvalidArchive,
    NotWritable,
    ScoopManaged,
    ApplyFailed,
    RollbackIncomplete,
    Cancelled,
    Unknown,
}

public sealed class AppUpdateException : Exception
{
    public AppUpdateException(AppUpdateErrorKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }

    public AppUpdateErrorKind Kind { get; }
}

public sealed record AppUpdateAsset(string Name, Uri DownloadUri, long Size, string? Digest);

public sealed record AppUpdateRelease(
    string Tag,
    AppSemanticVersion Version,
    string Title,
    string ReleaseNotes,
    Uri HtmlUrl,
    bool IsPrerelease,
    DateTimeOffset? PublishedAt,
    AppUpdateAsset ZipAsset,
    AppUpdateAsset ChecksumAsset);

/// <summary>
/// Fixed update endpoints. There is no user-configurable feed override: the
/// release feed is always the official repository's GitHub Releases API.
/// </summary>
public static class AppUpdateUriPolicy
{
    public const string RepositoryOwner = "jiamanong";
    public const string RepositoryName = "TorrServe-NT";
    public static readonly Uri ReleasesApiUri =
        new($"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases?per_page=30");

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    };

    public static Uri ValidateApiUri(Uri? uri)
    {
        if (uri is null
            || !uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort
            || !string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "The GitHub API URL is not allowed.");
        return uri;
    }

    public static Uri ValidateDownloadUri(Uri? uri)
    {
        if (uri is null
            || !uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort
            || !AllowedDownloadHosts.Contains(uri.Host))
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "The release asset download URL is not allowed.");
        return uri;
    }

    public static bool IsAllowedReleasePage(Uri? uri)
        => uri is not null
           && uri.IsAbsoluteUri
           && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && string.IsNullOrEmpty(uri.UserInfo)
           && uri.IsDefaultPort
           && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
           && uri.AbsolutePath.StartsWith($"/{RepositoryOwner}/{RepositoryName}/", StringComparison.OrdinalIgnoreCase);
}

public sealed record AppUpdateFeedReleaseDto(
    [property: JsonPropertyName("tag_name")] string? TagName,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
    [property: JsonPropertyName("assets")] List<AppUpdateAssetDto>? Assets);

public sealed record AppUpdateAssetDto(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("browser_download_url")] string? DownloadUrl,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("digest")] string? Digest);
