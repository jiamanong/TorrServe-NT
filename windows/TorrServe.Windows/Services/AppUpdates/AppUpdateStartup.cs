using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Windows.Storage;

namespace TorrServe.Windows.Services.AppUpdates;

public enum AppUpdateStartupAction
{
    Continue,
    Exit,
}

/// <summary>
/// Startup hooks for PM-006. <see cref="RecoverIfNeeded"/> runs before WinUI
/// initializes and either continues startup, exits while the helper owns the
/// update, or hands rollback to the copied helper outside the install folder.
/// <see cref="ConfirmLaunchIfPending"/> runs from App.OnLaunched after the
/// window activates and writes the launch confirmation the waiting helper polls.
/// </summary>
public static class AppUpdateStartup
{
    private static readonly TimeSpan PendingJournalStaleAge = TimeSpan.FromMinutes(1);

    public static AppUpdateStartupAction RecoverIfNeeded(
        string? updatesDirectory = null,
        AppSemanticVersion? currentVersion = null,
        Func<ProcessStartInfo, bool>? helperStarter = null)
    {
        var updatesRoot = updatesDirectory ?? StoragePaths.UpdatesDirectory;
        if (!Directory.Exists(updatesRoot)) return AppUpdateStartupAction.Continue;
        var version = (currentVersion ?? CurrentVersion())?.ToString();

        var lease = AppUpdateApplyLock.TryAcquire(updatesRoot);
        if (lease is null)
        {
            var active = AppUpdateStateStore.ReadJournal(updatesRoot);
            if (active is null) return AppUpdateStartupAction.Continue;
            return IsHelperActiveBlocking(active, version) ? AppUpdateStartupAction.Exit : AppUpdateStartupAction.Continue;
        }
        using (lease)
        {
            var journal = AppUpdateStateStore.ReadJournal(updatesRoot);
            if (journal is null) return AppUpdateStartupAction.Continue;

            if (journal.Phase == AppUpdateApplyPhase.Pending)
            {
                if (!IsStalePending(journal)) return AppUpdateStartupAction.Exit;
                AppUpdateApplyEngine.CleanupUpdateFiles(updatesRoot, journal);
                return AppUpdateStartupAction.Continue;
            }

            if (AppUpdateApplyEngine.IsRollbackIncomplete(journal))
            {
                PersistIncompleteRollbackResult(updatesRoot, journal);
                return AppUpdateStartupAction.Continue;
            }

            if (journal.Phase == AppUpdateApplyPhase.BackingUp)
            {
                AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
                    "Failed", journal.NewVersion, "The update was interrupted before any files were replaced.", DateTimeOffset.UtcNow));
                AppUpdateApplyEngine.CleanupUpdateFiles(updatesRoot, journal);
                return AppUpdateStartupAction.Continue;
            }

            if (journal.Phase is AppUpdateApplyPhase.Applying or AppUpdateApplyPhase.Verifying)
                return StartRollbackOrReport(journal, updatesRoot, helperStarter);

            if (journal.Phase == AppUpdateApplyPhase.AwaitingLaunch)
            {
                if (!string.IsNullOrEmpty(version)
                    && string.Equals(version, journal.NewVersion, StringComparison.OrdinalIgnoreCase))
                {
                    // New build is starting: leave the journal for ConfirmLaunchIfPending.
                    return AppUpdateStartupAction.Continue;
                }
                return StartRollbackOrReport(journal, updatesRoot, helperStarter);
            }

            if (journal.Phase is AppUpdateApplyPhase.Completed or AppUpdateApplyPhase.RolledBack)
            {
                AppUpdateApplyEngine.CleanupUpdateFiles(updatesRoot, journal);
                return AppUpdateStartupAction.Continue;
            }

            AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
                "Failed",
                journal.NewVersion,
                AppUpdateApplyEngine.IncompleteRollbackMessage(journal, $"The update is in an unrecognized state ({journal.Phase})."),
                DateTimeOffset.UtcNow));
            return AppUpdateStartupAction.Continue;
        }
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

    public static bool TryRetryRollback(
        int parentProcessId,
        string? updatesDirectory = null,
        Func<ProcessStartInfo, bool>? helperStarter = null)
    {
        var updatesRoot = updatesDirectory ?? StoragePaths.UpdatesDirectory;
        if (!Directory.Exists(updatesRoot)) return false;
        using var lease = AppUpdateApplyLock.TryAcquire(updatesRoot);
        if (lease is null) return false;
        var journal = AppUpdateStateStore.ReadJournal(updatesRoot);
        if (journal is null || !AppUpdateApplyEngine.IsRollbackIncomplete(journal)) return false;
        return TryStartRollbackHelper(updatesRoot, journal, parentProcessId, helperStarter);
    }

    public static AppSemanticVersion? CurrentVersion()
        => AppSemanticVersion.FromAssembly(typeof(AppUpdateStartup).Assembly);

    private static AppUpdateStartupAction StartRollbackOrReport(
        AppUpdateJournal journal,
        string updatesRoot,
        Func<ProcessStartInfo, bool>? helperStarter)
    {
        if (TryStartRollbackHelper(updatesRoot, journal, Environment.ProcessId, helperStarter))
            return AppUpdateStartupAction.Exit;
        if (journal.Phase != AppUpdateApplyPhase.RollbackIncomplete)
        {
            journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
            AppUpdateStateStore.WriteJournal(updatesRoot, journal);
        }
        AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
            "Failed",
            journal.NewVersion,
            AppUpdateApplyEngine.IncompleteRollbackMessage(journal, "The update could not start the rollback helper. The previous version was not restored."),
            DateTimeOffset.UtcNow));
        return AppUpdateStartupAction.Continue;
    }

    private static void PersistIncompleteRollbackResult(string updatesRoot, AppUpdateJournal journal)
    {
        if (journal.Phase != AppUpdateApplyPhase.RollbackIncomplete)
        {
            journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
            AppUpdateStateStore.WriteJournal(updatesRoot, journal);
        }
        AppUpdateStateStore.WriteLastResult(updatesRoot, new AppUpdateLastResult(
            "Failed",
            journal.NewVersion,
            AppUpdateApplyEngine.IncompleteRollbackMessage(journal, "The previous update could not be fully rolled back."),
            DateTimeOffset.UtcNow));
    }

    private static bool IsHelperActiveBlocking(AppUpdateJournal journal, string? version)
        => journal.Phase is AppUpdateApplyPhase.Pending
            or AppUpdateApplyPhase.BackingUp
            or AppUpdateApplyPhase.Applying
            or AppUpdateApplyPhase.Verifying
            or AppUpdateApplyPhase.RollbackIncomplete
            || (journal.Phase == AppUpdateApplyPhase.AwaitingLaunch
                && (string.IsNullOrEmpty(version)
                    || !string.Equals(version, journal.NewVersion, StringComparison.OrdinalIgnoreCase)));

    private static bool IsStalePending(AppUpdateJournal journal)
    {
        var timestamp = journal.CreatedAtUtc != default ? journal.CreatedAtUtc : journal.UpdatedAtUtc;
        return timestamp != default && DateTimeOffset.UtcNow - timestamp >= PendingJournalStaleAge;
    }

    private static bool TryStartRollbackHelper(
        string updatesRoot,
        AppUpdateJournal journal,
        int parentProcessId,
        Func<ProcessStartInfo, bool>? starter)
    {
        var helperExe = ResolveOrCreateRollbackHelper(updatesRoot, journal);
        if (helperExe is null) return false;
        var helperDirectory = Path.GetDirectoryName(helperExe);
        if (string.IsNullOrEmpty(helperDirectory)) return false;
        var startInfo = new ProcessStartInfo
        {
            FileName = helperExe,
            WorkingDirectory = helperDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(AppUpdateApplyHelper.RollbackArgument);
        startInfo.ArgumentList.Add(AppUpdateStateStore.JournalPath(updatesRoot));
        startInfo.ArgumentList.Add(parentProcessId.ToString(CultureInfo.InvariantCulture));
        try
        {
            if (starter is not null) return starter(startInfo);
            var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ResolveOrCreateRollbackHelper(string updatesRoot, AppUpdateJournal journal)
    {
        var updatesFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesRoot));
        if (!string.IsNullOrWhiteSpace(journal.HelperDirectory))
        {
            var helperRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.HelperDirectory));
            var allowedPrefix = Path.Combine(updatesFull, "helper") + Path.DirectorySeparatorChar;
            if (helperRoot.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var exe = Path.Combine(helperRoot, AppUpdateArchivePolicy.ExecutableName);
                if (File.Exists(exe)) return exe;
            }
        }
        return CreateRollbackHelperFromInstall(journal.InstallDirectory, updatesFull);
    }

    private static string? CreateRollbackHelperFromInstall(string installDirectory, string updatesRoot)
    {
        var helperDirectory = Path.Combine(updatesRoot, "helper", "rollback-" + Guid.NewGuid().ToString("N"));
        try
        {
            var installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            Directory.CreateDirectory(helperDirectory);
            foreach (var fileName in AppUpdateInstaller.HelperRuntimeFiles)
            {
                var source = Path.Combine(installRoot, fileName);
                if (!File.Exists(source))
                {
                    AppUpdateApplyEngine.TryDeleteUnder(helperDirectory, Path.Combine(updatesRoot, "helper"));
                    return null;
                }
                File.Copy(source, Path.Combine(helperDirectory, fileName), overwrite: true);
            }
            var exe = Path.Combine(helperDirectory, AppUpdateArchivePolicy.ExecutableName);
            return File.Exists(exe) ? exe : null;
        }
        catch (Exception)
        {
            AppUpdateApplyEngine.TryDeleteUnder(helperDirectory, Path.Combine(updatesRoot, "helper"));
            return null;
        }
    }
}
