using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// PM-023: controller orchestration tests using fake binary manager, process
/// controller and TorrServer client. Simulation never downloads, touches the
/// process or writes settings; a real failure rolls back to the previous
/// executable without overwriting the persisted path.
/// </summary>
public sealed class TorrServerDowngradeControllerTests
{
    private static readonly TorrServerDowngradeRelease Target = new("MatriX.140", "MatriX.140");

    [Fact]
    public async Task Simulated_ReportsPlan_WithoutDownloadProcessOrSettingsChanges()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        var downloadedPath = dir.Combine("torrserver-140.exe");
        File.WriteAllText(installedPath, "stub");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: true);
        var client = new FakeServer(process);
        var manager = new FakeBinaryManager
        {
            DownloadHandler = (_, _) => Task.FromResult(downloadedPath),
        };
        var controller = new TorrServerDowngradeController(manager, process, client, store);

        var outcome = await controller.ExecuteAsync(
            installedPath, Target, [Target], simulated: true);

        Assert.Equal(TorrServerDowngradeStatus.Simulated, outcome.Status);
        Assert.True(outcome.Simulated);
        Assert.Equal("MatriX.150", outcome.InstalledVersion);
        Assert.Equal("MatriX.140", outcome.TargetVersion);
        Assert.Equal(0, manager.DownloadCalls);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.Equal(installedPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Contains(TorrServerDowngradeStep.DownloadAndVerify, outcome.Steps);
        Assert.Contains(TorrServerDowngradeStep.StopServer, outcome.Steps);
        Assert.Contains(TorrServerDowngradeStep.StartAndHealthCheck, outcome.Steps);
    }

    [Fact]
    public async Task Real_WithRunningServer_StopsStartsAndPersistsNewPath()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        var downloadedPath = dir.Combine("torrserver-140.exe");
        File.WriteAllText(installedPath, "stub");
        File.WriteAllText(downloadedPath, "older");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: true);
        var manager = new FakeBinaryManager
        {
            DownloadHandler = (_, _) => Task.FromResult(downloadedPath),
        };
        var controller = new TorrServerDowngradeController(manager, process, new FakeServer(process), store);

        var outcome = await controller.ExecuteAsync(
            installedPath, Target, [Target], simulated: false);

        Assert.Equal(TorrServerDowngradeStatus.Installed, outcome.Status);
        Assert.False(outcome.Simulated);
        Assert.Equal(1, manager.DownloadCalls);
        Assert.Equal(downloadedPath, outcome.InstalledExecutablePath);
        Assert.Equal(downloadedPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Equal([downloadedPath], process.Started);
        Assert.Equal(1, process.StopCount);
        Assert.True(process.IsRunning);
        Assert.True(File.Exists(installedPath));
    }

    [Fact]
    public async Task Real_WithStoppedServer_DoesNotStopOrStartProcess_ButPersists()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        var downloadedPath = dir.Combine("torrserver-140.exe");
        File.WriteAllText(installedPath, "stub");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: false);
        var manager = new FakeBinaryManager
        {
            DownloadHandler = (_, _) => Task.FromResult(downloadedPath),
        };
        var controller = new TorrServerDowngradeController(manager, process, new FakeServer(process), store);

        var outcome = await controller.ExecuteAsync(
            installedPath, Target, [Target], simulated: false);

        Assert.Equal(TorrServerDowngradeStatus.Installed, outcome.Status);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.Equal(downloadedPath, await TorrServerBinarySettings.GetAsync(store));
    }

    [Fact]
    public async Task Real_FailedNewStart_RollsBackPrevious_AndKeepsPersistedPath()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        var downloadedPath = dir.Combine("torrserver-140.exe");
        File.WriteAllText(installedPath, "stub");
        File.WriteAllText(downloadedPath, "older");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: true)
        {
            ShouldStayRunning = path => !string.Equals(path, downloadedPath, StringComparison.OrdinalIgnoreCase),
        };
        var manager = new FakeBinaryManager
        {
            DownloadHandler = (_, _) => Task.FromResult(downloadedPath),
        };
        var controller = new TorrServerDowngradeController(manager, process, new FakeServer(process), store);

        var outcome = await controller.ExecuteAsync(
            installedPath, Target, [Target], simulated: false);

        Assert.Equal(TorrServerDowngradeStatus.Failed, outcome.Status);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Error));
        Assert.Equal([downloadedPath, installedPath], process.Started);
        Assert.Equal(2, process.StopCount);
        Assert.True(process.IsRunning);
        Assert.Equal(installedPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.True(File.Exists(installedPath));
        Assert.True(File.Exists(downloadedPath));
    }

    [Fact]
    public async Task Real_FailedHealthCheck_RollsBackPrevious_AndKeepsPersistedPath()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        var downloadedPath = dir.Combine("torrserver-140.exe");
        File.WriteAllText(installedPath, "stub");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: true);
        var server = new FakeServer(process)
        {
            Healthy = currentPath => !string.Equals(currentPath, downloadedPath, StringComparison.OrdinalIgnoreCase),
        };
        var manager = new FakeBinaryManager
        {
            DownloadHandler = (_, _) => Task.FromResult(downloadedPath),
        };
        var controller = new TorrServerDowngradeController(manager, process, server, store);

        var outcome = await controller.ExecuteAsync(
            installedPath, Target, [Target], simulated: false);

        Assert.Equal(TorrServerDowngradeStatus.Failed, outcome.Status);
        Assert.Equal([downloadedPath, installedPath], process.Started);
        Assert.Equal(installedPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.True(process.IsRunning);
        Assert.True(server.HealthCalls >= 1);
    }

    [Fact]
    public async Task Real_CancelledDuringDownload_MakesNoChanges()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        File.WriteAllText(installedPath, "stub");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: true);
        var manager = new FakeBinaryManager
        {
            DownloadHandler = (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("download should have been cancelled");
            },
        };
        var controller = new TorrServerDowngradeController(manager, process, new FakeServer(process), store);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var outcome = await controller.ExecuteAsync(
            installedPath, Target, [Target], simulated: false, progress: null, cancellationToken: cts.Token);

        Assert.Equal(TorrServerDowngradeStatus.Cancelled, outcome.Status);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.Equal(installedPath, await TorrServerBinarySettings.GetAsync(store));
    }

    [Fact]
    public async Task Real_InvalidTarget_IsRejectedBeforeDownloadOrProcess()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        File.WriteAllText(installedPath, "stub");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: true);
        var newer = new TorrServerDowngradeRelease("MatriX.160", "MatriX.160");
        var manager = new FakeBinaryManager
        {
            DownloadHandler = (_, _) => throw new InvalidOperationException("download must not run"),
        };
        var controller = new TorrServerDowngradeController(manager, process, new FakeServer(process), store);

        var outcome = await controller.ExecuteAsync(
            installedPath, newer, [newer], simulated: false);

        Assert.Equal(TorrServerDowngradeStatus.Rejected, outcome.Status);
        Assert.Equal(TorrServerDowngradeRejection.TargetNotOlder, outcome.Rejection);
        Assert.Equal(0, manager.DownloadCalls);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.Equal(installedPath, await TorrServerBinarySettings.GetAsync(store));
    }

    [Fact]
    public async Task Real_SelectionChangedDuringDownload_AbortsBeforeApply()
    {
        using var dir = new TempDirectory();
        var installedPath = dir.Combine("torrserver-current.exe");
        var otherPath = dir.Combine("torrserver-other.exe");
        var downloadedPath = dir.Combine("torrserver-140.exe");
        File.WriteAllText(installedPath, "stub");
        File.WriteAllText(otherPath, "other");
        var store = new FakeSettings();
        await TorrServerBinarySettings.SetAsync(store, installedPath);
        var process = new FakeProcessController(running: true);
        var manager = new FakeBinaryManager
        {
            DownloadHandler = async (_, _) =>
            {
                await TorrServerBinarySettings.SetAsync(store, otherPath);
                return downloadedPath;
            },
        };
        var controller = new TorrServerDowngradeController(manager, process, new FakeServer(process), store);

        var outcome = await controller.ExecuteAsync(
            installedPath, Target, [Target], simulated: false);

        Assert.Equal(TorrServerDowngradeStatus.Rejected, outcome.Status);
        Assert.Equal(TorrServerDowngradeRejection.SelectionChanged, outcome.Rejection);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.Equal(otherPath, await TorrServerBinarySettings.GetAsync(store));
    }

    [Fact]
    public async Task MissingExecutable_IsRejectedBeforeProbe()
    {
        using var dir = new TempDirectory();
        var missing = dir.Combine("missing-torrserver.exe");
        var store = new FakeSettings();
        var process = new FakeProcessController();
        var manager = new FakeBinaryManager();
        var controller = new TorrServerDowngradeController(manager, process, new FakeServer(process), store);

        var outcome = await controller.ExecuteAsync(missing, Target, [Target], simulated: false);

        Assert.Equal(TorrServerDowngradeStatus.Rejected, outcome.Status);
        Assert.Equal(TorrServerDowngradeRejection.MissingExecutable, outcome.Rejection);
        Assert.Equal(0, manager.ProbeCalls);
        Assert.Empty(process.Started);
    }

    private sealed class FakeSettings : IAppSettingsStore
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public ValueTask<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_values.TryGetValue(key, out var value) && value is T typed)
                return new ValueTask<T?>(typed);
            return new ValueTask<T?>(default(T));
        }

        public ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _values[key] = value;
            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _values.Remove(key);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeBinaryManager : ITorrServerBinaryManager
    {
        public TorrServerVersion? Installed { get; set; } = TorrServerVersion.Parse("MatriX.150");
        public int ProbeCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public Func<string, CancellationToken, Task<string>>? DownloadHandler { get; set; }

        public Task<TorrServerAvailableUpdate?> GetAvailableUpdateAsync(
            string installedExecutablePath, CancellationToken cancellationToken = default)
            => Task.FromResult<TorrServerAvailableUpdate?>(null);

        public Task<IReadOnlyList<TorrServerDowngradeRelease>> GetDowngradesAsync(
            string installedExecutablePath, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TorrServerDowngradeRelease>>([]);

        public Task<string> DownloadLatestAsync(
            IProgress<double>? progress = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> DownloadVersionAsync(
            string releaseTag, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            DownloadCalls++;
            return DownloadHandler!.Invoke(releaseTag, cancellationToken);
        }

        public Task<TorrServerVersion?> GetInstalledVersionAsync(
            string executablePath, CancellationToken cancellationToken = default)
        {
            ProbeCalls++;
            return Task.FromResult(Installed);
        }
    }

    private sealed class FakeProcessController : ITorrServerProcessController
    {
        private int _nextProcessId = 100;

        public FakeProcessController(bool running = false)
        {
            if (running)
            {
                IsRunning = true;
                ProcessId = _nextProcessId++;
                CurrentPath = "initial.exe";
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

    private sealed class FakeServer : ITorrServerClient
    {
        private readonly FakeProcessController _process;

        public FakeServer(FakeProcessController process) => _process = process;

        public Func<string?, bool> Healthy { get; set; } = _ => true;
        public int HealthCalls { get; private set; }

        public Task CheckHealthAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HealthCalls++;
            if (!Healthy(_process.CurrentPath))
                throw new InvalidOperationException("health check failed");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NativeTorrent>> ListTorrentsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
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
            => throw new NotSupportedException();
    }
}
