using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// PM-022/023: automatic TorrServer installation is gated by the opt-in
/// preference, failed-version suppression, session-only downgrade test mode,
/// and active TorrServer/offline tasks.
/// </summary>
public sealed class TorrServerUpdatePolicyTests
{
    [Fact]
    public void AutoInstall_Runs_WhenEnabledAndNoGateBlocks()
    {
        Assert.True(TorrServerUpdatePolicy.ShouldAutomaticallyInstall(true, null, "MatriX.150"));
        Assert.True(TorrServerUpdatePolicy.ShouldAutomaticallyInstall(true, "MatriX.140", "MatriX.150"));
    }

    [Fact]
    public void AutoInstall_Skips_WhenDisabled()
        => Assert.False(TorrServerUpdatePolicy.ShouldAutomaticallyInstall(false, null, "MatriX.150"));

    [Fact]
    public void AutoInstall_Skips_OnlyForTheFailedVersion()
    {
        Assert.False(TorrServerUpdatePolicy.ShouldAutomaticallyInstall(true, "MatriX.150", "MatriX.150"));
        Assert.True(TorrServerUpdatePolicy.ShouldAutomaticallyInstall(true, "MatriX.150", "MatriX.151"));
    }

    [Fact]
    public void AutoInstall_Skips_InDowngradeTestMode()
        => Assert.False(TorrServerUpdatePolicy.ShouldAutomaticallyInstall(
            true, null, "MatriX.150", testingDowngrade: true));

    [Fact]
    public void AutoInstall_Skips_WhileTorrServerTasksAreActive()
        => Assert.False(TorrServerUpdatePolicy.ShouldAutomaticallyInstall(
            true, null, "MatriX.150", hasActiveTasks: true));
}
