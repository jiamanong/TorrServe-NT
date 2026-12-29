using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// PM-006/PM-022: coordinator process lifecycle tests with a fake process
/// controller and TorrServer client: no stop when stopped, stop/start/health
/// when running, restore previous on start or health failure, and restore on
/// cancellation with a non-cancelled token.
/// </summary>
public sealed class TorrServerUpdateCoordinatorTests
{
    [Fact]
    public async Task Install_WhenServerNotRunning_OnlySelectsExecutable()
    {
        var process = new FakeProcessController(running: false);
        var server = new FakeServer(process);
        var selected = new List<string>();

        await new TorrServerUpdateCoordinator(process, server)
            .InstallAsync("new.exe", "old.exe", serverWasRunning: false, selected.Add);

        Assert.Equal(["new.exe"], selected);
        Assert.Empty(process.Started);
        Assert.Equal(0, process.StopCount);
        Assert.Equal(0, server.HealthCalls);
    }

    [Fact]
    public async Task Install_WhenServerRunning_StopsSelectsStartsAndChecksHealth()
    {
        var process = new FakeProcessController(running: true);
        var server = new FakeServer(process);
        var selected = new List<string>();

        await new TorrServerUpdateCoordinator(process, server)
            .InstallAsync("new.exe", "old.exe", serverWasRunning: true, selected.Add);

        Assert.Equal(["new.exe"], selected);
        Assert.Equal(["new.exe"], process.Started);
        Assert.Equal(1, process.StopCount);
        Assert.True(process.IsRunning);
        Assert.Equal("new.exe", process.CurrentPath);
        Assert.True(server.HealthCalls >= 1);
    }

    [Fact]
    public async Task Install_HealthTimeoutOnNewVersion_RestoresPreviousAndThrowsStartFailed()
    {
        var process = new FakeProcessController(running: true);
        var server = new FakeServer(process)
        {
            Healthy = path => !string.Equals(path, "new.exe", StringComparison.OrdinalIgnoreCase),
        };
        var selected = new List<string>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TorrServerUpdateCoordinator(process, server, readinessTimeout: TimeSpan.FromMilliseconds(150))
                .InstallAsync("new.exe", "old.exe", serverWasRunning: true, selected.Add));

        Assert.IsType<TimeoutException>(error.InnerException);
        Assert.Equal(["new.exe", "old.exe"], selected);
        Assert.Equal(["new.exe", "old.exe"], process.Started);
        Assert.Equal(2, process.StopCount);
        Assert.True(process.IsRunning);
        Assert.Equal("old.exe", process.CurrentPath);
    }

    [Fact]
    public async Task Install_WhenBothNewAndPreviousFail_ThrowsRestoreFailed()
    {
        var process = new FakeProcessController(running: true)
        {
            ShouldStayRunning = _ => false,
        };
        var server = new FakeServer(process);
        var selected = new List<string>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TorrServerUpdateCoordinator(process, server)
                .InstallAsync("new.exe", "old.exe", serverWasRunning: true, selected.Add));

        var aggregate = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.Equal(["new.exe", "old.exe"], selected);
        Assert.Equal(["new.exe", "old.exe"], process.Started);
        Assert.Equal(2, process.StopCount);
        Assert.False(process.IsRunning);
    }

    [Fact]
    public async Task Install_CancelledDuringReadiness_RestoresPreviousWithNonCancelledToken()
    {
        var process = new FakeProcessController(running: true);
        var server = new FakeServer(process)
        {
            Healthy = path => !string.Equals(path, "new.exe", StringComparison.OrdinalIgnoreCase),
        };
        var selected = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TorrServerUpdateCoordinator(process, server, readinessTimeout: TimeSpan.FromSeconds(5))
                .InstallAsync("new.exe", "old.exe", serverWasRunning: true, selected.Add, cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(["new.exe", "old.exe"], selected);
        Assert.True(process.IsRunning);
        Assert.Equal("old.exe", process.CurrentPath);
    }

    private sealed class FakeProcessController : ITorrServerProcessController
    {
        private int _nextProcessId = 200;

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
                throw new HttpRequestException("health probe failed");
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
