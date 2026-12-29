using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class IntegrationCleanupTests
{
    [Fact]
    public void CommandLineSwitch_IsStable()
    {
        Assert.Equal("--cleanup-integration", IntegrationCleanup.CommandLineSwitch);
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--solid-background" }, false)]
    [InlineData(new[] { "--cleanup-integration" }, true)]
    [InlineData(new[] { "--other", "--CLEANUP-INTEGRATION" }, true)]
    public void IsRequested_RecognizesSwitchCaseInsensitively(string[] args, bool expected)
    {
        Assert.Equal(expected, IntegrationCleanup.IsRequested(args));
    }

    [Fact]
    public void TryRun_WithoutSwitch_DoesNothingAndReportsNotRequested()
    {
        var handled = IntegrationCleanup.TryRun(new[] { "--solid-background" }, out var exitCode);
        Assert.False(handled);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void RunCore_NoEntries_CompletesWithoutReportingRemoval()
    {
        var result = IntegrationCleanup.RunCore(
            readStartupEnabled: () => false,
            disableStartup: () => true,
            unregisterHandler: () => true);

        Assert.False(result.StartupEntryRemoved);
        Assert.True(result.HandlerEntriesClean);
        Assert.True(result.Completed);
    }

    [Fact]
    public void RunCore_RemovesOwnedStartupOnce_AndIsIdempotent()
    {
        var startupPresent = true;
        var disableCalls = 0;

        IntegrationCleanupResult Run() => IntegrationCleanup.RunCore(
            readStartupEnabled: () => startupPresent,
            disableStartup: () =>
            {
                disableCalls++;
                startupPresent = false;
                return true;
            },
            unregisterHandler: () => true);

        var first = Run();
        Assert.True(first.StartupEntryRemoved);
        Assert.True(first.HandlerEntriesClean);
        Assert.True(first.Completed);

        var second = Run();
        Assert.False(second.StartupEntryRemoved);
        Assert.True(second.Completed);
        Assert.Equal(2, disableCalls);
    }

    [Fact]
    public void RunCore_PreservedStartupValue_FailsClosed()
    {
        var result = IntegrationCleanup.RunCore(
            readStartupEnabled: () => true,
            disableStartup: () => false,
            unregisterHandler: () => true);

        Assert.False(result.StartupEntryRemoved);
        Assert.True(result.HandlerEntriesClean);
        Assert.False(result.Completed);
    }

    [Fact]
    public void RunCore_HandlerPreserved_FailsClosed()
    {
        var result = IntegrationCleanup.RunCore(
            readStartupEnabled: () => false,
            disableStartup: () => true,
            unregisterHandler: () => false);

        Assert.False(result.StartupEntryRemoved);
        Assert.False(result.HandlerEntriesClean);
        Assert.False(result.Completed);
    }
}
