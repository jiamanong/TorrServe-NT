using System;
using System.Linq;
using TorrServe.Core.Services.AppUpdates;
using Xunit;

namespace TorrServe.Tests;

public sealed class AppUpdateVersionTests
{
    private static string ReleaseJson(string tag, bool prerelease, bool draft = false, string? zipUrl = null, string? checksumUrl = null, string? name = "TorrServe NT")
    {
        var zip = zipUrl ?? $"https://github.com/jiamanong/TorrServe-NT/releases/download/{tag}/TorrServe-NT-{tag.TrimStart('v')}-win-x64.zip";
        var checksum = checksumUrl ?? $"https://github.com/jiamanong/TorrServe-NT/releases/download/{tag}/TorrServe-NT-{tag.TrimStart('v')}-win-x64.zip.sha256";
        return $$"""
        {
          "tag_name": "{{tag}}",
          "name": "{{name}}",
          "body": "Notes for {{tag}}",
          "html_url": "https://github.com/jiamanong/TorrServe-NT/releases/tag/{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "published_at": "2026-01-01T00:00:00Z",
          "assets": [
            { "name": "TorrServe-NT-{{tag.TrimStart('v')}}-win-x64.zip", "browser_download_url": "{{zip}}", "size": 1024, "digest": "sha256:aa" },
            { "name": "TorrServe-NT-{{tag.TrimStart('v')}}-win-x64.zip.sha256", "browser_download_url": "{{checksum}}", "size": 100, "digest": null }
          ]
        }
        """;
    }

