using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Windows.Services.AppUpdates;
using Xunit;

namespace TorrServe.Tests;

public sealed class AppUpdateApplyEngineTests
{
    private sealed record Fixture(
        TempDirectory Root,
        string InstallDir,
        string UpdatesDir,
        AppUpdateJournal Journal,
        AppUpdateApplySchedule Schedule);

    private static async Task<Fixture> PrepareAsync(TempDirectory dir, string oldVersion = "1.0.0-beta.4", string newVersion = "1.0.0-beta.5")
    {
        var installDir = dir.Combine("install");
        Directory.CreateDirectory(installDir);
        var files = new Dictionary<string, string>
        {
            ["TorrServe.Windows.exe"] = "old-exe",
            ["TorrServe.Windows.dll"] = "old-dll",
            ["TorrServe.Core.dll"] = "old-core",
            ["TorrServe.Windows.runtimeconfig.json"] = "{}",
            ["TorrServe.Windows.deps.json"] = "{}",
            ["Microsoft.WindowsAppRuntime.Bootstrap.Net.dll"] = "bootstrap",
            ["WinRT.Runtime.dll"] = "winrt",
            ["Microsoft.Windows.AppLifecycle.Projection.dll"] = "lifecycle",
            ["user.txt"] = "user-data",
        };
        foreach (var pair in files) File.WriteAllText(Path.Combine(installDir, pair.Key), pair.Value);

        var updatesDir = dir.Combine("updates");
        var stagingDir = Path.Combine(updatesDir, "staging", "stage-one");
        var payloadDir = Path.Combine(stagingDir, "payload");
        Directory.CreateDirectory(payloadDir);
        File.WriteAllText(Path.Combine(payloadDir, "TorrServe.Windows.exe"), "new-exe");
        File.WriteAllText(Path.Combine(payloadDir, "TorrServe.Windows.dll"), "new-dll");
        Directory.CreateDirectory(Path.Combine(payloadDir, "Views"));
        File.WriteAllText(Path.Combine(payloadDir, "Views", "SettingsPage.xbf"), "new-xbf");
        File.WriteAllText(Path.Combine(payloadDir, "new-only.txt"), "new-only");
        File.WriteAllText(Path.Combine(stagingDir, "package.zip"), "zip");

        var version = AppSemanticVersion.Parse(newVersion);
        var release = new AppUpdateRelease(
            Tag: "v" + newVersion,
            Version: version,
            Title: "TorrServe NT " + newVersion,
            ReleaseNotes: "What changed in " + newVersion,
            HtmlUrl: new Uri($"https://github.com/jiamanong/TorrServe-NT/releases/tag/v{newVersion}"),
            IsPrerelease: true,
            PublishedAt: DateTimeOffset.UtcNow,
            ZipAsset: new AppUpdateAsset(AppUpdateArchivePolicy.ZipName(version), new Uri("https://github.com/file.zip"), 10, null),
            ChecksumAsset: new AppUpdateAsset(AppUpdateArchivePolicy.ChecksumName(version), new Uri("https://github.com/file.zip.sha256"), 10, null));
        var staged = new StagedAppUpdate(release, stagingDir, payloadDir, Path.Combine(stagingDir, "package.zip"), DateTimeOffset.UtcNow);
        var installer = new AppUpdateInstaller(updatesDir, _ => null);
        var schedule = await installer.PrepareApplyAsync(staged, AppSemanticVersion.Parse(oldVersion), installDir);
        return new Fixture(dir, installDir, updatesDir, schedule.Journal, schedule);
    }

    private static StagedAppUpdate BuildStagedUpdate(string updatesDir, string stagingName, string newVersion)
    {
        var stagingDir = Path.Combine(updatesDir, "staging", stagingName);
        var payloadDir = Path.Combine(stagingDir, "payload");
        Directory.CreateDirectory(payloadDir);
        File.WriteAllText(Path.Combine(payloadDir, "TorrServe.Windows.exe"), "next-exe");
        var version = AppSemanticVersion.Parse(newVersion);
        var release = new AppUpdateRelease(
            Tag: "v" + newVersion,
            Version: version,
            Title: "TorrServe NT " + newVersion,
            ReleaseNotes: "What changed in " + newVersion,
            HtmlUrl: new Uri($"https://github.com/jiamanong/TorrServe-NT/releases/tag/v{newVersion}"),
            IsPrerelease: true,
            PublishedAt: DateTimeOffset.UtcNow,
            ZipAsset: new AppUpdateAsset(AppUpdateArchivePolicy.ZipName(version), new Uri("https://github.com/file.zip"), 10, null),
            ChecksumAsset: new AppUpdateAsset(AppUpdateArchivePolicy.ChecksumName(version), new Uri("https://github.com/file.zip.sha256"), 10, null));
        return new StagedAppUpdate(release, stagingDir, payloadDir, Path.Combine(stagingDir, "package.zip"), DateTimeOffset.UtcNow);
    }

