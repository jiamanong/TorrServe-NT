using System;

namespace TorrServe.Core.Services;

/// <summary>
/// S2-DEF-01: bounds UI-facing download progress updates. Emits the first
/// report, then at most one per <see cref="DefaultMinimumInterval"/>, and
/// always the final 100% value. Values are clamped to [0, 1] and kept
/// monotonic so out-of-order stream reports cannot move progress backwards.
/// </summary>
public sealed class DownloadProgressCoalescer : IProgress<double>
{
    public static readonly TimeSpan DefaultMinimumInterval = TimeSpan.FromMilliseconds(150);

    private readonly IProgress<double>? _inner;
    private readonly long _minimumIntervalTicks;
    private readonly Func<long> _clock;
    private double _lastEmitted;
    private long _lastEmitTimestamp;
    private bool _hasEmitted;
    private bool _finalEmitted;

    public DownloadProgressCoalescer(
        IProgress<double>? inner,
        TimeSpan? minimumInterval = null,
        Func<long>? clock = null)
    {
        _inner = inner;
        var interval = minimumInterval ?? DefaultMinimumInterval;
        _minimumIntervalTicks = (long)Math.Max(0, interval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        _clock = clock ?? System.Diagnostics.Stopwatch.GetTimestamp;
    }

    /// <summary>Number of reports forwarded to the inner progress sink.</summary>
    public int EmittedCount { get; private set; }

    public void Report(double value)
    {
        if (_inner is null || _finalEmitted || double.IsNaN(value)) return;
        var clamped = Math.Clamp(value, 0.0, 1.0);
        // Monotonic: drop regressions and duplicate values.
        if (_hasEmitted && clamped <= _lastEmitted) return;
        var isFinal = clamped >= 1.0;
        var now = _clock();
        if (!isFinal && _hasEmitted && now - _lastEmitTimestamp < _minimumIntervalTicks) return;
        _lastEmitted = clamped;
        _hasEmitted = true;
        _lastEmitTimestamp = now;
        _finalEmitted = isFinal;
        EmittedCount++;
        _inner.Report(clamped);
    }
}
