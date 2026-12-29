using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace TorrServe.Core.Services.AppUpdates;

/// <summary>
/// Release package shape mirroring .github/workflows/release.yml. The updater
/// validates every archive entry against this policy before extraction.
/// </summary>
public static class AppUpdateArchivePolicy
{
    public const long MaxZipBytes = 300L * 1024 * 1024;
    public const long MaxExpandedBytes = 600L * 1024 * 1024;
    public const int MaxChecksumBytes = 4096;
    public const int MaxReleaseNotesChars = 100_000;
    public const string ExecutableName = "TorrServe.Windows.exe";

    public static readonly string[] RequiredFiles =
    {
        "TorrServe.Windows.exe",
        "TorrServe.Windows.dll",
        "TorrServe.Core.dll",
        "TorrServe.Windows.pri",
        "TorrServe.Windows.runtimeconfig.json",
        "TorrServe.Windows.deps.json",
        "App.xbf",
        "MainWindow.xbf",
        "Views\\LibraryPage.xbf",
        "Views\\OfflinePage.xbf",
        "Views\\SearchPage.xbf",
        "Views\\SettingsPage.xbf",
        "Assets\\app-icon.ico",
        "Assets\\tray\\tray-stopped.ico",
    };

    public static readonly string[] ForbiddenExtensions = { ".pdb", ".pfx", ".p12", ".key", ".db" };

    public static string PackageName(AppSemanticVersion version)
        => $"TorrServe-NT-{version}-win-x64";

    public static string ZipName(AppSemanticVersion version)
        => PackageName(version) + ".zip";

    public static string ChecksumName(AppSemanticVersion version)
        => ZipName(version) + ".sha256";
}

public static class AppUpdateFeed
{
    private static readonly Uri ReleasesPageUri =
        new($"https://github.com/{AppUpdateUriPolicy.RepositoryOwner}/{AppUpdateUriPolicy.RepositoryName}/releases");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    /// <summary>
    /// Selects the highest release newer than <paramref name="currentVersion"/>
    /// with a Windows x64 ZIP and its .sha256 asset. Prereleases are only
    /// offered when the running build is itself a prerelease; downgrades are
    /// never offered. Malformed feed data fails closed.
    /// </summary>
    public static AppUpdateRelease? SelectUpdate(string json, AppSemanticVersion currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "GitHub returned an empty release feed.");
        List<AppUpdateFeedReleaseDto?>? releases;
        try
        {
            releases = JsonSerializer.Deserialize<List<AppUpdateFeedReleaseDto?>>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "GitHub returned a malformed release feed.", ex);
        }
        if (releases is null)
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "GitHub returned a malformed release feed.");

        var allowPrerelease = currentVersion.IsPrerelease;
        (AppUpdateFeedReleaseDto Release, AppSemanticVersion Version)? candidate = null;
        foreach (var release in releases)
        {
            if (release is null || release.Draft) continue;
            var version = AppSemanticVersion.ParseTag(release.TagName);
            if (version is null) continue;
            if (version.CompareTo(currentVersion) <= 0) continue;
            if (release.Prerelease && !allowPrerelease) continue;
            if (release.Assets is null) continue;
            var zipName = AppUpdateArchivePolicy.ZipName(version);
            var checksumName = AppUpdateArchivePolicy.ChecksumName(version);
            var hasZip = release.Assets.Any(asset => string.Equals(asset?.Name, zipName, StringComparison.Ordinal));
            var hasChecksum = release.Assets.Any(asset => string.Equals(asset?.Name, checksumName, StringComparison.Ordinal));
            if (!hasZip || !hasChecksum) continue;
            if (candidate is null || version.CompareTo(candidate.Value.Version) > 0)
                candidate = (release, version);
        }
        if (candidate is null) return null;

        var selected = candidate.Value.Release;
        var selectedVersion = candidate.Value.Version;
        var zipAsset = BuildAsset(selected, AppUpdateArchivePolicy.ZipName(selectedVersion));
        var checksumAsset = BuildAsset(selected, AppUpdateArchivePolicy.ChecksumName(selectedVersion));
        if (zipAsset.Size <= 0 || zipAsset.Size > AppUpdateArchivePolicy.MaxZipBytes)
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "The release archive size is not acceptable.");
        if (checksumAsset.Size <= 0 || checksumAsset.Size > AppUpdateArchivePolicy.MaxChecksumBytes)
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "The release checksum asset size is not acceptable.");

        var htmlUri = ReleasesPageUri;
        if (Uri.TryCreate(selected.HtmlUrl, UriKind.Absolute, out var parsedHtml)
            && AppUpdateUriPolicy.IsAllowedReleasePage(parsedHtml))
            htmlUri = parsedHtml;

        var notes = selected.Body ?? string.Empty;
        if (notes.Length > AppUpdateArchivePolicy.MaxReleaseNotesChars)
            notes = notes[..AppUpdateArchivePolicy.MaxReleaseNotesChars];

        return new AppUpdateRelease(
            Tag: selected.TagName ?? ("v" + selectedVersion),
            Version: selectedVersion,
            Title: string.IsNullOrWhiteSpace(selected.Name) ? "TorrServe NT " + selectedVersion : selected.Name!,
            ReleaseNotes: notes,
            HtmlUrl: htmlUri,
            IsPrerelease: selected.Prerelease || selectedVersion.IsPrerelease,
            PublishedAt: selected.PublishedAt,
            ZipAsset: zipAsset,
            ChecksumAsset: checksumAsset);
    }

    private static AppUpdateAsset BuildAsset(AppUpdateFeedReleaseDto release, string name)
    {
        var dto = release.Assets?.FirstOrDefault(asset => string.Equals(asset?.Name, name, StringComparison.Ordinal))
            ?? throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, $"Release asset {name} is missing.");
        if (!Uri.TryCreate(dto.DownloadUrl, UriKind.Absolute, out var uri))
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, $"Release asset {name} has an invalid download URL.");
        var validated = AppUpdateUriPolicy.ValidateDownloadUri(uri);
        return new AppUpdateAsset(name, validated, dto.Size, dto.Digest);
    }
}
