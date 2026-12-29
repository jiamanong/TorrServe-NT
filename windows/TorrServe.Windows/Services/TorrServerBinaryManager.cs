using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using TorrServe.Core;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Services;

public sealed record TorrServerDowngradeRelease(string TagName, string Version)
{
    public override string ToString() => Version;
}

/// <summary>
/// PM-022/023: version discovery/download seam so downgrade orchestration and
/// rollback paths can be tested without GitHub or real TorrServer binaries.
/// </summary>
public interface ITorrServerBinaryManager
{
    Task<TorrServerAvailableUpdate?> GetAvailableUpdateAsync(string installedExecutablePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TorrServerDowngradeRelease>> GetDowngradesAsync(string installedExecutablePath, CancellationToken cancellationToken = default);
    Task<string> DownloadLatestAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default);
    Task<string> DownloadVersionAsync(string releaseTag, IProgress<double>? progress = null, CancellationToken cancellationToken = default);
    Task<TorrServerVersion?> GetInstalledVersionAsync(string executablePath, CancellationToken cancellationToken = default);
}

public sealed class TorrServerBinaryManager : ITorrServerBinaryManager
{
    private const string AssetName = "TorrServer-windows-amd64.exe";
    private static readonly Uri LatestReleaseUri = new("https://api.github.com/repos/YouROK/TorrServer/releases/latest");
    private static readonly Uri ReleasesUri = new("https://api.github.com/repos/YouROK/TorrServer/releases?per_page=100");
    private readonly HttpClient _httpClient;
    private readonly string _versionsDirectory;
    private readonly IAppSettingsStore? _settingsStore;
    private const long MaxAssetBytes = 200L * 1024 * 1024;
    private const int MaxRedirects = 5;
    private const int StaleStagingDirectoryAgeDays = 7;
    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase) { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };

    public TorrServerBinaryManager(HttpClient httpClient, string? versionsDirectory = null, IAppSettingsStore? settingsStore = null)
    {
        _httpClient = httpClient;
        _settingsStore = settingsStore;
        _versionsDirectory = versionsDirectory ?? TorrServe.Windows.Storage.StoragePaths.VersionsDirectory;
    }

    public async Task<TorrServerAvailableUpdate?> GetAvailableUpdateAsync(
        string installedExecutablePath, CancellationToken cancellationToken = default)
    {
        var installed = await GetInstalledVersionAsync(installedExecutablePath, cancellationToken).ConfigureAwait(false);
        if (installed is null) return null;

        var release = await GetLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
        var latest = TorrServerVersion.Parse(release.TagName);
        if (latest is null || installed.CompareTo(latest) >= 0 || FindWindowsAsset(release) is null)
            return null;
        return new TorrServerAvailableUpdate(installed.DisplayName, latest.DisplayName, new Uri(release.HtmlUrl));
    }

    // PM-023: lists stable older Windows builds; consumed by the Downgrade
    // section in Settings -> Updates and the downgrade-test planner.
    public async Task<IReadOnlyList<TorrServerDowngradeRelease>> GetDowngradesAsync(
        string installedExecutablePath, CancellationToken cancellationToken = default)
    {
        var installed = await GetInstalledVersionAsync(installedExecutablePath, cancellationToken).ConfigureAwait(false);
        if (installed is null) return [];

        using var request = CreateGitHubRequest(ReleasesUri);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var releases = await response.Content.ReadFromJsonAsync<List<GitHubRelease>>(cancellationToken: cancellationToken).ConfigureAwait(false) ?? [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return releases
            .Where(release => !release.Draft && !release.Prerelease && FindWindowsAsset(release) is { Size: > 32 })
            .Select(release => (Release: release, Version: TorrServerVersion.Parse(release.TagName)))
            .Where(item => item.Version is not null && item.Version.CompareTo(installed) < 0)
            .Where(item => seen.Add(item.Version!.DisplayName))
            .OrderByDescending(item => item.Version)
            .Select(item => new TorrServerDowngradeRelease(item.Release.TagName, item.Version!.DisplayName))
            .ToArray();
    }

    public async Task<string> DownloadLatestAsync(
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var release = await GetLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
        return await DownloadReleaseAsync(release, expectedTag: null, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> DownloadVersionAsync(
        string releaseTag, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var uri = new Uri($"https://api.github.com/repos/YouROK/TorrServer/releases/tags/{Uri.EscapeDataString(releaseTag)}");
        using var request = CreateGitHubRequest(uri);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<GitHubRelease>(cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub returned an empty TorrServer release.");
        return await DownloadReleaseAsync(release, releaseTag, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TorrServerVersion?> GetInstalledVersionAsync(
        string executablePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(executablePath)) return null;
        try
        {
            var output = await RunVersionCommandAsync(executablePath, cancellationToken).ConfigureAwait(false);
            return TorrServerVersion.Parse(output);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            // F-07: a --version probe that exceeds the 5 s timeout is a
            // best-effort miss (returns null), not an unhandled crash in the
            // async void Settings handlers. DownloadReleaseAsync retries once
            // and then still fails hard, so a hung downloaded binary remains a
            // hard failure there.
            return null;
        }
    }

    private async Task<string> DownloadReleaseAsync(
        GitHubRelease release, string? expectedTag, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (expectedTag is not null && !string.Equals(release.TagName, expectedTag, StringComparison.Ordinal))
            throw new InvalidDataException("GitHub returned a different TorrServer release than requested.");
        var version = TorrServerVersion.Parse(release.TagName)
            ?? throw new InvalidDataException("The TorrServer release has an invalid version tag.");
        var asset = FindWindowsAsset(release)
            ?? throw new FileNotFoundException($"Release {release.TagName} does not contain {AssetName}.");
        if (asset.Size <= 32)
            throw new InvalidDataException("The TorrServer release executable is unexpectedly small.");
        if (asset.Size > MaxAssetBytes)
            throw new InvalidDataException("The TorrServer release executable is too large.");
        if (!TryParseDigest(asset.Digest, out var expectedSha256))
            throw new InvalidDataException("The TorrServer release does not provide a valid SHA-256 digest.");
        var downloadUri = ValidateDownloadUri(asset.DownloadUrl);

        await PruneStaleStagingDirectoriesAsync(cancellationToken).ConfigureAwait(false);

        var versionDirectory = Path.Combine(_versionsDirectory, $"{version.DisplayName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(versionDirectory);
        var destination = Path.Combine(versionDirectory, AssetName);
        var staging = destination + ".download";
        try
        {
            using var response = await SendDownloadAsync(downloadUri, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"The TorrServer download failed with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            var total = response.Content.Headers.ContentLength ?? asset.Size;
            if (total > MaxAssetBytes)
                throw new InvalidDataException("The TorrServer downloadable executable is too large.");
            // S2-DEF-01: never forward one callback per stream read; coalesce
            // to a bounded cadence and always deliver the final 100%.
            var coalescedProgress = new TorrServe.Core.Services.DownloadProgressCoalescer(progress);
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                long written = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (written + count > asset.Size || written + count > MaxAssetBytes)
                        throw new InvalidDataException("The downloaded TorrServer executable exceeds the expected size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    written += count;
                    if (total > 0) coalescedProgress.Report((double)written / total);
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await ValidateExecutableAsync(staging, asset.Size, expectedSha256, cancellationToken).ConfigureAwait(false);
            string downloadedVersion;
            try
            {
                downloadedVersion = await RunVersionCommandAsync(staging, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A freshly written executable can be slow to start on first launch while
                // antivirus scans it; retry once before failing the download.
                downloadedVersion = await RunVersionCommandAsync(staging, cancellationToken).ConfigureAwait(false);
            }
            if (!TorrServerVersion.Parse(downloadedVersion)?.Equals(version) ?? true)
                throw new InvalidDataException("The downloaded TorrServer version did not match its release tag.");

            File.Move(staging, destination);
            coalescedProgress.Report(1);
            return destination;
        }
        catch
        {
            try
            {
                if (File.Exists(staging)) File.Delete(staging);
                if (Directory.Exists(versionDirectory) && !Directory.EnumerateFileSystemEntries(versionDirectory).Any())
                    Directory.Delete(versionDirectory);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup must not mask the download failure; stale staging is pruned later.
            }
            throw;
        }
    }

    private async Task<GitHubRelease> GetLatestReleaseAsync(CancellationToken cancellationToken)
    {
        using var request = CreateGitHubRequest(LatestReleaseUri);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GitHubRelease>(cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub returned an empty latest-release response.");
    }

    private static HttpRequestMessage CreateGitHubRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd(AppIdentity.DownloadUserAgent);
        return request;
    }

    private static GitHubAsset? FindWindowsAsset(GitHubRelease release)
        => release.Assets.FirstOrDefault(asset => string.Equals(asset.Name, AssetName, StringComparison.Ordinal));

    private static async Task ValidateExecutableAsync(
        string path, long expectedSize, string digest, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (info.Length != expectedSize || info.Length < 128)
            throw new InvalidDataException("The downloaded TorrServer executable size does not match the release metadata.");

        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true))
        {
            var dosHeader = new byte[64];
            await stream.ReadExactlyAsync(dosHeader, cancellationToken).ConfigureAwait(false);
            if (dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
                throw new InvalidDataException("The downloaded file is not a Windows executable.");
            var peOffset = BitConverter.ToInt32(dosHeader, 0x3c);
            if (peOffset < 64 || peOffset > stream.Length - 6)
                throw new InvalidDataException("The downloaded Windows executable has an invalid PE header.");
            stream.Position = peOffset;
            var peHeader = new byte[6];
            await stream.ReadExactlyAsync(peHeader, cancellationToken).ConfigureAwait(false);
            if (peHeader[0] != (byte)'P' || peHeader[1] != (byte)'E' || peHeader[2] != 0 || peHeader[3] != 0
                || BitConverter.ToUInt16(peHeader, 4) != 0x8664)
                throw new InvalidDataException("The TorrServer executable is not a Windows x64 build.");
        }

        await using var hashStream = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
        if (!string.Equals(actual, digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The downloaded TorrServer checksum does not match the release digest.");
    }

    private static bool TryParseDigest(string? digest, out string hex)
    {
        if (string.IsNullOrEmpty(digest) || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            hex = string.Empty;
            return false;
        }
        var candidate = digest["sha256:".Length..];
        if (candidate.Length != 64)
        {
            hex = string.Empty;
            return false;
        }
        foreach (var c in candidate)
        {
            if (!Uri.IsHexDigit(c))
            {
                hex = string.Empty;
                return false;
            }
        }
        hex = candidate.ToLowerInvariant();
        return true;
    }

    private static Uri ValidateDownloadUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort
            || !AllowedDownloadHosts.Contains(uri.Host))
            throw new InvalidDataException("The TorrServer download URL is not allowed.");
        return uri;
    }

    private async Task<HttpResponseMessage> SendDownloadAsync(Uri initialUri, CancellationToken cancellationToken)
    {
        // Handler has AllowAutoRedirect = false; redirects are followed manually
        // so every hop is validated against the download-host allowlist.
        var current = ValidateDownloadUri(initialUri);
        var redirected = 0;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;
            if (statusCode is not (301 or 302 or 303 or 307 or 308))
                return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null)
                throw new InvalidDataException("The TorrServer download returned a redirect without a location.");
            if (++redirected > MaxRedirects)
                throw new InvalidDataException("The TorrServer download redirected too many times.");
            current = ValidateDownloadUri(location.IsAbsoluteUri ? location : new Uri(current, location));
        }
    }

    // Orphaned {version}-{guid} staging directories from a hard kill are never resumed;
    // drop old ones while preserving the executable the user currently has selected.
    private async Task PruneStaleStagingDirectoriesAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(_versionsDirectory)) return;
            string? activePath = null;
            if (_settingsStore is not null)
                activePath = await TorrServe.Windows.Settings.TorrServerBinarySettings
                    .GetAsync(_settingsStore, cancellationToken).ConfigureAwait(false);
            var activeDirectory = string.IsNullOrWhiteSpace(activePath)
                ? null
                : Path.GetDirectoryName(Path.GetFullPath(activePath));
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(StaleStagingDirectoryAgeDays);
            foreach (var directory in Directory.EnumerateDirectories(_versionsDirectory))
            {
                var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                if (activeDirectory is not null &&
                    string.Equals(fullPath, Path.TrimEndingDirectorySeparator(activeDirectory), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Directory.GetLastWriteTimeUtc(fullPath) >= cutoff) continue;
                try
                {
                    Directory.Delete(fullPath, recursive: true);
                }
                catch (Exception)
                {
                    // Best-effort: locked or already removed by a concurrent cleanup.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Pruning is best-effort and must not block a download.
        }
    }

    private static async Task<string> RunVersionCommandAsync(string path, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Path.GetFullPath(path),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("--version");
        if (!process.Start()) throw new InvalidOperationException("Windows did not start the TorrServer version check.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (await outputTask.ConfigureAwait(false)) + "\n" + await errorTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                // Wait for the killed process to release its image handle before returning.
                process.WaitForExit(5000);
            }
            if (!cancellationToken.IsCancellationRequested)
                throw new TimeoutException("TorrServer did not return its version in time.");
            throw;
        }
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("html_url")] string HtmlUrl,
        [property: JsonPropertyName("assets")] List<GitHubAsset> Assets,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease);

    private sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] Uri DownloadUrl,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest);
}