    private static void WriteBackups(Fixture f)
    {
        Directory.CreateDirectory(f.Journal.BackupDirectory);
        foreach (var operation in f.Journal.Operations.Where(op => op.Existed))
        {
            var source = AppUpdateApplyEngine.TargetPath(f.InstallDir, operation.RelativePath);
            var backup = AppUpdateApplyEngine.BackupPath(f.Journal.BackupDirectory, operation.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Copy(source, backup, overwrite: true);
        }
    }

    private static string ExpectedLockName(string updatesDirectory)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesDirectory)).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "Local\\TorrServeNT.AppUpdate." + Convert.ToHexString(hash.AsSpan(0, 16));
    }

    private sealed class HeldApplyLock : IDisposable
    {
        private readonly Mutex _mutex;
        private readonly ManualResetEventSlim _acquired = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private readonly Thread _thread;
        private Exception? _error;

        public HeldApplyLock(string updatesDirectory)
        {
            _mutex = new Mutex(false, ExpectedLockName(updatesDirectory));
            _thread = new Thread(() =>
            {
                try
                {
                    try { _mutex.WaitOne(); }
                    catch (AbandonedMutexException) { }
                    _acquired.Set();
                    _release.Wait();
                    _mutex.ReleaseMutex();
                }
                catch (Exception ex)
                {
                    _error = ex;
                }
            }) { IsBackground = true };
            _thread.Start();
            if (!_acquired.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Could not acquire the update apply lock for the test.");
        }

        public void Dispose()
        {
            _release.Set();
            _thread.Join(TimeSpan.FromSeconds(5));
            _mutex.Dispose();
            _acquired.Dispose();
            _release.Dispose();
            if (_error is not null) throw new InvalidOperationException("Lock thread failed.", _error);
        }
    }

    private static string Read(Fixture f, string relative) => File.ReadAllText(Path.Combine(f.InstallDir, relative));

    [Fact]
    public async Task PrepareApply_PreflightsBuildsJournalAndCopiesOnlyHelperRuntime()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);

        Assert.Equal(AppUpdateApplyPhase.Pending, f.Journal.Phase);
        Assert.Equal("1.0.0-beta.4", f.Journal.OldVersion);
        Assert.Equal("1.0.0-beta.5", f.Journal.NewVersion);
        Assert.DoesNotContain(f.Journal.Operations, op => op.RelativePath == "user.txt");
        Assert.Contains(f.Journal.Operations, op => op.RelativePath == "TorrServe.Windows.exe" && op.Existed);
        Assert.Contains(f.Journal.Operations, op => op.RelativePath == "new-only.txt" && !op.Existed);
        Assert.True(File.Exists(f.Schedule.HelperExecutablePath));
        Assert.Equal(8, Directory.GetFiles(f.Schedule.HelperDirectory).Length);
        Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        // Preparation must not modify the installation.
        Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.False(File.Exists(Path.Combine(f.InstallDir, "new-only.txt")));
    }

    [Fact]
    public async Task PrepareApply_ScoopManagedInstall_IsRefusedBeforeAnyCopy()
    {
        using var dir = new TempDirectory();
        var scoopInstall = dir.Combine("scoop", "apps", "torrserve-nt", "current");
        var updatesDir = dir.Combine("updates");
        var stagingDir = Path.Combine(updatesDir, "staging", "stage");
        Directory.CreateDirectory(stagingDir);
        var version = AppSemanticVersion.Parse("1.0.0-beta.5");
        var release = new AppUpdateRelease("v1.0.0-beta.5", version, "t", "n", new Uri("https://github.com/release"),
            true, DateTimeOffset.UtcNow,
            new AppUpdateAsset(AppUpdateArchivePolicy.ZipName(version), new Uri("https://github.com/f.zip"), 1, null),
            new AppUpdateAsset(AppUpdateArchivePolicy.ChecksumName(version), new Uri("https://github.com/f.zip.sha256"), 1, null));
        var staged = new StagedAppUpdate(release, stagingDir, Path.Combine(stagingDir, "payload"), Path.Combine(stagingDir, "package.zip"), DateTimeOffset.UtcNow);
        var installer = new AppUpdateInstaller(updatesDir, _ => null);

        var ex = await Assert.ThrowsAsync<AppUpdateException>(() =>
            installer.PrepareApplyAsync(staged, AppSemanticVersion.Parse("1.0.0-beta.4"), scoopInstall));

        Assert.Equal(AppUpdateErrorKind.ScoopManaged, ex.Kind);
        Assert.False(Directory.Exists(scoopInstall));
    }

    [Fact]
    public async Task Apply_Success_ReplacesFilesKeepsUserDataAndWritesWhatsNew()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        var outsideSentinel = dir.Combine("userdata", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(outsideSentinel)!);
        File.WriteAllText(outsideSentinel, "precious-settings");

        AppUpdateApplyEngine.Apply(f.Journal, f.UpdatesDir, validateInstalledExecutable: (_, _) => { });

        Assert.Equal("new-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Equal("new-dll", Read(f, "TorrServe.Windows.dll"));
        Assert.Equal("new-only", Read(f, "new-only.txt"));
        Assert.Equal("new-xbf", Read(f, "Views/SettingsPage.xbf"));
        Assert.Equal("user-data", Read(f, "user.txt"));
        Assert.Equal("precious-settings", File.ReadAllText(outsideSentinel));
        Assert.Equal("old-exe", File.ReadAllText(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));
        Assert.Equal(AppUpdateApplyPhase.Verifying, f.Journal.Phase);

        AppUpdateApplyEngine.MarkAwaitingLaunch(f.Journal, f.UpdatesDir);
        Assert.Equal(AppUpdateApplyPhase.AwaitingLaunch, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
        Assert.Null(AppUpdateStateStore.ReadConfirmation(f.UpdatesDir));

        AppUpdateApplyEngine.ConfirmAppliedLaunch(f.UpdatesDir, f.Journal, "1.0.0-beta.5");

        var confirmation = AppUpdateStateStore.ReadConfirmation(f.UpdatesDir);
        var whatsNew = AppUpdateStateStore.ReadWhatsNew(f.UpdatesDir);
        var last = AppUpdateStateStore.ReadLastResult(f.UpdatesDir);
        Assert.Equal("1.0.0-beta.5", confirmation?.Version);
        Assert.Equal("1.0.0-beta.5", whatsNew?.Version);
        Assert.Equal("What changed in 1.0.0-beta.5", whatsNew?.ReleaseNotes);
        Assert.Equal("Success", last?.Status);

        AppUpdateApplyEngine.CleanupUpdateFiles(f.UpdatesDir, f.Journal);
        Assert.False(Directory.Exists(Path.Combine(f.UpdatesDir, "pending")));
        Assert.False(Directory.Exists(f.Journal.BackupDirectory));
        Assert.False(Directory.Exists(f.Journal.StagingDirectory));
        Assert.Equal("user-data", Read(f, "user.txt"));
    }

    [Fact]
    public async Task Apply_CopyFailure_RollsBackCompletedFilesAndRemovesNewOnes()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        var calls = 0;

        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => Task.Run(() =>
            AppUpdateApplyEngine.Apply(f.Journal, f.UpdatesDir, copyFile: (source, target) =>
            {
                if (++calls == 2) throw new IOException("simulated disk full");
                File.Copy(source, target, overwrite: true);
            }, validateInstalledExecutable: (_, _) => { })));

        Assert.Equal(AppUpdateErrorKind.ApplyFailed, ex.Kind);
        Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Equal("old-dll", Read(f, "TorrServe.Windows.dll"));
        Assert.Equal("user-data", Read(f, "user.txt"));
        Assert.False(File.Exists(Path.Combine(f.InstallDir, "new-only.txt")));
        Assert.Equal(AppUpdateApplyPhase.RolledBack, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
        Assert.Contains("File replacement failed", AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.FailureReason);
    }

    [Fact]
    public async Task Apply_VerificationFailure_RollsBackToPreviousVersion()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);

        var ex = Assert.Throws<AppUpdateException>(() =>
            AppUpdateApplyEngine.Apply(f.Journal, f.UpdatesDir, validateInstalledExecutable: (_, _) =>
                throw new InvalidDataException("ProductVersion mismatch")));

        Assert.Equal(AppUpdateErrorKind.ApplyFailed, ex.Kind);
        Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Equal("old-dll", Read(f, "TorrServe.Windows.dll"));
        Assert.False(File.Exists(Path.Combine(f.InstallDir, "new-only.txt")));
        Assert.Equal(AppUpdateApplyPhase.RolledBack, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
    }

    [Fact]
    public async Task ValidateJournal_RejectsTraversalMissingExecutableAndExternalStaging()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);

        var traversal = Clone(f.Journal);
        traversal.Operations.Add(new AppUpdateApplyOperation("../escape.txt", false));
        Assert.Equal(AppUpdateErrorKind.ApplyFailed,
            Assert.Throws<AppUpdateException>(() => AppUpdateApplyEngine.Apply(traversal, f.UpdatesDir, validateInstalledExecutable: (_, _) => { })).Kind);

        var external = Clone(f.Journal);
        external.StagingDirectory = dir.Combine("outside");
        external.PayloadDirectory = Path.Combine(external.StagingDirectory, "payload");
        Assert.Equal(AppUpdateErrorKind.ApplyFailed,
            Assert.Throws<AppUpdateException>(() => AppUpdateApplyEngine.Apply(external, f.UpdatesDir, validateInstalledExecutable: (_, _) => { })).Kind);

        var missingExe = Clone(f.Journal);
        missingExe.InstallDirectory = dir.Combine("empty-install");
        Directory.CreateDirectory(missingExe.InstallDirectory);
        Assert.Equal(AppUpdateErrorKind.ApplyFailed,
            Assert.Throws<AppUpdateException>(() => AppUpdateApplyEngine.Apply(missingExe, f.UpdatesDir, validateInstalledExecutable: (_, _) => { })).Kind);

        var noExeOperation = Clone(f.Journal);
        noExeOperation.Operations.RemoveAll(op => op.RelativePath == "TorrServe.Windows.exe");
        Assert.Equal(AppUpdateErrorKind.ApplyFailed,
            Assert.Throws<AppUpdateException>(() => AppUpdateApplyEngine.Apply(noExeOperation, f.UpdatesDir, validateInstalledExecutable: (_, _) => { })).Kind);
    }

    [Fact]
    public async Task RecoverInterruptedUpdate_InterruptedApply_RollsBackAndReportsFailure()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        // Simulate a crash after some files were replaced.
        File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        // Backups exist from the BackingUp phase in a real crash; recreate one.
        Directory.CreateDirectory(f.Journal.BackupDirectory);
        File.WriteAllText(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe"), "old-exe");

        var result = AppUpdateApplyEngine.RecoverInterruptedUpdate(f.UpdatesDir, "1.0.0-beta.4");

        Assert.NotNull(result);
        Assert.Equal("Failed", result!.Status);
        Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Null(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
    }

    [Fact]
    public async Task Startup_AwaitingLaunchWrongVersion_StartsRollbackHelperAndExits()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        AppUpdateApplyEngine.Apply(f.Journal, f.UpdatesDir, validateInstalledExecutable: (_, _) => { });
        AppUpdateApplyEngine.MarkAwaitingLaunch(f.Journal, f.UpdatesDir);
        ProcessStartInfo? captured = null;

        var action = AppUpdateStartup.RecoverIfNeeded(
            f.UpdatesDir,
            AppSemanticVersion.Parse("1.0.0-beta.4"),
            info => { captured = info; return true; });

        Assert.Equal(AppUpdateStartupAction.Exit, action);
        Assert.NotNull(captured);
        Assert.Equal(f.Schedule.HelperExecutablePath, captured!.FileName);
        Assert.Equal(new[] { "--rollback-update", AppUpdateStateStore.JournalPath(f.UpdatesDir), Environment.ProcessId.ToString() }, captured.ArgumentList.ToArray());
        Assert.Equal("new-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Equal(AppUpdateApplyPhase.AwaitingLaunch, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
        Assert.True(Directory.Exists(f.Journal.BackupDirectory));
    }

    [Fact]
    public async Task Startup_MatchingVersion_DefersConfirmationUntilOnLaunched()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        AppUpdateApplyEngine.Apply(f.Journal, f.UpdatesDir, validateInstalledExecutable: (_, _) => { });
        AppUpdateApplyEngine.MarkAwaitingLaunch(f.Journal, f.UpdatesDir);
        var newVersion = AppSemanticVersion.Parse("1.0.0-beta.5");

        var recover = AppUpdateStartup.RecoverIfNeeded(f.UpdatesDir, newVersion);
        Assert.Equal(AppUpdateStartupAction.Continue, recover);
        Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        Assert.Null(AppUpdateStateStore.ReadConfirmation(f.UpdatesDir));

        var confirmed = AppUpdateStartup.ConfirmLaunchIfPending(f.UpdatesDir, newVersion);

        Assert.NotNull(confirmed);
        Assert.Equal("Success", confirmed!.Status);
        Assert.Equal("1.0.0-beta.5", AppUpdateStateStore.ReadConfirmation(f.UpdatesDir)?.Version);
        Assert.Equal("1.0.0-beta.5", AppUpdateStateStore.ReadWhatsNew(f.UpdatesDir)?.Version);
        Assert.Null(AppUpdateStartup.ConfirmLaunchIfPending(f.UpdatesDir, AppSemanticVersion.Parse("1.0.0-beta.4")));
    }

    [Fact]
    public async Task Installer_StartHelperFailure_CancelsAndCleansSchedule()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);

        var started = new AppUpdateInstaller(f.UpdatesDir, _ => null)
            .StartHelper(f.Schedule, 4242, _ => false);

        Assert.False(started);
        Assert.Null(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        Assert.False(Directory.Exists(f.Schedule.HelperDirectory));
        Assert.False(Directory.Exists(f.Journal.StagingDirectory));
    }

    [Fact]
    public async Task Installer_StartHelper_LaunchesCopiedRuntimeWithJournalAndParentPid()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        ProcessStartInfo? captured = null;

        var started = new AppUpdateInstaller(f.UpdatesDir, _ => null)
            .StartHelper(f.Schedule, 4242, info => { captured = info; return true; });

        Assert.True(started);
        Assert.NotNull(captured);
        Assert.Equal(f.Schedule.HelperExecutablePath, captured!.FileName);
        Assert.Equal(f.Schedule.HelperDirectory, captured.WorkingDirectory);
        Assert.False(captured.UseShellExecute);
        Assert.True(captured.CreateNoWindow);
        Assert.Equal(new[] { "--apply-update", f.Schedule.JournalPath, "4242" }, captured.ArgumentList.ToArray());
    }

    [Fact]
    public void ValidateInstalledExecutableVersion_RejectsNonVersionedFile()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("TorrServe.Windows.exe");
        File.WriteAllText(path, "not a PE image");
        Assert.Throws<InvalidDataException>(() =>
            AppUpdateApplyEngine.ValidateInstalledExecutableVersion(path, "1.0.0-beta.5"));
    }

    [Fact]
    public void StateStore_CorruptOrMissingFiles_ReturnNullWithoutThrowing()
    {
        using var dir = new TempDirectory();
        var updates = dir.Combine("updates");
        Directory.CreateDirectory(AppUpdateStateStore.StateDirectory(updates));
        Directory.CreateDirectory(AppUpdateStateStore.PendingDirectory(updates));
        File.WriteAllText(AppUpdateStateStore.JournalPath(updates), "{ broken");
        File.WriteAllText(AppUpdateStateStore.LastResultPath(updates), "not json");
        File.WriteAllText(AppUpdateStateStore.WhatsNewPath(updates), "[1,2,3]");
        File.WriteAllText(AppUpdateStateStore.ConfirmationPath(updates), "\0\0");

        Assert.Null(AppUpdateStateStore.ReadJournal(updates));
        Assert.Null(AppUpdateStateStore.ReadLastResult(updates));
        Assert.Null(AppUpdateStateStore.ReadWhatsNew(updates));
        Assert.Null(AppUpdateStateStore.ReadConfirmation(updates));
    }

    [Fact]
    public void ApplyHelper_NonHelperArguments_ReturnFalse()
    {
        Assert.False(AppUpdateApplyHelper.TryRun(Array.Empty<string>(), out var exitCode));
        Assert.Equal(0, exitCode);
        Assert.False(AppUpdateApplyHelper.TryRun(new[] { "--solid-background" }, out _));
    }

    [Fact]
    public async Task Apply_CopyFailure_WithLockedTarget_ReportsIncompleteRollbackAndKeepsBackup()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        var exePath = Path.Combine(f.InstallDir, "TorrServe.Windows.exe");
        FileStream? locked = null;
        try
        {
            var ex = Assert.Throws<AppUpdateException>(() => AppUpdateApplyEngine.Apply(
                f.Journal,
                f.UpdatesDir,
                copyFile: (source, target) =>
                {
                    File.Copy(source, target, overwrite: true);
                    if (string.Equals(Path.GetFileName(target), "TorrServe.Windows.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        locked = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                        return;
                    }
                    if (locked is not null) throw new IOException("simulated copy failure");
                },
                validateInstalledExecutable: (_, _) => { }));

            Assert.Equal(AppUpdateErrorKind.ApplyFailed, ex.Kind);
            Assert.Contains(f.Journal.BackupDirectory, ex.Message);
            Assert.Equal("new-exe", Read(f, "TorrServe.Windows.exe"));

            var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
            Assert.NotNull(persisted);
            Assert.NotEqual(AppUpdateApplyPhase.RolledBack, persisted!.Phase);
            Assert.Contains("Rollback incomplete", persisted.FailureReason);
            Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));

            AppUpdateApplyEngine.CleanupUpdateFiles(f.UpdatesDir, persisted);
            Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));
            Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        }
        finally
        {
            locked?.Dispose();
        }
    }

    [Fact]
    public async Task RecoverInterruptedUpdate_LockedFile_PreservesBackupAndJournalAcrossRestart()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        var backupFile = Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe");

        using (var locked = new FileStream(
            Path.Combine(f.InstallDir, "TorrServe.Windows.exe"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read))
        {
            var first = AppUpdateApplyEngine.RecoverInterruptedUpdate(f.UpdatesDir, "1.0.0-beta.4");
            Assert.NotNull(first);
            Assert.Equal("Failed", first!.Status);
            Assert.Contains(f.Journal.BackupDirectory, first.Message);

            var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
            Assert.NotNull(persisted);
            Assert.NotEqual(AppUpdateApplyPhase.RolledBack, persisted!.Phase);
            Assert.Contains("Rollback incomplete", persisted.FailureReason);
            Assert.True(File.Exists(backupFile));
            Assert.True(Directory.Exists(f.Journal.StagingDirectory));
            Assert.Equal("partial-new-exe", Read(f, "TorrServe.Windows.exe"));

            var second = AppUpdateApplyEngine.RecoverInterruptedUpdate(f.UpdatesDir, "1.0.0-beta.4");
            Assert.NotNull(second);
            Assert.Contains(f.Journal.BackupDirectory, second!.Message);
            Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
            Assert.True(File.Exists(backupFile));
        }
    }

    [Fact]
    public async Task Rollback_InvalidJournal_PreservesBackupAndJournal()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        var backupFile = Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe");
        Directory.CreateDirectory(f.Journal.BackupDirectory);
        File.WriteAllText(backupFile, "old-exe");
        var invalid = Clone(f.Journal);
        invalid.Phase = AppUpdateApplyPhase.Applying;
        invalid.StagingDirectory = dir.Combine("outside");
        invalid.PayloadDirectory = Path.Combine(invalid.StagingDirectory, "payload");
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, invalid);

        AppUpdateApplyEngine.Rollback(invalid, f.UpdatesDir);

        var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
        Assert.NotNull(persisted);
        Assert.NotEqual(AppUpdateApplyPhase.RolledBack, persisted!.Phase);
        Assert.Contains("Rollback incomplete", persisted.FailureReason);
        Assert.True(File.Exists(backupFile));
        AppUpdateApplyEngine.CleanupUpdateFiles(f.UpdatesDir, persisted);
        Assert.True(File.Exists(backupFile));
        Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
    }

    [Fact]
    public async Task PrepareApply_AfterIncompleteRollback_IsRefusedAndKeepsBackup()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        var oldVersion = AppSemanticVersion.Parse("1.0.0-beta.4");
        using (var locked = new FileStream(
            Path.Combine(f.InstallDir, "TorrServe.Windows.exe"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read))
        {
            var recovered = AppUpdateApplyEngine.RecoverInterruptedUpdate(f.UpdatesDir, "1.0.0-beta.4");
            Assert.NotNull(recovered);
            Assert.Contains(f.Journal.BackupDirectory, recovered!.Message);
        }

        var next = BuildStagedUpdate(f.UpdatesDir, "stage-two", "1.0.0-beta.6");
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() =>
            new AppUpdateInstaller(f.UpdatesDir, _ => null).PrepareApplyAsync(next, oldVersion, f.InstallDir));

        Assert.Equal(AppUpdateErrorKind.RollbackIncomplete, ex.Kind);
        Assert.Contains(f.Journal.BackupDirectory, ex.Message);
        Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));
        var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
        Assert.NotNull(persisted);
        Assert.Equal("1.0.0-beta.5", persisted!.NewVersion);
        Assert.True(Directory.Exists(f.Journal.StagingDirectory));
    }

    [Theory]
    [InlineData(AppUpdateApplyPhase.Pending)]
    [InlineData(AppUpdateApplyPhase.BackingUp)]
    [InlineData(AppUpdateApplyPhase.Applying)]
    [InlineData(AppUpdateApplyPhase.Verifying)]
    [InlineData(AppUpdateApplyPhase.RollbackIncomplete)]
    public async Task Startup_WhileHelperHoldsLock_ExitsAndDoesNotRecoverOrCleanup(AppUpdateApplyPhase phase)
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        if (phase is AppUpdateApplyPhase.Applying or AppUpdateApplyPhase.Verifying)
            File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = phase;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        var expectedExe = phase is AppUpdateApplyPhase.Applying or AppUpdateApplyPhase.Verifying ? "partial-new-exe" : "old-exe";

        using (new HeldApplyLock(f.UpdatesDir))
        {
            var result = AppUpdateStartup.RecoverIfNeeded(f.UpdatesDir, AppSemanticVersion.Parse("1.0.0-beta.4"));

            Assert.Equal(AppUpdateStartupAction.Exit, result);
            var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
            Assert.NotNull(persisted);
            Assert.Equal(phase, persisted!.Phase);
            Assert.True(Directory.Exists(f.Journal.BackupDirectory));
            Assert.True(Directory.Exists(f.Journal.StagingDirectory));
            Assert.True(Directory.Exists(AppUpdateStateStore.PendingDirectory(f.UpdatesDir)));
            Assert.Equal(expectedExe, Read(f, "TorrServe.Windows.exe"));
        }
    }

    [Fact]
    public async Task Startup_WhileJournalPendingBeforeHelperLock_ExitsWithoutCleanup()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);

        var result = AppUpdateStartup.RecoverIfNeeded(f.UpdatesDir, AppSemanticVersion.Parse("1.0.0-beta.4"));

        Assert.Equal(AppUpdateStartupAction.Exit, result);
        var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
        Assert.NotNull(persisted);
        Assert.Equal(AppUpdateApplyPhase.Pending, persisted!.Phase);
        Assert.True(Directory.Exists(f.Journal.StagingDirectory));
        Assert.True(Directory.Exists(AppUpdateStateStore.PendingDirectory(f.UpdatesDir)));
    }

    [Fact]
    public async Task Startup_StalePendingJournal_CleansUpAndContinues()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        f.Journal.CreatedAtUtc = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);

        var result = AppUpdateStartup.RecoverIfNeeded(f.UpdatesDir, AppSemanticVersion.Parse("1.0.0-beta.4"));

        Assert.Equal(AppUpdateStartupAction.Continue, result);
        Assert.Null(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        Assert.False(Directory.Exists(f.Journal.StagingDirectory));
        Assert.False(Directory.Exists(AppUpdateStateStore.PendingDirectory(f.UpdatesDir)));
    }

    [Fact]
    public async Task Startup_ConfirmLaunchWhileHelperHoldsLock_WritesConfirmationWithoutBlocking()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        AppUpdateApplyEngine.Apply(f.Journal, f.UpdatesDir, validateInstalledExecutable: (_, _) => { });
        AppUpdateApplyEngine.MarkAwaitingLaunch(f.Journal, f.UpdatesDir);
        var newVersion = AppSemanticVersion.Parse("1.0.0-beta.5");

        using (new HeldApplyLock(f.UpdatesDir))
        {
            var recover = AppUpdateStartup.RecoverIfNeeded(f.UpdatesDir, newVersion);
            var confirmed = AppUpdateStartup.ConfirmLaunchIfPending(f.UpdatesDir, newVersion);

            Assert.Equal(AppUpdateStartupAction.Continue, recover);
            Assert.NotNull(confirmed);
            Assert.Equal("Success", confirmed!.Status);
            Assert.Equal("1.0.0-beta.5", AppUpdateStateStore.ReadConfirmation(f.UpdatesDir)?.Version);
            Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        }
    }

    [Fact]
    public async Task Startup_WhileHelperHoldsLock_AwaitingLaunchWrongVersion_DoesNotRollback()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        AppUpdateApplyEngine.Apply(f.Journal, f.UpdatesDir, validateInstalledExecutable: (_, _) => { });
        AppUpdateApplyEngine.MarkAwaitingLaunch(f.Journal, f.UpdatesDir);

        using (new HeldApplyLock(f.UpdatesDir))
        {
            var result = AppUpdateStartup.RecoverIfNeeded(f.UpdatesDir, AppSemanticVersion.Parse("1.0.0-beta.4"));

            Assert.Equal(AppUpdateStartupAction.Exit, result);
            var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
            Assert.NotNull(persisted);
            Assert.Equal(AppUpdateApplyPhase.AwaitingLaunch, persisted!.Phase);
            Assert.Equal("new-exe", Read(f, "TorrServe.Windows.exe"));
            Assert.True(Directory.Exists(f.Journal.BackupDirectory));
        }
    }

    [Fact]
    public async Task RecoverInterruptedUpdate_AfterAbandonedHelperLock_RollsBack()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);

        using var mutex = new Mutex(false, ExpectedLockName(f.UpdatesDir));
        Exception? ownerError = null;
        var owner = new Thread(() =>
        {
            try { mutex.WaitOne(); }
            catch (Exception ex) { ownerError = ex; }
        });
        owner.Start();
        Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(ownerError);

        var result = AppUpdateApplyEngine.RecoverInterruptedUpdate(f.UpdatesDir, "1.0.0-beta.4");

        Assert.NotNull(result);
        Assert.Equal("Failed", result!.Status);
        Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Null(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
    }

    [Fact]
    public async Task RecoverInterruptedUpdate_UnknownPhase_PreservesBackupAndJournal()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        f.Journal.Phase = (AppUpdateApplyPhase)999;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);

        var result = AppUpdateApplyEngine.RecoverInterruptedUpdate(f.UpdatesDir, "1.0.0-beta.4");

        Assert.NotNull(result);
        Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        Assert.True(Directory.Exists(f.Journal.BackupDirectory));
        Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));
        Assert.True(Directory.Exists(f.Journal.StagingDirectory));
    }

    [Theory]
    [InlineData(AppUpdateApplyPhase.Applying)]
    [InlineData(AppUpdateApplyPhase.Verifying)]
    public async Task Startup_InterruptedApply_StartsRollbackHelperAndExits(AppUpdateApplyPhase phase)
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = phase;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        ProcessStartInfo? captured = null;

        var action = AppUpdateStartup.RecoverIfNeeded(
            f.UpdatesDir,
            AppSemanticVersion.Parse("1.0.0-beta.4"),
            info => { captured = info; return true; });

        Assert.Equal(AppUpdateStartupAction.Exit, action);
        Assert.NotNull(captured);
        Assert.Equal(f.Schedule.HelperExecutablePath, captured!.FileName);
        Assert.Equal(new[] { "--rollback-update", AppUpdateStateStore.JournalPath(f.UpdatesDir), Environment.ProcessId.ToString() }, captured.ArgumentList.ToArray());
        Assert.Equal("partial-new-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Equal(phase, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
        Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));
    }

    [Fact]
    public async Task Startup_HelperStartFailure_MarksIncompleteAndContinues()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);

        var action = AppUpdateStartup.RecoverIfNeeded(
            f.UpdatesDir,
            AppSemanticVersion.Parse("1.0.0-beta.4"),
            _ => false);

        Assert.Equal(AppUpdateStartupAction.Continue, action);
        var persisted = AppUpdateStateStore.ReadJournal(f.UpdatesDir);
        Assert.NotNull(persisted);
        Assert.Equal(AppUpdateApplyPhase.RollbackIncomplete, persisted!.Phase);
        Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));
        Assert.Contains(f.Journal.BackupDirectory, AppUpdateStateStore.ReadLastResult(f.UpdatesDir)!.Message);
    }

    [Fact]
    public async Task Startup_RollbackIncomplete_AllowsUiWithoutRetryingOrCleaning()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        f.Journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
        f.Journal.FailureReason = "Rollback incomplete: simulated lock";
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);

        var action = AppUpdateStartup.RecoverIfNeeded(
            f.UpdatesDir,
            AppSemanticVersion.Parse("1.0.0-beta.4"),
            _ => throw new InvalidOperationException("RollbackIncomplete must not auto-retry."));

        Assert.Equal(AppUpdateStartupAction.Continue, action);
        Assert.Equal(AppUpdateApplyPhase.RollbackIncomplete, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
        Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));
        Assert.Contains(f.Journal.BackupDirectory, AppUpdateStateStore.ReadLastResult(f.UpdatesDir)!.Message);
    }

    [Fact]
    public async Task Rollback_MissingExecutable_RestoresFromBackup()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        File.Delete(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"));

        var restored = AppUpdateApplyEngine.Rollback(f.Journal, f.UpdatesDir);

        Assert.True(restored);
        Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Equal(AppUpdateApplyPhase.RolledBack, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
    }

    [Fact]
    public async Task Rollback_IdenticalFileLockedForWriting_IsSkipped()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);

        using (var locked = new FileStream(
            Path.Combine(f.InstallDir, "TorrServe.Windows.exe"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read))
        {
            var restored = AppUpdateApplyEngine.Rollback(f.Journal, f.UpdatesDir);

            Assert.True(restored);
            Assert.Equal(AppUpdateApplyPhase.RolledBack, AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.Phase);
            Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyHelper_RollbackMode_RestoresAndCleans(bool removeExecutable)
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        File.WriteAllText(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"), "partial-new-exe");
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        if (removeExecutable) File.Delete(Path.Combine(f.InstallDir, "TorrServe.Windows.exe"));

        var handled = AppUpdateApplyHelper.TryRun(
            new[] { AppUpdateApplyHelper.RollbackArgument, AppUpdateStateStore.JournalPath(f.UpdatesDir), int.MaxValue.ToString() },
            out var exitCode);

        Assert.True(handled);
        Assert.Equal(0, exitCode);
        Assert.Equal("old-exe", Read(f, "TorrServe.Windows.exe"));
        Assert.Null(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        Assert.Equal("The update was interrupted and the previous version was restored.", AppUpdateStateStore.ReadLastResult(f.UpdatesDir)!.Message);
    }

    [Fact]
    public async Task ConfirmManualRollbackRecovery_RemovesJournalKeepsBackupAndUnblocksPrepare()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        f.Journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
        f.Journal.FailureReason = "Rollback incomplete: simulated lock";
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);

        var result = AppUpdateApplyEngine.ConfirmManualRollbackRecovery(f.UpdatesDir);

        Assert.NotNull(result);
        Assert.Contains(f.Journal.BackupDirectory, result!.Message);
        Assert.Null(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
        Assert.False(Directory.Exists(AppUpdateStateStore.PendingDirectory(f.UpdatesDir)));
        Assert.True(File.Exists(Path.Combine(f.Journal.BackupDirectory, "TorrServe.Windows.exe")));

        var next = BuildStagedUpdate(f.UpdatesDir, "stage-two", "1.0.0-beta.6");
        var schedule = await new AppUpdateInstaller(f.UpdatesDir, _ => null)
            .PrepareApplyAsync(next, AppSemanticVersion.Parse("1.0.0-beta.4"), f.InstallDir);

        Assert.Equal("1.0.0-beta.6", AppUpdateStateStore.ReadJournal(f.UpdatesDir)!.NewVersion);
        Assert.True(Directory.Exists(schedule.HelperDirectory));
    }

    [Fact]
    public async Task TryRetryRollback_LaunchesRollbackHelperForIncompleteState()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        f.Journal.Phase = AppUpdateApplyPhase.RollbackIncomplete;
        f.Journal.FailureReason = "Rollback incomplete: simulated lock";
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        ProcessStartInfo? captured = null;

        var started = AppUpdateStartup.TryRetryRollback(
            4242,
            f.UpdatesDir,
            info => { captured = info; return true; });

        Assert.True(started);
        Assert.NotNull(captured);
        Assert.Equal(f.Schedule.HelperExecutablePath, captured!.FileName);
        Assert.Equal(new[] { "--rollback-update", AppUpdateStateStore.JournalPath(f.UpdatesDir), "4242" }, captured.ArgumentList.ToArray());
        Assert.NotNull(AppUpdateStateStore.ReadJournal(f.UpdatesDir));
    }

    [Fact]
    public async Task Startup_LegacyJournalWithoutHelperDirectory_CreatesRollbackHelperAndExits()
    {
        using var dir = new TempDirectory();
        var f = await PrepareAsync(dir);
        WriteBackups(f);
        f.Journal.HelperDirectory = string.Empty;
        f.Journal.Phase = AppUpdateApplyPhase.Applying;
        AppUpdateStateStore.WriteJournal(f.UpdatesDir, f.Journal);
        ProcessStartInfo? captured = null;

        var action = AppUpdateStartup.RecoverIfNeeded(
            f.UpdatesDir,
            AppSemanticVersion.Parse("1.0.0-beta.4"),
            info => { captured = info; return true; });

        Assert.Equal(AppUpdateStartupAction.Exit, action);
        Assert.NotNull(captured);
        Assert.True(File.Exists(captured!.FileName));
        Assert.StartsWith(Path.Combine(f.UpdatesDir, "helper") + Path.DirectorySeparatorChar, captured.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(f.Schedule.HelperExecutablePath, captured.FileName);
        Assert.Equal(new[] { "--rollback-update", AppUpdateStateStore.JournalPath(f.UpdatesDir), Environment.ProcessId.ToString() }, captured.ArgumentList.ToArray());
    }

    private static AppUpdateJournal Clone(AppUpdateJournal source) => new()
    {
        NewVersion = source.NewVersion,
        OldVersion = source.OldVersion,
        InstallDirectory = source.InstallDirectory,
        StagingDirectory = source.StagingDirectory,
        PayloadDirectory = source.PayloadDirectory,
        BackupDirectory = source.BackupDirectory,
        HelperDirectory = source.HelperDirectory,
        ReleaseTitle = source.ReleaseTitle,
        ReleaseTag = source.ReleaseTag,
        ReleaseNotes = source.ReleaseNotes,
        ReleaseUrl = source.ReleaseUrl,
        Operations = source.Operations.ToList(),
        Phase = source.Phase,
        CreatedAtUtc = source.CreatedAtUtc,
        UpdatedAtUtc = source.UpdatedAtUtc,
        FailureReason = source.FailureReason,
    };
}
