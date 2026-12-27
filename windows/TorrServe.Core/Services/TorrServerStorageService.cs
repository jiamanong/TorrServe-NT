using System.IO;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Core.Services;

/// <summary>
/// S-B (Settings → Server → Storage metrics + Clear cache). Windows port of
/// the macOS composition found in
/// <c>TorrServe-Silicon/Sources/Features/Server/Services/TorrServerDiagnostics.swift:257-305</c>.
///
/// Behaviour parity checklist (verified against v2.10.1, reviewed at S-B rf1):
/// <list type="bullet">
/// <item><c>freeDiskSpace</c> — <see cref="DriveInfo.AvailableFreeSpace"/> on
/// the drive hosting the configured cache folder (when disk cache is on) or
/// the user's home drive (macOS uses <c>NSHomeDirectory</c> on a single drive;
/// Windows may span multiple drives, so we resolve per-cache-root).</item>
/// <item><c>cacheCapacity</c> — starts from <see cref="TorrServerSettingsSnapshot.CacheSize"/>
/// (already decoded from <c>POST /settings</c> with <c>{"action":"get"}</c>;
/// bytes, not megabytes). S-B rf1: each successful per-torrent cacheState
/// also raises the floor via <c>Math.Max(settings.CacheSize, state.Capacity)</c>,
/// matching macOS line 279 — without this the UI could show a denominator
/// smaller than the actual buffer cap.</item>
/// <item><c>cacheUsed</c> — sum of <see cref="TorrServerCacheState.Filled"/>
/// across all currently listed torrents that
/// <see cref="NativeTorrent.IsActive"/> reports active (matches the macOS
/// <c>for torrent in torrents where torrent.isActive</c> guard).</item>
/// <item><c>diskCacheEnabled</c> + <c>diskCachePath</c> — passthrough from
/// <see cref="TorrServerSettingsSnapshot"/>.</item>
/// <item><c>diskCacheSize</c> — recursive sum of file sizes under
/// <c>torrentsSavePath</c>, only when <c>useDisk</c> is true AND the
/// configured root passes the same safety filter macOS applies via
/// <c>isSafeCacheRoot(_:)</c> (non-empty, not a drive root, not the home
/// directory, length > 4).</item>
/// </list>
///
/// Clear-cache parity checklist (S-B rf1):
/// <list type="bullet">
/// <item>Iterate every listed torrent whose hash is non-empty and call
/// <see cref="ITorrServerClient.DropTorrentCacheAsync"/> per hash (matches
/// <c>api.dropTorrentCache(hash:)</c> at TorrServerNativeAPI.swift:133-138).</item>
/// <item>S-B rf1: the settings read is tolerant (<c>try?</c> parity with
/// macOS line 286). A settings outage no longer blocks the per-hash drop
/// loop. The local on-disk pass is gated on <c>settings != null</c> +
/// <c>useDisk</c> + safe-root, so a missing settings snapshot cannot
/// trigger filesystem writes we cannot justify.</item>
/// <item>When disk cache is enabled and the configured root passes the
/// safety filter, delete the per-hash subdirectory
/// <c>&lt;root&gt;/&lt;hash&gt;</c> for every 40-char lowercase hash (matches
/// <c>TorrServerDiagnostics.clearCache</c> lines 297-304; we never delete
/// anything outside <c>root</c> because the parent-of-target check is
/// preserved).</item>
/// <item>S-B rf1: per-hash drop failures are no longer silently absorbed.
/// They land in <see cref="TorrServerClearCacheResult.FailedHashes"/>;
/// the VM formats the InfoBar message from that list so a partial drop
/// does not look like a complete success.</item>
/// <item>S-B close-out: on-disk deletion is isolated per hash. A failing
/// folder is recorded in <see cref="TorrServerClearCacheResult.FailedDiskFolders"/>
/// instead of aborting the loop, and a reparse point (junction/symlink) named
/// like a hash is skipped and reported rather than followed.</item>
/// <item>S-B close-out: snapshot reads mirror macOS <c>try?</c> tolerance —
/// a failed <c>/settings</c> or <c>/torrents</c> call is recorded in the
/// snapshot flags, and per-hash <c>/cache</c> failures are counted, so the UI
/// can show an honest unavailable/partial state instead of zeros.</item>
/// </list>
/// </summary>
public sealed class TorrServerStorageService : ITorrServerStorageService
{
    private readonly ITorrServerClient _client;

