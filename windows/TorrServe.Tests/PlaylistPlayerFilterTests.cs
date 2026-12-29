using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

[Collection("StoragePathsEnvironment")]
public sealed class PlaylistPlayerFilterTests
{
    private static EnvVarScope CleanEnvironment() => new(
        StoragePaths.DataRootEnvironmentVariable,
        StoragePaths.SettingsPathEnvironmentVariable,
        StoragePaths.LibraryDirectoryEnvironmentVariable,
        StoragePaths.TranslationCachePathEnvironmentVariable);

    [Theory]
    [InlineData("vlc.exe")]
    [InlineData(@"C:\Program Files\VLC\vlc.exe")]
    [InlineData(@"D:\portable\MPC-BE64.exe")]
    [InlineData("mpc-be.exe")]
    [InlineData("mpc-hc.exe")]
    [InlineData("mpc-hc64.exe")]
    [InlineData("potplayer.exe")]
    [InlineData("potplayer64.exe")]
    [InlineData("smplayer.exe")]
    [InlineData("C:\\x\\VLC.EXE")]
    [InlineData("\"C:\\Program Files\\VLC\\vlc.exe\"")]
    public void IsPlaylistCapablePath_KnownPlayers_AreSupported(string path)
    {
        Assert.True(KnownPlayers.IsPlaylistCapablePath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("mpv.exe")]
    [InlineData("notepad.exe")]
    [InlineData("custom.exe")]
    [InlineData("vlc.exe.bak")]
    [InlineData(@"C:\Tools\vlc")]
    public void IsPlaylistCapablePath_UnknownPlayers_AreUnsupported(string? path)
    {
        Assert.False(KnownPlayers.IsPlaylistCapablePath(path));
    }

    [Fact]
    public void GetPlaylistCapablePlayers_FiltersSystemDefaultAndUnknownCustom()
    {
        var installed = new List<KnownPlayers.DetectedPlayer>
        {
            new("MPC-BE (64-bit)", @"C:\Program Files\MPC-BE x64\mpc-be64.exe", true),
            new("VLC", @"C:\Program Files\VLC\vlc.exe", true),
            new("Unknown", @"C:\Tools\foo.exe", false),
        };
        var saved = new List<string>
        {
            @"D:\Apps\mpv.exe",
            @"D:\Apps\vlc.exe",
        };

        var result = PlayerSettings.GetPlaylistCapablePlayers(
            PlayerSettings.ModeSystem, null, saved, installed);

        Assert.Contains(result, p => p.Path == @"C:\Program Files\MPC-BE x64\mpc-be64.exe");
        Assert.Contains(result, p => p.Path == @"C:\Program Files\VLC\vlc.exe");
        Assert.Contains(result, p => p.Path == @"D:\Apps\vlc.exe");
        Assert.DoesNotContain(result, p => p.Path == @"D:\Apps\mpv.exe");
        Assert.DoesNotContain(result, p => p.Path == @"C:\Tools\foo.exe");
        Assert.Single(result.FindAll(
            p => string.Equals(p.Path, @"C:\Program Files\VLC\vlc.exe", System.StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void GetPlaylistCapablePlayers_DedupesInstalledAndSavedSamePath()
    {
        var installed = new List<KnownPlayers.DetectedPlayer>
        {
            new("VLC", @"C:\Program Files\VLC\vlc.exe", true),
        };
        var saved = new List<string> { @"c:\program files\vlc\vlc.exe" };

        var result = PlayerSettings.GetPlaylistCapablePlayers(
            PlayerSettings.ModePath, @"C:\Program Files\VLC\vlc.exe", saved, installed);

        Assert.Single(result.FindAll(
            p => string.Equals(p.Path, @"C:\Program Files\VLC\vlc.exe", System.StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void GetPlaylistCapablePlayers_ActiveUnsupportedCustomPath_Excluded()
    {
        var installed = new List<KnownPlayers.DetectedPlayer>();

        var result = PlayerSettings.GetPlaylistCapablePlayers(
            PlayerSettings.ModePath, @"D:\Apps\mpv.exe", new List<string>(), installed);

        Assert.Empty(result);
    }

    [Fact]
    public async Task PlayerSelection_PersistsAcrossStoreInstances_AndCustomPathsArePreserved()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var root = dir.Combine("root");
        env.Set(StoragePaths.DataRootEnvironmentVariable, root);

        var playerPath = @"D:\Apps\vlc.exe";
        var secondPath = @"D:\Apps\second.exe";
        var store = new JsonAppSettingsStore();
        await PlayerSettings.SetAsync(store, playerPath);
        await PlayerSettings.SetModeAsync(store, PlayerSettings.ModePath);
        await PlayerSettings.RememberCustomPathAsync(store, playerPath);
        await PlayerSettings.RememberCustomPathAsync(store, secondPath);

        // Fresh store instance simulates an app restart reading the same JSON.
        var reloaded = new JsonAppSettingsStore();
        Assert.Equal(playerPath, await PlayerSettings.GetAsync(reloaded));
        Assert.Equal(PlayerSettings.ModePath, await PlayerSettings.GetModeAsync(reloaded));
        Assert.Equal(playerPath, await PlayerSettings.GetAsync(store));
        var custom = await PlayerSettings.GetCustomPathsAsync(reloaded);
        Assert.Contains(playerPath, custom);
        Assert.Contains(secondPath, custom);
        Assert.Equal(PlayerSettings.ModePath, PlayerSettings.ModePath);
    }

    [Fact]
    public async Task SystemDefaultMode_PersistsAndNeverBecomesPlaylistCapable()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        env.Set(StoragePaths.DataRootEnvironmentVariable, dir.Combine("root"));

        var store = new JsonAppSettingsStore();
        await PlayerSettings.SetModeAsync(store, PlayerSettings.ModeSystem);
        var reloaded = new JsonAppSettingsStore();

        Assert.True(PlayerSettings.IsSystemDefault(await PlayerSettings.GetModeAsync(reloaded)));
        // System default is not a known playlist-capable executable.
        Assert.False(KnownPlayers.IsPlaylistCapablePath(null));
        Assert.Empty(PlayerSettings.GetPlaylistCapablePlayers(
            await PlayerSettings.GetModeAsync(reloaded),
            await PlayerSettings.GetAsync(reloaded),
            await PlayerSettings.GetCustomPathsAsync(reloaded),
            new List<KnownPlayers.DetectedPlayer>()));
    }
}
