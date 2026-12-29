using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TorrServe.Core.Services.AppUpdates;

namespace TorrServe.Windows.Services.AppUpdates;

/// <summary>
/// Portable ZIP apply engine used by the exit helper and startup recovery.
/// Backups are written before any install file changes; every failure path
/// restores backed-up files and removes newly created ones. Only files listed
/// in the validated journal inside the install directory are ever touched.
/// </summary>
public static class AppUpdateApplyEngine
{
    internal static void ValidateJournal(AppUpdateJournal journal, string updatesDirectory, bool requireExecutable = true)
    {
        var updatesRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesDirectory));
        if (string.IsNullOrWhiteSpace(journal.InstallDirectory))
            throw ApplyFailed("The update plan has no install directory.");
        var installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.InstallDirectory));
        var driveRoot = Path.GetPathRoot(installRoot)?.TrimEnd(Path.DirectorySeparatorChar) ?? "";
        if (installRoot.Length <= driveRoot.Length + 1)
            throw ApplyFailed("The update install directory is not acceptable.");
        if (requireExecutable && !File.Exists(Path.Combine(installRoot, AppUpdateArchivePolicy.ExecutableName)))
            throw ApplyFailed("The current application executable is missing from the install directory.");

        var stagingRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.StagingDirectory));
        var payloadRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.PayloadDirectory));
        var backupRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.BackupDirectory));
        var expectedStagingPrefix = Path.Combine(updatesRoot, "staging") + Path.DirectorySeparatorChar;
        var expectedBackupPrefix = Path.Combine(updatesRoot, "backup") + Path.DirectorySeparatorChar;
        if (!stagingRoot.StartsWith(expectedStagingPrefix, StringComparison.OrdinalIgnoreCase))
            throw ApplyFailed("The update staging directory is outside the app-owned updates directory.");
        if (!payloadRoot.StartsWith(stagingRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw ApplyFailed("The update payload directory is not inside its staging directory.");
        if (!backupRoot.StartsWith(expectedBackupPrefix, StringComparison.OrdinalIgnoreCase))
            throw ApplyFailed("The update backup directory is outside the app-owned updates directory.");
        if (!string.IsNullOrWhiteSpace(journal.HelperDirectory))
        {
            var helperRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.HelperDirectory));
            var expectedHelperPrefix = Path.Combine(updatesRoot, "helper") + Path.DirectorySeparatorChar;
            if (!helperRoot.StartsWith(expectedHelperPrefix, StringComparison.OrdinalIgnoreCase))
                throw ApplyFailed("The update helper directory is outside the app-owned updates directory.");
        }
        if (journal.Operations is null || journal.Operations.Count == 0)
            throw ApplyFailed("The update plan has no files to apply.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in journal.Operations)
        {
            var relative = operation.RelativePath;
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)
                || relative.Contains(':') || relative.Contains('\0')
                || relative.Split('/', '\\').Any(segment => segment.Length == 0 || segment == "." || segment == ".."))
                throw ApplyFailed("The update plan contains an invalid relative path.");
            var normalized = relative.Replace('/', Path.DirectorySeparatorChar);
            var target = Path.GetFullPath(Path.Combine(installRoot, normalized));
            if (!target.StartsWith(installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw ApplyFailed("The update plan escapes the install directory.");
            if (!seen.Add(relative.Replace('/', '\\')))
                throw ApplyFailed("The update plan contains a duplicate path.");
        }
        if (!journal.Operations.Any(op => string.Equals(op.RelativePath.Replace('\\', '/'), AppUpdateArchivePolicy.ExecutableName, StringComparison.OrdinalIgnoreCase)))
            throw ApplyFailed("The update plan does not include the application executable.");
    }

    internal static void Apply(
        AppUpdateJournal journal,
        string updatesDirectory,
        Action<string, string>? copyFile = null,
        Action<string, string>? validateInstalledExecutable = null)
    {
        ValidateJournal(journal, updatesDirectory);
        var installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.InstallDirectory));
        var payloadRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.PayloadDirectory));
        var backupRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.BackupDirectory));

        EnsureDirectoryWritable(installRoot);
        foreach (var operation in journal.Operations)
        {
            var source = Path.Combine(payloadRoot, operation.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(source))
                throw ApplyFailed($"The staged update is missing a file: {operation.RelativePath}");
        }
        foreach (var operation in journal.Operations)
        {
            var target = TargetPath(installRoot, operation.RelativePath);
            if (!operation.Existed && File.Exists(target))
                throw ApplyFailed("A destination file appeared before the update was applied.");
        }

        journal.Phase = AppUpdateApplyPhase.BackingUp;
        AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
        try
        {
            Directory.CreateDirectory(backupRoot);
            for (var i = 0; i < journal.Operations.Count; i++)
            {
                var operation = journal.Operations[i];
                var target = TargetPath(installRoot, operation.RelativePath);
                if (!operation.Existed) continue;
                if (!File.Exists(target))
                {
                    journal.Operations[i] = operation with { Existed = false };
                    continue;
                }
                var backup = BackupPath(backupRoot, operation.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(target, backup, overwrite: true);
            }
            AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            journal.FailureReason = "Backup failed: " + ex.Message;
            AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
            throw ApplyFailed("The update could not back up the current installation.", ex);
        }

        journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
        try
        {
            foreach (var operation in journal.Operations)
            {
                var source = Path.Combine(payloadRoot, operation.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                var target = TargetPath(installRoot, operation.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (copyFile is not null)
                    copyFile(source, target);
                else
                    File.Copy(source, target, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AppUpdateException)
        {
            journal.FailureReason = "File replacement failed: " + ex.Message;
            if (!Rollback(journal, updatesDirectory))
                throw ApplyFailed(IncompleteRollbackMessage(journal, "The update could not replace the installation files, and the previous version could not be fully restored."), ex);
            throw ApplyFailed("The update could not replace the installation files. The previous version was restored.", ex);
        }

        journal.Phase = AppUpdateApplyPhase.Verifying;
        AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
        try
        {
            var executablePath = Path.Combine(installRoot, AppUpdateArchivePolicy.ExecutableName);
            if (!File.Exists(executablePath))
                throw new InvalidDataException("The updated executable is missing after apply.");
            if (validateInstalledExecutable is not null)
                validateInstalledExecutable(executablePath, journal.NewVersion);
            else
                ValidateInstalledExecutableVersion(executablePath, journal.NewVersion);
        }
        catch (Exception ex)
        {
            journal.FailureReason = "Installed version verification failed: " + ex.Message;
            if (!Rollback(journal, updatesDirectory))
                throw ApplyFailed(IncompleteRollbackMessage(journal, "The installed update did not pass version verification, and the previous version could not be fully restored."), ex);
            throw ApplyFailed("The installed update did not pass version verification. The previous version was restored.", ex);
        }
    }

    internal static bool Rollback(AppUpdateJournal journal, string updatesDirectory)
    {
        try
        {
            ValidateJournal(journal, updatesDirectory, requireExecutable: false);
        }
        catch (AppUpdateException ex)
        {
            journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
            AppendFailure(journal, "Rollback incomplete: the update plan was invalid during rollback (" + ex.Message + ").");
            AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
            return false;
        }
        var installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.InstallDirectory));
        var backupRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.BackupDirectory));
        var errors = new List<string>();
        foreach (var operation in journal.Operations)
        {
            var target = TargetPath(installRoot, operation.RelativePath);
            try
            {
                if (operation.Existed)
                {
                    var backup = BackupPath(backupRoot, operation.RelativePath);
                    if (File.Exists(backup))
                    {
                        if (File.Exists(target) && FilesHaveSameContent(backup, target)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(backup, target, overwrite: true);
                    }
                }
                else if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(operation.RelativePath + ": " + ex.Message);
            }
        }
        if (errors.Count > 0)
        {
            journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
            AppendFailure(journal, "Rollback incomplete: " + string.Join("; ", errors.Take(5)));
            AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
            return false;
        }
        journal.Phase = AppUpdateApplyPhase.RolledBack;
        AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
        return true;
    }

    internal static bool IsRollbackIncomplete(AppUpdateJournal journal)
        => journal.Phase == AppUpdateApplyPhase.RollbackIncomplete
           || (journal.Phase == AppUpdateApplyPhase.RolledBack
               && journal.FailureReason?.StartsWith("Rollback incomplete", StringComparison.OrdinalIgnoreCase) == true);

    internal static string IncompleteRollbackMessage(AppUpdateJournal journal, string prefix)
    {
        var backup = string.IsNullOrWhiteSpace(journal.BackupDirectory) ? "(unknown)" : journal.BackupDirectory;
        var reason = string.IsNullOrWhiteSpace(journal.FailureReason) ? string.Empty : " " + journal.FailureReason;
        return $"{prefix} The backup was kept at '{backup}'.{reason}";
    }

    private static void AppendFailure(AppUpdateJournal journal, string detail)
    {
        journal.FailureReason = string.IsNullOrWhiteSpace(journal.FailureReason)
            ? detail
            : journal.FailureReason + " " + detail;
    }

    internal static AppUpdateLastResult? ConfirmManualRollbackRecovery(string updatesDirectory)
    {
        using var applyLock = AppUpdateApplyLock.TryAcquire(updatesDirectory);
        if (applyLock is null) return null;
        var journal = AppUpdateStateStore.ReadJournal(updatesDirectory);
        if (journal is null || !IsRollbackIncomplete(journal)) return null;
        CleanupPendingOnly(updatesDirectory, journal);
        var result = new AppUpdateLastResult(
            "Failed",
            journal.NewVersion,
            $"Incomplete recovery was marked as manually resolved. The backup was kept at '{journal.BackupDirectory}'.",
            DateTimeOffset.UtcNow);
        AppUpdateStateStore.WriteLastResult(updatesDirectory, result);
        return result;
    }

    private static bool FilesHaveSameContent(string left, string right)
    {
        var leftInfo = new FileInfo(left);
        var rightInfo = new FileInfo(right);
        if (leftInfo.Length != rightInfo.Length) return false;
        using var leftStream = new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        using var rightStream = new FileStream(right, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        var leftBuffer = new byte[64 * 1024];
        var rightBuffer = new byte[64 * 1024];
        while (true)
        {
            var leftRead = leftStream.Read(leftBuffer, 0, leftBuffer.Length);
            var rightRead = rightStream.Read(rightBuffer, 0, rightBuffer.Length);
            if (leftRead != rightRead) return false;
            if (leftRead == 0) return true;
            if (!leftBuffer.AsSpan(0, leftRead).SequenceEqual(rightBuffer.AsSpan(0, rightRead))) return false;
        }
    }

    internal static void MarkAwaitingLaunch(AppUpdateJournal journal, string updatesDirectory)
    {
        journal.Phase = AppUpdateApplyPhase.AwaitingLaunch;
        AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
    }

    /// <summary>
    /// Rolls back and cleans an update interrupted before confirmation. Called
    /// from the old application on startup (or when the new version failed to
    /// start). Returns the failure result written, or null when nothing was
    /// pending.
    /// </summary>
    public static AppUpdateLastResult? RecoverInterruptedUpdate(string updatesDirectory, string? currentVersion = null)
    {
        using var applyLock = AppUpdateApplyLock.TryAcquire(updatesDirectory);
        if (applyLock is null) return null;
        var journal = AppUpdateStateStore.ReadJournal(updatesDirectory);
        if (journal is null)
        {
            CleanupPendingOnly(updatesDirectory, null);
            return null;
        }
        if (journal.Phase == AppUpdateApplyPhase.Pending)
        {
            // The helper may still be starting after the old process exited.
            return null;
        }
        if (IsRollbackIncomplete(journal))
        {
            if (journal.Phase != AppUpdateApplyPhase.RollbackIncomplete)
            {
                journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
                AppUpdateStateStore.WriteJournal(updatesDirectory, journal);
            }
            var incomplete = new AppUpdateLastResult(
                "Failed",
                journal.NewVersion,
                IncompleteRollbackMessage(journal, "The previous update could not be fully rolled back."),
                DateTimeOffset.UtcNow);
            AppUpdateStateStore.WriteLastResult(updatesDirectory, incomplete);
            return incomplete;
        }
        string message;
        if (journal.Phase is AppUpdateApplyPhase.Applying or AppUpdateApplyPhase.Verifying)
        {
            if (!Rollback(journal, updatesDirectory))
            {
                var incomplete = new AppUpdateLastResult(
                    "Failed",
                    journal.NewVersion,
                    IncompleteRollbackMessage(journal, "The update was interrupted and the previous version could not be fully restored."),
                    DateTimeOffset.UtcNow);
                AppUpdateStateStore.WriteLastResult(updatesDirectory, incomplete);
                return incomplete;
            }
            message = "The update was interrupted and the previous version was restored.";
        }
        else if (journal.Phase == AppUpdateApplyPhase.AwaitingLaunch)
        {
            if (!string.IsNullOrEmpty(currentVersion)
                && string.Equals(currentVersion, journal.NewVersion, StringComparison.OrdinalIgnoreCase))
            {
                ConfirmAppliedLaunch(updatesDirectory, journal, currentVersion);
                return null;
            }
            if (!Rollback(journal, updatesDirectory))
            {
                var incomplete = new AppUpdateLastResult(
                    "Failed",
                    journal.NewVersion,
                    IncompleteRollbackMessage(journal, "The updated application did not start and the previous version could not be fully restored."),
                    DateTimeOffset.UtcNow);
                AppUpdateStateStore.WriteLastResult(updatesDirectory, incomplete);
                return incomplete;
            }
            message = "The updated application did not start; the previous version was restored.";
        }
        else if (journal.Phase == AppUpdateApplyPhase.Completed)
        {
            CleanupUpdateFiles(updatesDirectory, journal);
            return AppUpdateStateStore.ReadLastResult(updatesDirectory);
        }
        else if (journal.Phase == AppUpdateApplyPhase.RolledBack)
        {
            CleanupUpdateFiles(updatesDirectory, journal);
            return AppUpdateStateStore.ReadLastResult(updatesDirectory);
        }
        else if (journal.Phase == AppUpdateApplyPhase.BackingUp)
        {
            message = "The update was interrupted before any files were replaced.";
        }
        else
        {
            var unknown = new AppUpdateLastResult(
                "Failed",
                journal.NewVersion,
                IncompleteRollbackMessage(journal, $"The update is in an unrecognized state ({journal.Phase})."),
                DateTimeOffset.UtcNow);
            AppUpdateStateStore.WriteLastResult(updatesDirectory, unknown);
            return unknown;
        }
        var result = new AppUpdateLastResult("Failed", journal.NewVersion, message, DateTimeOffset.UtcNow);
        AppUpdateStateStore.WriteLastResult(updatesDirectory, result);
        CleanupUpdateFiles(updatesDirectory, journal);
        return result;
    }

    internal static void ConfirmAppliedLaunch(string updatesDirectory, AppUpdateJournal journal, string currentVersion)
    {
        AppUpdateStateStore.WriteConfirmation(updatesDirectory, new AppUpdateLaunchConfirmation(currentVersion, DateTimeOffset.UtcNow));
        AppUpdateStateStore.WriteWhatsNew(updatesDirectory, new AppWhatsNewRecord(
            Version: journal.NewVersion,
            Title: string.IsNullOrWhiteSpace(journal.ReleaseTitle) ? "TorrServe NT " + journal.NewVersion : journal.ReleaseTitle,
            ReleaseNotes: journal.ReleaseNotes ?? string.Empty,
            ReleaseUrl: journal.ReleaseUrl ?? string.Empty,
            AppliedAtUtc: DateTimeOffset.UtcNow));
        AppUpdateStateStore.WriteLastResult(updatesDirectory, new AppUpdateLastResult(
            "Success", journal.NewVersion, "The update was installed.", DateTimeOffset.UtcNow));
    }

    internal static void CleanupUpdateFiles(string updatesDirectory, AppUpdateJournal? journal)
    {
        if (journal is not null && IsRollbackIncomplete(journal)) return;
        var updatesRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesDirectory));
        if (journal is not null)
        {
            TryDeleteUnder(Path.GetFullPath(journal.StagingDirectory), Path.Combine(updatesRoot, "staging"));
            TryDeleteUnder(Path.GetFullPath(journal.BackupDirectory), Path.Combine(updatesRoot, "backup"));
        }
        CleanupPendingOnly(updatesDirectory, journal);
    }

    internal static void CleanupPendingOnly(string updatesDirectory, AppUpdateJournal? journal)
    {
        var pending = Path.Combine(updatesDirectory, "pending");
        try
        {
            if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
        }
        catch (Exception) { }
    }

    internal static void TryDeleteUnder(string directory, string allowedParent)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedParent)) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) return;
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
        catch (Exception) { }
    }

    internal static string TargetPath(string installRoot, string relativePath)
        => Path.GetFullPath(Path.Combine(installRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    internal static string BackupPath(string backupRoot, string relativePath)
        => Path.GetFullPath(Path.Combine(backupRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private static void EnsureDirectoryWritable(string installRoot)
    {
        var probe = Path.Combine(installRoot, ".torrserve-update-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch (Exception) { }
            throw new AppUpdateException(AppUpdateErrorKind.NotWritable, "The application folder is not writable; the update was not applied.", ex);
        }
    }

    internal static void ValidateInstalledExecutableVersion(string executablePath, string expectedVersion)
    {
        var productVersion = FileVersionInfo.GetVersionInfo(executablePath).ProductVersion ?? string.Empty;
        if (!productVersion.StartsWith(expectedVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"ProductVersion '{productVersion}' does not match '{expectedVersion}'.");
    }

    private static AppUpdateException ApplyFailed(string message, Exception? inner = null)
        => new(AppUpdateErrorKind.ApplyFailed, message, inner);
}
