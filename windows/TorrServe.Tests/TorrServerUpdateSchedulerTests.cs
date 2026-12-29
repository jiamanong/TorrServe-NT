using System;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// PM-022: deterministic scheduler tests using an injected clock and delay so
/// the 6 h loop, launch/activation dedupe, single-flight coalescing, busy gate,
/// failure containment and clean stop are exercised without real timers.
/// </summary>
public sealed class TorrServerUpdateSchedulerTests
{
    [Fact]
    public async Task Trigger_RunsCheck_AndRecordsTimestamps()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(
            _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; },
            utcNow: () => now);

        Assert.Equal(TimeSpan.FromHours(6), scheduler.Interval);
        Assert.Equal(TimeSpan.FromHours(6), TorrServerUpdateScheduler.DefaultInterval);

        var ran = await scheduler.TriggerAsync(TorrServerUpdateTrigger.Launch);

        Assert.True(ran);
        Assert.Equal(1, calls);
        Assert.Equal(1, scheduler.ChecksStarted);
        Assert.Equal(now, scheduler.LastCheckStartedUtc);
        Assert.Equal(now, scheduler.LastCheckCompletedUtc);
        scheduler.Dispose();
    }

    [Fact]
    public async Task LaunchAndActivation_InsideDedupeWindow_AreDropped()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(
            _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; },
            utcNow: () => now);

        Assert.True(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Launch));
        Assert.False(await scheduler.NotifyActivationAsync());
        Assert.Equal(1, scheduler.DedupedCount);
        Assert.Equal(1, calls);

        now = now.AddSeconds(2);
        Assert.True(await scheduler.NotifyActivationAsync());
        Assert.Equal(2, calls);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Trigger_WhileCheckIsInFlight_IsCoalesced()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(
            async _ => { Interlocked.Increment(ref calls); await gate.Task; },
            utcNow: () => now);

        var first = scheduler.TriggerAsync(TorrServerUpdateTrigger.Launch);
        Assert.True(scheduler.IsChecking);
        Assert.False(await scheduler.NotifyActivationAsync());
        Assert.Equal(1, scheduler.CoalescedCount);
        Assert.Equal(1, calls);

        gate.SetResult();
        Assert.True(await first);
        Assert.False(scheduler.IsChecking);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Trigger_WhenBusyGateDenies_SkipsWithoutRunningCheck()
    {
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(
            _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; },
            canRun: () => false);

        Assert.False(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Periodic));
        Assert.Equal(0, calls);
        Assert.Equal(0, scheduler.ChecksStarted);
        Assert.Equal(1, scheduler.SkippedBusyCount);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Trigger_WhenCheckThrows_IsContainedAndReleasesGate()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    throw new InvalidOperationException("boom");
                return Task.CompletedTask;
            },
            utcNow: () => now);

        Assert.False(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Periodic));
        Assert.Equal(1, scheduler.ChecksStarted);
        Assert.Equal(now, scheduler.LastCheckCompletedUtc);

        Assert.True(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Periodic));
        Assert.Equal(2, calls);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Trigger_WhenCallerCancels_ReturnsFalse()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var scheduler = new TorrServerUpdateScheduler(
            token =>
            {
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            utcNow: () => now);

        Assert.False(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Periodic, cts.Token));
        Assert.Equal(1, scheduler.ChecksStarted);
        scheduler.Dispose();
    }

    [Fact]
    public async Task Start_RunsLaunchAndPeriodicLoop_AndStopEndsLoop()
    {
        var checkCalls = 0;
        var delayCalls = 0;
        var scheduler = new TorrServerUpdateScheduler(
            _ => { Interlocked.Increment(ref checkCalls); return Task.CompletedTask; },
            interval: TimeSpan.FromMinutes(5),
            dedupeWindow: TimeSpan.Zero,
            delayAsync: (_, cancellationToken) =>
            {
                var call = Interlocked.Increment(ref delayCalls);
                if (call == 1) return Task.CompletedTask;
                var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => wait.TrySetCanceled(cancellationToken));
                return wait.Task;
            });

        scheduler.Start();
        scheduler.Start(); // idempotent
        await WaitUntilAsync(() =>
            Volatile.Read(ref checkCalls) >= 2 && Volatile.Read(ref delayCalls) >= 2);
        Assert.True(scheduler.IsStarted);
        Assert.True(scheduler.ChecksStarted >= 2);

        await scheduler.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var callsAfterStop = Volatile.Read(ref checkCalls);
        var delaysAfterStop = Volatile.Read(ref delayCalls);
        await Task.Delay(60);
        Assert.Equal(callsAfterStop, Volatile.Read(ref checkCalls));
        Assert.Equal(delaysAfterStop, Volatile.Read(ref delayCalls));
        scheduler.Dispose();
    }

    [Fact]
    public async Task Dispose_PreventsFurtherTriggersAndStart()
    {
        var calls = 0;
        var scheduler = new TorrServerUpdateScheduler(
            _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        scheduler.Dispose();

        Assert.False(await scheduler.TriggerAsync(TorrServerUpdateTrigger.Periodic));
        scheduler.Start();
        Assert.False(scheduler.IsStarted);
        Assert.Equal(0, calls);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Scheduler condition was not met in time.");
            await Task.Delay(10);
        }
    }
}
