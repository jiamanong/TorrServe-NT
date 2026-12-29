using System.Collections.Generic;
using System.Linq;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

public sealed class SettingsSearchIndexTests
{
    private static SettingsSearchEntry Entry(
        string title,
        string group = "",
        string description = "",
        SettingsCategoryId category = SettingsCategoryId.General,
        bool isGroup = false,
        string categoryName = "General")
        => new(category, categoryName, group, title, description, isGroup);

    [Fact]
    public void Normalize_FoldsCaseAndDiacritics()
    {
        Assert.Equal("елка иод", SettingsSearchIndex.Normalize("Ёлка Йод"));
        Assert.Equal("speed", SettingsSearchIndex.Normalize("SPEED"));
        Assert.Equal(string.Empty, SettingsSearchIndex.Normalize(null));
        Assert.Equal("   ", SettingsSearchIndex.Normalize("   "));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Search_EmptyQuery_ReturnsNoResults(string? query)
    {
        var entries = new[] { Entry("Speed display unit") };
        Assert.Empty(SettingsSearchIndex.Search(query, entries));
    }

    [Fact]
    public void Search_MatchesEnglishCaseInsensitively()
    {
        var entries = new[] { Entry("Speed display unit") };

        var results = SettingsSearchIndex.Search("SPEED", entries);

        Assert.Single(results);
        Assert.Equal("Speed display unit", results[0].Title);
    }

    [Fact]
    public void Search_FoldsRussianDiacritics()
    {
        var entries = new[]
        {
            Entry("Ёлка"),
            Entry("Показать все"),
        };

        Assert.Single(SettingsSearchIndex.Search("елка", entries));
        Assert.Single(SettingsSearchIndex.Search("показат", entries));
        Assert.Empty(SettingsSearchIndex.Search("еж", entries));
    }

    [Fact]
    public void Search_SplitsWhitespaceForChineseQueries()
    {
        var entries = new[] { Entry("速度显示单位", description: "系统托盘") };

        var results = SettingsSearchIndex.Search("  速度   单位 ", entries);

        Assert.Single(results);
    }

    [Fact]
    public void Search_RequiresAllWordsAcrossTitleGroupAndDescription()
    {
        var entries = new[]
        {
            Entry("Show speed", group: "System tray", description: "Readout"),
        };

        Assert.Single(SettingsSearchIndex.Search("show tray", entries));
        Assert.Single(SettingsSearchIndex.Search("speed readout", entries));
        Assert.Empty(SettingsSearchIndex.Search("show missing", entries));
    }

    [Fact]
    public void Search_RanksExactThenPrefixThenContains()
    {
        var entries = new[]
        {
            Entry("Display speed"),
            Entry("Speed display unit"),
            Entry("Speed"),
        };

        var results = SettingsSearchIndex.Search("speed", entries);

        Assert.Equal(new[] { "Speed", "Speed display unit", "Display speed" }, results.Select(r => r.Title).ToArray());
    }

    [Fact]
    public void Search_DeduplicatesByCategoryGroupTitle()
    {
        var entries = new[]
        {
            Entry("System tray", group: "Window"),
            Entry("System tray", group: "Window"),
            Entry("System tray", group: "Other"),
        };

        var results = SettingsSearchIndex.Search("system tray", entries);

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public void Search_SkipsRowRepeatingItsGroupHeading()
    {
        var entries = new[]
        {
            Entry("Startup", group: "Startup"),
            Entry("Startup", group: "", isGroup: true),
        };

        var results = SettingsSearchIndex.Search("startup", entries);

        Assert.Single(results);
        Assert.True(results[0].IsGroup);
    }

    [Fact]
    public void Search_BreaksTiesByCategoryOrderThenGroupThenTitle()
    {
        var entries = new List<SettingsSearchEntry>
        {
            Entry("Speed", category: SettingsCategoryId.MenuBar, categoryName: "Menu Bar"),
            Entry("Speed", category: SettingsCategoryId.General, categoryName: "General"),
        };

        var results = SettingsSearchIndex.Search("speed", entries);

        Assert.Equal(SettingsCategoryId.General, results[0].CategoryId);
        Assert.Equal(SettingsCategoryId.MenuBar, results[1].CategoryId);
    }

    [Fact]
    public void Search_ReturnsEmptyWhenNothingMatches()
    {
        var entries = new[] { Entry("Speed display unit") };
        Assert.Empty(SettingsSearchIndex.Search("zzzz", entries));
    }
}
