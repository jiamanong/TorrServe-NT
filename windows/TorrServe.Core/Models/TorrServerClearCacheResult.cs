namespace TorrServe.Core.Models;

/// <summary>
/// S-B review-fix #1: outcome of <see cref="Abstractions.ITorrServerStorageService.ClearCacheAsync"/>.
/// Carries enough per-hash detail to let the VM show "Cleared (N hashes failed)"
/// instead of a blanket success when individual <c>action=drop</c> requests fail.
///
/// S-B close-out: <see cref="FailedDiskFolders"/> and
/// <see cref="SettingsUnavailable"/> expose on-disk removal failures and the
/// skipped disk pass so partial clears are never reported as complete.
/// </summary>
/// <param name="AttemptedHashes">Total torrents whose hash was non-empty at the
/// moment the clear started (matches macOS
/// <c>for torrent in torrents where !torrent.hash.isEmpty</c>).</param>
/// <param name="DroppedHashes">How many <c>DropTorrentCacheAsync</c> calls
/// returned successfully (HTTP 2xx).</param>
/// <param name="FailedHashes">Hashes whose drop call threw. The user sees
/// these so a partial failure is not masked.</param>
/// <param name="DiskFoldersRemoved">Number of per-hash subdirectories deleted
/// under the disk-cache root. Always 0 when settings could not be read or
/// when the root fails the safety check.</param>
/// <param name="FailedDiskFolders">Hashes whose on-disk folder could not be
/// deleted (or was a reparse point and skipped).</param>
/// <param name="SettingsUnavailable">True when <c>POST /settings</c> failed, so
/// the on-disk pass could not be attempted at all.</param>
public sealed record TorrServerClearCacheResult(
    int AttemptedHashes,
    int DroppedHashes,
    IReadOnlyList<string> FailedHashes,
    int DiskFoldersRemoved,
    IReadOnlyList<string> FailedDiskFolders,
    bool SettingsUnavailable)
{
    public bool HasFailures => FailedHashes.Count > 0 || FailedDiskFolders.Count > 0;
    public bool HasDiskCacheChanges => DiskFoldersRemoved > 0;
    public static TorrServerClearCacheResult Empty { get; } =
        new(
            AttemptedHashes: 0,
            DroppedHashes: 0,
            FailedHashes: [],
            DiskFoldersRemoved: 0,
            FailedDiskFolders: [],
            SettingsUnavailable: false);
}
