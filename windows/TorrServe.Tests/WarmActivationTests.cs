using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TorrServe.Core.Models;
using TorrServe.Windows.AppLifecycle;
using TorrServe.Windows.Platform;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// AC-0-11: warm activation regression tests for the launch payload
/// resolution and the serial activation queue. WinRT redirect itself is
/// exercised in the isolated VM UAT; these tests cover the pure resolution
/// rule and queue semantics around it.
/// </summary>
public sealed class WarmActivationTests
{
    private const string Executable = "\"C:\\Program Files\\TorrServe NT\\TorrServe.Windows.exe\"";
    private static readonly WindowsCommandLineAppActivationParser Parser = new();

    private static IReadOnlyList<AppActivationRequest> Cold(
        string? launchCommandLine,
        params string[] processCommandLine)
        => Parser.Parse(WindowsAppActivationService.ResolveLaunchArguments(
            launchCommandLine, fallbackToCommandLine: true, processCommandLine));

    private static IReadOnlyList<AppActivationRequest> Warm(
        string? launchCommandLine,
        params string[] processCommandLine)
        => Parser.Parse(WindowsAppActivationService.ResolveLaunchArguments(
            launchCommandLine, fallbackToCommandLine: false, processCommandLine));

    [Fact]
    public void ColdMagnet_IsParsedFromLaunchCommandLine()
    {
        const string magnet = "magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa&dn=Cold+Magnet";
        var requests = Cold($"{Executable} \"{magnet}\"", "C:\\primary\\TorrServe.Windows.exe");

        var request = Assert.Single(requests);
        Assert.Equal(AppActivationKind.Magnet, request.Kind);
        Assert.Equal(magnet, request.MagnetUri);
    }

    [Fact]
    public void ColdTorrent_IsParsedFromLaunchCommandLine()
    {
        const string path = "C:\\My Files\\movie (1).torrent";
        var requests = Cold($"{Executable} \"{path}\"", "C:\\primary\\TorrServe.Windows.exe");

        var request = Assert.Single(requests);
        Assert.Equal(AppActivationKind.Torrent, request.Kind);
        Assert.Equal(path, request.TorrentPath);
    }

    [Fact]
    public void WarmMagnet_IsParsedFromRedirectedCommandLine()
    {
        const string magnet = "magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&dn=Warm+Magnet";
        var requests = Warm($"{Executable} \"{magnet}\"", "C:\\primary\\TorrServe.Windows.exe");

        var request = Assert.Single(requests);
        Assert.Equal(AppActivationKind.Magnet, request.Kind);
        Assert.Equal(magnet, request.MagnetUri);
    }

    [Fact]
    public void WarmTorrent_IsParsedFromRedirectedCommandLine()
    {
        const string path = "C:\\My Files\\warm file (2).torrent";
        var requests = Warm($"{Executable} \"{path}\"", "C:\\primary\\TorrServe.Windows.exe");

        var request = Assert.Single(requests);
        Assert.Equal(AppActivationKind.Torrent, request.Kind);
        Assert.Equal(path, request.TorrentPath);
    }

    [Fact]
    public void WarmActivation_NeverFallsBackToPrimaryCommandLine()
    {
        var primaryArgs = new[]
        {
            "C:\\primary\\TorrServe.Windows.exe",
            "magnet:?xt=urn:btih:cccccccccccccccccccccccccccccccccccccccc&dn=Primary+Cold"
        };

        Assert.Empty(Warm(null, primaryArgs));
        Assert.Empty(Warm(string.Empty, primaryArgs));
        Assert.Empty(Warm("   ", primaryArgs));
        Assert.Empty(Warm("\"C:\\primary\\TorrServe.Windows.exe\"", primaryArgs));
    }

    [Fact]
    public void ColdActivation_FallsBackToProcessCommandLine_WhenLaunchCommandLineMissing()
    {
        const string magnet = "magnet:?xt=urn:btih:dddddddddddddddddddddddddddddddddddddddd&dn=Cold+Fallback";
        var requests = Cold(null, "C:\\primary\\TorrServe.Windows.exe", magnet);

        var request = Assert.Single(requests);
        Assert.Equal(AppActivationKind.Magnet, request.Kind);
        Assert.Equal(magnet, request.MagnetUri);
    }

