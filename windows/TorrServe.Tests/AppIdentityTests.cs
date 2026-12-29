using System;
using TorrServe.Core;
using Xunit;

namespace TorrServe.Tests;

public sealed class AppIdentityTests
{
    [Fact]
    public void Constants_MatchApprovedBeta4Identifiers()
    {
        Assert.Equal("TorrServe NT", AppIdentity.ProductName);
        Assert.Equal("TorrServeNT", AppIdentity.Identifier);
        Assert.Equal("TorrServeNT", AppIdentity.InstanceKey);
        Assert.Equal("TorrServeNT", AppIdentity.StartupValueName);
        Assert.Equal("TorrServeNT.MagnetTorrent", AppIdentity.ProgId);
        Assert.Equal("TorrServeNT/2.8 (Windows; native torrent search)", AppIdentity.SearchUserAgent);
        Assert.Equal("TorrServeNT-Windows", AppIdentity.DownloadUserAgent);
    }

    [Fact]
    public void RuntimeIdentityValues_ContainNoLegacySiliconToken()
    {
        var values = new[]
        {
            AppIdentity.ProductName,
            AppIdentity.Identifier,
            AppIdentity.InstanceKey,
            AppIdentity.StartupValueName,
            AppIdentity.ProgId,
            AppIdentity.SearchUserAgent,
            AppIdentity.DownloadUserAgent,
        };
        foreach (var value in values)
        {
            Assert.DoesNotContain("silicon", value, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProgramSingleInstanceKey_UsesAppIdentity()
    {
        Assert.Equal(AppIdentity.InstanceKey, TorrServe.Windows.Program.InstanceKey);
    }

    [Fact]
    public void InternalAssemblyIdentity_RemainsUnchanged()
    {
        Assert.Equal("TorrServe.Windows", typeof(TorrServe.Windows.Program).Assembly.GetName().Name);
    }
}
