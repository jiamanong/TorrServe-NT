using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Persists the user-picked offline-download destination folder. Mirrors
/// macOS UserDefaults key "OfflineDownloadConfiguredDirectory". macOS parity:
/// changing the directory does NOT migrate active downloads or checkpoint
/// rows; new downloads use the new path while in-flight downloads and
/// persisted checkpoints keep the previously-configured DestinationPath.
/// See OfflineDownloadCoordinator.ReconcileCheckpointAsync for the recovery branch.
/// </summary>
public static class OfflineDownloadSettings
{
    public const string Key = "OfflineDownloadConfiguredDirectory";

    public static async ValueTask<string?> GetAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => await store.GetAsync<string>(Key, cancellationToken).ConfigureAwait(false);

    public static ValueTask SetAsync(IAppSettingsStore store, string path, CancellationToken cancellationToken = default)
        => store.SetAsync(Key, path, cancellationToken);

    public static ValueTask ClearAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => store.RemoveAsync(Key, cancellationToken);

    // rf2: synchronous read helpers so the download-start code can tell
    // "user explicitly configured a folder" from "default fallback in use"
    // without async-over-sync at the call site. Mirrors the precedent at
    // TorrServerEndpointSettings.Get (sync GetAwaiter.GetResult over
    // local settings.json).

    /// <summary>
    /// True when the user has explicitly configured a download root.
    /// False means the default fallback is in use.
    /// </summary>
    public static bool IsConfigured(IAppSettingsStore store)
    {
        var configured = GetAsync(store).AsTask().GetAwaiter().GetResult();
        return !string.IsNullOrWhiteSpace(configured);
    }

    /// <summary>
    /// Resolve the configured root, or null when no override is set.
    /// Caller is responsible for Directory.Exists checks before
    /// recreating; see LibraryViewModel.EnqueueOfflineDownloadAsync.
    /// </summary>
    public static string? GetConfiguredRoot(IAppSettingsStore store)
    {
        var configured = GetAsync(store).AsTask().GetAwaiter().GetResult();
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }
}