    [Theory]
    [InlineData("1.0.0", 1, 0, 0, false)]
    [InlineData("1.0.0-beta.4", 1, 0, 0, true)]
    [InlineData("10.20.30-rc.1+build.7", 10, 20, 30, true)]
    public void TryParse_ValidVersions(string text, int major, int minor, int patch, bool prerelease)
    {
        Assert.True(AppSemanticVersion.TryParse(text, out var version));
        Assert.NotNull(version);
        Assert.Equal(major, version!.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(prerelease, version.IsPrerelease);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-")]
    [InlineData("version-1")]
    [InlineData("1.0.0 beta.4")]
    public void TryParse_RejectsInvalidVersions(string text)
    {
        Assert.False(AppSemanticVersion.TryParse(text, out _));
    }

    [Fact]
    public void Compare_FollowsSemVerPrereleaseOrdering()
    {
        var beta3 = AppSemanticVersion.Parse("1.0.0-beta.3");
        var beta4 = AppSemanticVersion.Parse("1.0.0-beta.4");
        var beta10 = AppSemanticVersion.Parse("1.0.0-beta.10");
        var stable = AppSemanticVersion.Parse("1.0.0");

        Assert.True(beta3.CompareTo(beta4) < 0);
        Assert.True(beta4.CompareTo(beta10) < 0);
        Assert.True(beta10.CompareTo(stable) < 0);
        Assert.True(stable.CompareTo(beta4) > 0);
        Assert.Equal(0, stable.CompareTo(AppSemanticVersion.Parse("1.0.0+build.9")));
    }

    [Fact]
    public void ParseTag_StripsOnlyLeadingV()
    {
        Assert.Equal("1.2.3", AppSemanticVersion.ParseTag("v1.2.3")?.ToString());
        Assert.Equal("1.2.3", AppSemanticVersion.ParseTag("1.2.3")?.ToString());
        Assert.Null(AppSemanticVersion.ParseTag("vv1.2.3"));
    }

    [Fact]
    public void Feed_StableCurrent_IgnoresPrereleaseAndDowngrades()
    {
        var json = "[" + string.Join(",",
            ReleaseJson("v1.1.0-beta.5", prerelease: true),
            ReleaseJson("v0.9.0", prerelease: false),
            ReleaseJson("v2.0.0", prerelease: false, draft: true)) + "]";

        var selected = AppUpdateFeed.SelectUpdate(json, AppSemanticVersion.Parse("1.0.0"));

        Assert.Null(selected);
    }

    [Fact]
    public void Feed_PrereleaseCurrent_PicksHighestPrereleaseAndStable()
    {
        var json = "[" + string.Join(",",
            ReleaseJson("v1.0.0-beta.4", prerelease: true),
            ReleaseJson("v1.0.0-beta.10", prerelease: true),
            ReleaseJson("v1.0.0-beta.12", prerelease: true, draft: true)) + "]";

        var selected = AppUpdateFeed.SelectUpdate(json, AppSemanticVersion.Parse("1.0.0-beta.4"));

        Assert.NotNull(selected);
        Assert.Equal("1.0.0-beta.10", selected!.Version.ToString());
        Assert.Equal("v1.0.0-beta.10", selected.Tag);
        Assert.Equal("Notes for v1.0.0-beta.10", selected.ReleaseNotes);
        Assert.True(selected.IsPrerelease);
        Assert.Equal("TorrServe-NT-1.0.0-beta.10-win-x64.zip", selected.ZipAsset.Name);
        Assert.Equal("TorrServe-NT-1.0.0-beta.10-win-x64.zip.sha256", selected.ChecksumAsset.Name);
    }

    [Fact]
    public void Feed_StableCurrent_PicksStableReleaseOverHigherPrerelease()
    {
        var json = "[" + string.Join(",",
            ReleaseJson("v1.1.0-beta.1", prerelease: true),
            ReleaseJson("v1.1.0", prerelease: false)) + "]";

        var selected = AppUpdateFeed.SelectUpdate(json, AppSemanticVersion.Parse("1.0.0"));

        Assert.NotNull(selected);
        Assert.Equal("1.1.0", selected!.Version.ToString());
        Assert.False(selected.IsPrerelease);
    }

    [Fact]
    public void Feed_RejectsDisallowedAssetHost()
    {
        var json = "[" + ReleaseJson("v1.0.0-beta.5", prerelease: true,
            zipUrl: "https://evil.example/TorrServe-NT-1.0.0-beta.5-win-x64.zip",
            checksumUrl: "https://evil.example/TorrServe-NT-1.0.0-beta.5-win-x64.zip.sha256") + "]";

        var ex = Assert.Throws<AppUpdateException>(() =>
            AppUpdateFeed.SelectUpdate(json, AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.InvalidFeed, ex.Kind);
    }

    [Fact]
    public void Feed_MalformedJson_FailsClosed()
    {
        var ex = Assert.Throws<AppUpdateException>(() =>
            AppUpdateFeed.SelectUpdate("{ not json", AppSemanticVersion.Parse("1.0.0-beta.4")));
        Assert.Equal(AppUpdateErrorKind.InvalidFeed, ex.Kind);
        Assert.Throws<AppUpdateException>(() =>
            AppUpdateFeed.SelectUpdate("", AppSemanticVersion.Parse("1.0.0-beta.4")));
    }

    [Fact]
    public void UriPolicy_ValidatesApiAndDownloadHosts()
    {
        Assert.Equal("api.github.com", AppUpdateUriPolicy.ValidateApiUri(AppUpdateUriPolicy.ReleasesApiUri).Host);
        Assert.Throws<AppUpdateException>(() =>
            AppUpdateUriPolicy.ValidateApiUri(new Uri("http://api.github.com/repos/jiamanong/TorrServe-NT/releases")));
        Assert.Throws<AppUpdateException>(() =>
            AppUpdateUriPolicy.ValidateApiUri(new Uri("https://user@api.github.com/repos/jiamanong/TorrServe-NT/releases")));
        Assert.Throws<AppUpdateException>(() =>
            AppUpdateUriPolicy.ValidateApiUri(new Uri("https://example.com/releases")));

        foreach (var host in new[] { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" })
        {
            Assert.Equal(host, AppUpdateUriPolicy.ValidateDownloadUri(new Uri($"https://{host}/file.zip")).Host);
        }
        Assert.Throws<AppUpdateException>(() =>
            AppUpdateUriPolicy.ValidateDownloadUri(new Uri("http://github.com/file.zip")));
        Assert.Throws<AppUpdateException>(() =>
            AppUpdateUriPolicy.ValidateDownloadUri(new Uri("https://github.com:8443/file.zip")));
        Assert.Throws<AppUpdateException>(() =>
            AppUpdateUriPolicy.ValidateDownloadUri(new Uri("https://github.com.evil.test/file.zip")));
    }

    [Fact]
    public void ScoopDetector_DetectsScoopPathsAndEnvironment()
    {
        Assert.True(ScoopInstallDetector.IsScoopManaged(@"C:\Users\me\scoop\apps\torrserve-nt\current", _ => null));
        Assert.True(ScoopInstallDetector.IsScoopManaged(@"D:\Tools\scoop\apps", _ => null));
        Assert.True(ScoopInstallDetector.IsScoopManaged(@"D:\Programs\apps\torrserve-nt\current", name =>
            name == "SCOOP" ? @"D:\Programs" : null));
        Assert.False(ScoopInstallDetector.IsScoopManaged(@"C:\Users\me\Apps\TorrServe NT", _ => null));
        Assert.False(ScoopInstallDetector.IsScoopManaged(@"C:\Users\me\scoop\apps-other\TorrServe", _ => null));
        Assert.False(ScoopInstallDetector.IsScoopManaged("", _ => null));
    }
}
