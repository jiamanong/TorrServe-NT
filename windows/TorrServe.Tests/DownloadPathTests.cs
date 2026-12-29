using System;
using System.IO;
using System.Threading.Tasks;
using TorrServe.Core.Services;
using TorrServe.Windows.Composition;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

[Collection("StoragePathsEnvironment")]
public sealed class DownloadPathTests
{
    private static EnvVarScope CleanEnvironment() => new(
        StoragePaths.DataRootEnvironmentVariable,
        StoragePaths.SettingsPathEnvironmentVariable,
        StoragePaths.LibraryDirectoryEnvironmentVariable,
        StoragePaths.TranslationCachePathEnvironmentVariable);

    [Fact]
    public void FreshSettings_DefaultDownloadsLiveUnderNewRoot()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var root = dir.Combine("root");
        env.Set(StoragePaths.DataRootEnvironmentVariable, root);

        var store = new JsonAppSettingsStore();
        var result = AppServices.GetDownloadsDirectory("ABCDEF123456", store);

        var expected = Path.Combine(Path.GetFullPath(root), "TorrServer", "Library", "Downloads", "abcdef123456");
        Assert.Equal(expected, result);
        Assert.StartsWith(Path.Combine(Path.GetFullPath(root), "TorrServer", "Library", "Downloads") + Path.DirectorySeparatorChar,
            result, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(result));
    }

    [Fact]
    public async Task ConfiguredExternalDownloadsDirectory_IsHonoredAndNotRewritten()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var root = dir.Combine("root");
        env.Set(StoragePaths.DataRootEnvironmentVariable, root);
        var externalRoot = dir.Combine("My Downloads", "Media");
        Directory.CreateDirectory(externalRoot);

        var store = new JsonAppSettingsStore();
        await OfflineDownloadSettings.SetAsync(store, externalRoot);

        var result = AppServices.GetDownloadsDirectory("DEADBEEF", store);

        Assert.Equal(Path.Combine(externalRoot, "deadbeef"), result);
        Assert.Equal(externalRoot, await OfflineDownloadSettings.GetAsync(store));
        Assert.Equal(externalRoot, OfflineDownloadSettings.GetConfiguredRoot(store));
        var defaultHashDirectory = Path.Combine(Path.GetFullPath(root), "TorrServer", "Library", "Downloads", "deadbeef");
        Assert.NotEqual(defaultHashDirectory, result);
    }

    [Fact]
    public async Task FreshSettings_PreserveUserSelectedExternalPathsUnchanged()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        env.Set(StoragePaths.DataRootEnvironmentVariable, dir.Combine("root"));
        var playerPath = dir.Combine("Players", "custom player.exe");
        var torrServerPath = dir.Combine("Server", "TorrServer-windows-amd64.exe");
        var endpoint = new Uri("http://127.0.0.1:8090/");
        var store = new JsonAppSettingsStore();

        await PlayerSettings.SetAsync(store, playerPath);
        await TorrServerBinarySettings.SetAsync(store, torrServerPath);
        await TorrServerEndpointSettings.SetAsync(store, endpoint);

        Assert.Equal(playerPath, await PlayerSettings.GetAsync(store));
        Assert.Equal(torrServerPath, await TorrServerBinarySettings.GetAsync(store));
        Assert.Equal(endpoint, TorrServerEndpointSettings.Get(store));
    }

    [Fact]
    public void PartialSibling_UsesNewDefaultDestination_AndBlocksCollision()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var root = dir.Combine("root");
        env.Set(StoragePaths.DataRootEnvironmentVariable, root);
        var store = new JsonAppSettingsStore();
        var hashDirectory = AppServices.GetDownloadsDirectory("abc123", store);
        Directory.CreateDirectory(hashDirectory);
        var fileName = SafeFileName.BuildFileName(1, "video.mp4");
        var destination = Path.Combine(hashDirectory, fileName);
        var partial = destination + SafeFileName.PartialFileSuffix;
        File.WriteAllBytes(partial, [1, 2, 3]);

        Assert.EndsWith(".torrserve-part", partial, StringComparison.Ordinal);
        Assert.StartsWith(Path.Combine(Path.GetFullPath(root), "TorrServer", "Library", "Downloads"), partial, StringComparison.OrdinalIgnoreCase);
        Assert.False(SafeFileName.IsDestinationAvailable(destination));

        var resolved = SafeFileName.ResolveAvailableDestination(hashDirectory, fileName);
        Assert.Equal(Path.Combine(hashDirectory, "1_video (2).mp4"), resolved);
        Assert.True(SafeFileName.IsDestinationAvailable(resolved));
    }
}
