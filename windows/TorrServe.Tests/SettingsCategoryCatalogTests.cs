using System;
using System.Linq;
using TorrServe.Windows.Settings;
using TorrServe.Windows.ViewModels;
using Xunit;

namespace TorrServe.Tests;

public sealed class SettingsCategoryCatalogTests
{
    [Fact]
    public void DefaultCategory_IsGeneral()
    {
        Assert.Equal(SettingsCategoryId.General, SettingsCategoryCatalog.DefaultCategory);
        Assert.Equal(SettingsCategoryId.General, SettingsDeepLinks.Default);
    }

    [Fact]
    public void VisibleCategories_MatchOwnerDecisionOrder_AndHideReservedCatalog()
    {
        var ids = SettingsCategoryCatalog.Visible.Select(descriptor => descriptor.Id).ToArray();

        Assert.Equal(
            new[]
            {
                SettingsCategoryId.General,
                SettingsCategoryId.Server,
                SettingsCategoryId.Interface,
                SettingsCategoryId.MenuBar,
                SettingsCategoryId.Updates,
                SettingsCategoryId.Playback,
                SettingsCategoryId.Downloads,
                SettingsCategoryId.Metadata,
                SettingsCategoryId.Keyboard,
            },
            ids);
        Assert.DoesNotContain(SettingsCategoryId.Catalog, ids);
        Assert.Equal(10, SettingsCategoryCatalog.All.Count);
        Assert.Equal(9, SettingsCategoryCatalog.Visible.Count);
    }

    [Fact]
    public void AllDescriptors_HaveUniqueIdsAndResolvableKeysAndBodies()
    {
        Assert.Equal(
            SettingsCategoryCatalog.All.Count,
            SettingsCategoryCatalog.All.Select(descriptor => descriptor.Id).Distinct().Count());
        foreach (var descriptor in SettingsCategoryCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(descriptor.TitleKey));
            Assert.False(string.IsNullOrWhiteSpace(descriptor.SubtitleKey));
            Assert.EndsWith("Body", descriptor.BodyName);
        }
    }

    [Fact]
    public void BodyNames_MatchSettingsPagePanels()
    {
        var expected = new[]
        {
            (SettingsCategoryId.General, "GeneralBody"),
            (SettingsCategoryId.Server, "ServerBody"),
            (SettingsCategoryId.Interface, "InterfaceSearchBody"),
            (SettingsCategoryId.MenuBar, "MenuBarBody"),
            (SettingsCategoryId.Updates, "UpdatesBody"),
            (SettingsCategoryId.Playback, "PlaybackBody"),
            (SettingsCategoryId.Downloads, "DownloadsBody"),
            (SettingsCategoryId.Metadata, "MetadataBody"),
            (SettingsCategoryId.Keyboard, "KeyboardBody"),
        };
        foreach (var (id, body) in expected)
        {
            Assert.Equal(body, SettingsCategoryCatalog.ResolveVisible(id).BodyName);
        }
    }

    [Fact]
    public void IndexOfAndGetAt_RoundTripForVisibleCategories()
    {
        for (var index = 0; index < SettingsCategoryCatalog.Visible.Count; index++)
        {
            var id = SettingsCategoryCatalog.GetAt(index);
            Assert.Equal(index, SettingsCategoryCatalog.IndexOf(id));
        }
    }

    [Fact]
    public void ReservedCatalogAndOutOfRangeIndices_FallBackToGeneral()
    {
        Assert.Equal(-1, SettingsCategoryCatalog.IndexOf(SettingsCategoryId.Catalog));
        Assert.Equal(SettingsCategoryId.General, SettingsCategoryCatalog.GetAt(-1));
        Assert.Equal(SettingsCategoryId.General, SettingsCategoryCatalog.GetAt(999));
        Assert.Equal(SettingsCategoryId.General, SettingsCategoryCatalog.NormalizeVisible(SettingsCategoryId.Catalog));
        Assert.Equal(SettingsCategoryId.General, SettingsCategoryCatalog.ResolveVisible(SettingsCategoryId.Catalog).Id);
    }

    [Fact]
    public void DeepLinks_AddressStableCategoryIds()
    {
        Assert.Equal(SettingsCategoryId.Updates, SettingsDeepLinks.UpdateNotice);
        Assert.Equal(SettingsCategoryId.MenuBar, SettingsDeepLinks.TraySettings);
        Assert.Equal(SettingsCategoryId.Updates, SettingsDeepLinks.TrayUpdates);
    }

    [Fact]
    public void SettingsViewModel_RequestCategory_DefaultsToGeneralAndNormalizesReservedCatalog()
    {
        using var dir = new TempDirectory();
        var store = new JsonAppSettingsStore(dir.Combine("settings.json"));
        var viewModel = new SettingsViewModel(store, new Uri("http://localhost:8090"));

        Assert.Equal(SettingsCategoryId.General, viewModel.SelectedCategoryRequest);

        SettingsCategoryId? observed = null;
        viewModel.CategoryRequested += (sender, id) => observed = id;

        viewModel.RequestCategory(SettingsCategoryId.Catalog);
        Assert.Equal(SettingsCategoryId.General, viewModel.SelectedCategoryRequest);
        Assert.Equal(SettingsCategoryId.General, observed);

        viewModel.RequestCategory(SettingsCategoryId.MenuBar);
        Assert.Equal(SettingsCategoryId.MenuBar, viewModel.SelectedCategoryRequest);
        Assert.Equal(SettingsCategoryId.MenuBar, observed);
    }
}
