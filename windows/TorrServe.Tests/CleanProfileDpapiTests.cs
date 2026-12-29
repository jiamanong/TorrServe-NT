using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using TorrServe.Windows.Security;
using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

public sealed class CleanProfileDpapiTests
{
    private const string DummySecret = "dummy-dpapi-roundtrip-value";

    [Fact]
    public async Task FreshCleanBreakSettingsPath_SupportsDpapiRoundTrip_WithoutPlaintext()
    {
        using var dir = new TempDirectory();
        var settingsPath = Path.Combine(dir.Path, "TorrServe NT", "settings.json");
        Assert.False(File.Exists(settingsPath));

        var store = new JsonAppSettingsStore(settingsPath);
        var credentials = new DpapiCredentialStore(store);
        Assert.Null(await credentials.GetSecretAsync("tmdb"));

        await credentials.SetSecretAsync("tmdb", DummySecret);

        Assert.True(File.Exists(settingsPath));
        Assert.StartsWith(Path.Combine(dir.Path, "TorrServe NT"), store.StoragePath, StringComparison.OrdinalIgnoreCase);
        var storedText = File.ReadAllText(settingsPath, Encoding.UTF8);
        Assert.DoesNotContain(DummySecret, storedText, StringComparison.Ordinal);
        Assert.Contains("metadata.apiKey.tmdb", storedText, StringComparison.Ordinal);

        var restartedStore = new JsonAppSettingsStore(settingsPath);
        var restartedCredentials = new DpapiCredentialStore(restartedStore);
        Assert.Equal(DummySecret, await restartedCredentials.GetSecretAsync("tmdb"));

        await restartedCredentials.RemoveSecretAsync("tmdb");
        Assert.Null(await new DpapiCredentialStore(new JsonAppSettingsStore(settingsPath)).GetSecretAsync("tmdb"));
        var afterRemove = File.ReadAllText(settingsPath, Encoding.UTF8);
        Assert.DoesNotContain(DummySecret, afterRemove, StringComparison.Ordinal);
        Assert.DoesNotContain("metadata.apiKey.tmdb", afterRemove, StringComparison.Ordinal);
    }
}