    public TorrServerStorageService(ITorrServerClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<TorrServerStorageSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = TorrServerStorageSnapshot.Empty;

        // S-B close-out: macOS reads settings with `try?`
        // (TorrServerDiagnostics.swift:265). A settings outage must not throw
        // away the per-torrent buffer usage or the local free-space reading;
        // SettingsAvailable tells the UI what is missing.
        TorrServerSettingsSnapshot? settings = null;
        try
        {
            settings = await _client.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[TorrServerStorageService] Snapshot settings read failed: {ex.GetType().Name}");
        }

        if (settings is not null)
        {
            snapshot = snapshot with
            {
                CacheCapacity = settings.CacheSize,
                DiskCacheEnabled = settings.UseDisk,
                DiskCachePath = settings.TorrentsSavePath,
                SettingsAvailable = true,
            };
        }

        // Per-torrent buffer usage. MacOS serializes these calls in a
        // for-await loop (TorrServerDiagnostics.swift:276-281); the cache
        // endpoint is per-hash and TorrServer MatriX serializes them on
        // the server side anyway, so a parallel batch would not speed
        // anything up but would lose the per-hash error isolation. Stick
        // with the macOS shape — failing one torrent's cacheState must
        // not fail the whole snapshot.
        //
        // S-B review-fix #1: also fold each successful state's Capacity
        // into CacheCapacity via Math.Max. macOS writes
        //   snapshot.cacheCapacity = max(snapshot.cacheCapacity, state.capacity)
        // inside the same loop (TorrServerDiagnostics.swift:278-279); the
        // Windows code previously only summed Filled, so the UI could
        // show a smaller denominator than the actual buffer cap.
        IReadOnlyList<NativeTorrent>? torrents = null;
        try
        {
            torrents = await _client.ListTorrentsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[TorrServerStorageService] Snapshot torrent list failed: {ex.GetType().Name}");
        }

        long cacheUsed = 0;
        var cacheFailures = 0;
        var capacityFloor = settings?.CacheSize ?? 0;
        if (torrents is not null)
        {
            foreach (var torrent in torrents)
            {
                if (!torrent.IsActive || string.IsNullOrEmpty(torrent.Hash)) continue;
                try
                {
                    var state = await _client
                        .GetCacheStateAsync(torrent.Hash, cancellationToken)
                        .ConfigureAwait(false);
                    cacheUsed += state.Filled;
                    if (state.Capacity > capacityFloor) capacityFloor = state.Capacity;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // Per-torrent failure is non-fatal (macOS `try?`), but it
                    // is counted so the UI can flag the buffer usage as partial.
                    cacheFailures++;
                    System.Diagnostics.Debug.WriteLine(
                        $"[TorrServerStorageService] CacheState({torrent.Hash}) failed: {ex.GetType().Name}");
                }
            }
            snapshot = snapshot with
            {
                CacheUsed = cacheUsed,
                CacheCapacity = capacityFloor,
                TorrentsAvailable = true,
            };
        }

        // Disk cache size: only when disk cache is enabled and the root
        // passes macOS's isSafeCacheRoot check.
        var safeDiskRoot = settings is not null
            && settings.UseDisk
            && IsSafeCacheRoot(settings.TorrentsSavePath);
        if (safeDiskRoot)
        {
            var size = DirectorySize(settings!.TorrentsSavePath);
            snapshot = snapshot with { DiskCacheSize = size };
        }

        // Free disk space: drive hosting the disk cache root when disk
        // cache is on, otherwise the user's home drive (mirrors macOS
        // NSHomeDirectory fallback).
        snapshot = snapshot with
        {
            CacheStateFailures = cacheFailures,
            FreeDiskSpace = FreeSpaceFor(safeDiskRoot ? settings!.TorrentsSavePath : null),
        };

        return snapshot;
    }

