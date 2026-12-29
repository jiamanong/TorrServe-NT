using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services.Playlists;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class PlaylistLauncherServiceTests
{
    private static NativeTorrent Torrent(params string[] names)
    {
        var files = names.Select((name, index) => new TorrentFile(index + 1, name, 1000)).ToArray();
        return new NativeTorrent { Hash = "ABCDEF", Title = "Test", FileStats = files };
    }

    private static string PlayerFile(TempDirectory dir, string fileName)
    {
        var path = dir.Combine(fileName);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    private sealed class FakeClient : ITorrServerClient
    {
        public IReadOnlyList<TorrentViewedFile> Viewed { get; set; } = [];
        public bool ViewedThrows { get; set; }
        public Uri? StreamUriOverride { get; set; }

        public Uri? GetStreamUri(NativeTorrent torrent, TorrentFile file)
            => StreamUriOverride ?? new Uri(
                $"http://127.0.0.1:8090/stream/{Uri.EscapeDataString(file.DisplayName)}?link={torrent.Hash}&index={file.Id}&play=");

        public Task<IReadOnlyList<TorrentViewedFile>> GetViewedFilesAsync(
            string torrentHash, CancellationToken cancellationToken = default)
        {
            if (ViewedThrows) throw new HttpRequestException("viewed endpoint unavailable");
            return Task.FromResult(Viewed);
        }

        public Task<IReadOnlyList<NativeTorrent>> ListTorrentsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NativeTorrent> GetTorrentAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NativeTorrent> AddMagnetAsync(string magnet, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveTorrentAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DropTorrentCacheAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TorrServerCacheState> GetCacheStateAsync(string hash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TorrServerSettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateSettingsAsync(TorrServerSettingsSnapshot current, TorrServerSettingsDraft draft, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<NativeTorrent>> UploadTorrentAsync(Stream torrent, string fileName, string title = "", string poster = "", string category = "", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateMetadataAsync(string hash, string title, string poster, string category, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Stream> OpenStreamAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PreloadAsync(string torrentHash, int fileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CheckHealthAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long?> GetStatReadDataBytesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeLauncher : IVideoPlayerLauncher
    {
        public PlaybackOutcome Outcome { get; set; } = PlaybackOutcome.Launched;
        public string? CapturedPlaylistPath { get; private set; }
        public string? CapturedContent { get; private set; }
        public int Calls { get; private set; }

        public Task<PlaybackOutcome> LaunchPlaylistAsync(
            string playlistPath, string playerPath, CancellationToken cancellationToken = default)
        {
            Calls++;
            CapturedPlaylistPath = playlistPath;
            CapturedContent = File.Exists(playlistPath) ? File.ReadAllText(playlistPath) : null;
            return Task.FromResult(Outcome);
        }

        public Task<PlaybackOutcome> LaunchAsync(Uri streamUri, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PlaybackOutcome> LaunchWithPlayerAsync(
            Uri streamUri, string playerPath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    // RR-015: a real player starts asynchronously after Process.Start; this
    // fake reports Launched without opening the file, like a slow-start player.
    private sealed class SlowStartLauncher : IVideoPlayerLauncher
    {
        public string? PlaylistPath { get; private set; }

        public Task<PlaybackOutcome> LaunchPlaylistAsync(
            string playlistPath, string playerPath, CancellationToken cancellationToken = default)
        {
            PlaylistPath = playlistPath;
            return Task.FromResult(PlaybackOutcome.Launched);
        }

        public Task<PlaybackOutcome> LaunchAsync(Uri streamUri, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PlaybackOutcome> LaunchWithPlayerAsync(
            Uri streamUri, string playerPath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task Launch_FullPlaylist_Success_RetainsOwnPlaylistForPlayer()
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        var launcher = new FakeLauncher { Outcome = PlaybackOutcome.Launched };
        var service = new PlaylistLauncherService(new FakeClient(), launcher, playlistDir);
        var player = PlayerFile(root, "vlc.exe");

        var outcome = await service.LaunchAsync(Torrent("a.mp4", "b.mkv"), PlaylistMode.Full, player);

        Assert.Equal(PlaybackOutcome.Launched, outcome);
        Assert.Equal(1, launcher.Calls);
        Assert.NotNull(launcher.CapturedPlaylistPath);
        Assert.True(PlaylistFileStore.IsOwnPlaylistFileName(Path.GetFileName(launcher.CapturedPlaylistPath)));
        Assert.NotNull(launcher.CapturedContent);
        var lines = launcher.CapturedContent!.Split('\n');
        Assert.Equal("#EXTM3U", lines[0]);
        Assert.Equal("#EXTINF:-1,a.mp4", lines[1]);
        Assert.Contains("/stream/a.mp4", lines[2]);
        Assert.Equal("#EXTINF:-1,b.mkv", lines[3]);
        Assert.Contains("/stream/b.mkv", lines[4]);
        // RR-015: the playlist is kept for the player (and the 7-day pruner).
        Assert.True(File.Exists(launcher.CapturedPlaylistPath));
        Assert.Equal(launcher.CapturedPlaylistPath, Assert.Single(Directory.GetFiles(playlistDir)));
    }

    [Fact]
    public async Task Launch_SlowStartPlayer_PlaylistPresentAndReadableAfterLaunch()
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        var launcher = new SlowStartLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, playlistDir);
        var player = PlayerFile(root, "mpc-be64.exe");

        var outcome = await service.LaunchAsync(Torrent("a.mp4", "b.mkv"), PlaylistMode.Full, player);

        Assert.Equal(PlaybackOutcome.Launched, outcome);
        Assert.NotNull(launcher.PlaylistPath);
        Assert.True(PlaylistFileStore.IsOwnPlaylistFileName(Path.GetFileName(launcher.PlaylistPath)));
        // The service returned before the slow player started; the file must
        // still be there when the player finally opens it.
        Assert.True(File.Exists(launcher.PlaylistPath));
        var content = File.ReadAllText(launcher.PlaylistPath!);
        Assert.Equal("#EXTM3U", content.Split('\n')[0]);
        Assert.Contains("#EXTINF:-1,a.mp4", content);
        Assert.Contains("#EXTINF:-1,b.mkv", content);
        Assert.True(File.Exists(launcher.PlaylistPath));
        Assert.Equal(launcher.PlaylistPath, Assert.Single(Directory.GetFiles(playlistDir)));
    }

    [Fact]
    public async Task Launch_PlayerFails_LeavesOwnPlaylistForPruner()
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        var launcher = new FakeLauncher { Outcome = PlaybackOutcome.Failed };
        var service = new PlaylistLauncherService(new FakeClient(), launcher, playlistDir);
        var player = PlayerFile(root, "vlc.exe");

        var outcome = await service.LaunchAsync(Torrent("a.mp4"), PlaylistMode.Full, player);

        Assert.Equal(PlaybackOutcome.Failed, outcome);
        Assert.NotNull(launcher.CapturedPlaylistPath);
        Assert.True(File.Exists(launcher.CapturedPlaylistPath));
        Assert.True(PlaylistFileStore.IsOwnPlaylistFileName(Path.GetFileName(launcher.CapturedPlaylistPath)));
        Assert.Single(Directory.GetFiles(playlistDir));
    }

    [Fact]
    public async Task Launch_FromFurthestViewed_StartsAtFurthestViewedFile()
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        var launcher = new FakeLauncher();
        var client = new FakeClient
        {
            Viewed = [new TorrentViewedFile("ABCDEF", 2, 42.0)],
        };
        var service = new PlaylistLauncherService(client, launcher, playlistDir);
        var player = PlayerFile(root, "mpc-be64.exe");

        var outcome = await service.LaunchAsync(
            Torrent("a.mp4", "b.mkv", "c.avi"), PlaylistMode.FromFurthestViewed, player);

        Assert.Equal(PlaybackOutcome.Launched, outcome);
        var content = launcher.CapturedContent!;
        Assert.DoesNotContain("a.mp4", content);
        Assert.Contains("#EXTINF:-1,b.mkv", content);
        Assert.Contains("#EXTINF:-1,c.avi", content);
        Assert.True(content.IndexOf("b.mkv", StringComparison.Ordinal) < content.IndexOf("c.avi", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Launch_FromFurthestViewed_LastViewedFile_OnlyLastEntry()
    {
        using var root = new TempDirectory();
        var launcher = new FakeLauncher();
        var client = new FakeClient
        {
            Viewed = [new TorrentViewedFile("ABCDEF", 3, 0)],
        };
        var service = new PlaylistLauncherService(client, launcher, root.Combine("playlists"));
        var player = PlayerFile(root, "vlc.exe");

        await service.LaunchAsync(Torrent("a.mp4", "b.mkv", "c.avi"), PlaylistMode.FromFurthestViewed, player);

        var content = launcher.CapturedContent!;
        Assert.DoesNotContain("a.mp4", content);
        Assert.DoesNotContain("b.mkv", content);
        Assert.Contains("#EXTINF:-1,c.avi", content);
    }

    [Fact]
    public async Task Launch_FromFurthestViewed_ViewedForOtherHashIgnored_FallsBackToBeginning()
    {
        using var root = new TempDirectory();
        var launcher = new FakeLauncher();
        var client = new FakeClient
        {
            Viewed = [new TorrentViewedFile("OTHERHASH", 3, 0)],
        };
        var service = new PlaylistLauncherService(client, launcher, root.Combine("playlists"));
        var player = PlayerFile(root, "vlc.exe");

        await service.LaunchAsync(Torrent("a.mp4", "b.mkv"), PlaylistMode.FromFurthestViewed, player);

        Assert.Contains("#EXTINF:-1,a.mp4", launcher.CapturedContent!);
        Assert.Contains("#EXTINF:-1,b.mkv", launcher.CapturedContent!);
    }

    [Fact]
    public async Task Launch_FromFurthestViewed_ViewedEndpointThrows_FallsBackToBeginning()
    {
        using var root = new TempDirectory();
        var launcher = new FakeLauncher();
        var client = new FakeClient { ViewedThrows = true };
        var service = new PlaylistLauncherService(client, launcher, root.Combine("playlists"));
        var player = PlayerFile(root, "vlc.exe");

        var outcome = await service.LaunchAsync(Torrent("a.mp4", "b.mkv"), PlaylistMode.FromFurthestViewed, player);

        Assert.Equal(PlaybackOutcome.Launched, outcome);
        Assert.Contains("#EXTINF:-1,a.mp4", launcher.CapturedContent!);
        Assert.Contains("#EXTINF:-1,b.mkv", launcher.CapturedContent!);
    }

    [Fact]
    public async Task Launch_FromFurthestViewed_EmptyViewed_StartsAtBeginning()
    {
        using var root = new TempDirectory();
        var launcher = new FakeLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, root.Combine("playlists"));
        var player = PlayerFile(root, "vlc.exe");

        await service.LaunchAsync(Torrent("a.mp4", "b.mkv"), PlaylistMode.FromFurthestViewed, player);

        Assert.Contains("#EXTINF:-1,a.mp4", launcher.CapturedContent!);
    }

    [Fact]
    public async Task Launch_UnsupportedPlayer_ReturnsFailedAndWritesNoFile()
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        var launcher = new FakeLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, playlistDir);
        var player = PlayerFile(root, "mpv.exe");

        var outcome = await service.LaunchAsync(Torrent("a.mp4"), PlaylistMode.Full, player);

        Assert.Equal(PlaybackOutcome.Failed, outcome);
        Assert.Equal(0, launcher.Calls);
        Assert.False(Directory.Exists(playlistDir));
    }

    [Fact]
    public async Task Launch_MissingPlayer_ReturnsNoHandler()
    {
        using var root = new TempDirectory();
        var launcher = new FakeLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, root.Combine("playlists"));

        var outcome = await service.LaunchAsync(
            Torrent("a.mp4"), PlaylistMode.Full, root.Combine("missing", "vlc.exe"));

        Assert.Equal(PlaybackOutcome.NoHandler, outcome);
        Assert.Equal(0, launcher.Calls);
    }

    [Fact]
    public async Task Launch_NoPlayableFiles_ReturnsFailed()
    {
        using var root = new TempDirectory();
        var launcher = new FakeLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, root.Combine("playlists"));
        var player = PlayerFile(root, "vlc.exe");
        var torrent = new NativeTorrent
        {
            Hash = "ABCDEF",
            FileStats = [new TorrentFile(1, "readme.txt", 10)],
        };

        var outcome = await service.LaunchAsync(torrent, PlaylistMode.Full, player);

        Assert.Equal(PlaybackOutcome.Failed, outcome);
        Assert.Equal(0, launcher.Calls);
    }

    [Theory]
    [InlineData("ftp://host/stream/a.mp4")]
    [InlineData("http://user:pass@host/stream/a.mp4")]
    public async Task Launch_UnsafeStreamUrl_ThrowsPlaylistBuildException(string url)
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        var launcher = new FakeLauncher();
        var client = new FakeClient { StreamUriOverride = new Uri(url) };
        var service = new PlaylistLauncherService(client, launcher, playlistDir);
        var player = PlayerFile(root, "vlc.exe");

        var error = await Assert.ThrowsAsync<PlaylistBuildException>(
            () => service.LaunchAsync(Torrent("a.mp4"), PlaylistMode.Full, player));

        Assert.Equal(PlaylistBuildError.InvalidUrl, error.Error);
        Assert.Equal(0, launcher.Calls);
        Assert.False(Directory.Exists(playlistDir));
    }

    [Fact]
    public async Task Launch_PreCancelled_Throws()
    {
        using var root = new TempDirectory();
        var launcher = new FakeLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, root.Combine("playlists"));
        var player = PlayerFile(root, "vlc.exe");

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.LaunchAsync(Torrent("a.mp4"), PlaylistMode.Full, player, new CancellationToken(true)));

        Assert.Equal(0, launcher.Calls);
    }

    [Fact]
    public async Task Launch_CreatesPlaylistDirectoryRestrictedToCurrentUser()
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        var launcher = new FakeLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, playlistDir);
        var player = PlayerFile(root, "vlc.exe");

        await service.LaunchAsync(Torrent("a.mp4"), PlaylistMode.Full, player);

        var security = new DirectoryInfo(playlistDir).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var user = WindowsIdentity.GetCurrent().User;
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        Assert.NotEmpty(rules);
        foreach (FileSystemAccessRule rule in rules)
        {
            Assert.Equal(user, rule.IdentityReference);
        }
    }

    [Fact]
    public async Task Launch_PrunesStaleOwnPlaylistAndKeepsForeignFile()
    {
        using var root = new TempDirectory();
        var playlistDir = root.Combine("playlists");
        Directory.CreateDirectory(playlistDir);
        var staleOwn = Path.Combine(playlistDir, Guid.NewGuid().ToString("D") + ".m3u8");
        var foreign = Path.Combine(playlistDir, "user-playlist.m3u8");
        File.WriteAllText(staleOwn, "#EXTM3U\n");
        File.WriteAllText(foreign, "#EXTM3U\n");
        var oldTime = DateTime.UtcNow.AddDays(-30);
        File.SetLastWriteTimeUtc(staleOwn, oldTime);
        File.SetLastWriteTimeUtc(foreign, oldTime);
        var launcher = new FakeLauncher();
        var service = new PlaylistLauncherService(new FakeClient(), launcher, playlistDir);
        var player = PlayerFile(root, "vlc.exe");

        var outcome = await service.LaunchAsync(Torrent("a.mp4"), PlaylistMode.Full, player);

        Assert.Equal(PlaybackOutcome.Launched, outcome);
        Assert.False(File.Exists(staleOwn));
        Assert.True(File.Exists(foreign));
        // RR-015: the fresh own playlist is retained alongside the foreign file.
        var files = Directory.GetFiles(playlistDir);
        Assert.Equal(2, files.Length);
        Assert.Contains(foreign, files);
        Assert.Contains(launcher.CapturedPlaylistPath, files);
        Assert.Equal(launcher.CapturedPlaylistPath, files.Single(path => PlaylistFileStore.IsOwnPlaylistFileName(Path.GetFileName(path))));
    }
}
