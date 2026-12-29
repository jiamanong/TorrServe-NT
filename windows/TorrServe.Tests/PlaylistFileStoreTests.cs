using System;
using System.IO;
using System.Linq;
using System.Text;
using TorrServe.Core.Services.Playlists;
using Xunit;

namespace TorrServe.Tests;

public sealed class PlaylistFileStoreTests
{
    [Fact]
    public void WriteAtomic_WritesUtf8UuidM3u8File()
    {
        using var dir = new TempDirectory();
        var content = "#EXTM3U\n#EXTINF:-1,Сериал\nhttp://host/1.mp4\n";

        var path = PlaylistFileStore.WriteAtomic(dir.Path, content);

        Assert.True(File.Exists(path));
        Assert.Equal(".m3u8", Path.GetExtension(path));
        Assert.True(PlaylistFileStore.IsOwnPlaylistFileName(Path.GetFileName(path)));
        Assert.Equal(content, File.ReadAllText(path, new UTF8Encoding(false)));
        // No leftover staging file.
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void WriteAtomic_CalledTwice_ProducesDistinctFiles()
    {
        using var dir = new TempDirectory();

        var first = PlaylistFileStore.WriteAtomic(dir.Path, "#EXTM3U\n");
        var second = PlaylistFileStore.WriteAtomic(dir.Path, "#EXTM3U\n");

        Assert.NotEqual(first, second);
        Assert.Equal(2, Directory.GetFiles(dir.Path).Length);
    }

    [Fact]
    public void Prune_DeletesOnlyOwnUuidM3u8OlderThanSevenDays()
    {
        using var dir = new TempDirectory();
        var now = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        var old = PlaylistFileStore.WriteAtomic(dir.Path, "#EXTM3U\n");
        var recent = PlaylistFileStore.WriteAtomic(dir.Path, "#EXTM3U\n");
        var boundary = PlaylistFileStore.WriteAtomic(dir.Path, "#EXTM3U\n");
        File.SetLastWriteTimeUtc(old, now.AddDays(-7).AddSeconds(-1));
        File.SetLastWriteTimeUtc(recent, now.AddDays(-2));
        File.SetLastWriteTimeUtc(boundary, now.AddDays(-7)); // exactly 7 days is not "older"

        var removed = PlaylistFileStore.Prune(dir.Path, now);

        Assert.Equal(1, removed);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(boundary));
    }

    [Fact]
    public void Prune_LeavesForeignFilesUntouchedEvenWhenOld()
    {
        using var dir = new TempDirectory();
        var now = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        var oldTime = now.AddDays(-30);
        var foreignM3u8 = dir.Combine("my-playlist.m3u8");
        var foreignUuidOtherExt = dir.Combine(Guid.NewGuid().ToString("D") + ".txt");
        var foreignNotUuid = dir.Combine("notes.m3u8");
        var foreignTemp = dir.Combine("." + Guid.NewGuid().ToString("D") + ".m3u8.tmp");
        File.WriteAllText(foreignM3u8, "user data");
        File.WriteAllText(foreignUuidOtherExt, "user data");
        File.WriteAllText(foreignNotUuid, "user data");
        File.WriteAllText(foreignTemp, "user data");
        foreach (var file in Directory.GetFiles(dir.Path))
        {
            File.SetLastWriteTimeUtc(file, oldTime);
        }

        var removed = PlaylistFileStore.Prune(dir.Path, now);

        Assert.Equal(0, removed);
        Assert.True(File.Exists(foreignM3u8));
        Assert.True(File.Exists(foreignUuidOtherExt));
        Assert.True(File.Exists(foreignNotUuid));
        Assert.True(File.Exists(foreignTemp));
    }

    [Theory]
    [InlineData("{0:N}.m3u8", true)]
    [InlineData("{0:D}.m3u8", true)]
    [InlineData("{0:N}.M3U8", true)]
    [InlineData("{0:N}.m3u", false)]
    [InlineData("playlist-{0:N}.m3u8", false)]
    [InlineData("{0:N}.m3u8.tmp", false)]
    public void IsOwnPlaylistFileName_MatchesOnlyUuidM3u8Shape(string pattern, bool expected)
    {
        var name = string.Format(pattern, Guid.NewGuid());
        Assert.Equal(expected, PlaylistFileStore.IsOwnPlaylistFileName(name));
    }

    [Fact]
    public void Prune_MissingDirectory_ReturnsZero()
    {
        using var dir = new TempDirectory();
        Assert.Equal(0, PlaylistFileStore.Prune(dir.Combine("missing"), DateTime.UtcNow));
    }
}
