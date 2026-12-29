using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using TorrServe.Core.Services.AppUpdates;

namespace TorrServe.Windows.Services.AppUpdates;

/// <summary>
/// Narrow exit-helper mode compiled into the main executable and launched
/// from a copied runtime under %LOCALAPPDATA%\TorrServe NT\Updates\helper.
/// It waits for the old process to exit, applies the staged files with
/// backup/rollback, relaunches the app and rolls back if the new version does
/// not confirm a successful startup.
/// </summary>
public static class AppUpdateApplyHelper
{
    public const string Argument = "--apply-update";
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LaunchConfirmationTimeout = TimeSpan.FromSeconds(30);

    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0 || !string.Equals(args[0], Argument, StringComparison.Ordinal))
            return false;
        exitCode = RunCore(args);
        return true;
    }

    private static int RunCore(string[] args)
    {
        if (args.Length < 3
            || !int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parentPid)
            || parentPid <= 0)
            return 2;
        var journalPath = Path.GetFullPath(args[1]);
        var pendingDirectory = Path.GetDirectoryName(journalPath);
        var updatesRoot = pendingDirectory is null ? null : Path.GetDirectoryName(pendingDirectory);
        if (string.IsNullOrEmpty(updatesRoot)) return 2;
        var applyLock = AppUpdateApplyLock.Acquire(updatesRoot, ParentExitTimeout);
        if (applyLock is null) return 3;
        using var lockLease = applyLock;
        var journal = AppUpdateStateStore.ReadJournal(updatesRoot);
        if (journal is null) return 2;

        if (!WaitForParentExit(parentPid, ParentExitTimeout))
            return 3;

        string? failureMessage = null;
        try
        {
            AppUpdateApplyEngine.Apply(journal, updatesRoot);
        }
        catch (AppUpdateException ex)
        {
            failureMessage = ex.Message;
        }
        catch (Exception ex)
        {
            failureMessage = "The update could not be applied: " + ex.Message;
        }
        if (failureMessage is not null)
        {
            var safeToCleanup = !AppUpdateApplyEngine.IsRollbackIncomplete(journal)
                && journal.Phase is AppUpdateApplyPhase.Pending
                    or AppUpdateApplyPhase.BackingUp
                    or AppUpdateApplyPhase.RolledBack
                    or AppUpdateApplyPhase.Completed;
            if (!safeToCleanup)
                failureMessage = AppUpdateApplyEngine.IncompleteRollbackMessage(journal, "The update failed and the previous version could not be fully restored.");
            AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
                "Failed", journal.NewVersion, failureMessage, DateTimeOffset.UtcNow));
            if (safeToCleanup)
                AppUpdateApplyEngine.CleanupUpdateFiles(updatesRoot, journal);
            _ = LaunchInstalledApp(journal.InstallDirectory);
            return 1;
        }

        AppUpdateApplyEngine.MarkAwaitingLaunch(journal, updatesRoot);
        AppUpdateStateStore.DeleteConfirmation(updatesRoot);
        var launched = LaunchInstalledApp(journal.InstallDirectory);
        if (launched is null)
        {
            return FailAndRollback(journal, updatesRoot, "The updated application could not be started; the previous version was restored.");
        }

        var deadline = DateTime.UtcNow + LaunchConfirmationTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var confirmation = AppUpdateStateStore.ReadConfirmation(updatesRoot);
            if (confirmation is not null
                && string.Equals(confirmation.Version, journal.NewVersion, StringComparison.OrdinalIgnoreCase))
            {
                AppUpdateApplyEngine.CleanupUpdateFiles(updatesRoot, journal);
                return 0;
            }
            try
            {
                if (launched.HasExited) break;
            }
            catch (Exception) { }
            Thread.Sleep(250);
        }

        try
        {
            if (!launched.HasExited)
            {
                launched.Kill(entireProcessTree: true);
                launched.WaitForExit(5000);
            }
        }
        catch (Exception) { }
        return FailAndRollback(journal, updatesRoot, "The updated application did not start correctly; the previous version was restored.");
    }

    private static int FailAndRollback(AppUpdateJournal journal, string updatesRoot, string message)
    {
        var restored = false;
        string? rollbackError = null;
        try
        {
            restored = AppUpdateApplyEngine.Rollback(journal, updatesRoot);
        }
        catch (Exception ex)
        {
            rollbackError = ex.Message;
        }
        if (!restored)
        {
            var prefix = "The updated application did not start correctly, and the previous version could not be fully restored.";
            if (rollbackError is not null) prefix += " Rollback error: " + rollbackError;
            message = AppUpdateApplyEngine.IncompleteRollbackMessage(journal, prefix);
        }
        AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
            "Failed", journal.NewVersion, message, DateTimeOffset.UtcNow));
        if (restored)
            AppUpdateApplyEngine.CleanupUpdateFiles(updatesRoot, journal);
        _ = LaunchInstalledApp(journal.InstallDirectory);
        return 1;
    }

    private static Process? LaunchInstalledApp(string installDirectory)
    {
        try
        {
            var executable = Path.Combine(installDirectory, AppUpdateArchivePolicy.ExecutableName);
            if (!File.Exists(executable)) return null;
            return Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = installDirectory,
                UseShellExecute = false,
            });
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool WaitForParentExit(int parentPid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(parentPid);
            if (process.HasExited) return true;
            return process.WaitForExit((int)timeout.TotalMilliseconds) || process.HasExited;
        }
        catch (ArgumentException)
        {
            return true; // parent already exited
        }
        catch (Exception)
        {
            return false;
        }
    }
}
