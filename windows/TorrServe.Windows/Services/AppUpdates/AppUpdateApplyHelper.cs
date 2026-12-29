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
/// not confirm a successful startup. A second mode rolls back an interrupted
/// or incomplete update outside the running install directory.
/// </summary>
public static class AppUpdateApplyHelper
{
    public const string Argument = "--apply-update";
    public const string RollbackArgument = "--rollback-update";
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LaunchConfirmationTimeout = TimeSpan.FromSeconds(30);

    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length == 0) return false;
        if (string.Equals(args[0], Argument, StringComparison.Ordinal))
        {
            exitCode = RunCore(args);
            return true;
        }
        if (string.Equals(args[0], RollbackArgument, StringComparison.Ordinal))
        {
            exitCode = RunRollback(args);
            return true;
        }
        return false;
    }

    private static int RunCore(string[] args)
    {
        if (!TryParseInvocation(args, out var parentPid, out _, out var updatesRoot))
            return 2;
        var applyLock = AppUpdateApplyLock.Acquire(updatesRoot, ParentExitTimeout);
        if (applyLock is null) return 3;
        try
        {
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
                applyLock.Dispose();
                _ = LaunchInstalledApp(journal.InstallDirectory);
                return 1;
            }

            AppUpdateApplyEngine.MarkAwaitingLaunch(journal, updatesRoot);
            AppUpdateStateStore.DeleteConfirmation(updatesRoot);
            var launched = LaunchInstalledApp(journal.InstallDirectory);
            if (launched is null)
            {
                return FailAndRollback(journal, updatesRoot, "The updated application could not be started; the previous version was restored.", applyLock);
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
            return FailAndRollback(journal, updatesRoot, "The updated application did not start correctly; the previous version was restored.", applyLock);
        }
        finally
        {
            applyLock.Dispose();
        }
    }

    private static int RunRollback(string[] args)
    {
        if (!TryParseInvocation(args, out var parentPid, out _, out var updatesRoot))
            return 2;
        var applyLock = AppUpdateApplyLock.Acquire(updatesRoot, ParentExitTimeout);
        if (applyLock is null) return 3;
        try
        {
            var journal = AppUpdateStateStore.ReadJournal(updatesRoot);
            if (journal is null) return 2;
            if (!WaitForParentExit(parentPid, ParentExitTimeout))
                return 3;

            var phaseBefore = journal.Phase;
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
            if (restored)
            {
                var message = phaseBefore switch
                {
                    AppUpdateApplyPhase.AwaitingLaunch => "The updated application did not start; the previous version was restored.",
                    AppUpdateApplyPhase.RollbackIncomplete => "The previous version was restored.",
                    _ => "The update was interrupted and the previous version was restored.",
                };
                AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
                    "Failed", journal.NewVersion, message, DateTimeOffset.UtcNow));
                AppUpdateApplyEngine.CleanupUpdateFiles(updatesRoot, journal);
            }
            else
            {
                var prefix = phaseBefore switch
                {
                    AppUpdateApplyPhase.AwaitingLaunch => "The updated application did not start and the previous version could not be fully restored.",
                    AppUpdateApplyPhase.RollbackIncomplete => "The previous version still could not be fully restored.",
                    _ => "The update was interrupted and the previous version could not be fully restored.",
                };
                if (rollbackError is not null) prefix += " Rollback error: " + rollbackError;
                AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
                    "Failed", journal.NewVersion, AppUpdateApplyEngine.IncompleteRollbackMessage(journal, prefix), DateTimeOffset.UtcNow));
            }
            applyLock.Dispose();
            _ = LaunchInstalledApp(journal.InstallDirectory);
            return restored ? 0 : 1;
        }
        finally
        {
            applyLock.Dispose();
        }
    }

    private static int FailAndRollback(AppUpdateJournal journal, string updatesRoot, string message, IDisposable applyLock)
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
        applyLock.Dispose();
        _ = LaunchInstalledApp(journal.InstallDirectory);
        return 1;
    }

    private static bool TryParseInvocation(string[] args, out int parentPid, out string journalPath, out string updatesRoot)
    {
        parentPid = 0;
        journalPath = string.Empty;
        updatesRoot = string.Empty;
        if (args.Length < 3
            || !int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid)
            || parentPid <= 0)
            return false;
        journalPath = Path.GetFullPath(args[1]);
        var pendingDirectory = Path.GetDirectoryName(journalPath);
        var root = pendingDirectory is null ? null : Path.GetDirectoryName(pendingDirectory);
        if (string.IsNullOrEmpty(root)) return false;
        updatesRoot = root;
        return true;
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
