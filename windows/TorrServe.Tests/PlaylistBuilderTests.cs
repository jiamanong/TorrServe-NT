using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TorrServe.Core.Models;
using TorrServe.Core.Services.Playlists;
using Xunit;

namespace TorrServe.Tests;

public sealed class PlaylistBuilderTests
{
    private static PlaylistEntry Entry(string url, string title)
        => new(new Uri(url), title);

    [Fact]
    public void Build_ValidEntries_EmitsHeaderExtinfAndUrlsInOrder()
    {
        var result = PlaylistBuilder.Build(
        [
            Entry("http://127.0.0.1:8090/stream/ep1.mp4?link=abc&index=1&play=", "Episode 1"),
            Entry("https://example.test/stream/ep2.mp4?index=2", "Episode 2"),
        ]);

        var lines = result.Split('\n');
        Assert.Equal("#EXTM3U", lines[0]);
        Assert.Equal("#EXTINF:-1,Episode 1", lines[1]);
        Assert.Equal("http://127.0.0.1:8090/stream/ep1.mp4?link=abc&index=1&play=", lines[2]);
        Assert.Equal("#EXTINF:-1,Episode 2", lines[3]);
        Assert.Equal("https://example.test/stream/ep2.mp4?index=2", lines[4]);
        Assert.Equal(string.Empty, lines[5]); // trailing newline
    }

    [Fact]
    public void Build_OutputIsUtf8RoundTrippable_AndPreservesUnicodeTitle()
    {
        var result = PlaylistBuilder.Build([Entry("http://host/stream/1.mkv", "Сериал 中文 タイトル")]);

        Assert.Contains("#EXTINF:-1,Сериал 中文 タイトル\n", result);
        var bytes = Encoding.UTF8.GetBytes(result);
        Assert.Equal(result, Encoding.UTF8.GetString(bytes));
        Assert.Equal(result, new UTF8Encoding(false).GetString(bytes));
    }

    [Fact]
    public void Build_StripsNewlinesAndControlCharactersFromTitle()
    {
        var title = "Line1\r\nLine2\nhttp://evil.test/injected\t\u0000\u2028\u2029End";
        var result = PlaylistBuilder.Build([Entry("http://host/stream/1.mkv", title)]);

        var lines = result.Split('\n');
        Assert.Equal(4, lines.Length); // header + extinf + url + trailing empty line
        Assert.StartsWith("#EXTINF:-1,", lines[1]);
        Assert.DoesNotContain('\r', result);
        Assert.DoesNotContain('\t', result);
        Assert.DoesNotContain('\u0000', result);
        Assert.DoesNotContain('\u2028', result);
        Assert.DoesNotContain('\u2029', result);
        Assert.Equal("http://host/stream/1.mkv", lines[2]);
    }

    [Fact]
    public void Build_EmptyTitle_IsAllowed()
    {
        var result = PlaylistBuilder.Build([new PlaylistEntry(new Uri("http://host/1.mp4"), null!)]);

        Assert.Contains("#EXTINF:-1,\nhttp://host/1.mp4\n", result);
    }

    [Theory]
    [InlineData("ftp://host/file.mp4")]
    [InlineData("file:///C:/video.mp4")]
    [InlineData("javascript:alert(1)")]
    [InlineData("rtsp://host/live")]
    public void Build_RejectsNonHttpSchemes(string url)
    {
        var error = Assert.Throws<PlaylistBuildException>(() =>
            PlaylistBuilder.Build([new PlaylistEntry(new Uri(url), "x")]));
        Assert.Equal(PlaylistBuildError.InvalidUrl, error.Error);
    }

    [Theory]
    [InlineData("http://user:pass@host/1.mp4")]
    [InlineData("https://user@host/1.mp4")]
    public void Build_RejectsCredentialsInUrl(string url)
    {
        var error = Assert.Throws<PlaylistBuildException>(() =>
            PlaylistBuilder.Build([new PlaylistEntry(new Uri(url), "x")]));
        Assert.Equal(PlaylistBuildError.InvalidUrl, error.Error);
    }

    [Fact]
    public void Build_RejectsNoEntries()
    {
        var error = Assert.Throws<PlaylistBuildException>(() => PlaylistBuilder.Build([]));
        Assert.Equal(PlaylistBuildError.NoEntries, error.Error);
    }

    [Fact]
    public void Build_RejectsNullEntryList()
    {
        var error = Assert.Throws<PlaylistBuildException>(() => PlaylistBuilder.Build(null!));
        Assert.Equal(PlaylistBuildError.NoEntries, error.Error);
    }

    [Fact]
    public void Build_LargeInput_EmitsOneExtinfAndUrlPerEntry()
    {
        var entries = Enumerable.Range(1, 2000)
            .Select(i => Entry($"http://127.0.0.1:8090/stream/file{i}.mkv?index={i}", $"Episode {i}"))
            .ToList();

        var result = PlaylistBuilder.Build(entries);
        var lines = result.Split('\n');

        Assert.Equal(1 + entries.Count * 2 + 1, lines.Length);
        Assert.Equal("#EXTM3U", lines[0]);
        Assert.Equal("#EXTINF:-1,Episode 1", lines[1]);
        Assert.Equal("http://127.0.0.1:8090/stream/file2000.mkv?index=2000", lines[^2]);
    }

    [Fact]
    public void Build_DuplicateEntries_ArePreservedInOrder()
    {
        var entry = Entry("http://host/same.mp4", "Same");
        var result = PlaylistBuilder.Build([entry, entry]);

        Assert.Equal(2, result.Split("#EXTINF:-1,Same").Length - 1);
    }

    [Fact]
    public void ResolveStartIndex_NoViewed_ReturnsZero()
    {
        Assert.Equal(0, PlaylistBuilder.ResolveStartIndex([1, 2, 3], new HashSet<int>()));
        Assert.Equal(0, PlaylistBuilder.ResolveStartIndex([], new HashSet<int> { 1 }));
    }

    [Fact]
    public void ResolveStartIndex_FurthestViewed_SelectsFurthestPosition()
    {
        // Viewed ids {1, 3}; position of 3 is index 2.
        Assert.Equal(2, PlaylistBuilder.ResolveStartIndex([10, 20, 30, 40], new HashSet<int> { 10, 30 }));
    }

    [Fact]
    public void ResolveStartIndex_ViewedNotInPlayable_ReturnsZero()
    {
        Assert.Equal(0, PlaylistBuilder.ResolveStartIndex([1, 2, 3], new HashSet<int> { 99 }));
    }

    [Fact]
    public void ResolveStartIndex_LastViewedFile_ReturnsLastIndex()
    {
        Assert.Equal(2, PlaylistBuilder.ResolveStartIndex([5, 6, 7], new HashSet<int> { 5, 6, 7 }));
    }
}
