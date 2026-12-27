using TorrServe.Core.Models;

namespace TorrServe.Core.Abstractions;

/// <summary>
/// S-B (Settings → Server → Storage metrics + Clear cache):
/// composition of the macOS <c>TorrServerDiagnostics.storageSnapshot</c> +
/// <c>TorrServerDiagnostics.clearCache</c> into a single Core contract the
/// Settings view model can drive. The implementation talks to TorrServer via
/// <see cref="ITorrServerClient"/> (already singleton-registered) and to the
/// local filesystem for free-disk / disk-cache size measurement.
/// </summary>
public interface ITorrServerStorageService
{
    /// <summary>
    /// Compute the current storage snapshot. Returns
    /// <see cref="TorrServerStorageSnapshot.Empty"/> on failure and reports
    /// the failure via <paramref name="onError"/> (used by the VM to
    /// surface an InfoBar message without crashing on a transient
    /// TorrServer outage).
    /// </summary>
    Task<TorrServerStorageSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Drop the per-hash cache for every currently listed torrent and
    /// remove the matching on-disk hash subfolders under
    /// <c>torrentsSavePath</c> (only when disk cache is enabled and the
    /// configured root passes the same safety checks the macOS service
    /// applies). Mirrors
    /// <c>TorrServerDiagnostics.clearCache(torrents:)</c> line-for-line.
    /// Returns a per-hash breakdown so the caller can show partial-failure
    /// counts instead of a blanket success.
    /// </summary>
    Task<TorrServerClearCacheResult> ClearCacheAsync(
        CancellationToken cancellationToken = default);
}

