using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Windows.Storage;

namespace TorrServe.Windows.Services.AppUpdates;

public enum AppUpdateStage
{
    Downloading,
    Verifying,
    Extracting,
}

public sealed record AppUpdateProgress(AppUpdateStage Stage, double Fraction);

public sealed record StagedAppUpdate(
    AppUpdateRelease Release,
    string StagingDirectory,
    string PayloadDirectory,
    string ZipPath,
    DateTimeOffset StagedAtUtc);

/// <summary>
/// PM-006 app update client: GitHub Releases check, bounded download,
/// checksum verification and ZIP staging. All network requests use a fixed
/// official endpoint, manual redirects validated by host allowlist, size caps
/// and timeouts. Downloaded code is never executed.
/// </summary>
public sealed class AppUpdateManager
{
    private const int MaxRedirects = 5;
    private const int MaxFeedBytes = 2 * 1024 * 1024;
    private const int StaleStagingDirectoryAgeDays = 7;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ChecksumTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);

    private readonly HttpClient _httpClient;
    private readonly string _updatesDirectory;
    private readonly Func<string, long> _getAvailableFreeSpace;
    private readonly Action<string, AppSemanticVersion> _validateExecutable;
    private readonly IBackendLogger _logger;

    public AppUpdateManager(HttpClient httpClient, IBackendLogger? logger = null)
        : this(httpClient, StoragePaths.UpdatesDirectory, logger: logger)
    {
    }

    internal AppUpdateManager(
        HttpClient httpClient,
        string updatesDirectory,
        Func<string, long>? availableFreeSpace = null,
        Action<string, AppSemanticVersion>? validateExecutable = null,
        IBackendLogger? logger = null)
    {
        _httpClient = httpClient;
        if (string.IsNullOrWhiteSpace(updatesDirectory))
            throw new ArgumentException("Updates directory must not be empty.", nameof(updatesDirectory));
        _updatesDirectory = Path.GetFullPath(updatesDirectory);
        _getAvailableFreeSpace = availableFreeSpace ?? GetAvailableFreeSpace;
        _validateExecutable = validateExecutable ?? ValidateStagedExecutable;
        _logger = logger ?? NullBackendLogger.Instance;
    }

    public string UpdatesDirectory => _updatesDirectory;

    public async Task<AppUpdateRelease?> CheckForUpdateAsync(
        AppSemanticVersion currentVersion,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            using var response = await SendWithRedirectsAsync(
                AppUpdateUriPolicy.ReleasesApiUri,
                AppUpdateUriPolicy.ValidateApiUri,
                CreateApiRequest,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                if (status == 429 || (status == 403 && IsRateLimited(response)))
                    throw new AppUpdateException(AppUpdateErrorKind.RateLimited, "GitHub Releases rate limit was reached.");
                throw new AppUpdateException(AppUpdateErrorKind.ApiUnavailable, $"GitHub Releases returned HTTP {status}.");
            }
            var json = await ReadBoundedStringAsync(
                response.Content, MaxFeedBytes, AppUpdateErrorKind.InvalidFeed, timeout.Token).ConfigureAwait(false);
            return AppUpdateFeed.SelectUpdate(json, currentVersion);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Warning("AppUpdateManager", "update check failed kind=Network error=Timeout", ex);
            throw new AppUpdateException(AppUpdateErrorKind.Network, "The update check timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.Warning("AppUpdateManager", $"update check failed kind=Network error={ex.GetType().Name}", ex);
            throw new AppUpdateException(AppUpdateErrorKind.Network, "Could not reach GitHub Releases.", ex);
        }
        catch (IOException ex)
        {
            _logger.Warning("AppUpdateManager", $"update check failed kind=Network error={ex.GetType().Name}", ex);
            throw new AppUpdateException(AppUpdateErrorKind.Network, "Could not read the GitHub Releases response.", ex);
        }
    }

    public async Task<StagedAppUpdate> DownloadAndStageAsync(
        AppUpdateRelease release,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        AppUpdateUriPolicy.ValidateDownloadUri(release.ZipAsset.DownloadUri);
        AppUpdateUriPolicy.ValidateDownloadUri(release.ChecksumAsset.DownloadUri);
        if (release.ZipAsset.Size <= 0 || release.ZipAsset.Size > AppUpdateArchivePolicy.MaxZipBytes)
            throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "The release archive size is not acceptable.");

        var expandedEstimate = Math.Min(release.ZipAsset.Size * 3, AppUpdateArchivePolicy.MaxExpandedBytes);
        var required = release.ZipAsset.Size + expandedEstimate + 16L * 1024 * 1024;
        if (_getAvailableFreeSpace(_updatesDirectory) < required)
            throw new AppUpdateException(AppUpdateErrorKind.InsufficientSpace, "Not enough free disk space to stage the update.");

        await PruneStaleStagingDirectoriesAsync(cancellationToken).ConfigureAwait(false);

        var stagingDirectory = Path.Combine(_updatesDirectory, "staging", $"{release.Version}-{Guid.NewGuid():N}");
        var payloadDirectory = Path.Combine(stagingDirectory, "payload");
        var zipDownloadPath = Path.Combine(stagingDirectory, "package.zip.download");
        var zipPath = Path.Combine(stagingDirectory, "package.zip");
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            progress?.Report(new AppUpdateProgress(AppUpdateStage.Downloading, 0));
            var checksumText = await DownloadChecksumAsync(release, cancellationToken).ConfigureAwait(false);
            var expectedHash = ParseChecksumFile(checksumText, AppUpdateArchivePolicy.ZipName(release.Version));
            ValidateAssetDigest(release.ZipAsset.Digest, expectedHash);

            using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadTimeout.CancelAfter(DownloadTimeout);
            using var zipResponse = await SendWithRedirectsAsync(
                release.ZipAsset.DownloadUri,
                AppUpdateUriPolicy.ValidateDownloadUri,
                CreateDownloadRequest,
                downloadTimeout.Token).ConfigureAwait(false);
            if (!zipResponse.IsSuccessStatusCode)
                throw new AppUpdateException(AppUpdateErrorKind.Network, $"The update download failed with HTTP {(int)zipResponse.StatusCode}.");
            var contentLength = zipResponse.Content.Headers.ContentLength;
            if (contentLength is long declared && (declared != release.ZipAsset.Size || declared > AppUpdateArchivePolicy.MaxZipBytes))
                throw new AppUpdateException(AppUpdateErrorKind.DownloadInterrupted, "The update download size did not match the release metadata.");
            await using (var input = await zipResponse.Content.ReadAsStreamAsync(downloadTimeout.Token).ConfigureAwait(false))
            await using (var output = new FileStream(zipDownloadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                long written = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, downloadTimeout.Token).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > release.ZipAsset.Size || written > AppUpdateArchivePolicy.MaxZipBytes)
                        throw new AppUpdateException(AppUpdateErrorKind.DownloadInterrupted, "The update download exceeded the expected size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), downloadTimeout.Token).ConfigureAwait(false);
                    progress?.Report(new AppUpdateProgress(
                        AppUpdateStage.Downloading,
                        Math.Clamp((double)written / release.ZipAsset.Size, 0, 1)));
                }
                await output.FlushAsync(downloadTimeout.Token).ConfigureAwait(false);
                if (written != release.ZipAsset.Size)
                    throw new AppUpdateException(AppUpdateErrorKind.DownloadInterrupted, "The update download was incomplete.");
            }

            progress?.Report(new AppUpdateProgress(AppUpdateStage.Verifying, 0.92));
            var actualHash = await ComputeSha256HexAsync(zipDownloadPath, cancellationToken).ConfigureAwait(false);
            if (!FixedTimeHexEquals(actualHash, expectedHash))
                throw new AppUpdateException(AppUpdateErrorKind.ChecksumMismatch, "The downloaded update checksum does not match the release checksum.");
            File.Move(zipDownloadPath, zipPath);

            progress?.Report(new AppUpdateProgress(AppUpdateStage.Extracting, 0.96));
            await AppUpdateArchiveExtractor.ExtractValidatedAsync(zipPath, payloadDirectory, release.Version, cancellationToken).ConfigureAwait(false);
            var executablePath = Path.Combine(payloadDirectory, AppUpdateArchivePolicy.ExecutableName);
            _validateExecutable(executablePath, release.Version);
            progress?.Report(new AppUpdateProgress(AppUpdateStage.Extracting, 1));
            _logger.Information("AppUpdateManager", $"update staged version={release.Version}");
            return new StagedAppUpdate(release, stagingDirectory, payloadDirectory, zipPath, DateTimeOffset.UtcNow);
        }
        catch (AppUpdateException ex)
        {
            _logger.Warning("AppUpdateManager", $"update stage failed kind={ex.Kind} error={ex.GetType().Name}", ex);
            TryDeleteDirectory(stagingDirectory);
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Warning("AppUpdateManager", "update stage timed out", ex);
            TryDeleteDirectory(stagingDirectory);
            throw new AppUpdateException(AppUpdateErrorKind.DownloadInterrupted, "The update download was interrupted.", ex);
        }
        catch (OperationCanceledException)
        {
            _logger.Debug("AppUpdateManager", "update stage cancelled");
            TryDeleteDirectory(stagingDirectory);
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.Warning("AppUpdateManager", $"update stage network failure error={ex.GetType().Name}", ex);
            TryDeleteDirectory(stagingDirectory);
            throw new AppUpdateException(AppUpdateErrorKind.DownloadInterrupted, "The update download was interrupted.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warning("AppUpdateManager", $"update stage save failed error={ex.GetType().Name}", ex);
            TryDeleteDirectory(stagingDirectory);
            throw new AppUpdateException(AppUpdateErrorKind.DownloadInterrupted, "The update could not be saved to disk.", ex);
        }
    }

    public static string ParseChecksumFile(string content, string expectedZipName)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new AppUpdateException(AppUpdateErrorKind.ChecksumMismatch, "The release checksum file is empty.");
        var line = content.Replace("\uFEFF", string.Empty)
            .Split('\n')
            .Select(part => part.Trim())
            .FirstOrDefault(part => part.Length > 0);
        if (line is null)
            throw new AppUpdateException(AppUpdateErrorKind.ChecksumMismatch, "The release checksum file is empty.");
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !IsHexSha256(parts[0]))
            throw new AppUpdateException(AppUpdateErrorKind.ChecksumMismatch, "The release checksum file is malformed.");
        var fileName = parts[1].TrimStart('*');
        if (!string.Equals(fileName, expectedZipName, StringComparison.Ordinal))
            throw new AppUpdateException(AppUpdateErrorKind.ChecksumMismatch, "The release checksum file names a different archive.");
        return parts[0].ToLowerInvariant();
    }

    public static void ValidateAssetDigest(string? assetDigest, string expectedHashHex)
    {
        if (string.IsNullOrWhiteSpace(assetDigest)) return;
        if (!assetDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            throw new AppUpdateException(AppUpdateErrorKind.ChecksumMismatch, "The release asset digest is not SHA-256.");
        var hex = assetDigest["sha256:".Length..].Trim();
        if (!IsHexSha256(hex) || !FixedTimeHexEquals(hex.ToLowerInvariant(), expectedHashHex))
            throw new AppUpdateException(AppUpdateErrorKind.ChecksumMismatch, "The release asset digest and checksum file disagree.");
    }

    internal static bool IsHexSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    internal static bool FixedTimeHexEquals(string leftHex, string rightHex)
    {
        if (!IsHexSha256(leftHex) || !IsHexSha256(rightHex)) return false;
        var left = Convert.FromHexString(leftHex);
        var right = Convert.FromHexString(rightHex);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }

    internal static async Task<string> ComputeSha256HexAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task<string> DownloadChecksumAsync(AppUpdateRelease release, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ChecksumTimeout);
        try
        {
            using var response = await SendWithRedirectsAsync(
                release.ChecksumAsset.DownloadUri,
                AppUpdateUriPolicy.ValidateDownloadUri,
                CreateDownloadRequest,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new AppUpdateException(AppUpdateErrorKind.Network, $"The update checksum download failed with HTTP {(int)response.StatusCode}.");
            return await ReadBoundedStringAsync(
                response.Content,
                AppUpdateArchivePolicy.MaxChecksumBytes,
                AppUpdateErrorKind.ChecksumMismatch,
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Warning("AppUpdateManager", "checksum download failed error=Timeout", ex);
            throw new AppUpdateException(AppUpdateErrorKind.Network, "The update checksum download timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.Warning("AppUpdateManager", $"checksum download failed error={ex.GetType().Name}", ex);
            throw new AppUpdateException(AppUpdateErrorKind.Network, "Could not download the update checksum.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(
        Uri initialUri,
        Func<Uri, Uri> validateUri,
        Func<Uri, HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        var current = validateUri(initialUri);
        var redirects = 0;
        while (true)
        {
            using var request = requestFactory(current);
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308))
                return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null)
                throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "The update request returned a redirect without a location.");
            if (++redirects > MaxRedirects)
                throw new AppUpdateException(AppUpdateErrorKind.InvalidFeed, "The update request redirected too many times.");
            var next = location.IsAbsoluteUri ? location : new Uri(current, location);
            current = validateUri(next);
        }
    }

    private static HttpRequestMessage CreateApiRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd(AppIdentity.DownloadUserAgent);
        return request;
    }

    private static HttpRequestMessage CreateDownloadRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd(AppIdentity.DownloadUserAgent);
        return request;
    }

    private static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests) return true;
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining))
            return remaining.Any(value => string.Equals(value.Trim(), "0", StringComparison.Ordinal));
        return false;
    }

    private static async Task<string> ReadBoundedStringAsync(
        HttpContent content, int maxBytes, AppUpdateErrorKind overflowKind, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new AppUpdateException(overflowKind, "The update server response exceeded the allowed size.");
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void ValidateStagedExecutable(string path, AppSemanticVersion version)
    {
        if (!File.Exists(path))
            throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The update archive does not contain the application executable.");
        var info = new FileInfo(path);
        if (info.Length < 128 || info.Length > 512L * 1024 * 1024)
            throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The staged application executable has an invalid size.");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var dosHeader = new byte[64];
            stream.ReadExactly(dosHeader, 0, dosHeader.Length);
            if (dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
                throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The staged application is not a Windows executable.");
            var peOffset = BitConverter.ToInt32(dosHeader, 0x3c);
            if (peOffset < 64 || peOffset > stream.Length - 6)
                throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The staged application has an invalid PE header.");
            stream.Position = peOffset;
            var peHeader = new byte[6];
            stream.ReadExactly(peHeader, 0, peHeader.Length);
            if (peHeader[0] != (byte)'P' || peHeader[1] != (byte)'E' || peHeader[2] != 0 || peHeader[3] != 0
                || BitConverter.ToUInt16(peHeader, 4) != 0x8664)
                throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The staged application is not a Windows x64 build.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The staged application executable could not be inspected.", ex);
        }
        var productVersion = FileVersionInfo.GetVersionInfo(path).ProductVersion ?? string.Empty;
        if (!productVersion.StartsWith(version.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new AppUpdateException(AppUpdateErrorKind.InvalidArchive, "The staged application version does not match the release tag.");
    }

    private async Task PruneStaleStagingDirectoriesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(StaleStagingDirectoryAgeDays);
            foreach (var rootName in new[] { "staging", "helper" })
            {
                var root = Path.Combine(_updatesDirectory, rootName);
                if (!Directory.Exists(root)) continue;
                foreach (var directory in Directory.EnumerateDirectories(root))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Directory.GetLastWriteTimeUtc(directory) >= cutoff) continue;
                    try { Directory.Delete(directory, recursive: true); }
                    catch (Exception) { }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Best-effort cleanup; never blocks an update check.
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static long GetAvailableFreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return long.MaxValue;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return long.MaxValue;
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of app-owned staging only.
        }
    }
}
