using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Windows.Storage;

namespace TorrServe.Windows.Services.AppUpdates;

public sealed record AppUpdateApplySchedule(
    AppUpdateJournal Journal,
    string UpdatesDirectory,
    string JournalPath,
    string HelperExecutablePath,
    string HelperDirectory);

/// <summary>
/// Schedules a staged update: preflights Scoop/writability, copies the narrow
/// helper runtime outside the install folder, and writes the apply journal.
/// Install files are not touched here; the helper applies only after the app
/// exits.
/// </summary>
public sealed class AppUpdateInstaller
{
    // The helper copy must load Program.Main: WindowsAppSDK auto-initialize
    // needs its bootstrap assembly, Program.Main references the AppLifecycle
    // projection, and the WinRT projection needs WinRT.Runtime. Nothing else
    // from the install (XAML, assets, WinUI) is needed before the early exit.
    internal static readonly string[] HelperRuntimeFiles =
    {
        "TorrServe.Windows.exe",
        "TorrServe.Windows.dll",
        "TorrServe.Core.dll",
        "TorrServe.Windows.runtimeconfig.json",
        "TorrServe.Windows.deps.json",
        "Microsoft.WindowsAppRuntime.Bootstrap.Net.dll",
        "WinRT.Runtime.dll",
        "Microsoft.Windows.AppLifecycle.Projection.dll",
    };

    private readonly string _updatesDirectory;
    private readonly Func<string, string?> _getEnvironmentVariable;

    public AppUpdateInstaller(string? updatesDirectory = null, Func<string, string?>? getEnvironmentVariable = null)
    {
        _updatesDirectory = Path.GetFullPath(updatesDirectory ?? StoragePaths.UpdatesDirectory);
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    }

    public string UpdatesDirectory => _updatesDirectory;

    public Task<AppUpdateApplySchedule> PrepareApplyAsync(
        StagedAppUpdate staged,
        AppSemanticVersion currentVersion,
        string installDirectory,
        CancellationToken cancellationToken = default)
    {
        if (ScoopInstallDetector.IsScoopManaged(installDirectory, _getEnvironmentVariable))
            throw new AppUpdateException(AppUpdateErrorKind.ScoopManaged, "Scoop manages this installation; use 'scoop update torrserve-nt' instead of the in-app updater.");
        var existingJournal = AppUpdateStateStore.ReadJournal(_updatesDirectory);
        if (existingJournal is not null && AppUpdateApplyEngine.IsRollbackIncomplete(existingJournal))
            throw new AppUpdateException(
                AppUpdateErrorKind.RollbackIncomplete,
                $"The previous update did not finish restoring the installation. The backup was kept at '{existingJournal.BackupDirectory}'. Open Settings > Updates to retry the rollback or confirm that you restored the files manually before installing another update.");

        var installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        if (!File.Exists(Path.Combine(installRoot, AppUpdateArchivePolicy.ExecutableName)))
            throw new AppUpdateException(AppUpdateErrorKind.ApplyFailed, "The application executable was not found in its install directory.");
        if (!Directory.Exists(staged.PayloadDirectory))
            throw new AppUpdateException(AppUpdateErrorKind.ApplyFailed, "The staged update payload is missing.");

        var payloadRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staged.PayloadDirectory));
        var operations = new List<AppUpdateApplyOperation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(payloadRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(payloadRoot, file).Replace('\\', '/');
            if (!seen.Add(relative))
                throw new AppUpdateException(AppUpdateErrorKind.ApplyFailed, "The update payload contains duplicate paths.");
            var target = AppUpdateApplyEngine.TargetPath(installRoot, relative);
            if (!target.StartsWith(installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new AppUpdateException(AppUpdateErrorKind.ApplyFailed, "The update payload path escapes the install directory.");
            operations.Add(new AppUpdateApplyOperation(relative, Existed: File.Exists(target)));
        }
        if (operations.Count == 0 || !seen.Contains(AppUpdateArchivePolicy.ExecutableName))
            throw new AppUpdateException(AppUpdateErrorKind.ApplyFailed, "The update payload is incomplete.");
        ProbeWritable(installRoot);

        var nonce = Guid.NewGuid().ToString("N");
        var backupDirectory = Path.Combine(_updatesDirectory, "backup", $"{staged.Release.Version}-{nonce}");
        var helperDirectory = Path.Combine(_updatesDirectory, "helper", nonce);
        var journal = new AppUpdateJournal
        {
            NewVersion = staged.Release.Version.ToString(),
            OldVersion = currentVersion.ToString(),
            InstallDirectory = installRoot,
            StagingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(staged.StagingDirectory)),
            PayloadDirectory = payloadRoot,
            BackupDirectory = backupDirectory,
            HelperDirectory = helperDirectory,
            ReleaseTitle = staged.Release.Title,
            ReleaseTag = staged.Release.Tag,
            ReleaseNotes = staged.Release.ReleaseNotes,
            ReleaseUrl = staged.Release.HtmlUrl.ToString(),
            Operations = operations,
            Phase = AppUpdateApplyPhase.Pending,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
        try
        {
            AppUpdateApplyEngine.ValidateJournal(journal, _updatesDirectory);
            Directory.CreateDirectory(helperDirectory);
            foreach (var fileName in HelperRuntimeFiles)
            {
                var source = Path.Combine(installRoot, fileName);
                if (!File.Exists(source))
                    throw new AppUpdateException(AppUpdateErrorKind.ApplyFailed, $"The update helper cannot be prepared: {fileName} is missing.");
                File.Copy(source, Path.Combine(helperDirectory, fileName), overwrite: true);
            }
            AppUpdateStateStore.WriteJournal(_updatesDirectory, journal);
        }
        catch
        {
            AppUpdateApplyEngine.TryDeleteUnder(helperDirectory, Path.Combine(_updatesDirectory, "helper"));
            AppUpdateApplyEngine.CleanupPendingOnly(_updatesDirectory, journal);
            throw;
        }

        var helperExe = Path.Combine(helperDirectory, "TorrServe.Windows.exe");
        return Task.FromResult(new AppUpdateApplySchedule(
            journal,
            _updatesDirectory,
            AppUpdateStateStore.JournalPath(_updatesDirectory),
            helperExe,
            helperDirectory));
    }

    public bool StartHelper(
        AppUpdateApplySchedule schedule,
        int parentProcessId,
        Func<ProcessStartInfo, bool>? starter = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = schedule.HelperExecutablePath,
            WorkingDirectory = schedule.HelperDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--apply-update");
        startInfo.ArgumentList.Add(schedule.JournalPath);
        startInfo.ArgumentList.Add(parentProcessId.ToString(CultureInfo.InvariantCulture));
        var started = false;
        try
        {
            if (starter is not null)
            {
                started = starter(startInfo);
            }
            else
            {
                var process = Process.Start(startInfo);
                started = process is not null;
            }
        }
        catch (Exception)
        {
            started = false;
        }
        if (!started)
        {
            CancelSchedule(schedule);
            return false;
        }
        return true;
    }

    public static void CancelSchedule(AppUpdateApplySchedule schedule)
    {
        AppUpdateApplyEngine.TryDeleteUnder(schedule.HelperDirectory, Path.Combine(schedule.UpdatesDirectory, "helper"));
        AppUpdateApplyEngine.CleanupUpdateFiles(schedule.UpdatesDirectory, schedule.Journal);
    }

    private static void ProbeWritable(string installRoot)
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
            throw new AppUpdateException(AppUpdateErrorKind.NotWritable, "The installation folder is not writable; the update cannot be installed.", ex);
        }
    }
}
