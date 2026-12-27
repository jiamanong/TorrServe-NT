using System;
using System.Collections.Generic;
using System.IO;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class SafeFileNameTests
{
    [Theory]
    [InlineData("Фильм: Часть 2.mkv", "Фильм_ Часть 2.mkv")]   // NTFS ADS colon is never kept
    [InlineData("a?b*c<d>e|f\"g.mkv", "a_b_c_d_e_f_g.mkv")]
    [InlineData("line\nbreak\tname.mkv", "line_break_name.mkv")]
    [InlineData("what%ever.mkv", "what%ever.mkv")]
    [InlineData("folder/sub\\file.mkv", "file.mkv")]
    [InlineData("name.mkv...", "name.mkv")]
    [InlineData("name . ", "name")]
    [InlineData("  padded  ", "padded")]
    [InlineData("padded  .mkv", "padded.mkv")]
    [InlineData("CON", "_CON")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("con .mkv", "_con.mkv")]
    [InlineData("COM1.mkv", "_COM1.mkv")]
    [InlineData("COM10.mkv", "COM10.mkv")]
    [InlineData("NUL.tar.gz", "_NUL.tar.gz")]
    [InlineData("LPT9", "_LPT9")]
    [InlineData("CONOUT$.txt", "_CONOUT$.txt")]
    [InlineData("archive.tar.gz", "archive.tar.gz")]
    public void SanitizeFileName_ProducesSafeComponent(string input, string expected)
    {
        Assert.Equal(expected, SafeFileName.SanitizeFileName(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData(" . ")]
    public void SanitizeFileName_UsesFallbackForEmptyInput(string? input)
    {
        Assert.Equal("download", SafeFileName.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_CapsLengthAndPreservesExtension()
    {
        var input = new string('a', 200) + ".mkv";

        var sanitized = SafeFileName.SanitizeFileName(input);

        Assert.Equal(SafeFileName.MaxFileNameLength, sanitized.Length);
        Assert.EndsWith(".mkv", sanitized);
        Assert.Equal(new string('a', SafeFileName.MaxFileNameLength - 4), sanitized[..^4]);
    }

    [Fact]
    public void BuildFileName_KeepsIdPrefixAndSanitizesDisplayName()
    {
        Assert.Equal("7_Фильм_ Часть 2.mkv", SafeFileName.BuildFileName(7, "Фильм: Часть 2.mkv"));
        Assert.Equal("12_download", SafeFileName.BuildFileName(12, null));
    }

    [Fact]
    public void BuildFileName_CapsTotalLengthAndPreservesExtension()
    {
        var built = SafeFileName.BuildFileName(123, new string('b', 200) + ".mkv");

        Assert.Equal(SafeFileName.MaxFileNameLength, built.Length);
        Assert.StartsWith("123_", built);
        Assert.EndsWith(".mkv", built);
    }

    [Theory]
    [InlineData("movie.mkv", 2, "movie (2).mkv")]
    [InlineData("movie.mkv", 12, "movie (12).mkv")]
    [InlineData("a.b.c.mkv", 2, "a.b.c (2).mkv")]
    [InlineData("movie", 2, "movie (2)")]
    [InlineData("7_Фильм_ Часть 2.mkv", 3, "7_Фильм_ Часть 2 (3).mkv")]
    public void WithCollisionSuffix_InsertsSuffixBeforeExtension(string fileName, int suffix, string expected)
    {
        Assert.Equal(expected, SafeFileName.WithCollisionSuffix(fileName, suffix));
    }

    [Fact]
    public void WithCollisionSuffix_RejectsSuffixBelowTwo()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SafeFileName.WithCollisionSuffix("movie.mkv", 1));
    }

    [Theory]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_movie.mkv", true)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_movie (2).mkv", true)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\DL\7_MOVIE (9999).MKV", true)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_movie (1).mkv", false)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_movie (0).mkv", false)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_movie (02).mkv", false)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_movie (10000).mkv", false)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_movie (2).mkv.bak", false)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\other\7_movie (2).mkv", false)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\8_movie (2).mkv", false)]
    [InlineData(@"C:\dl\7_movie.mkv", @"C:\dl\7_other.mkv", false)]
    public void BelongsToDestinationFamily_MatchesOnlySuffixVariantsInSameDirectory(
        string preferred, string candidate, bool expected)
    {
        Assert.Equal(expected, SafeFileName.BelongsToDestinationFamily(preferred, candidate));
    }

    [Fact]
    public void ResolveAvailableDestination_ReturnsPreferredWhenFree()
    {
        using var dir = new TempDirectory();

        var resolved = SafeFileName.ResolveAvailableDestination(dir.Path, "7_movie.mkv");

        Assert.Equal(Path.Combine(dir.Path, "7_movie.mkv"), resolved);
    }

    [Fact]
    public void ResolveAvailableDestination_SkipsExistingDestinationAndLeavesItUntouched()
    {
        using var dir = new TempDirectory();
        var preferred = dir.Combine("7_movie.mkv");
        File.WriteAllText(preferred, "user data");

        var resolved = SafeFileName.ResolveAvailableDestination(dir.Path, "7_movie.mkv");

        Assert.Equal(dir.Combine("7_movie (2).mkv"), resolved);
        Assert.Equal("user data", File.ReadAllText(preferred));
    }

    [Fact]
    public void ResolveAvailableDestination_SkipsExistingPartial()
    {
        using var dir = new TempDirectory();
        var partial = dir.Combine("7_movie.mkv.torrserve-part");
        File.WriteAllText(partial, "partial data");

        var resolved = SafeFileName.ResolveAvailableDestination(dir.Path, "7_movie.mkv");

        Assert.Equal(dir.Combine("7_movie (2).mkv"), resolved);
        Assert.Equal("partial data", File.ReadAllText(partial));
    }

    [Fact]
    public void ResolveAvailableDestination_SkipsOccupiedPathsCaseInsensitively()
    {
        using var dir = new TempDirectory();
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            dir.Combine("7_movie.mkv"),
            dir.Combine("7_MOVIE (2).MKV"),
        };

        var resolved = SafeFileName.ResolveAvailableDestination(dir.Path, "7_movie.mkv", occupied);

        Assert.Equal(dir.Combine("7_movie (3).mkv"), resolved);
    }

    [Fact]
    public void ResolveAvailableDestination_ThrowsWhenEverySuffixIsOccupied()
    {
        using var dir = new TempDirectory();
        var occupied = new List<string> { dir.Combine("7_movie.mkv") };
        for (var suffix = 2; suffix <= SafeFileName.MaxCollisionSuffix; suffix++)
        {
            occupied.Add(dir.Combine(SafeFileName.WithCollisionSuffix("7_movie.mkv", suffix)));
        }

        Assert.Throws<IOException>(() =>
            SafeFileName.ResolveAvailableDestination(dir.Path, "7_movie.mkv", occupied));
    }

    [Theory]
    [InlineData("Simple Title", "Simple Title")]
    [InlineData("a/b:c?d*e|f\"g<h>i%j", "a b c d e f g h i j")]
    [InlineData("CON", "_CON")]
    [InlineData("CON.torrent", "_CON.torrent")]
    public void SanitizeTorrentTitle_KeepsJackettBehavior(string title, string expected)
    {
        Assert.Equal(expected, SafeFileName.SanitizeTorrentTitle(title));
    }
}
