using System.Collections.Generic;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// PM-023: the pure downgrade planner validates the installed/target pair and
/// builds the ordered plan; no download, process or file work is involved.
/// </summary>
public sealed class TorrServerDowngradePlannerTests
{
    private static readonly TorrServerDowngradeRelease Older = new("MatriX.140", "MatriX.140");
    private static readonly TorrServerDowngradeRelease[] Available = [Older];

    private static TorrServerDowngradePlan Plan(
        TorrServerDowngradeRelease? target,
        bool simulated = false,
        bool serverRunning = true,
        string? installedVersion = "MatriX.150",
        IReadOnlyList<TorrServerDowngradeRelease>? available = null)
        => TorrServerDowngradePlanner.CreatePlan(
            installedVersion, target, available ?? Available, simulated, serverRunning);

    [Fact]
    public void ValidTarget_BuildsFullPlan_WhenServerIsRunning()
    {
        var plan = Plan(Older);

        Assert.True(plan.IsValid);
        Assert.Equal(TorrServerDowngradeRejection.None, plan.Rejection);
        Assert.Equal("MatriX.150", plan.InstalledVersion);
        Assert.Equal("MatriX.140", plan.TargetVersion);
        Assert.False(plan.Simulated);
        Assert.Equal(
            new[]
            {
                TorrServerDowngradeStep.ValidateTarget,
                TorrServerDowngradeStep.DownloadAndVerify,
                TorrServerDowngradeStep.RetainPrevious,
                TorrServerDowngradeStep.StopServer,
                TorrServerDowngradeStep.ApplyBinary,
                TorrServerDowngradeStep.StartAndHealthCheck,
                TorrServerDowngradeStep.RestorePreviousOnFailure,
                TorrServerDowngradeStep.Complete,
            },
            plan.Steps);
    }

    [Fact]
    public void ValidTarget_OmitsProcessSteps_WhenServerIsNotRunning_AndCarriesSimulatedFlag()
    {
        var plan = Plan(Older, simulated: true, serverRunning: false);

        Assert.True(plan.IsValid);
        Assert.True(plan.Simulated);
        Assert.Equal(
            new[]
            {
                TorrServerDowngradeStep.ValidateTarget,
                TorrServerDowngradeStep.DownloadAndVerify,
                TorrServerDowngradeStep.RetainPrevious,
                TorrServerDowngradeStep.ApplyBinary,
                TorrServerDowngradeStep.RestorePreviousOnFailure,
                TorrServerDowngradeStep.Complete,
            },
            plan.Steps);
    }

    [Theory]
    [InlineData("MatriX")]
    [InlineData("")]
    [InlineData("not a version")]
    public void InvalidInstalledVersion_IsRejected(string installed)
    {
        var plan = Plan(Older, installedVersion: installed);

        Assert.False(plan.IsValid);
        Assert.Equal(TorrServerDowngradeRejection.InstalledVersionUnavailable, plan.Rejection);
    }

    [Fact]
    public void MissingTarget_IsRejected()
    {
        var plan = Plan(null);

        Assert.False(plan.IsValid);
        Assert.Equal(TorrServerDowngradeRejection.MissingTarget, plan.Rejection);
    }

    [Fact]
    public void TargetNotInDiscoveredList_IsRejected()
    {
        Assert.Equal(
            TorrServerDowngradeRejection.TargetNotInAvailableList,
            Plan(Older, available: []).Rejection);

        var lookalike = new[] { new TorrServerDowngradeRelease("MatriX.140", "MatriX.141") };
        Assert.Equal(
            TorrServerDowngradeRejection.TargetNotInAvailableList,
            Plan(Older, available: lookalike).Rejection);
    }

    [Fact]
    public void UnparseableTargetVersion_IsRejected()
    {
        var target = new TorrServerDowngradeRelease("nightly", "nightly");
        var plan = Plan(target, available: [target]);

        Assert.False(plan.IsValid);
        Assert.Equal(TorrServerDowngradeRejection.InvalidTargetVersion, plan.Rejection);
    }

    [Fact]
    public void TagVersionMismatch_IsRejected()
    {
        var target = new TorrServerDowngradeRelease("MatriX.140", "MatriX.141");
        var plan = Plan(target, available: [target]);

        Assert.False(plan.IsValid);
        Assert.Equal(TorrServerDowngradeRejection.TagVersionMismatch, plan.Rejection);
    }

    [Theory]
    [InlineData("MatriX.150")]
    [InlineData("MatriX.160")]
    public void EqualOrNewerTarget_IsRejected(string targetTag)
    {
        var target = new TorrServerDowngradeRelease(targetTag, targetTag);
        var plan = Plan(target, available: [target]);

        Assert.False(plan.IsValid);
        Assert.Equal(TorrServerDowngradeRejection.TargetNotOlder, plan.Rejection);
    }
}
