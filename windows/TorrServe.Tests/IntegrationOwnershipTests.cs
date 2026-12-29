using System;
using System.IO;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class IntegrationOwnershipTests
{
    private const string CurrentExe = @"C:\Apps\TorrServe.Windows.exe";
    private const string SpacedExe = @"C:\Apps\TorrServe NT\TorrServe.Windows.exe";
    private const string ForeignExe = @"C:\Other App\Other.exe";
    private const string OldBeta3Exe = @"C:\Old\TorrServe-NT-1.0.0-beta.3\TorrServe.Windows.exe";

    [Fact]
    public void FormatRunCommand_QuotesExecutableAndRoundTrips()
    {
        var command = IntegrationOwnership.FormatRunCommand(CurrentExe);

        Assert.Equal("\"C:\\Apps\\TorrServe.Windows.exe\"", command);
        Assert.True(IntegrationOwnership.IsOwnedCommand(command, CurrentExe));
        Assert.Equal(CurrentExe, IntegrationOwnership.TryParseExecutablePath(command));
    }

    [Fact]
    public void FormatShellOpenCommand_IncludesArgumentPlaceholderAndRoundTrips()
    {
        var command = IntegrationOwnership.FormatShellOpenCommand(SpacedExe);

        Assert.Equal("\"C:\\Apps\\TorrServe NT\\TorrServe.Windows.exe\" \"%1\"", command);
        Assert.True(IntegrationOwnership.IsOwnedCommand(command, SpacedExe));
        Assert.Equal(SpacedExe, IntegrationOwnership.TryParseExecutablePath(command));
    }

    [Theory]
    [InlineData("\"C:\\Apps\\TorrServe.Windows.exe\"")]
    [InlineData("C:\\Apps\\TorrServe.Windows.exe")]
    [InlineData("\"C:\\Apps\\TorrServe.Windows.exe\" --minimized")]
    [InlineData("\"c:\\apps\\torrserve.windows.exe\" \"C:\\My Files\\a.torrent\"")]
    public void IsOwnedCommand_AcceptsMatchingExecutableWithOptionalArguments(string command)
    {
        Assert.True(IntegrationOwnership.IsOwnedCommand(command, CurrentExe));
    }

    [Fact]
    public void IsOwnedCommand_AcceptsQuotedExecutablePathContainingSpaces()
    {
        Assert.True(IntegrationOwnership.IsOwnedCommand(
            "\"c:\\apps\\torrserve nt\\torrserve.windows.exe\" \"C:\\My Files\\a.torrent\"", SpacedExe));
        Assert.False(IntegrationOwnership.IsOwnedCommand(SpacedExe, SpacedExe));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"C:\\Other App\\Other.exe\"")]
    [InlineData("C:\\Other App\\Other.exe")]
    [InlineData("\"C:\\Apps\\TorrServe.Windows.exe\"extra")]
    [InlineData("\"C:\\Apps\\TorrServe.Windows.exe")]
    [InlineData("C:\\Apps\\TorrServe.Windows.exe\"")]
    [InlineData("\"C:\\Apps\\TorrServe.Windows.exe\" \"unterminated")]
    public void IsOwnedCommand_RejectsForeignMissingOrMalformedValues(string? command)
    {
        Assert.False(IntegrationOwnership.IsOwnedCommand(command, CurrentExe));
    }

    [Fact]
    public void IsOwnedCommand_RejectsOldBeta3PathEvenWithSameFileName()
    {
        Assert.False(IntegrationOwnership.IsOwnedCommand($"\"{OldBeta3Exe}\"", CurrentExe));
        Assert.False(IntegrationOwnership.IsOwnedCommand($"\"{OldBeta3Exe}\"", OldBeta3Exe + ".other"));
        Assert.False(IntegrationOwnership.IsOwnedCommand($"\"{ForeignExe}\"", CurrentExe));
    }

    [Fact]
    public void IsOwnedCommand_RejectsRelativeAndEmptyExpectedPaths()
    {
        Assert.False(IntegrationOwnership.IsOwnedCommand("TorrServe.Windows.exe", CurrentExe));
        Assert.False(IntegrationOwnership.IsOwnedCommand("\"C:\\Apps\\TorrServe.Windows.exe\"", ""));
        Assert.False(IntegrationOwnership.IsOwnedCommand("\"C:\\Apps\\TorrServe.Windows.exe\"", "TorrServe.Windows.exe"));
        Assert.False(IntegrationOwnership.IsOwnedCommand("\"C:\\Apps\\TorrServe.Windows.exe\"", null));
    }

    [Fact]
    public void IsOwnedCommand_ExpandsEnvironmentVariablesInCommand()
    {
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var expected = Path.Combine(windowsDir, "System32", "TorrServe.Windows.exe");

        Assert.True(IntegrationOwnership.IsOwnedCommand(
            "\"%SystemRoot%\\System32\\TorrServe.Windows.exe\" \"%1\"", expected));
    }

    [Fact]
    public void TryParseExecutablePath_ReturnsFullPathForUnquotedAbsolutePath()
    {
        var parsed = IntegrationOwnership.TryParseExecutablePath("C:\\Tools\\TorrServe.Windows.exe --flag");

        Assert.Equal("C:\\Tools\\TorrServe.Windows.exe", parsed);
    }

    [Fact]
    public void SplitCommandLine_ParsesQuotedPathsAndArguments()
    {
        var args = IntegrationOwnership.SplitCommandLine(
            "\"C:\\Program Files\\TorrServe NT\\TorrServe.Windows.exe\" \"C:\\My Files\\video (1).torrent\"");
        Assert.Equal(2, args.Count);
        Assert.Equal("C:\\Program Files\\TorrServe NT\\TorrServe.Windows.exe", args[0]);
        Assert.Equal("C:\\My Files\\video (1).torrent", args[1]);
    }

    [Fact]
    public void SplitCommandLine_HandlesEscapedQuotesAndUnterminatedInput()
    {
        var args = IntegrationOwnership.SplitCommandLine("\"C:\\Tools\\a\\\"b.exe\" arg");
        Assert.Equal(2, args.Count);
        Assert.Equal("C:\\Tools\\a\"b.exe", args[0]);
        Assert.Equal("arg", args[1]);
        Assert.Empty(IntegrationOwnership.SplitCommandLine("\"C:\\Tools\\unterminated.exe"));
    }
}
