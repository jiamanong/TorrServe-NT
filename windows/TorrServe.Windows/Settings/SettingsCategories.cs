using System.Collections.Generic;
using System.Linq;

namespace TorrServe.Windows.Settings;

/// <summary>
/// PM-008/PM-009: stable settings category IDs replace positional indices in
/// deep links and page selection. Catalog is reserved for Phase 10 and is not
/// shown until that phase is approved.
/// </summary>
public enum SettingsCategoryId
{
    General,
    Server,
    Interface,
    MenuBar,
    Updates,
    Playback,
    Downloads,
    Metadata,
    Keyboard,
    Catalog,
}

public sealed record SettingsCategoryDescriptor(
    SettingsCategoryId Id,
    string TitleKey,
    string SubtitleKey,
    string BodyName,
    bool IsVisible = true);

public static class SettingsCategoryCatalog
{
    public static IReadOnlyList<SettingsCategoryDescriptor> All { get; } = new[]
    {
        new SettingsCategoryDescriptor(SettingsCategoryId.General,
            "SettingsPage.Category.General.Title", "SettingsPage.Category.General.Subtitle", "GeneralBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Server,
            "SettingsPage.Category.Server.Title", "SettingsPage.Category.Server.Subtitle", "ServerBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Interface,
            "SettingsPage.Category.InterfaceSearch.Title", "SettingsPage.Category.InterfaceSearch.Subtitle", "InterfaceSearchBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.MenuBar,
            "SettingsPage.Category.MenuBar.Title", "SettingsPage.Category.MenuBar.Subtitle", "MenuBarBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Updates,
            "SettingsPage.Category.Updates.Title", "SettingsPage.Category.Updates.Subtitle", "UpdatesBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Playback,
            "SettingsPage.Category.Playback.Title", "SettingsPage.Category.Playback.Subtitle", "PlaybackBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Downloads,
            "SettingsPage.Category.Downloads.Title", "SettingsPage.Category.Downloads.Subtitle", "DownloadsBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Metadata,
            "SettingsPage.Category.Metadata.Title", "SettingsPage.Category.Metadata.Subtitle", "MetadataBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Keyboard,
            "SettingsPage.Category.Keyboard.Title", "SettingsPage.Category.Keyboard.Subtitle", "KeyboardBody"),
        new SettingsCategoryDescriptor(SettingsCategoryId.Catalog,
            "SettingsPage.Category.Catalog.Title", "SettingsPage.Category.Catalog.Subtitle", "CatalogBody", IsVisible: false),
    };

    public static IReadOnlyList<SettingsCategoryDescriptor> Visible { get; } =
        All.Where(descriptor => descriptor.IsVisible).ToArray();

    public static SettingsCategoryId DefaultCategory => SettingsCategoryId.General;

    public static int IndexOf(SettingsCategoryId id)
    {
        for (var index = 0; index < Visible.Count; index++)
        {
            if (Visible[index].Id == id) return index;
        }
        return -1;
    }

    public static SettingsCategoryId GetAt(int index)
        => index >= 0 && index < Visible.Count ? Visible[index].Id : DefaultCategory;

    public static SettingsCategoryDescriptor ResolveVisible(SettingsCategoryId id)
    {
        foreach (var descriptor in Visible)
        {
            if (descriptor.Id == id) return descriptor;
        }
        return Visible[0];
    }

    public static SettingsCategoryId NormalizeVisible(SettingsCategoryId id)
        => ResolveVisible(id).Id;
}

/// <summary>
/// Deep-link call sites kept in one place so tray, sidebar, update notice and
/// tests agree on the destination category IDs.
/// </summary>
public static class SettingsDeepLinks
{
    public static SettingsCategoryId Default => SettingsCategoryCatalog.DefaultCategory;
    public static SettingsCategoryId UpdateNotice => SettingsCategoryId.Updates;
    public static SettingsCategoryId TraySettings => SettingsCategoryId.MenuBar;
    public static SettingsCategoryId TrayUpdates => SettingsCategoryId.Updates;
}
