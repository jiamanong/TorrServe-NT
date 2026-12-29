using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using TorrServe.Windows.Services;
using TorrServe.Windows.Services.SystemTray;
using TorrServe.Windows.Settings;
using TorrServe.Windows.ViewModels;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// S2-DEF-01 regression tests: coalesced download progress, changed-only
/// status notifications, and a single visible-only tray/popover refresh owner.
/// </summary>
public sealed class S2Def01ProgressAndTrayTests
{
    private static readonly Uri Endpoint = new("http://localhost:8090");

    private sealed class CollectProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    private sealed class InlineSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { d(state); }
            finally { SetSynchronizationContext(previous); }
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    [Fact]
    public void Coalescer_Flood_IsBoundedMonotonicAndDeliversFinal()
    {
        var inner = new CollectProgress();
        long now = 0;
        var coalescer = new DownloadProgressCoalescer(
            inner, TimeSpan.FromMilliseconds(150), () => now);
        var millisecondTicks = System.Diagnostics.Stopwatch.Frequency / 1000;

        for (var i = 1; i <= 10_000; i++)
        {
            now += millisecondTicks; // 10 seconds total, 1 ms apart
            coalescer.Report(i / 10_000.0);
        }
        coalescer.Report(1.0);

        Assert.InRange(inner.Values.Count, 2, 10_000 / 150 + 3);
        Assert.Equal(1.0, inner.Values[^1]);
        for (var i = 1; i < inner.Values.Count; i++)
            Assert.True(inner.Values[i] > inner.Values[i - 1], "progress must be monotonic");
        Assert.Equal(inner.Values.Count, coalescer.EmittedCount);
    }

    [Fact]
    public void Coalescer_ReportsInsideInterval_FirstAndFinalStillDelivered()
    {
        var inner = new CollectProgress();
        long now = 0;
        var coalescer = new DownloadProgressCoalescer(
            inner, TimeSpan.FromMilliseconds(150), () => now);

        coalescer.Report(0.01); // first report emitted immediately
        for (var i = 2; i < 100; i++) coalescer.Report(i / 100.0); // same timestamp: dropped
        coalescer.Report(1.0); // final always delivered even inside the interval

        Assert.Equal([0.01, 1.0], inner.Values);
    }

    [Fact]
    public void Coalescer_NonMonotonicAndOutOfRange_ClampsAndIgnores()
    {
        var inner = new CollectProgress();
        long now = 0;
        var coalescer = new DownloadProgressCoalescer(
            inner, TimeSpan.FromMilliseconds(150), () => now);

        coalescer.Report(0.50);
        now += System.Diagnostics.Stopwatch.Frequency / 5;
        coalescer.Report(0.20); // regression: ignored
        now += System.Diagnostics.Stopwatch.Frequency / 5;
        coalescer.Report(0.60);
        now += System.Diagnostics.Stopwatch.Frequency / 5;
        coalescer.Report(double.NaN); // ignored
        now += System.Diagnostics.Stopwatch.Frequency / 5;
        coalescer.Report(1.50); // clamped to 1.0 final
        now += System.Diagnostics.Stopwatch.Frequency / 5;
        coalescer.Report(0.70); // ignored after final

        Assert.Equal([0.50, 0.60, 1.0], inner.Values);
    }

    [Fact]
    public void Coalescer_NullInner_IsNoOp()
    {
        var coalescer = new DownloadProgressCoalescer(null);
        coalescer.Report(0.5);
        coalescer.Report(1.0);
        Assert.Equal(0, coalescer.EmittedCount);
    }