    [Fact]
    public void WarmActivation_DoesNotReprocessPrimaryColdPayload()
    {
        const string primaryMagnet = "magnet:?xt=urn:btih:1111111111111111111111111111111111111111&dn=Primary+Cold";
        const string warmMagnet = "magnet:?xt=urn:btih:2222222222222222222222222222222222222222&dn=Warm+New";
        var primaryArgs = new[] { "C:\\primary\\TorrServe.Windows.exe", primaryMagnet };

        var warm = Warm($"{Executable} \"{warmMagnet}\"", primaryArgs);
        var request = Assert.Single(warm);
        Assert.Equal(warmMagnet, request.MagnetUri);

        Assert.Empty(Warm(null, primaryArgs));
        Assert.Empty(Warm($"{Executable} --solid-background", primaryArgs));
    }

    [Fact]
    public void FourSequentialWarmActivations_EachRouteTheirOwnPayload()
    {
        for (var i = 0; i < 4; i++)
        {
            var hash = new string((char)('1' + i), 40);
            var magnet = $"magnet:?xt=urn:btih:{hash}&dn=Sequential+{i}";
            var requests = Warm($"{Executable} \"{magnet}\"", "C:\\primary\\TorrServe.Windows.exe");

            var request = Assert.Single(requests);
            Assert.Equal(AppActivationKind.Magnet, request.Kind);
            Assert.Equal(magnet, request.MagnetUri);
        }
    }

    [Fact]
    public void WarmPayloadVariants_EmptyMalformedHostile_AreHandledPredictably()
    {
        var primaryArgs = new[]
        {
            "C:\\primary\\TorrServe.Windows.exe",
            "magnet:?xt=urn:btih:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee&dn=Primary"
        };

        Assert.Empty(Warm(null, primaryArgs));
        Assert.Empty(Warm($"{Executable} --solid-background", primaryArgs));
        Assert.Empty(Warm($"{Executable} \"magnet:xt=urn:btih:ffffffffffffffffffffffffffffffffffffffff\"", primaryArgs));
        Assert.Empty(Warm($"{Executable} \"not-a-magnet:?xt=urn:btih:ffffffffffffffffffffffffffffffffffffffff\"", primaryArgs));
        Assert.Empty(Warm($"{Executable} \"C:\\Windows\\System32\\calc.exe\"", primaryArgs));
        Assert.Empty(Warm($"{Executable} \"C:\\missing\\not-a-torrent.txt\"", primaryArgs));
    }

    [Fact]
    public void WarmMagnetPrefixOnly_IsForwardedToServerValidation()
    {
        // Existing trust boundary: the parser validates only the magnet:?
        // prefix and lets TorrServer reject incomplete magnets.
        var requests = Warm($"{Executable} \"magnet:?\"", "C:\\primary\\TorrServe.Windows.exe");

        var request = Assert.Single(requests);
        Assert.Equal(AppActivationKind.Magnet, request.Kind);
        Assert.Equal("magnet:?", request.MagnetUri);
    }

    [Fact]
    public void WarmPayload_WithSpacesAndSpecialCharacters_IsPreservedExactly()
    {
        const string torrent = "C:\\My Files\\Queue & Stuff (2026) [x64]\\a & b (1).torrent";
        const string magnet = "magnet:?xt=urn:btih:abcdefabcdefabcdefabcdefabcdefabcdefabcd&dn=My%20Movie+%281%29%20%26%20More&tr=udp%3A%2F%2Ftracker.example%3A80%2Fannounce";

        var torrentRequest = Assert.Single(Warm($"{Executable} \"{torrent}\"", "C:\\primary\\TorrServe.Windows.exe"));
        Assert.Equal(AppActivationKind.Torrent, torrentRequest.Kind);
        Assert.Equal(torrent, torrentRequest.TorrentPath);

        var magnetRequest = Assert.Single(Warm($"{Executable} \"{magnet}\"", "C:\\primary\\TorrServe.Windows.exe"));
        Assert.Equal(AppActivationKind.Magnet, magnetRequest.Kind);
        Assert.Equal(magnet, magnetRequest.MagnetUri);
    }

