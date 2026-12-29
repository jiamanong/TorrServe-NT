using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.ViewModels;

/// <summary>
/// Sidebar TorrServer status. Probes <see cref="ITorrServerClient.CheckHealthAsync"/>
/// on a fixed interval and exposes a brush + text suitable for a one-line
/// status row. No version / uptime payload is invented: the /echo endpoint
/// returns 200 or throws, the VM maps the outcome to a tri-state
/// (Checking / Healthy / Unreachable).
///
/// Registered as a SINGLETON so the probe loop runs once and is shared by
/// the sidebar PaneFooter and any future status surface (Offline page,
/// Settings page).
/// </summary>
public sealed class TorrServerStatusViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(15);

    private readonly ITorrServerClient _client;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly DispatcherQueue? _dispatcher;
    private readonly TorrServe.Windows.Services.TorrServerProcessManager _processManager;
    private readonly TorrServe.Windows.Services.TorrServerBinaryManager _binaryManager;
    private readonly SettingsViewModel _settings;
    private int _probeVersion;
    private Task? _loop;

    // macOS parity (TorrServerSpeedMonitor.swift): the sidebar speed is the
    // delta of the /stat BytesReadData counter measured every 2 s, not the
    // per-torrent NativeTorrent.DownloadSpeed (which is missing from most
    // /torrents snapshots and therefore reads as a bursty 0).
    private static readonly TimeSpan SpeedInterval = TimeSpan.FromSeconds(2);
    private Task? _speedLoop;
    private long? _lastReadBytes;
    private long _lastSampleTicks;
    private bool _disposed;
    private bool _hasExecutablePath;       // false today (no Settings picker)
    private string? _currentExecutablePath;
    private TorrServe.Core.Abstractions.IAppSettingsStore? _appSettingsStore;
    private int _initGeneration;
    private bool _isLifecycleBusy;          // true during Start/Stop
    private TorrServerLifecycleKind _lifecycleKind = TorrServerLifecycleKind.Stopped;
    private string? _lifecycleError;
    private bool _connectionIssue;

    // S2-DEF-01: snapshot of the derived status properties last raised so a
    // settings update (for example update progress) only notifies the ones
    // whose values actually changed.
    private UpdateDerivedSnapshot _updateSnapshot;

    private readonly record struct UpdateDerivedSnapshot(
        bool HasUpdateActivity,
        bool UpdateCompleted,
        bool HasAvailableUpdate,
        string AvailableUpdateVersion,
        string UpdateActivityDetail,
        double UpdateActivityProgress,
        bool ShowProgressRing,
        bool ShowUpdateRing,
        bool ShowUpdateCompleted,
        bool ShowButtonGlyph,
        bool CanInstallUpdate,
        string InstallUpdateTooltip,
        bool CanStart,
        bool CanStop,
        bool CanInteract,
        string LifecycleTooltip,
        string SidebarStatusText,
        string SidebarTooltip,
        TorrServerStatusKind StatusKind);

    public TorrServerStatusViewModel(
        ITorrServerClient client,
        TorrServe.Windows.Services.TorrServerProcessManager processManager,
        TorrServe.Core.Abstractions.IAppSettingsStore appSettingsStore,
        TorrServe.Windows.Services.TorrServerBinaryManager binaryManager,
        SettingsViewModel settings)
    {
        _client = client;
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
        _appSettingsStore = appSettingsStore ?? throw new ArgumentNullException(nameof(appSettingsStore));
        _binaryManager = binaryManager ?? throw new ArgumentNullException(nameof(binaryManager));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        // W10.5: subscribe to lifecycle state changes. Event fires under
        // manager's _sync lock; marshal to UI before PropertyChanged.
        _processManager.StateChanged += OnProcessManagerStateChanged;
        // TSB-2: single update owner is SettingsViewModel; mirror its offered
        // update and activity into the sidebar.
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        // RR-008: follow executable selection changes even when Settings and
        // the tray have never been opened; SettingsViewModel raises this only
        // after the new path has been persisted.
        _settings.TorrServerExecutableChanged += OnTorrServerExecutableChanged;
        // W11-rf1: live language switch for the composed status captions/tooltips.
        TorrServe.Windows.Settings.AppLanguageSettings.Changed += OnAppLanguageChanged;
        // PM-011: repaint the speed readout when the display unit changes.
        TorrServe.Windows.Settings.SpeedDisplaySettings.Changed += OnSpeedDisplaySettingsChanged;

        // H13 review-fix: capture the UI DispatcherQueue on construction.
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _updateSnapshot = CaptureUpdateSnapshot();

        // W10.7: persisted path load moved to InitializeAsync() to avoid
        // sync-over-async on the UI dispatcher. MainWindow.OnActivated
        // kicks the load; _initGeneration guards against an in-flight init
        // being clobbered by a concurrent SetExecutablePath call from
        // Settings → Server → Browse.
        StartLoop();
    }

    private TorrServerHealthState _status = TorrServerHealthState.Checking;
    public TorrServerHealthState Status
    {
        get => _status;
        private set
        {
            if (_status == value) return;
            _status = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(ActiveBrush));
            _updateSnapshot = CaptureUpdateSnapshot();
        }
    }

    // SP-68: typed lifecycle state; replaces the raw-string comparisons that
    // broke under non-English captions and on connection-issue states.
    public TorrServerLifecycleKind LifecycleKind => _lifecycleKind;
    public bool IsConnectionIssue => _connectionIssue;

    // macOS MainWindowModel.effectiveStatusKind (:162-164): a connection issue
    // forces failed; otherwise working (busy / active update) beats running,
    // which beats stopped.
    public TorrServerStatusKind StatusKind =>
        _connectionIssue || _lifecycleKind == TorrServerLifecycleKind.Error ? TorrServerStatusKind.Failed :
        _isLifecycleBusy || (HasUpdateActivity && !UpdateCompleted) ? TorrServerStatusKind.Working :
        _status == TorrServerHealthState.Healthy ? TorrServerStatusKind.Running :
        TorrServerStatusKind.Stopped;

    // macOS parity (AppSidebarView.swift:246-263): four short captions. The
    // failure detail lives in the block tooltip instead of wrapping the
    // caption over two lines inside a 215-DIP pane.
    public string StatusText =>
        _isLifecycleBusy ? Localization.Loc.Get("TorrServerStatusView.Status.Working", "Working") :
        _lifecycleKind == TorrServerLifecycleKind.Error ? Localization.Loc.Get("TorrServerStatusView.Status.Error", "Error") :
        _status == TorrServerHealthState.Healthy ? Localization.Loc.Get("TorrServerStatusView.Status.Running", "Running") :
        !_hasExecutablePath ? Localization.Loc.Get("TorrServerStatusView.Status.ChooseOrDownload", "Choose TorrServer") :
        Localization.Loc.Get("TorrServerStatusView.Status.Stopped", "Stopped");

    public string StatusTooltip =>
        _lifecycleKind == TorrServerLifecycleKind.Error ? (_lifecycleError ?? Localization.Loc.Get("TorrServerStatusView.Status.Error", "Error")) :
        string.IsNullOrEmpty(_lastError) ? StatusText : _lastError;

    // TSB-2: sidebar caption/tooltip follow macOS AppSidebarView.swift:246-263,357:
    // update activity title wins, then "No connection" while a managed server
    // is unreachable, then the one-word lifecycle state.
    public string SidebarStatusText =>
        UpdateActivity is { } activity ? activity.Title :
        _connectionIssue ? Localization.Loc.Get("TorrServerStatusView.Status.NoConnection", "No connection") :
        StatusText;

    public string SidebarTooltip =>
        UpdateActivity is { } activity ? activity.Detail :
        StatusTooltip;

    // macOS MainStatusKind colors (Sources/Core/Presentation/MainStatusKind.swift):
    // running green, working orange, failed red, stopped secondary. A managed
    // server that stopped answering paints red (MainWindowModel.effectiveStatusKind
    // at :162-164); an active update paints working-orange like updateUI's
    // isDownloading branch (AppDelegate+Monitoring.swift:34-53).
    // SP-68: derived from StatusKind so red (failed / connection issue) wins
    // over working-orange, matching macOS effectiveStatusKind.
    // S2-DEF-01: brush instances are cached; allocating a SolidColorBrush on
    // every refresh kept the UI thread busy during progress storms.
    private Brush? _failedBrush;
    private Brush? _workingBrush;
    private Brush? _runningBrush;
    private Brush? _stoppedBrush;
    private Brush? _updateCompletedBrush;

    public Brush ActiveBrush => StatusKind switch
    {
        TorrServerStatusKind.Failed => _failedBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x3B, 0x30)),
        TorrServerStatusKind.Working => _workingBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x95, 0x00)),
        TorrServerStatusKind.Running => _runningBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0x28, 0xCD, 0x41)),
        _ => _stoppedBrush ??= new SolidColorBrush(Colors.Gray),
    };

    public Brush UpdateCompletedBrush => _updateCompletedBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0x28, 0xCD, 0x41));

    // W10.5: sidebar lifecycle button state. _lifecycleKind mirrors the
    // TorrServerProcessStatus enum + an extra "ExternalRunning" value the
    // /echo probe promotes when the HTTP endpoint answers but the manager
    // does not own the serving process (user's PID 32624 today).
    // TSB-2: also gated off while an update owns the process
    // (AppSidebarView.swift:314-317).
    public bool CanStart => _hasExecutablePath && !_isLifecycleBusy && !HasUpdateActivity && _lifecycleKind == TorrServerLifecycleKind.Stopped;
    public bool CanStop => !_isLifecycleBusy && !HasUpdateActivity && _lifecycleKind == TorrServerLifecycleKind.Running;
    // W10.5: button is interactive when it can drive a Start OR a Stop. Disabled
    // in ExternalRunning / Error (manager cannot act on an out-of-process server
    // and Failed is terminal until a manual retry / app restart).
    public bool CanInteract => CanStart || CanStop;
    public bool IsLifecycleBusy => _isLifecycleBusy;
    public string LifecycleGlyph => _lifecycleKind switch
    {
        TorrServerLifecycleKind.Running => "\uEE95",         // StopSolid
        TorrServerLifecycleKind.Stopped => "\uE768",         // Play
        TorrServerLifecycleKind.ExternalRunning => "\uEE95", // StopSolid (greyed)
        TorrServerLifecycleKind.Error => "\uE7BA",           // Warning
        _ => "\uE768",
    };
    public string LifecycleTooltip =>
        UpdateActivity is { } activity ? activity.Detail :
        _lifecycleKind switch
    {
        TorrServerLifecycleKind.Running => Localization.Loc.Get("TorrServerStatusView.Lifecycle.Stop", "Stop TorrServer"),
        TorrServerLifecycleKind.Stopped => _hasExecutablePath
            ? Localization.Loc.Get("TorrServerStatusView.Lifecycle.Start", "Start TorrServer")
            : Localization.Loc.Get("TorrServerStatusView.Lifecycle.NoBinary", "No TorrServer binary selected — set in Settings"),
        TorrServerLifecycleKind.ExternalRunning => Localization.Loc.Get(
            "TorrServerStatusView.Lifecycle.ExternalRunning",
            "TorrServer is running externally — this app does not own it"),
        TorrServerLifecycleKind.Error => _lifecycleError ?? Localization.Loc.Get("TorrServerStatusView.Lifecycle.Error", "TorrServer error"),
        _ => "",
    };

    // TSB-2: update projection read from SettingsViewModel (single update
    // owner). SidebarUpdateNotice shows the offered version; the status
    // block swaps metrics for detail + progress bar while an update runs.
    private TorrServerUpdateActivity? UpdateActivity => _settings.TorrServerUpdateActivity;
    public bool HasUpdateActivity => UpdateActivity is not null;
    public bool UpdateCompleted => UpdateActivity?.IsCompleted == true;
    public bool HasAvailableUpdate => _settings.AvailableTorrServerUpdate is not null;
    public string AvailableUpdateVersion => _settings.AvailableTorrServerUpdate?.LatestVersion ?? string.Empty;
    public string UpdateActivityDetail => UpdateActivity?.Detail ?? string.Empty;
    public double UpdateActivityProgress => UpdateActivity?.ClampedProgress ?? 0;
    public bool ShowProgressRing => _isLifecycleBusy && !HasUpdateActivity;
    public bool ShowUpdateRing => HasUpdateActivity && !UpdateCompleted;
    public bool ShowUpdateCompleted => HasUpdateActivity && UpdateCompleted;
    public bool ShowButtonGlyph => !ShowProgressRing && !HasUpdateActivity;
    public bool CanInstallUpdate => _settings.CanInstallTorrServerUpdate && !_isLifecycleBusy && !HasUpdateActivity;
    public string InstallUpdateTooltip =>
        HasAvailableUpdate
            ? string.Format(
                CultureInfo.CurrentCulture,
                Localization.Loc.Get("TorrServerStatusView.Lifecycle.InstallUpdateFormat", "Install {0}"),
                AvailableUpdateVersion)
            : Localization.Loc.Get("TorrServerStatusView.Lifecycle.InstallUpdate", "Install TorrServer update");

    public System.Threading.Tasks.Task InstallAvailableUpdateAsync(CancellationToken cancellationToken = default)
        => _settings.InstallAvailableTorrServerUpdateAsync(cancellationToken);

    private void OnAppLanguageChanged(object? sender, EventArgs e)
    {
        Raise(() =>
        {
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(LifecycleTooltip));
            RaisePropertyChanged(nameof(InstallUpdateTooltip));
            RaisePropertyChanged(nameof(MaterialsTooltip));
            _updateSnapshot = CaptureUpdateSnapshot();
        });
    }

    private void OnTorrServerExecutableChanged(object? sender, string path)
        => SetExecutablePath(path);

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.AvailableTorrServerUpdate)
            && e.PropertyName != nameof(SettingsViewModel.TorrServerUpdateActivity)
            && e.PropertyName != nameof(SettingsViewModel.CanInstallTorrServerUpdate)
            && !string.IsNullOrEmpty(e.PropertyName))
            return;
        Raise(RaiseUpdateDerivedChanged);
    }

    private UpdateDerivedSnapshot CaptureUpdateSnapshot() => new(
        HasUpdateActivity,
        UpdateCompleted,
        HasAvailableUpdate,
        AvailableUpdateVersion,
        UpdateActivityDetail,
        UpdateActivityProgress,
        ShowProgressRing,
        ShowUpdateRing,
        ShowUpdateCompleted,
        ShowButtonGlyph,
        CanInstallUpdate,
        InstallUpdateTooltip,
        CanStart,
        CanStop,
        CanInteract,
        LifecycleTooltip,
        SidebarStatusText,
        SidebarTooltip,
        StatusKind);

    // S2-DEF-01: notify only derived properties whose value changed since the
    // last raise instead of fanning out all twenty on every progress tick.
    private void RaiseUpdateDerivedChanged()
    {
        var next = CaptureUpdateSnapshot();
        var previous = _updateSnapshot;
        _updateSnapshot = next;
        if (previous.HasUpdateActivity != next.HasUpdateActivity) RaisePropertyChanged(nameof(HasUpdateActivity));
        if (previous.UpdateCompleted != next.UpdateCompleted) RaisePropertyChanged(nameof(UpdateCompleted));
        if (previous.HasAvailableUpdate != next.HasAvailableUpdate) RaisePropertyChanged(nameof(HasAvailableUpdate));
        if (!string.Equals(previous.AvailableUpdateVersion, next.AvailableUpdateVersion, StringComparison.Ordinal))
            RaisePropertyChanged(nameof(AvailableUpdateVersion));
        if (!string.Equals(previous.UpdateActivityDetail, next.UpdateActivityDetail, StringComparison.Ordinal))
            RaisePropertyChanged(nameof(UpdateActivityDetail));
        if (previous.UpdateActivityProgress != next.UpdateActivityProgress)
            RaisePropertyChanged(nameof(UpdateActivityProgress));
        if (previous.ShowProgressRing != next.ShowProgressRing) RaisePropertyChanged(nameof(ShowProgressRing));
        if (previous.ShowUpdateRing != next.ShowUpdateRing) RaisePropertyChanged(nameof(ShowUpdateRing));
        if (previous.ShowUpdateCompleted != next.ShowUpdateCompleted) RaisePropertyChanged(nameof(ShowUpdateCompleted));
        if (previous.ShowButtonGlyph != next.ShowButtonGlyph) RaisePropertyChanged(nameof(ShowButtonGlyph));
        if (previous.CanInstallUpdate != next.CanInstallUpdate) RaisePropertyChanged(nameof(CanInstallUpdate));
        if (!string.Equals(previous.InstallUpdateTooltip, next.InstallUpdateTooltip, StringComparison.Ordinal))
            RaisePropertyChanged(nameof(InstallUpdateTooltip));
        if (previous.CanStart != next.CanStart) RaisePropertyChanged(nameof(CanStart));
        if (previous.CanStop != next.CanStop) RaisePropertyChanged(nameof(CanStop));
        if (previous.CanInteract != next.CanInteract) RaisePropertyChanged(nameof(CanInteract));
        if (!string.Equals(previous.LifecycleTooltip, next.LifecycleTooltip, StringComparison.Ordinal))
            RaisePropertyChanged(nameof(LifecycleTooltip));
        if (!string.Equals(previous.SidebarStatusText, next.SidebarStatusText, StringComparison.Ordinal))
            RaisePropertyChanged(nameof(SidebarStatusText));
        if (!string.Equals(previous.SidebarTooltip, next.SidebarTooltip, StringComparison.Ordinal))
            RaisePropertyChanged(nameof(SidebarTooltip));
        if (previous.StatusKind != next.StatusKind)
        {
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(ActiveBrush));
        }
    }

    // macOS sidebar metrics (AppSidebarView.swift:225-232, 334-353): both
    // cells are always visible - "0 KB/s" while the server is idle and the
    // material count from the last successful /torrents list.
    private string _speedText = TorrServe.Windows.Settings.SpeedFormatter.Format(
        0, TorrServe.Windows.Settings.SpeedDisplaySettings.Current);
    private double _lastSpeedBytesPerSecond;
    private string _materialsCountText = "0";

    // W10.28-rf1: last 30 /stat speed samples (2 s apart = 60 s), the Windows
    // counterpart of macOS speedHistory (AppDelegate+Monitoring.swift:181-193).
    private const int SpeedSampleCapacity = 30;
    private readonly object _speedSamplesGate = new();
    private readonly Queue<double> _speedSamples = new();

    public string SpeedText => _speedText;

    public IReadOnlyList<double> SpeedSamples
    {
        get
        {
            lock (_speedSamplesGate) return _speedSamples.ToArray();
        }
    }

    private void ClearSpeedSamples()
    {
        bool hadSamples;
        lock (_speedSamplesGate)
        {
            hadSamples = _speedSamples.Count > 0;
            _speedSamples.Clear();
        }
        if (hadSamples) RaisePropertyChanged(nameof(SpeedSamples));
    }
    public string MaterialsCountText => _materialsCountText;
    public string MaterialsTooltip => string.Format(
        CultureInfo.CurrentCulture,
        Localization.Loc.Get("TorrServerStatusView.MaterialsTooltip", "Materials on the server: {0}"),
        _materialsCountText);

    private string? _lastError;
    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (_lastError == value) return;
            _lastError = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarTooltip));
            _updateSnapshot = CaptureUpdateSnapshot();
        }
    }

    public async Task RefreshAsync()
    {
        await ProbeAsync(_shutdownCts.Token).ConfigureAwait(true);
    }

    // W10.6: refresh the executable-path gate after Settings saves.
    // Updates _hasExecutablePath, _currentExecutablePath, raises PropertyChanged
    // for the gated properties so the sidebar Start/Stop button enables/
    // disables immediately without requiring an app restart.
    // Marshal to UI dispatcher — SettingsViewModel.SaveAsync calls this from
    // the awaited continuation which runs on the UI thread, but the path
    // may also be set from the constructor or a non-UI thread.
    //
    // W10.7: bump _initGeneration BEFORE the UI update so an in-flight
    // InitializeAsync sees the stale generation check and bails out,
    // keeping the user's explicit selection over the persisted fallback.
    public string? ExecutablePath => _currentExecutablePath;

    public void SetExecutablePath(string? path)
    {
        Interlocked.Increment(ref _initGeneration);
        Raise(() =>
        {
            _currentExecutablePath = string.IsNullOrWhiteSpace(path) ? null : path;
            _hasExecutablePath = _currentExecutablePath != null;
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(CanStop));
            RaisePropertyChanged(nameof(CanInteract));
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(LifecycleTooltip));
            _updateSnapshot = CaptureUpdateSnapshot();
        });
    }

    // W10.7: load the persisted executable path off the UI thread, then
    // push it through SetExecutablePath so the same gated-state path runs.
    // MainWindow.OnActivated kicks this once on app launch; the
    // _initGeneration guard makes a concurrent Settings save (which bumps
    // generation inside SetExecutablePath) win over this persisted read.
    //
    // W10.7 review-fix #1: re-validate the persisted binary with the
    // TorrServerBinaryManager version probe. If the file was moved,
    // deleted, or replaced with a non-TorrServer binary between sessions,
    // drop _hasExecutablePath so Start is disabled. The store path is
    // NOT cleared — the user's prior valid selection may be restored
    // (e.g. external drive reconnected).
    public async Task InitializeAsync()
    {
        var generation = Interlocked.Increment(ref _initGeneration);
        try
        {
            if (_appSettingsStore is null) return;
            var persisted = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_appSettingsStore).ConfigureAwait(true);
            if (Volatile.Read(ref _initGeneration) != generation) return; // stale

            string? gatedPath = persisted;
            if (!string.IsNullOrWhiteSpace(persisted))
            {
                try
                {
                    var probed = await _binaryManager.GetInstalledVersionAsync(persisted).ConfigureAwait(true);
                    if (Volatile.Read(ref _initGeneration) != generation) return; // stale
                    if (probed is null) gatedPath = null;
                }
                catch
                {
                    // Probe failure is non-fatal at startup; gate Start off.
                    gatedPath = null;
                }
            }
            SetExecutablePath(gatedPath);
        }
        catch
        {
            // Corrupt/missing settings: keep _hasExecutablePath = false.
        }
    }

    private void StartLoop()
    {
        _loop = Task.Run(async () =>
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                try { await ProbeAsync(_shutdownCts.Token).ConfigureAwait(false); }
                catch { /* loop continues; ProbeAsync itself catches */ }
                try { await Task.Delay(ProbeInterval, _shutdownCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        });

        _speedLoop = Task.Run(async () =>
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                try { await SampleSpeedAsync(_shutdownCts.Token).ConfigureAwait(false); }
                catch { /* SampleSpeedAsync handles its own errors */ }
                try { await Task.Delay(SpeedInterval, _shutdownCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        });
    }

    /// <summary>
    /// One <c>/stat</c> sample: <c>speed = (bytes - previousBytes) / elapsed</c>
    /// with Swift's <c>max(0, …)</c> and 0.1 s minimum interval. The first
    /// sample, a failed fetch, a counter reset (TorrServer restart) and a
    /// wrapped/overflowed delta all yield 0 for that tick; a failed fetch
    /// also drops the baseline so the next success starts fresh, exactly
    /// like <c>TorrServerSpeedMonitor</c> clearing <c>previousSample</c>.
    /// </summary>
    private async Task SampleSpeedAsync(CancellationToken ct)
    {
        long? bytes;
        try
        {
            bytes = await _client.GetStatReadDataBytesAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            bytes = null;
        }

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        double speed = 0;
        if (bytes is long current && _lastReadBytes is long previous)
        {
            var seconds = Math.Max(
                (now - _lastSampleTicks) / (double)System.Diagnostics.Stopwatch.Frequency,
                0.1);
            speed = Math.Max(0, (current - previous) / seconds);
        }

        if (bytes is long sampled)
        {
            _lastReadBytes = sampled;
            _lastSampleTicks = now;
        }
        else
        {
            _lastReadBytes = null;
        }

        if (Status == TorrServerHealthState.Healthy)
        {
            lock (_speedSamplesGate)
            {
                _speedSamples.Enqueue(Math.Max(0, speed));
                while (_speedSamples.Count > SpeedSampleCapacity) _speedSamples.Dequeue();
            }
            RaisePropertyChanged(nameof(SpeedSamples));
        }

        _lastSpeedBytesPerSecond = speed;
        _speedText = FormatSpeed(speed);
        RaisePropertyChanged(nameof(SpeedText));
    }

    private void OnSpeedDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _speedText = FormatSpeed(_lastSpeedBytesPerSecond);
        RaisePropertyChanged(nameof(SpeedText));
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        var version = Interlocked.Increment(ref _probeVersion);
        try
        {
            await _client.CheckHealthAsync(ct).ConfigureAwait(false);
            if (Volatile.Read(ref _probeVersion) != version) return; // stale
            _connectionIssue = false;
            LastError = null;
            Status = TorrServerHealthState.Healthy;

            // W10.5: detect external TorrServer. If /echo OK but manager doesn't own
            // a process, the endpoint is served by something we don't manage.
            if (_processManager.IsRunning)
            {
                _lifecycleKind = TorrServerLifecycleKind.Running;
            }
            else
            {
                _lifecycleKind = TorrServerLifecycleKind.ExternalRunning;
                // W10.6: do NOT touch _hasExecutablePath here. The path is owned
                // by SetExecutablePath and persists across probe ticks. Resetting
                // it every 15 s would undo a Settings save while the user's
                // external TorrServer is serving the endpoint.
            }
            RaisePropertyChanged(nameof(LifecycleKind));
            RaisePropertyChanged(nameof(IsConnectionIssue));
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(LifecycleGlyph));
            RaisePropertyChanged(nameof(LifecycleTooltip));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(CanStop));
            RaisePropertyChanged(nameof(CanInteract));
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(ActiveBrush));
            _updateSnapshot = CaptureUpdateSnapshot();

            // macOS materialCount comes from the library and survives a
            // failed refresh, so the cell keeps its last sampled value.
            // Speed is NOT derived here: SampleSpeedAsync owns SpeedText
            // from the /stat counter delta (macOS TorrServerSpeedMonitor).
            try
            {
                var list = await _client.ListTorrentsAsync(ct).ConfigureAwait(false);
                if (Volatile.Read(ref _probeVersion) != version) return; // stale
                _materialsCountText = list.Count.ToString("N0", CultureInfo.CurrentCulture);
                RaisePropertyChanged(nameof(MaterialsCountText));
                RaisePropertyChanged(nameof(MaterialsTooltip));
            }
            catch
            {
                // Keep the last count.
            }
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _probeVersion) != version) return; // stale
            LastError = ex.Message;
            _connectionIssue = _lifecycleKind != TorrServerLifecycleKind.Error && _processManager.IsRunning;
            Status = TorrServerHealthState.Unreachable;

            // W10.5 + TSB-2: unreachable -> Stopped (or Error if the manager
            // already published a Failed), but a process the manager still owns
            // stays Running with a connection issue, matching macOS
            // handleServerConnectionIssue (AppDelegate+Monitoring.swift:125-139).
            // Probe-side health check does not own the lifecycle error string;
            // the OnProcessManagerStateChanged handler sets _lifecycleKind =
            // Error on a Failed state.
            if (_lifecycleKind != TorrServerLifecycleKind.Error)
            {
                _lifecycleKind = _processManager.IsRunning
                    ? TorrServerLifecycleKind.Running
                    : TorrServerLifecycleKind.Stopped;
            }
            // W10.28-rf1: macOS clears speedHistory when the server stops
            // (updateSpeedMonitor, AppDelegate+Monitoring.swift:146-166); a
            // managed server that merely lost its probe keeps its history.
            if (!_processManager.IsRunning) ClearSpeedSamples();
            RaisePropertyChanged(nameof(LifecycleKind));
            RaisePropertyChanged(nameof(IsConnectionIssue));
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(LifecycleGlyph));
            RaisePropertyChanged(nameof(LifecycleTooltip));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(CanStop));
            RaisePropertyChanged(nameof(CanInteract));
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(ActiveBrush));
            _updateSnapshot = CaptureUpdateSnapshot();
        }
    }

    // PM-011: shared formatter mirrors SpeedFormatter (TransferFormatting.swift).
    private static string FormatSpeed(double bytesPerSecond) =>
        TorrServe.Windows.Settings.SpeedFormatter.Format(
            bytesPerSecond, TorrServe.Windows.Settings.SpeedDisplaySettings.Current);

    // W10.5: lifecycle start. Called from TorrServerStatusView.xaml.cs
    // OnLifecycleButtonClick when LifecycleKind == Stopped and
    // CanStart is true. Guarded by CanStart (which includes the
    // _hasExecutablePath precondition). The actual
    // TorrServerProcessManager.Start call is synchronous (file I/O + Win32
    // CreateProcess) so we hop to the threadpool only to avoid blocking the
    // UI dispatcher while the child spins up.
    public async Task StartLifecycleAsync()
    {
        if (!CanStart) return;
        _isLifecycleBusy = true;
        RaisePropertyChanged(nameof(IsLifecycleBusy));
        RaisePropertyChanged(nameof(CanStart));
        RaisePropertyChanged(nameof(CanStop));
        RaisePropertyChanged(nameof(CanInteract));
        RaisePropertyChanged(nameof(ShowProgressRing));
        RaisePropertyChanged(nameof(ShowButtonGlyph));
        RaisePropertyChanged(nameof(CanInstallUpdate));
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(SidebarStatusText));
        RaisePropertyChanged(nameof(SidebarTooltip));
        RaisePropertyChanged(nameof(StatusKind));
        RaisePropertyChanged(nameof(ActiveBrush));
        _updateSnapshot = CaptureUpdateSnapshot();
        try
        {
            // W10.6: persisted path is the value seeded in the ctor (or set
            // via SetExecutablePath from Settings). Start is synchronous
            // (env-var expand + File.Exists + .exe ext + Win32 CreateProcess);
            // hop to the threadpool so the UI dispatcher is not blocked
            // while the child spins up.
            var path = _currentExecutablePath
                ?? throw new InvalidOperationException("No TorrServer executable path is configured.");
            await Task.Run(() => _processManager.Start(path), _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            _lifecycleError = ex.Message;
            _lifecycleKind = TorrServerLifecycleKind.Error;
            RaisePropertyChanged(nameof(LifecycleKind));
            RaisePropertyChanged(nameof(LifecycleTooltip));
            RaisePropertyChanged(nameof(LifecycleGlyph));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(CanStop));
            RaisePropertyChanged(nameof(CanInteract));
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(ActiveBrush));
            _updateSnapshot = CaptureUpdateSnapshot();
        }
        finally
        {
            _isLifecycleBusy = false;
            RaisePropertyChanged(nameof(IsLifecycleBusy));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(CanStop));
            RaisePropertyChanged(nameof(CanInteract));
            RaisePropertyChanged(nameof(ShowProgressRing));
            RaisePropertyChanged(nameof(ShowButtonGlyph));
            RaisePropertyChanged(nameof(CanInstallUpdate));
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(ActiveBrush));
            _updateSnapshot = CaptureUpdateSnapshot();
        }
    }

    // W10.5: lifecycle stop. Called from OnLifecycleButtonClick when
    // LifecycleKind == Running and CanStop is true. The
    // TorrServerProcessManager owns the bounded kill + 3s grace wait.
    public async Task StopLifecycleAsync()
    {
        if (!CanStop) return;
        _isLifecycleBusy = true;
        RaisePropertyChanged(nameof(IsLifecycleBusy));
        RaisePropertyChanged(nameof(CanStart));
        RaisePropertyChanged(nameof(CanStop));
        RaisePropertyChanged(nameof(CanInteract));
        RaisePropertyChanged(nameof(ShowProgressRing));
        RaisePropertyChanged(nameof(ShowButtonGlyph));
        RaisePropertyChanged(nameof(CanInstallUpdate));
        RaisePropertyChanged(nameof(StatusText));
        RaisePropertyChanged(nameof(SidebarStatusText));
        RaisePropertyChanged(nameof(SidebarTooltip));
        RaisePropertyChanged(nameof(StatusKind));
        RaisePropertyChanged(nameof(ActiveBrush));
        _updateSnapshot = CaptureUpdateSnapshot();
        try
        {
            await _processManager.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _lifecycleError = ex.Message;
            _lifecycleKind = TorrServerLifecycleKind.Error;
            RaisePropertyChanged(nameof(LifecycleKind));
            RaisePropertyChanged(nameof(LifecycleTooltip));
            RaisePropertyChanged(nameof(LifecycleGlyph));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(CanStop));
            RaisePropertyChanged(nameof(CanInteract));
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(StatusTooltip));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(ActiveBrush));
            _updateSnapshot = CaptureUpdateSnapshot();
        }
        finally
        {
            _isLifecycleBusy = false;
            RaisePropertyChanged(nameof(IsLifecycleBusy));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(CanStop));
            RaisePropertyChanged(nameof(CanInteract));
            RaisePropertyChanged(nameof(ShowProgressRing));
            RaisePropertyChanged(nameof(ShowButtonGlyph));
            RaisePropertyChanged(nameof(CanInstallUpdate));
            RaisePropertyChanged(nameof(StatusText));
            RaisePropertyChanged(nameof(SidebarStatusText));
            RaisePropertyChanged(nameof(SidebarTooltip));
            RaisePropertyChanged(nameof(StatusKind));
            RaisePropertyChanged(nameof(ActiveBrush));
            _updateSnapshot = CaptureUpdateSnapshot();
        }
    }

    // W10.5: handle TorrServerProcessManager.StateChanged. Fires under
    // manager's _sync lock on the same thread that called Start / Stop /
    // Dispose; we marshal to UI before mutating _lifecycleKind or raising
    // PropertyChanged so x:Bind can read on its UI thread.
    private void OnProcessManagerStateChanged(object? sender, TorrServe.Windows.Services.TorrServerProcessState e)
    {
        Raise(() =>
        {
            var newKind = e.Status switch
            {
                TorrServe.Windows.Services.TorrServerProcessStatus.Running => TorrServerLifecycleKind.Running,
                TorrServe.Windows.Services.TorrServerProcessStatus.Stopped => TorrServerLifecycleKind.Stopped,
                TorrServe.Windows.Services.TorrServerProcessStatus.Stopping => TorrServerLifecycleKind.Stopped,  // treat as Stopped for UI; busy flag handles spinner
                TorrServe.Windows.Services.TorrServerProcessStatus.Failed => TorrServerLifecycleKind.Error,
                _ => TorrServerLifecycleKind.Stopped,
            };
            if (newKind != _lifecycleKind)
            {
                _lifecycleKind = newKind;
                if (newKind == TorrServerLifecycleKind.Error) _lifecycleError = e.Error;
                if (newKind is TorrServerLifecycleKind.Stopped or TorrServerLifecycleKind.Error) ClearSpeedSamples();
                RaisePropertyChanged(nameof(LifecycleKind));
                RaisePropertyChanged(nameof(LifecycleGlyph));
                RaisePropertyChanged(nameof(LifecycleTooltip));
                RaisePropertyChanged(nameof(CanStart));
                RaisePropertyChanged(nameof(CanStop));
                RaisePropertyChanged(nameof(CanInteract));
                RaisePropertyChanged(nameof(StatusText));
                RaisePropertyChanged(nameof(StatusTooltip));
                RaisePropertyChanged(nameof(SidebarStatusText));
                RaisePropertyChanged(nameof(SidebarTooltip));
                RaisePropertyChanged(nameof(StatusKind));
                RaisePropertyChanged(nameof(ActiveBrush));
                _updateSnapshot = CaptureUpdateSnapshot();
            }
        });
    }

    private void Raise(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // W10.5: unsubscribe BEFORE cancelling the probe CTS. The probe loop
        // owns the only other handler of StateChanged; on a clean Dispose
        // it has already exited (the CTS cancel caused Task.Delay to throw
        // OperationCanceledException) so removing the handler here is just
        // defensive against a final raise from the manager's Dispose path.
        _processManager.StateChanged -= OnProcessManagerStateChanged;
        _settings.PropertyChanged -= OnSettingsPropertyChanged;
        _settings.TorrServerExecutableChanged -= OnTorrServerExecutableChanged;
        TorrServe.Windows.Settings.AppLanguageSettings.Changed -= OnAppLanguageChanged;
        TorrServe.Windows.Settings.SpeedDisplaySettings.Changed -= OnSpeedDisplaySettingsChanged;
        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        _shutdownCts.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void RaisePropertyChanged([CallerMemberName] string? name = null)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        else
            _dispatcher.TryEnqueue(() =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)));
    }
}

public enum TorrServerHealthState { Checking, Healthy, Unreachable }

// SP-68: typed lifecycle state (mirrors TorrServerProcessStatus plus the
// external-running and error states the sidebar/tray track).
public enum TorrServerLifecycleKind { Stopped, Running, ExternalRunning, Error }

// SP-68: macOS MainStatusKind parity (Core/Presentation/MainStatusKind.swift).
public enum TorrServerStatusKind { Stopped, Running, Working, Failed }
