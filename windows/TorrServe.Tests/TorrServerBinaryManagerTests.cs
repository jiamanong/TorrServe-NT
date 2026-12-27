using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// F-07: GetInstalledVersionAsync must return null on a hung --version probe
/// (TimeoutException), must keep propagating caller cancellation, and must not
/// regress the ordinary success/failure paths. The stub "executable" is a
/// per-test .bat in an isolated temp directory, so no real TorrServer binary
/// or network is involved.
/// </summary>
public sealed class TorrServerBinaryManagerTests
{
    private static TorrServerBinaryManager CreateManager(TempDirectory dir)
        => new(new HttpClient(), dir.Combine("versions"));

    [Fact]
    public async Task GetInstalledVersionAsync_ParsesMatrixVersionFromStub()
    {
        using var dir = new TempDirectory();
        var stub = dir.Combine("torrserver-matryx.bat");
        File.WriteAllText(stub, "@echo off\r\necho MatriX.135.0\r\n");

        var version = await CreateManager(dir).GetInstalledVersionAsync(stub);

        Assert.NotNull(version);
        Assert.Equal("MatriX.135.0", version!.DisplayName);
    }

    [Fact]
    public async Task GetInstalledVersionAsync_ReturnsNullWhenMissing()
    {
        using var dir = new TempDirectory();

        var version = await CreateManager(dir).GetInstalledVersionAsync(dir.Combine("missing.exe"));

        Assert.Null(version);
    }

    [Fact]
    public async Task GetInstalledVersionAsync_ReturnsNullForUnstartableExecutable()
    {
        using var dir = new TempDirectory();
        var broken = dir.Combine("broken.exe");
        File.WriteAllText(broken, "this is not a PE image");

        var version = await CreateManager(dir).GetInstalledVersionAsync(broken);

        Assert.Null(version);
    }

    [Fact]
    public async Task GetInstalledVersionAsync_ReturnsNullWhenProbeTimesOut()
    {
        using var dir = new TempDirectory();
        var stub = dir.Combine("hanging-torrserver.bat");
        File.WriteAllText(stub, HangingStubScript + "echo MatriX.999.0\r\n");

        var stopwatch = Stopwatch.StartNew();
        var version = await CreateManager(dir).GetInstalledVersionAsync(stub);
        stopwatch.Stop();

        Assert.Null(version);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(4),
            $"Expected the 5 s probe timeout, returned after {stopwatch.Elapsed}.");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30),
            $"Timeout path took unexpectedly long: {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task GetInstalledVersionAsync_PropagatesCallerCancellation()
    {
        using var dir = new TempDirectory();
        var stub = dir.Combine("hanging-torrserver.bat");
        File.WriteAllText(stub, HangingStubScript);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateManager(dir).GetInstalledVersionAsync(stub, cts.Token));
    }

    // Deterministic 9 s delay without network/console input: the 5 s probe
    // timeout always fires first and kills the whole process tree.
    private const string HangingStubScript =
        "@echo off\r\n\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 9\"\r\n";
}