    public async Task<TorrServerClearCacheResult> ClearCacheAsync(
        CancellationToken cancellationToken = default)
    {
        // S-B review-fix #1: macOS reads settings as `try?` so a settings
        // outage does not block the per-torrent drop loop
        // (TorrServerDiagnostics.swift:285-289). We mirror that — the
        // local on-disk pass is gated on `settings != null`, but the
        // action=drop loop is unconditional. Cancellation still
        // propagates via the explicit re-throw below.
        TorrServerSettingsSnapshot? settings = null;
        try
        {
            settings = await _client.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[TorrServerStorageService] ClearCache settings read failed: {ex.GetType().Name}");
        }

        var torrents = await _client.ListTorrentsAsync(cancellationToken).ConfigureAwait(false);

        // Per-torrent drop on the TorrServer side. Preserve the macOS
        // semantics: one failing hash does not abort the rest of the
        // drop, but every failure is recorded so the caller can show a
        // truthful InfoBar instead of a blanket "cleared".
        var attempted = 0;
        var dropped = 0;
        var failedHashes = new List<string>();
        foreach (var torrent in torrents)
        {
            if (string.IsNullOrEmpty(torrent.Hash)) continue;
            attempted++;
            try
            {
                await _client
                    .DropTorrentCacheAsync(torrent.Hash, cancellationToken)
                    .ConfigureAwait(false);
                dropped++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[TorrServerStorageService] DropTorrentCache({torrent.Hash}) failed: {ex.GetType().Name}");
                failedHashes.Add(torrent.Hash);
            }
        }

        // On-disk removal of per-hash subfolders under the configured
        // root, only when disk cache is on AND the root passes the safety
        // check AND settings were readable. Without settings we cannot
        // resolve the configured torrentsSavePath safely.
        var diskFoldersRemoved = 0;
        var failedDiskFolders = new List<string>();
        if (settings is not null
            && settings.UseDisk
            && IsSafeCacheRoot(settings.TorrentsSavePath))
        {
            var root = new DirectoryInfo(settings.TorrentsSavePath).FullName;
            var knownHashes = new HashSet<string>(
                torrents.Select(t => (t.Hash ?? "").ToLowerInvariant()).Where(h => h.Length == 40));
            foreach (var hash in knownHashes)
            {
                DirectoryInfo candidate;
                try
                {
                    candidate = new DirectoryInfo(Path.Combine(root, hash));
                    // Defensive parent check — match macOS guard
                    // (target.deletingLastPathComponent() == root). DirectoryInfo
                    // throws on traversal mismatches; we just inspect FullName.
                    if (!string.Equals(
                            Path.GetDirectoryName(candidate.FullName),
                            root,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!candidate.Exists) continue;
                    // Never recurse through a junction/symlink planted under the
                    // cache root; report it instead of touching its target.
                    if ((candidate.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        failedDiskFolders.Add(hash);
                        System.Diagnostics.Debug.WriteLine(
                            $"[TorrServerStorageService] Disk cache folder ({hash}) is a reparse point; skipped.");
                        continue;
                    }
                    candidate.Delete(recursive: true);
                    diskFoldersRemoved++;
                }
                catch (Exception ex)
                {
                    failedDiskFolders.Add(hash);
                    System.Diagnostics.Debug.WriteLine(
                        $"[TorrServerStorageService] Delete disk cache ({hash}) failed: {ex.GetType().Name}");
                }
            }
        }

        return new TorrServerClearCacheResult(
            AttemptedHashes: attempted,
            DroppedHashes: dropped,
            FailedHashes: failedHashes,
            DiskFoldersRemoved: diskFoldersRemoved,
            FailedDiskFolders: failedDiskFolders,
            SettingsUnavailable: settings is null);
    }

    private static bool IsSafeCacheRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized;
        try
        {
            normalized = new DirectoryInfo(path).FullName;
        }
        catch (Exception)
        {
            return false;
        }
        if (normalized.Length <= 4) return false;
        if (string.Equals(normalized, Path.GetPathRoot(normalized), StringComparison.OrdinalIgnoreCase))
            return false;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.Equals(normalized, home, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static long DirectorySize(string path)
    {
        try
        {
            var root = new DirectoryInfo(path);
            if (!root.Exists) return 0;
            long total = 0;
            foreach (var file in root.EnumerateFiles(
                         "*",
                         new EnumerationOptions
                         {
                             RecurseSubdirectories = true,
                             AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                         }))
            {
                try { total += file.Length; }
                catch (IOException) { /* mirror macOS `try?` */ }
                catch (UnauthorizedAccessException) { /* mirror macOS `try?` */ }
            }
            return total;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static long FreeSpaceFor(string? anchorPath)
    {
        try
        {
            string root;
            if (!string.IsNullOrWhiteSpace(anchorPath))
            {
                var anchor = new DirectoryInfo(anchorPath);
                root = anchor.Root.FullName;
            }
            else
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                root = new DirectoryInfo(home).Root.FullName;
            }
            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace;
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
