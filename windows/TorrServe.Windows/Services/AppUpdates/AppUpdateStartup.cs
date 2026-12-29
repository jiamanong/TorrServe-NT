using System;
using System.IO;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Windows.Storage;

namespace TorrServe.Windows.Services.AppUpdates;

/// <summary>
/// Startup hooks for PM-006. <see cref="RecoverIfNeeded"/> runs before WinUI
/// initializes and rolls back an update interrupted before the new build
/// confirmed a successful launch. <see cref="ConfirmLaunchIfPending"/> runs
/// from App.OnLaunched after the window activates and writes the launch
/// confirmation the waiting helper polls.
/// </summary>
public static class AppUpdateStartup
{
    public static AppUpdateLastResult? RecoverIfNeeded(
        string? updatesDirectory = null,
        AppSemanticVersion? currentVersion = null)
    {
        var updatesRoot = updatesDirectory ?? StoragePaths.UpdatesDirectory;
        if (!Directory.Exists(updatesRoot)) return null;
        var journal = AppUpdateStateStore.ReadJournal(updatesRoot);
        if (journal is null)
        {
            // Cleanup may remove the pending folder helper reads; only touch it
            // when no apply is in flight.
            return null;
        }
        var version = (currentVersion ?? CurrentVersion())?.ToString();
        if (journal.Phase == AppUpdateApplyPhase.AwaitingLaunch
            && !string.IsNullOrEmpty(version)
            && string.Equals(version, journal.NewVersion, StringComparison.OrdinalIgnoreCase))
        {
            // New build is starting: leave the journal for ConfirmLaunchIfPending.
            return null;
        }
        return AppUpdateApplyEngine.RecoverInterruptedUpdate(updatesRoot, version);
    }

    public static AppUpdateLastResult? ConfirmLaunchIfPending(
        string? updatesDirectory = null,
        AppSemanticVersion? currentVersion = null)
    {
        var updatesRoot = updatesDirectory ?? StoragePaths.UpdatesDirectory;
        if (!Directory.Exists(updatesRoot)) return null;
        var journal = AppUpdateStateStore.ReadJournal(updatesRoot);
        if (journal is null || journal.Phase != AppUpdateApplyPhase.AwaitingLaunch) return null;
        var version = (currentVersion ?? CurrentVersion())?.ToString();
        if (string.IsNullOrEmpty(version)
            || !string.Equals(version, journal.NewVersion, StringComparison.OrdinalIgnoreCase))
            return null;
        AppUpdateApplyEngine.ConfirmAppliedLaunch(updatesRoot, journal, version);
        return AppUpdateStateStore.ReadLastResult(updatesRoot);
    }

    public static AppSemanticVersion? CurrentVersion()
        => AppSemanticVersion.FromAssembly(typeof(AppUpdateStartup).Assembly);
}