    [Fact]
    public async Task UpdateProgressFlood_RaisesBoundedUpdatesAndCompletesAcrossStatusViewModel()
    {
        using var fixture = new StatusFixture();
        var vm = fixture.Vm;
        var status = fixture.Status;
        var oldContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineSyncContext());
        try
        {
            await vm.CheckForTorrServerUpdatesAsync();
            Assert.NotNull(vm.AvailableTorrServerUpdate);

            var progressValues = new List<double>();
            var vmRaises = new Dictionary<string, int>(StringComparer.Ordinal);
            var statusRaises = new Dictionary<string, int>(StringComparer.Ordinal);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is null) return;
                vmRaises[e.PropertyName] = vmRaises.GetValueOrDefault(e.PropertyName) + 1;
                if (e.PropertyName == nameof(SettingsViewModel.TorrServerUpdateProgress))
                    progressValues.Add(vm.TorrServerUpdateProgress);
            };
            status.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is null) return;
                statusRaises[e.PropertyName] = statusRaises.GetValueOrDefault(e.PropertyName) + 1;
            };

            fixture.Binary.DownloadLatestHandler = (progress, _) =>
            {
                if (progress is not null)
                {
                    for (var i = 1; i <= 5_000; i++) progress.Report(i / 5_000.0);
                    progress.Report(1.0);
                }
                return Task.FromResult(fixture.NewPath);
            };

            await vm.InstallAvailableTorrServerUpdateAsync();

            // 5,000 raw stream reports become at most 101 integer-percent updates.
            var activityRaises = vmRaises.GetValueOrDefault(nameof(SettingsViewModel.TorrServerUpdateActivity));
            var progressRaises = vmRaises.GetValueOrDefault(nameof(SettingsViewModel.TorrServerUpdateProgress));
            var textRaises = vmRaises.GetValueOrDefault(nameof(SettingsViewModel.TorrServerUpdateProgressText));
            Assert.InRange(activityRaises, 1, 105);
            Assert.InRange(progressRaises, 1, 101);
            // 101 percent strings plus Preparing/Installing/cleared text.
            Assert.InRange(textRaises, 1, 105);

            // Unchanged derived status properties are not re-raised per tick.
            Assert.InRange(statusRaises.GetValueOrDefault(nameof(TorrServerStatusViewModel.UpdateActivityProgress)), 1, 105);
            Assert.InRange(statusRaises.GetValueOrDefault(nameof(TorrServerStatusViewModel.StatusKind)), 0, 2);
            Assert.InRange(statusRaises.GetValueOrDefault(nameof(TorrServerStatusViewModel.ActiveBrush)), 0, 2);
            Assert.InRange(statusRaises.GetValueOrDefault(nameof(TorrServerStatusViewModel.CanStart)), 0, 2);
            Assert.InRange(statusRaises.GetValueOrDefault(nameof(TorrServerStatusViewModel.SidebarStatusText)), 0, 3);
            Assert.True(statusRaises.GetValueOrDefault(nameof(TorrServerStatusViewModel.ActiveBrush))
                        <= statusRaises.GetValueOrDefault(nameof(TorrServerStatusViewModel.StatusKind)) + 1);

            // Progress is monotonic until the final reset to zero.
            var monotonic = progressValues.TakeWhile(value => value > 0).ToList();
            for (var i = 1; i < monotonic.Count; i++)
                Assert.True(monotonic[i] > monotonic[i - 1], "UI progress notifications must be monotonic");

            // Completion state is delivered.
            Assert.Equal(fixture.NewPath, await TorrServerBinarySettings.GetAsync(fixture.Store));
            Assert.False(vm.IsInstallingTorrServerUpdate);
            Assert.Equal(0, vm.TorrServerUpdateProgress);
            Assert.Null(vm.AvailableTorrServerUpdate);
            Assert.True(vm.TorrServerUpdateActivity is null or { IsCompleted: true });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(oldContext);
        }
    }

    [Fact]
    public async Task UpdateProgressFlood_DownloadFailure_RestoresStateAndClearsActivity()
    {
        using var fixture = new StatusFixture();
        var vm = fixture.Vm;
        var oldContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineSyncContext());
        try
        {
            await vm.CheckForTorrServerUpdatesAsync();
            Assert.NotNull(vm.AvailableTorrServerUpdate);
            fixture.Binary.DownloadLatestHandler = (progress, _) =>
            {
                if (progress is not null)
                {
                    for (var i = 1; i <= 1_000; i++) progress.Report(i / 1_000.0);
                }
                throw new InvalidOperationException("synthetic download failure");
            };

            await vm.InstallAvailableTorrServerUpdateAsync();

            Assert.False(vm.IsInstallingTorrServerUpdate);
            Assert.Null(vm.TorrServerUpdateActivity);
            Assert.Equal(0, vm.TorrServerUpdateProgress);
            Assert.Equal(string.Empty, vm.TorrServerUpdateProgressText);
            Assert.NotNull(vm.AvailableTorrServerUpdate);
            Assert.Equal(fixture.OldPath, await TorrServerBinarySettings.GetAsync(fixture.Store));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(oldContext);
        }
    }

    [Fact]
    public void TrayDispatcher_HiddenWidget_RefreshesTrayOnceAndNeverWidget()
    {
        using var fixture = new StatusFixture();
        var queue = new Queue<Action>();
        var trayRefreshes = 0;
        var widgetRefreshes = 0;
        using var dispatcher = new SystemTrayRefreshDispatcher(
            fixture.Status, fixture.Vm, queue.Enqueue,
            () => trayRefreshes++, () => false, () => widgetRefreshes++);

        // One status change raises four status properties synchronously.
        fixture.Status.SetExecutablePath(fixture.OldPath);

        Assert.Single(queue);
        while (queue.Count > 0) queue.Dequeue()();
        Assert.Equal(1, trayRefreshes);
        Assert.Equal(0, widgetRefreshes);
    }

    [Fact]
    public void TrayDispatcher_VisibleWidget_SingleRefreshPerStatusBurst()
    {
        using var fixture = new StatusFixture();
        var queue = new Queue<Action>();
        var trayRefreshes = 0;
        var widgetRefreshes = 0;
        var visible = true;
        using var dispatcher = new SystemTrayRefreshDispatcher(
            fixture.Status, fixture.Vm, queue.Enqueue,
            () => trayRefreshes++, () => visible, () => widgetRefreshes++);

        fixture.Status.SetExecutablePath(fixture.OldPath);

        Assert.Single(queue);
        while (queue.Count > 0) queue.Dequeue()();
        Assert.Equal(1, trayRefreshes);
        Assert.Equal(1, widgetRefreshes);

        // A storm of direct status events still coalesces to one refresh.
        for (var i = 0; i < 100; i++)
            dispatcher.OnStatusPropertyChanged(fixture.Status, new System.ComponentModel.PropertyChangedEventArgs("Any"));
        Assert.Single(queue);
        while (queue.Count > 0) queue.Dequeue()();
        Assert.Equal(2, trayRefreshes);
        Assert.Equal(2, widgetRefreshes);

        // Hidden popover refreshes the icon only.
        visible = false;
        dispatcher.OnStatusPropertyChanged(fixture.Status, new System.ComponentModel.PropertyChangedEventArgs("Any"));
        while (queue.Count > 0) queue.Dequeue()();
        Assert.Equal(3, trayRefreshes);
        Assert.Equal(2, widgetRefreshes);
    }

    [Fact]
    public void TrayDispatcher_SettingsEvents_FilterUpdateProperties()
    {
        using var fixture = new StatusFixture();
        var queue = new Queue<Action>();
        var trayRefreshes = 0;
        var widgetRefreshes = 0;
        using var dispatcher = new SystemTrayRefreshDispatcher(
            fixture.Status, fixture.Vm, queue.Enqueue,
            () => trayRefreshes++, () => true, () => widgetRefreshes++);

        dispatcher.OnSettingsPropertyChanged(fixture.Vm,
            new System.ComponentModel.PropertyChangedEventArgs(nameof(SettingsViewModel.AutoUpdateTorrServer)));
        Assert.Empty(queue);

        foreach (var name in new[]
        {
            nameof(SettingsViewModel.UpdatesInstalledVersion),
            nameof(SettingsViewModel.AvailableTorrServerUpdate),
            nameof(SettingsViewModel.TorrServerUpdateActivity),
            nameof(SettingsViewModel.IsCheckingForTorrServerUpdates),
            nameof(SettingsViewModel.IsInstallingTorrServerUpdate),
        })
        {
            dispatcher.OnSettingsPropertyChanged(fixture.Vm,
                new System.ComponentModel.PropertyChangedEventArgs(name));
        }

        Assert.Single(queue);
        while (queue.Count > 0) queue.Dequeue()();
        Assert.Equal(1, trayRefreshes);
        Assert.Equal(1, widgetRefreshes);
    }

    [Fact]
    public void TrayDispatcher_Dispose_StopsRefreshing()
    {
        using var fixture = new StatusFixture();
        var queue = new Queue<Action>();
        var trayRefreshes = 0;
        var dispatcher = new SystemTrayRefreshDispatcher(
            fixture.Status, fixture.Vm, queue.Enqueue,
            () => trayRefreshes++, () => true, () => { });

        dispatcher.OnStatusPropertyChanged(fixture.Status, new System.ComponentModel.PropertyChangedEventArgs("Any"));
        dispatcher.Dispose();
        while (queue.Count > 0) queue.Dequeue()();

        Assert.Equal(0, trayRefreshes);

        fixture.Status.SetExecutablePath(fixture.OldPath);
        Assert.Empty(queue);
    }

    private sealed class StatusFixture : IDisposable
    {
        private readonly TempDirectory _dir = new();
        private readonly TorrServerProcessManager _statusProcess = new();
        private readonly TorrServerBinaryManager _statusBinary = new(new HttpClient());
        private readonly BlockingStatusClient _statusClient;

        public StatusFixture()
        {
            OldPath = WriteStub("torrserver-old.exe");
            NewPath = WriteStub("torrserver-new.exe");
            Store = new JsonAppSettingsStore(_dir.Combine("settings.json"));
            TorrServerBinarySettings.SetAsync(Store, OldPath).AsTask().GetAwaiter().GetResult();
            Binary = new FloodBinaryManager();
            Process = new FakeProcessController(running: false, initialPath: OldPath);
            Client = new SettingsFakeClient(Process);
            Vm = new SettingsViewModel(Store, Endpoint, null, Client, Process, Binary);
            _statusClient = new BlockingStatusClient();
            Status = new TorrServerStatusViewModel(_statusClient, _statusProcess, Store, _statusBinary, Vm);
            Status.SetExecutablePath(OldPath);
        }

        public string OldPath { get; }
        public string NewPath { get; }
        public JsonAppSettingsStore Store { get; }
        public FloodBinaryManager Binary { get; }
        public FakeProcessController Process { get; }
        public SettingsFakeClient Client { get; }
        public SettingsViewModel Vm { get; }
        public TorrServerStatusViewModel Status { get; }

        private string WriteStub(string name)
        {
            var path = _dir.Combine(name);
            File.WriteAllText(path, "stub");
            return path;
        }

        public void Dispose()
        {
            Status.Dispose();
            _statusProcess.Dispose();
            _dir.Dispose();
        }
    }

    private sealed class FloodBinaryManager : ITorrServerBinaryManager
    {
        public int DownloadLatestCalls { get; private set; }
        public Func<IProgress<double>?, CancellationToken, Task<string>> DownloadLatestHandler { get; set; }
            = (_, _) => Task.FromResult("latest.exe");
        public Func<IProgress<double>?, CancellationToken, Task<string>> DownloadVersionHandler { get; set; }
            = (_, _) => Task.FromResult("older.exe");
        public Func<string, TorrServerVersion?> InstalledVersion { get; set; }
            = _ => TorrServerVersion.Parse("MatriX.150");

        public Task<TorrServerAvailableUpdate?> GetAvailableUpdateAsync(string installedExecutablePath, CancellationToken cancellationToken = default)
            => Task.FromResult<TorrServerAvailableUpdate?>(
                new TorrServerAvailableUpdate("MatriX.150", "MatriX.160", new Uri("https://example.test/release")));

        public Task<IReadOnlyList<TorrServerDowngradeRelease>> GetDowngradesAsync(string installedExecutablePath, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([]);

        public Task<string> DownloadLatestAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            DownloadLatestCalls++;
            return DownloadLatestHandler(progress, cancellationToken);
        }

        public Task<string> DownloadVersionAsync(string releaseTag, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
            => DownloadVersionHandler(progress, cancellationToken);

        public Task<TorrServerVersion?> GetInstalledVersionAsync(string executablePath, CancellationToken cancellationToken = default)
            => Task.FromResult(InstalledVersion(executablePath));
    }

    private sealed class FakeProcessController : ITorrServerProcessController
    {
        public FakeProcessController(bool running, string initialPath)
        {
            if (running)
            {
                IsRunning = true;
                ProcessId = 1;
                CurrentPath = initialPath;
            }
        }

        public bool IsRunning { get; private set; }
        public int? ProcessId { get; private set; }
        public string? CurrentPath { get; private set; }

        public void Start(string executablePath)
        {
            CurrentPath = executablePath;
            IsRunning = true;
            ProcessId = 2;
        }

        public Task StopAsync(TimeSpan? gracefulWait = null, CancellationToken cancellationToken = default)
        {
            IsRunning = false;
            ProcessId = null;
            CurrentPath = null;
            return Task.CompletedTask;
        }
    }

    private sealed class SettingsFakeClient : ITorrServerClient
    {
        private readonly FakeProcessController _process;

        public SettingsFakeClient(FakeProcessController process) => _process = process;

        public Task CheckHealthAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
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
        public Uri? GetStreamUri(NativeTorrent torrent, TorrentFile file) => throw new NotSupportedException();
        public Task<Stream> OpenStreamAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task PreloadAsync(string torrentHash, int fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<TorrentViewedFile>> GetViewedFilesAsync(string torrentHash, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<long?> GetStatReadDataBytesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);
    }

    // Keeps the status probe and speed loops pending so background notifications
    // cannot race the deterministic event counts.
    private sealed class BlockingStatusClient : ITorrServerClient
    {
        public Task CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.Delay(Timeout.Infinite, cancellationToken);
        public async Task<long?> GetStatReadDataBytesAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return null;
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
        public Uri? GetStreamUri(NativeTorrent torrent, TorrentFile file) => throw new NotSupportedException();
        public Task<Stream> OpenStreamAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task PreloadAsync(string torrentHash, int fileId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<TorrentViewedFile>> GetViewedFilesAsync(string torrentHash, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
