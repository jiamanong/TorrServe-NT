using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class ExplicitPathVideoPlayerLauncherTests
{
    private sealed class NullStore : IAppSettingsStore
    {
        public ValueTask<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<T?>(default);

        public ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    [Fact]
    public void IsSupportedUri_HttpStream_IsAllowed()
    {
        Assert.True(ExplicitPathVideoPlayerLauncher.IsSupportedUri(
            new Uri("http://127.0.0.1:8090/stream/a.mp4?link=abc&index=1&play=")));
    }

    [Fact]
    public void IsSupportedUri_CredentialsAndUnsupportedSchemes_AreRejected()
    {
        Assert.False(ExplicitPathVideoPlayerLauncher.IsSupportedUri(new Uri("http://user:pass@host/a.mp4")));
        Assert.False(ExplicitPathVideoPlayerLauncher.IsSupportedUri(new Uri("ftp://host/a.mp4")));
    }

    [Fact]
    public void IsSupportedLocalFile_VideoAllowed_ExecutableBlocked()
    {
        Assert.True(ExplicitPathVideoPlayerLauncher.IsSupportedLocalFile(@"C:\Media\video.mp4"));
        Assert.False(ExplicitPathVideoPlayerLauncher.IsSupportedLocalFile(@"C:\Media\video.mp4.exe"));
        Assert.False(ExplicitPathVideoPlayerLauncher.IsSupportedLocalFile(@"C:\Media\script.bat"));
    }

    [Fact]
    public void IsSupportedUri_GeneratedPlaylistFile_StaysOutsideStreamAllowlist()
    {
        // PM-063 added LaunchPlaylistAsync separately; the stream/local allowlist
        // must not start accepting .m3u8 files.
        Assert.False(ExplicitPathVideoPlayerLauncher.IsSupportedUri(new Uri(@"file:///C:/Temp/list.m3u8")));
    }

    [Fact]
    public async Task LaunchPlaylistAsync_MissingPlaylist_ReturnsFailed()
    {
        using var dir = new TempDirectory();
        var launcher = new ExplicitPathVideoPlayerLauncher(new NullStore());
        var player = dir.Combine("vlc.exe");
        File.WriteAllText(player, string.Empty);

        var outcome = await launcher.LaunchPlaylistAsync(dir.Combine("missing.m3u8"), player);

        Assert.Equal(PlaybackOutcome.Failed, outcome);
    }

    [Fact]
    public async Task LaunchPlaylistAsync_NonM3u8File_ReturnsFailed()
    {
        using var dir = new TempDirectory();
        var launcher = new ExplicitPathVideoPlayerLauncher(new NullStore());
        var playlist = dir.Combine("list.txt");
        File.WriteAllText(playlist, "not a playlist");
        var player = dir.Combine("vlc.exe");
        File.WriteAllText(player, string.Empty);

        var outcome = await launcher.LaunchPlaylistAsync(playlist, player);

        Assert.Equal(PlaybackOutcome.Failed, outcome);
    }

    [Fact]
    public async Task LaunchPlaylistAsync_MissingPlayer_ReturnsNoHandler()
    {
        using var dir = new TempDirectory();
        var launcher = new ExplicitPathVideoPlayerLauncher(new NullStore());
        var playlist = dir.Combine(Guid.NewGuid().ToString("D") + ".m3u8");
        File.WriteAllText(playlist, "#EXTM3U\n");

        var outcome = await launcher.LaunchPlaylistAsync(playlist, dir.Combine("missing", "vlc.exe"));

        Assert.Equal(PlaybackOutcome.NoHandler, outcome);
    }
}