    [Fact]
    public async Task RepeatedDelivery_OfSamePayload_RoutesEachDeliveryExactlyOnce()
    {
        const string magnet = "magnet:?xt=urn:btih:3333333333333333333333333333333333333333&dn=Repeated";
        var commandLine = $"{Executable} \"{magnet}\"";
        var first = Assert.Single(Warm(commandLine, "C:\\primary\\TorrServe.Windows.exe"));
        var second = Assert.Single(Warm(commandLine, "C:\\primary\\TorrServe.Windows.exe"));
        Assert.Equal(first, second);

        var queue = new SerialTaskQueue();
        var routed = new List<string>();
        var tasks = new List<Task>();
        for (var i = 0; i < 2; i++)
        {
            var payload = first.MagnetUri!;
            tasks.Add(queue.Enqueue(async () =>
            {
                await Task.Yield();
                lock (routed) routed.Add(payload);
            }));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([magnet, magnet], routed);
    }

    [Fact]
    public async Task RapidWarmActivations_QueuePreservesOrderAndRunsEachOnce()
    {
        var queue = new SerialTaskQueue();
        var events = new List<string>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new List<Task>();

        for (var i = 0; i < 6; i++)
        {
            var index = i;
            tasks.Add(queue.Enqueue(async () =>
            {
                lock (events) events.Add($"start{index}");
                if (index == 0)
                {
                    firstStarted.TrySetResult();
                    await gate.Task;
                }
                else
                {
                    await Task.Yield();
                }
                lock (events) events.Add($"end{index}");
            }));
        }

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lock (events) Assert.Equal(["start0"], events);

        gate.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

        var expected = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            expected.Add($"start{i}");
            expected.Add($"end{i}");
        }
        Assert.Equal(expected, events);
    }

    [Fact]
    public async Task NearSimultaneousSecondaryProcesses_AreSerializedWithoutLoss()
    {
        var queue = new SerialTaskQueue();
        var received = new List<string>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEnqueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstPayload = Assert.Single(Warm(
            $"{Executable} \"magnet:?xt=urn:btih:4444444444444444444444444444444444444444&dn=First\"",
            "C:\\primary\\TorrServe.Windows.exe"));
        var secondPayload = Assert.Single(Warm(
            $"{Executable} \"magnet:?xt=urn:btih:5555555555555555555555555555555555555555&dn=Second\"",
            "C:\\primary\\TorrServe.Windows.exe"));

        var first = queue.Enqueue(async () =>
        {
            lock (received) received.Add(firstPayload.MagnetUri!);
            firstStarted.TrySetResult();
            await gate.Task;
        });

        var secondLauncher = Task.Run(() =>
        {
            var task = queue.Enqueue(async () =>
            {
                await Task.Yield();
                lock (received) received.Add(secondPayload.MagnetUri!);
            });
            secondEnqueued.TrySetResult();
            return task;
        });

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await secondEnqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lock (received) Assert.Equal([firstPayload.MagnetUri!], received);

        gate.SetResult();
        await Task.WhenAll(first, secondLauncher).WaitAsync(TimeSpan.FromSeconds(10));

        lock (received) Assert.Equal([firstPayload.MagnetUri!, secondPayload.MagnetUri!], received);
    }

    [Fact]
    public async Task InvalidRequestBeforeValidRequest_DoesNotBlockQueue()
    {
        var queue = new SerialTaskQueue();
        var ran = new List<string>();

        var bad = queue.Enqueue(async () =>
        {
            ran.Add("bad");
            await Task.Yield();
            throw new InvalidOperationException("synthetic route failure");
        });
        var good = queue.Enqueue(async () =>
        {
            await Task.Yield();
            ran.Add("good");
        });
        var later = queue.Enqueue(async () =>
        {
            await Task.Yield();
            ran.Add("later");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => bad);
        await Task.WhenAll(good, later).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["bad", "good", "later"], ran);
    }
}
