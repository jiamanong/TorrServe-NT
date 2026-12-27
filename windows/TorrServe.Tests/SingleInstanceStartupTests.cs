using System.Collections.Generic;
using TorrServe.Windows.AppLifecycle;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// F-01: the single-instance gate runs first. A secondary instance only
/// redirects activation and terminates; the startup callback (settings load,
/// DI composition, coordinator initialization) must never run for it.
/// </summary>
public sealed class SingleInstanceStartupTests
{
    [Fact]
    public void SecondaryInstance_RedirectsAndTerminates_WithoutRunningStartup()
    {
        var events = new List<string>();

        var primary = SingleInstanceStartup.Run(
            claimPrimaryKey: () => { events.Add("claim"); return false; },
            redirectActivation: () => events.Add("redirect"),
            terminate: () => events.Add("terminate"),
            startup: () => events.Add("startup"));

        Assert.False(primary);
        Assert.Equal(["claim", "redirect", "terminate"], events);
    }

    [Fact]
    public void PrimaryInstance_RunsStartup_WithoutRedirectOrTerminate()
    {
        var events = new List<string>();

        var primary = SingleInstanceStartup.Run(
            claimPrimaryKey: () => { events.Add("claim"); return true; },
            redirectActivation: () => events.Add("redirect"),
            terminate: () => events.Add("terminate"),
            startup: () => events.Add("startup"));

        Assert.True(primary);
        Assert.Equal(["claim", "startup"], events);
    }
}
