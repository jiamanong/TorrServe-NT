using System;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.BackendLog;

namespace TorrServe.Windows.Services;

public enum TorrServerUpdateTrigger
{
    Launch,
    Activation,
    Periodic,
}

/// <summary>
/// PM-022: periodic (6 h) TorrServer update scheduler with launch/activation
/// triggers. Owns only timing and single-flight coordination; it never
/// downloads, installs or touches the TorrServer process - those stay in the
/// update coordinator / binary manager.
/// </summary>
public sealed class TorrServerUpdateScheduler : IDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan DefaultDedupeWindow = TimeSpan.FromSeconds(1);

    private readonly Func<CancellationToken, Task> _checkAsync;
    private readonly Func<bool>? _canRun;
    private readonly IBackendLogger _logger;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _dedupeWindow;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private DateTimeOffset? _lastCheckStartedUtc;
    private DateTimeOffset? _lastCheckCompletedUtc;
    private int _disposed;
    private int _started;
    private int _stopped;
    private long _checksStarted;
    private long _dedupedCount;
    private long _coalescedCount;
    private long _skippedBusyCount;

    public TorrServerUpdateScheduler(
        Func<CancellationToken, Task> checkAsync,
        Func<bool>? canRun = null,
        IBackendLogger? logger = null,
        TimeSpan? interval = null,
        TimeSpan? dedupeWindow = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _checkAsync = checkAsync ?? throw new ArgumentNullException(nameof(checkAsync));
        _canRun = canRun;
        _logger = logger ?? NullBackendLogger.Instance;
        _interval = interval ?? DefaultInterval;
        _dedupeWindow = dedupeWindow ?? DefaultDedupeWindow;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsync ?? ((delay, token) => Task.Delay(delay, token));
    }

    public TimeSpan Interval => _interval;

    public bool IsStarted => Volatile.Read(ref _started) == 1;

    public bool IsStopped => Volatile.Read(ref _stopped) == 1;

    public bool IsChecking => _gate.CurrentCount == 0;

    public long ChecksStarted => Interlocked.Read(ref _checksStarted);
    public long DedupedCount => Interlocked.Read(ref _dedupedCount);
    public long CoalescedCount => Interlocked.Read(ref _coalescedCount);
    public long SkippedBusyCount => Interlocked.Read(ref _skippedBusyCount);
    public DateTimeOffset? LastCheckStartedUtc => _lastCheckStartedUtc;
    public DateTimeOffset? LastCheckCompletedUtc => _lastCheckCompletedUtc;

    /// <summary>
    /// Starts the 6 h periodic loop and schedules the initial launch check.
    /// Idempotent; does not block the caller.
    /// </summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _stopped) == 1) return;
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
        _logger.Information("TorrServerUpdateScheduler", "started interval=6h");
        _ = TriggerAsync(TorrServerUpdateTrigger.Launch);
    }

    /// <summary>Activation trigger (window becomes active); fire-and-forget safe.</summary>
    public Task<bool> NotifyActivationAsync(CancellationToken cancellationToken = default)
        => TriggerAsync(TorrServerUpdateTrigger.Activation, cancellationToken);

    /// <summary>
    /// Runs one check unless another check is in flight (coalesced), the
    /// caller-supplied busy gate denies it, or a launch/activation trigger
    /// arrives inside the dedupe window. Returns true when a check ran.
    /// </summary>
    public async Task<bool> TriggerAsync(TorrServerUpdateTrigger trigger, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _stopped) == 1) return false;
        if (!_gate.Wait(0))
        {
            Interlocked.Increment(ref _coalescedCount);
            _logger.Information("TorrServerUpdateScheduler", $"trigger skipped reason=in_flight trigger={trigger}");
            return false;
        }

        try
        {
            if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _stopped) == 1) return false;
            var now = _utcNow();
            if (trigger is TorrServerUpdateTrigger.Launch or TorrServerUpdateTrigger.Activation
                && _lastCheckStartedUtc is { } last
                && now - last < _dedupeWindow)
            {
                Interlocked.Increment(ref _dedupedCount);
                _logger.Information("TorrServerUpdateScheduler", $"trigger deduped trigger={trigger}");
                return false;
            }
            if (_canRun is not null && !_canRun())
            {
                Interlocked.Increment(ref _skippedBusyCount);
                _logger.Information("TorrServerUpdateScheduler", $"trigger skipped reason=busy trigger={trigger}");
                return false;
            }

            _lastCheckStartedUtc = now;
            Interlocked.Increment(ref _checksStarted);
            _logger.Information("TorrServerUpdateScheduler", $"check started trigger={trigger}");
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
            var effectiveToken = linkedCts.Token;
            try
            {
                await _checkAsync(effectiveToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
            {
                _logger.Information("TorrServerUpdateScheduler", $"check cancelled trigger={trigger}");
                return false;
            }
            catch (Exception ex)
            {
                _logger.Warning("TorrServerUpdateScheduler", $"check failed trigger={trigger} error={ex.GetType().Name}");
                return false;
            }
            finally
            {
                _lastCheckCompletedUtc = _utcNow();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _delayAsync(_interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (cancellationToken.IsCancellationRequested) return;
            await TriggerAsync(TorrServerUpdateTrigger.Periodic, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the periodic loop, cancels any in-flight check and waits for it
    /// to observe cancellation. New triggers are rejected once stop begins.
    /// </summary>
    public async Task StopAsync()
    {
        Interlocked.Exchange(ref _stopped, 1);
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        var cts = Interlocked.Exchange(ref _loopCts, null);
        var loop = _loopTask;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        // Wait for an in-flight TriggerAsync to observe the lifetime
        // cancellation and finish its own cleanup/rollback before the caller
        // proceeds to stop the TorrServer process.
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
        _loopTask = null;
        if (cts is not null) cts.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _loopCts?.Cancel(); } catch (ObjectDisposedException) { }
        _logger.Information("TorrServerUpdateScheduler", "stopped");
    }
}
