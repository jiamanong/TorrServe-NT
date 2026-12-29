using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// S-G: persists the Settings -&gt; Updates "Automatic MatriX updates" toggle.
/// Mirrors the macOS UserDefaults key <c>AutoUpdateTorrServer</c>
/// (AppDelegate.swift:15, default false at AppDelegate.swift:790).
/// </summary>
public static class TorrServerUpdateSettings
{
    public const string AutoUpdateKey = "AutoUpdateTorrServer";

    public const bool DefaultAutoUpdate = false;

    public static async ValueTask<bool> GetAutoUpdateAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<bool?>(AutoUpdateKey, cancellationToken).ConfigureAwait(false);
        return value ?? DefaultAutoUpdate;
    }

    public static ValueTask SetAutoUpdateAsync(
        IAppSettingsStore store,
        bool enabled,
        CancellationToken cancellationToken = default)
        => store.SetAsync(AutoUpdateKey, enabled, cancellationToken);
}

/// <summary>
/// SP-53 / PM-022/023: mirrors Silicon <c>TorrServerUpdatePolicy</c>
/// (TorrServerReleaseChecker.swift:213-220). Automatic installation requires
/// the user preference to be on, no active downgrade test mode, no active
/// TorrServer/offline tasks, and this release not already suppressed after a
/// failed automatic install.
/// </summary>
public static class TorrServerUpdatePolicy
{
    public static bool ShouldAutomaticallyInstall(
        bool enabled,
        string? failedVersion,
        string latestVersion,
        bool testingDowngrade = false,
        bool hasActiveTasks = false)
        => enabled && !testingDowngrade && !hasActiveTasks && failedVersion != latestVersion;
}
