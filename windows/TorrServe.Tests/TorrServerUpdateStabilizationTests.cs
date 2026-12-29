using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using TorrServe.Windows.ViewModels;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// Stabilization 1 regression tests for RR-005..RR-008:
/// startup auto-update persistence, downgrade test-mode policy, shutdown /
/// update concurrency and stale executable path propagation.
/// </summary>
public sealed class TorrServerUpdateStabilizationTests
{
    private static readonly Uri Endpoint = new("http://localhost:8090");

    [Fact]
    public async Task Rr005_ColdStart_LoadsPersistedAutoUpdatePreference()
    {
        using var dir = new TempDirectory();
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);

        var vm = new SettingsViewModel(store, Endpoint);
        Assert.False(vm.AutoUpdateTorrServer);

        await vm.LoadAutoUpdatePreferenceAsync();

        Assert.True(vm.AutoUpdateTorrServer);
    }

    [Fact]
    public async Task Rr005_MissingOrInvalidPreference_DefaultsToFalse()
    {
        using var dir = new TempDirectory();
        var missingPath = dir.Combine("missing", "settings.json");
        var missingVm = new SettingsViewModel(new JsonAppSettingsStore(missingPath), Endpoint);
        await missingVm.LoadAutoUpdatePreferenceAsync();
        Assert.False(missingVm.AutoUpdateTorrServer);

        var invalidPath = dir.Combine("invalid", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(invalidPath)!);
        File.WriteAllText(invalidPath, "{\"AutoUpdateTorrServer\":\"yes\"}");
        var invalidVm = new SettingsViewModel(new JsonAppSettingsStore(invalidPath), Endpoint);
        await invalidVm.LoadAutoUpdatePreferenceAsync();
        Assert.False(invalidVm.AutoUpdateTorrServer);

        var corruptPath = dir.Combine("corrupt", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        File.WriteAllText(corruptPath, "{not json");
        var corruptVm = new SettingsViewModel(new JsonAppSettingsStore(corruptPath), Endpoint);
        await corruptVm.LoadAutoUpdatePreferenceAsync();
        Assert.False(corruptVm.AutoUpdateTorrServer);
    }

    [Fact]
    public async Task Rr005_RepeatedPreferenceLoad_ReflectsPersistedChanges()
    {
        using var dir = new TempDirectory();
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);
        var vm = new SettingsViewModel(store, Endpoint);

        await vm.LoadAutoUpdatePreferenceAsync();
        Assert.True(vm.AutoUpdateTorrServer);

        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, false);
        await vm.LoadAutoUpdatePreferenceAsync();
        Assert.False(vm.AutoUpdateTorrServer);

        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);
        await vm.LoadUpdatePreferencesAsync();
        Assert.True(vm.AutoUpdateTorrServer);
    }

    [Fact]
    public async Task Rr005_SchedulerCheck_UsesPersistedAutoUpdateBeforeDecision()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var newPath = NewExe(dir, "torrserver-new.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
        };
        var process = new FakeProcessController(running: false, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);

        // Cold-start path: no Settings page open, no explicit Load call.
        await vm.CheckForTorrServerUpdatesAsync(automaticScheduled: true);

        Assert.Equal(1, binary.DownloadLatestCalls);
        Assert.Equal(newPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Null(vm.AvailableTorrServerUpdate);
    }

    [Fact]
    public async Task Rr006_EnablingAutoUpdateInTestMode_DoesNotInstallAvailableUpdate()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var newPath = NewExe(dir, "torrserver-new.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
        };
        var process = new FakeProcessController(running: false, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);

        await vm.CheckForTorrServerUpdatesAsync();
        Assert.NotNull(vm.AvailableTorrServerUpdate);
        Assert.Equal(0, binary.DownloadLatestCalls);

        vm.IsMatrixDowngradeTestMode = true;
        var attemptsBefore = binary.GetAvailableCalls;
        vm.AutoUpdateTorrServer = true;

        await WaitUntilAsync(() =>
            binary.GetAvailableCalls > attemptsBefore && !vm.IsCheckingForTorrServerUpdates);

        Assert.Equal(0, binary.DownloadLatestCalls);
        Assert.NotNull(vm.AvailableTorrServerUpdate);
        Assert.True(vm.IsMatrixDowngradeTestMode);
        Assert.Equal(oldPath, await TorrServerBinarySettings.GetAsync(store));
    }

    [Fact]
    public async Task Rr006_SchedulerLaunchActivationPeriodic_InTestMode_NeverAutoInstalls()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var newPath = NewExe(dir, "torrserver-new.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
        };
        var process = new FakeProcessController(running: false, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);
        await vm.LoadAutoUpdatePreferenceAsync();
        vm.IsMatrixDowngradeTestMode = true;

        var scheduler = new TorrServerUpdateScheduler(
            checkAsync: token => vm.CheckForTorrServerUpdatesAsync(token, automaticScheduled: true),
            dedupeWindow: TimeSpan.Zero);
        try
        {
            scheduler.Start();
            await WaitUntilAsync(() => binary.GetAvailableCalls >= 1 && !vm.IsCheckingForTorrServerUpdates);
            var afterLaunch = binary.GetAvailableCalls;

            Assert.True(await scheduler.NotifyActivationAsync());
            await WaitUntilAsync(() => binary.GetAvailableCalls == afterLaunch + 1 && !vm.IsCheckingForTorrServerUpdates);

            Assert.True(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Periodic));
            await WaitUntilAsync(() => binary.GetAvailableCalls == afterLaunch + 2 && !vm.IsCheckingForTorrServerUpdates);

            Assert.Equal(0, binary.DownloadLatestCalls);
            Assert.NotNull(vm.AvailableTorrServerUpdate);
            Assert.True(vm.IsMatrixDowngradeTestMode);
            Assert.Equal(oldPath, await TorrServerBinarySettings.GetAsync(store));
        }
        finally
        {
            await scheduler.StopAsync();
            scheduler.Dispose();
        }
    }

    [Fact]
    public async Task Rr006_ManualInstallInTestMode_RemainsExplicitlyAllowed()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var newPath = NewExe(dir, "torrserver-new.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
        };
        var process = new FakeProcessController(running: false, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);

        await vm.CheckForTorrServerUpdatesAsync();
        Assert.NotNull(vm.AvailableTorrServerUpdate);
        vm.IsMatrixDowngradeTestMode = true;

        await vm.InstallAvailableTorrServerUpdateAsync();

        Assert.Equal(1, binary.DownloadLatestCalls);
        Assert.Equal(newPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Null(vm.AvailableTorrServerUpdate);
        Assert.True(vm.IsMatrixDowngradeTestMode);
    }

    [Fact]
    public async Task Rr006_DowngradeThenAutoCheck_DoesNotReUpgrade_UntilRestartModel()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-150.exe");
        var olderPath = NewExe(dir, "torrserver-140.exe");
        var newPath = NewExe(dir, "torrserver-160.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);
        var target = new TorrServerDowngradeRelease("MatriX.140", "MatriX.140");

        static TorrServerVersion? VersionFor(string path, string oldPath, string olderPath, string newPath)
            => string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase) ? TorrServerVersion.Parse("MatriX.150")
             : string.Equals(path, olderPath, StringComparison.OrdinalIgnoreCase) ? TorrServerVersion.Parse("MatriX.140")
             : string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase) ? TorrServerVersion.Parse("MatriX.160")
             : null;

        var binary = new FakeBinaryManager
        {
            InstalledVersion = path => VersionFor(path, oldPath, olderPath, newPath),
            DowngradesHandler = (_, _) => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([target]),
            DownloadVersionHandler = (_, _) => Task.FromResult(olderPath),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
        };
        var process = new FakeProcessController(running: true, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);
        await vm.LoadAutoUpdatePreferenceAsync();
        Assert.True(vm.AutoUpdateTorrServer);

        await vm.LoadOlderMatrixReleasesAsync();
        vm.RequestMatrixDowngrade();
        await vm.ConfirmMatrixDowngradeAsync();

        Assert.True(vm.IsMatrixDowngradeTestMode);
        Assert.Equal(olderPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Equal(olderPath, process.CurrentPath);
        Assert.Equal(1, binary.DownloadVersionCalls);
        Assert.Equal(0, binary.DownloadLatestCalls);

        await vm.CheckForTorrServerUpdatesAsync(automaticScheduled: true);
        Assert.Equal(0, binary.DownloadLatestCalls);
        Assert.Equal(olderPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.True(vm.IsMatrixDowngradeTestMode);
        Assert.NotNull(vm.AvailableTorrServerUpdate);

        // Approved test-mode model is session-only: after restart it resets
        // and persisted AutoUpdateTorrServer=true applies again.
        var binary2 = new FakeBinaryManager
        {
            InstalledVersion = path => VersionFor(path, oldPath, olderPath, newPath),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
        };
        var process2 = new FakeProcessController(running: false, initialPath: olderPath);
        var client2 = new FakeClient(process2);
        var vm2 = new SettingsViewModel(store, Endpoint, null, client2, process2, binary2);
        Assert.False(vm2.IsMatrixDowngradeTestMode);
        await vm2.LoadAutoUpdatePreferenceAsync();
        Assert.True(vm2.AutoUpdateTorrServer);

        await vm2.CheckForTorrServerUpdatesAsync(automaticScheduled: true);
        Assert.Equal(1, binary2.DownloadLatestCalls);
        Assert.Equal(newPath, await TorrServerBinarySettings.GetAsync(store));
    }

    [Fact]
    public async Task Rr007_StopAsync_CancelsInFlightCheckAndRejectsNewTriggers()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var finalized = 0;
        var scheduler = new TorrServerUpdateScheduler(async token =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
            finally
            {
                Interlocked.Exchange(ref finalized, 1);
            }
        });

        var trigger = scheduler.TriggerAsync(TorrServerUpdateTrigger.Launch);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await scheduler.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(await trigger);
        Assert.True(cancelled.Task.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref finalized));
        Assert.True(scheduler.IsStopped);
        Assert.False(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Activation));
        Assert.False(await scheduler.NotifyActivationAsync());
        Assert.Equal(1, calls);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Rr007_StopBeforeStart_PreventsStartAndTriggers()
    {
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });

        await scheduler.StopAsync();
        scheduler.Start();

        Assert.True(scheduler.IsStopped);
        Assert.False(scheduler.IsStarted);
        Assert.False(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Launch));
        Assert.Equal(0, calls);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Rr007_ParallelLaunchActivationTriggers_AreCoalescedAndStopCancels()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(async token =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        });

        var first = scheduler.TriggerAsync(TorrServerUpdateTrigger.Launch);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await scheduler.NotifyActivationAsync());
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(1, scheduler.CoalescedCount);

        await scheduler.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await first);
        Assert.False(await scheduler.NotifyActivationAsync());
        Assert.Equal(1, calls);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Rr007_ShutdownBeforeUpdate_RejectsNewUpdateOperations()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var newPath = NewExe(dir, "torrserver-new.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
            DowngradesHandler = (_, _) => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([new("MatriX.140", "MatriX.140")]),
        };
        var process = new FakeProcessController(running: false, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);

        Assert.True(await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromSeconds(2)));
        Assert.True(vm.IsShuttingDown);
        Assert.True(await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromSeconds(2)));

        await vm.CheckForTorrServerUpdatesAsync();
        await vm.InstallAvailableTorrServerUpdateAsync();
        await vm.LoadOlderMatrixReleasesAsync();
        vm.AutoUpdateTorrServer = true;
        await Task.Delay(80);

        Assert.Equal(0, binary.GetAvailableCalls);
        Assert.Equal(0, binary.DownloadLatestCalls);
        Assert.Equal(0, binary.GetDowngradesCalls);
    }

    [Fact]
    public async Task Rr007_ShutdownDuringCheck_CancelsAndWaits()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            AvailableHandler = async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return null;
            },
        };
        var process = new FakeProcessController(running: false, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);

        var check = vm.CheckForTorrServerUpdatesAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shutdownOk = await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromSeconds(2));
        await check;

        Assert.True(shutdownOk);
        Assert.True(cancelled.Task.IsCompleted);
        Assert.Equal(0, binary.DownloadLatestCalls);
        Assert.Equal(1, binary.GetAvailableCalls);

        await vm.CheckForTorrServerUpdatesAsync();
        Assert.Equal(1, binary.GetAvailableCalls);
    }

    [Fact]
    public async Task Rr007_ShutdownDuringDownload_CancelsWithoutInstalling()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var newPath = NewExe(dir, "torrserver-new.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DownloadLatestHandler = async token =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return newPath;
            },
        };
        var process = new FakeProcessController(running: true, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);
        await vm.LoadAutoUpdatePreferenceAsync();

        var check = vm.CheckForTorrServerUpdatesAsync(automaticScheduled: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shutdownOk = await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromSeconds(2));
        await check;

        Assert.True(shutdownOk);
        Assert.True(cancelled.Task.IsCompleted);
        Assert.Equal(1, binary.DownloadLatestCalls);
        Assert.Equal(oldPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Equal(oldPath, process.CurrentPath);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.NotNull(vm.AvailableTorrServerUpdate);
    }

    [Fact]
    public async Task Rr007_ShutdownDuringApply_CancelsAndCoordinatorRestoresPrevious()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var newPath = NewExe(dir, "torrserver-new.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        await TorrServerUpdateSettings.SetAutoUpdateAsync(store, true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DownloadLatestHandler = _ => Task.FromResult(newPath),
        };
        var process = new FakeProcessController(running: true, initialPath: oldPath);
        var client = new FakeClient(process)
        {
            HealthHandler = async (path, token) =>
            {
                if (string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase))
                {
                    entered.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                }
            },
        };
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);
        await vm.LoadAutoUpdatePreferenceAsync();

        var check = vm.CheckForTorrServerUpdatesAsync(automaticScheduled: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shutdownOk = await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromSeconds(3));
        await check;

        Assert.True(shutdownOk);
        Assert.True(cancelled.Task.IsCompleted);
        Assert.Equal(oldPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Equal(oldPath, process.CurrentPath);
        Assert.True(process.IsRunning);
        Assert.Equal([newPath, oldPath], process.Started);
        Assert.Equal(2, process.StopCount);
        Assert.NotNull(vm.AvailableTorrServerUpdate);
    }

    [Fact]
    public async Task Rr007_ShutdownDuringDowngradeDownload_CancelsWithoutPersisting()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-150.exe");
        var olderPath = NewExe(dir, "torrserver-140.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        var target = new TorrServerDowngradeRelease("MatriX.140", "MatriX.140");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            DowngradesHandler = (_, _) => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([target]),
            DownloadVersionHandler = async (_, token) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return olderPath;
            },
        };
        var process = new FakeProcessController(running: true, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);

        await vm.LoadOlderMatrixReleasesAsync();
        vm.RequestMatrixDowngrade();
        var downgrade = vm.ConfirmMatrixDowngradeAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var shutdownOk = await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromSeconds(2));
        await downgrade;

        Assert.True(shutdownOk);
        Assert.True(cancelled.Task.IsCompleted);
        Assert.Equal(oldPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Equal(oldPath, process.CurrentPath);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.False(vm.IsMatrixDowngradeTestMode);
    }

    [Fact]
    public async Task Rr007_ShutdownWait_IsBoundedAndBecomesIdleAfterRelease()
    {
        using var dir = new TempDirectory();
        var oldPath = NewExe(dir, "torrserver-old.exe");
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        await TorrServerBinarySettings.SetAsync(store, oldPath);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var binary = new FakeBinaryManager
        {
            InstalledVersion = _ => TorrServerVersion.Parse("MatriX.150"),
            AvailableHandler = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                return null;
            },
        };
        var process = new FakeProcessController(running: false, initialPath: oldPath);
        var client = new FakeClient(process);
        var vm = new SettingsViewModel(store, Endpoint, null, client, process, binary);

        var check = vm.CheckForTorrServerUpdatesAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var firstWait = await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromMilliseconds(120));
        sw.Stop();
        Assert.False(firstWait);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3));
        Assert.False(await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromMilliseconds(60)));

        release.SetResult();
        await check;
        Assert.True(await vm.ShutdownUpdateOperationsAsync(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task Rr008_UpdateSuccess_NotifiesStatusViewModelWithNewPath()
    {
        using var h = new StatusHarness();
        h.Binary.InstalledVersion = path => VersionOf(path, h.OldPath, "MatriX.150");
        h.Binary.DownloadLatestHandler = _ => Task.FromResult(h.NewPath);
        await TorrServerUpdateSettings.SetAutoUpdateAsync(h.Store, true);
        await h.Vm.LoadAutoUpdatePreferenceAsync();

        await h.Vm.CheckForTorrServerUpdatesAsync(automaticScheduled: true);

        Assert.Equal(h.NewPath, await TorrServerBinarySettings.GetAsync(h.Store));
        Assert.Equal(h.NewPath, h.Status.ExecutablePath);
        Assert.Equal(h.NewPath, h.Process.CurrentPath);
    }

    [Fact]
    public async Task Rr008_DowngradeSuccess_NotifiesStatusViewModelWithOlderPath()
    {
        using var h = new StatusHarness();
        var olderPath = h.NewFile("torrserver-140.exe");
        var target = new TorrServerDowngradeRelease("MatriX.140", "MatriX.140");
        h.Binary.InstalledVersion = path => VersionOf(path, h.OldPath, "MatriX.150");
        h.Binary.DowngradesHandler = (_, _) => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([target]);
        h.Binary.DownloadVersionHandler = (_, _) => Task.FromResult(olderPath);

        await h.Vm.LoadOlderMatrixReleasesAsync();
        h.Vm.RequestMatrixDowngrade();
        await h.Vm.ConfirmMatrixDowngradeAsync();

        Assert.Equal(olderPath, await TorrServerBinarySettings.GetAsync(h.Store));
        Assert.Equal(olderPath, h.Status.ExecutablePath);
        Assert.Equal(olderPath, h.Process.CurrentPath);
    }

    [Fact]
    public async Task Rr008_UpdateRollback_KeepsPreviousPathInStatusAndStore()
    {
        using var h = new StatusHarness();
        h.Binary.InstalledVersion = path => VersionOf(path, h.OldPath, "MatriX.150");
        h.Binary.DownloadLatestHandler = _ => Task.FromResult(h.NewPath);
        h.Process.ShouldStayRunning = path => !string.Equals(path, h.NewPath, StringComparison.OrdinalIgnoreCase);
        await TorrServerUpdateSettings.SetAutoUpdateAsync(h.Store, true);
        await h.Vm.LoadAutoUpdatePreferenceAsync();

        await h.Vm.CheckForTorrServerUpdatesAsync(automaticScheduled: true);

        Assert.Equal(h.OldPath, await TorrServerBinarySettings.GetAsync(h.Store));
        Assert.Equal(h.OldPath, h.Status.ExecutablePath);
        Assert.Equal(h.OldPath, h.Process.CurrentPath);
        Assert.True(h.Process.IsRunning);
    }

    [Fact]
    public async Task Rr008_DowngradeRollback_KeepsPreviousPathInStatusAndStore()
    {
        using var h = new StatusHarness();
        var olderPath = h.NewFile("torrserver-140.exe");
        var target = new TorrServerDowngradeRelease("MatriX.140", "MatriX.140");
        h.Binary.InstalledVersion = path => VersionOf(path, h.OldPath, "MatriX.150");
        h.Binary.DowngradesHandler = (_, _) => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([target]);
        h.Binary.DownloadVersionHandler = (_, _) => Task.FromResult(olderPath);
        h.Process.ShouldStayRunning = path => !string.Equals(path, olderPath, StringComparison.OrdinalIgnoreCase);

        await h.Vm.LoadOlderMatrixReleasesAsync();
        h.Vm.RequestMatrixDowngrade();
        await h.Vm.ConfirmMatrixDowngradeAsync();

        Assert.Equal(h.OldPath, await TorrServerBinarySettings.GetAsync(h.Store));
        Assert.Equal(h.OldPath, h.Status.ExecutablePath);
        Assert.Equal(h.OldPath, h.Process.CurrentPath);
        Assert.False(h.Vm.IsMatrixDowngradeTestMode);
    }

    [Fact]
    public void UiPolish_StatusWithoutExecutable_ShowsSelectionHintAndDisablesStart()
    {
        using var h = new StatusHarness();

        h.Status.SetExecutablePath(null);
        Assert.False(h.Status.CanStart);
        Assert.False(h.Status.CanInteract);
        Assert.Equal("Choose TorrServer", h.Status.StatusText);
        Assert.Equal("Choose TorrServer", h.Status.SidebarStatusText);

        h.Status.SetExecutablePath(h.OldPath);
        Assert.True(h.Status.CanStart);
        Assert.Equal("Stopped", h.Status.StatusText);
    }

    private static string NewExe(TempDirectory dir, string name)
    {
        var path = dir.Combine(name);
        File.WriteAllText(path, "stub");
        return path;
    }

    private static TorrServerVersion? VersionOf(string path, string oldPath, string oldDisplay)
        => string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase)
            ? TorrServerVersion.Parse(oldDisplay)
            : null;

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private sealed class StatusHarness : IDisposable
    {
        private readonly TempDirectory _dir = new();
        private readonly TorrServerProcessManager _statusProcess = new();
        private readonly TorrServerBinaryManager _statusBinary = new(new HttpClient());
        private readonly FakeClient _statusClient;

        public StatusHarness()
        {
            OldPath = NewExe(_dir, "torrserver-old.exe");
            NewPath = NewExe(_dir, "torrserver-new.exe");
            Store = new JsonAppSettingsStore(_dir.Combine("settings.json"));
            TorrServerBinarySettings.SetAsync(Store, OldPath).AsTask().GetAwaiter().GetResult();
            Binary = new FakeBinaryManager
            {
                InstalledVersion = path => VersionOf(path, OldPath, "MatriX.150"),
                DownloadLatestHandler = _ => Task.FromResult(NewPath),
            };
            Process = new FakeProcessController(running: true, initialPath: OldPath);
            Client = new FakeClient(Process);
            Vm = new SettingsViewModel(Store, Endpoint, null, Client, Process, Binary);
            _statusClient = new FakeClient(null) { Healthy = _ => throw new HttpRequestException("probe off") };
            Status = new TorrServerStatusViewModel(_statusClient, _statusProcess, Store, _statusBinary, Vm);
            Status.SetExecutablePath(OldPath);
        }

        public string OldPath { get; }
        public string NewPath { get; }
        public JsonAppSettingsStore Store { get; }
        public FakeBinaryManager Binary { get; }
        public FakeProcessController Process { get; }
        public FakeClient Client { get; }
        public SettingsViewModel Vm { get; }
        public TorrServerStatusViewModel Status { get; }

        public string NewFile(string name) => NewExe(_dir, name);

        public void Dispose()
        {
            Status.Dispose();
            _statusProcess.Dispose();
            _dir.Dispose();
        }
    }

    private sealed class FakeBinaryManager : ITorrServerBinaryManager
    {
        private int _getAvailableCalls;
        private int _downloadLatestCalls;
        private int _downloadVersionCalls;
        private int _getDowngradesCalls;
        private int _getInstalledVersionCalls;

        public int GetAvailableCalls => Volatile.Read(ref _getAvailableCalls);
        public int DownloadLatestCalls => Volatile.Read(ref _downloadLatestCalls);
        public int DownloadVersionCalls => Volatile.Read(ref _downloadVersionCalls);
        public int GetDowngradesCalls => Volatile.Read(ref _getDowngradesCalls);
        public int GetInstalledVersionCalls => Volatile.Read(ref _getInstalledVersionCalls);
        public Func<string, TorrServerVersion?> InstalledVersion { get; set; } = _ => TorrServerVersion.Parse("MatriX.150");
        public Func<string, CancellationToken, Task<TorrServerAvailableUpdate?>> AvailableHandler { get; set; }
            = (_, _) => Task.FromResult<TorrServerAvailableUpdate?>(new TorrServerAvailableUpdate("MatriX.150", "MatriX.160", new Uri("https://example.test/release")));
        public Func<CancellationToken, Task<string>> DownloadLatestHandler { get; set; } = _ => Task.FromResult("latest.exe");
        public Func<string, CancellationToken, Task<string>> DownloadVersionHandler { get; set; } = (_, _) => Task.FromResult("older.exe");
        public Func<string, CancellationToken, Task<IReadOnlyList<TorrServerDowngradeRelease>>> DowngradesHandler { get; set; }
            = (_, _) => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([]);

        public Task<TorrServerAvailableUpdate?> GetAvailableUpdateAsync(string installedExecutablePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _getAvailableCalls);
            return AvailableHandler(installedExecutablePath, cancellationToken);
        }

        public Task<IReadOnlyList<TorrServerDowngradeRelease>> GetDowngradesAsync(string installedExecutablePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _getDowngradesCalls);
            return DowngradesHandler(installedExecutablePath, cancellationToken);
        }

        public Task<string> DownloadLatestAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadLatestCalls);
            return DownloadLatestHandler(cancellationToken);
        }

        public Task<string> DownloadVersionAsync(string releaseTag, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadVersionCalls);
            return DownloadVersionHandler(releaseTag, cancellationToken);
        }

        public Task<TorrServerVersion?> GetInstalledVersionAsync(string executablePath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _getInstalledVersionCalls);
            return Task.FromResult(InstalledVersion(executablePath));
        }
    }

    private sealed class FakeProcessController : ITorrServerProcessController
    {
        private int _nextProcessId = 10;

        public FakeProcessController(bool running, string initialPath)
        {
            if (running)
            {
                IsRunning = true;
                ProcessId = _nextProcessId++;
                CurrentPath = initialPath;
            }
        }

        public bool IsRunning { get; private set; }
        public int? ProcessId { get; private set; }
        public string? CurrentPath { get; private set; }
        public List<string> Started { get; } = [];
        public int StopCount { get; private set; }
        public Func<string, bool> ShouldStayRunning { get; set; } = _ => true;

        public void Start(string executablePath)
        {
            Started.Add(executablePath);
            if (ShouldStayRunning(executablePath))
            {
                CurrentPath = executablePath;
                IsRunning = true;
                ProcessId = _nextProcessId++;
            }
            else
            {
                CurrentPath = null;
                IsRunning = false;
                ProcessId = null;
            }
        }

        public Task StopAsync(TimeSpan? gracefulWait = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StopCount++;
            IsRunning = false;
            ProcessId = null;
            CurrentPath = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeClient : ITorrServerClient
    {
        private readonly FakeProcessController? _process;

        public FakeClient(FakeProcessController? process) => _process = process;

        public Func<string?, bool> Healthy { get; set; } = _ => true;
        public Func<string?, CancellationToken, Task>? HealthHandler { get; set; }
        public int HealthCalls { get; private set; }

        public Task CheckHealthAsync(CancellationToken cancellationToken = default)
        {
            HealthCalls++;
            var path = _process?.CurrentPath;
            if (HealthHandler is not null) return HealthHandler(path, cancellationToken);
            if (!Healthy(path)) throw new HttpRequestException("health probe failed");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NativeTorrent>> ListTorrentsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<NativeTorrent>>([]);
        public Task<NativeTorrent> GetTorrentAsync(string hash, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<NativeTorrent> AddMagnetAsync(string magnet, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task RemoveTorrentAsync(string hash, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task DropTorrentCacheAsync(string hash, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<TorrServerCacheState> GetCacheStateAsync(string hash, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<TorrServerSettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateSettingsAsync(TorrServerSettingsSnapshot current, TorrServerSettingsDraft draft, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<NativeTorrent>> UploadTorrentAsync(Stream torrent, string fileName, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpdateMetadataAsync(string hash, string title, string poster, string category, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Uri? GetStreamUri(NativeTorrent torrent, TorrentFile file)
            => throw new NotSupportedException();
        public Task<Stream> OpenStreamAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task PreloadAsync(string torrentHash, int fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<TorrentViewedFile>> GetViewedFilesAsync(string torrentHash, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<long?> GetStatReadDataBytesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);
    }
}
