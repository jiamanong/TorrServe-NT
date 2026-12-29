using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TorrServe.Windows.Services.Keyboard;

[Flags]
public enum AppShortcutScope
{
    None = 0,
    Window = 1,
    Library = 2,
    Search = 4,
}

public enum AppShortcutGroup
{
    Navigation,
    Library,
    LibraryView,
}

public enum AppShortcutId
{
    Library,
    Search,
    Settings,
    FocusSearch,
    Refresh,
    AddTorrentFile,
    AddMagnet,
    SelectAll,
    RemoveSelection,
    Escape,
    ViewList,
    ViewPosters,
    ViewCards,
}

/// <summary>
/// PM-080: one model for the wired Windows shortcuts. The same entries
/// register the keyboard accelerators and build the Keyboard settings
/// reference, so the reference cannot list an action that is not wired.
/// macOS parity: AppKeyboardShortcuts.swift (Cmd maps to Ctrl, Option to Alt).
/// </summary>
public sealed record AppKeyboardShortcut(
    AppShortcutId Id,
    AppShortcutGroup Group,
    AppShortcutScope Scope,
    string TitleKey,
    string? DescriptionKey,
    IReadOnlyList<string> DisplayKeys,
    VirtualKey? AcceleratorKey,
    VirtualKeyModifiers AcceleratorModifiers,
    VirtualKey? BareKey,
    bool IsNativeControlShortcut = false);

public static class AppKeyboardShortcuts
{
    private const string NavPrefix = "SettingsPage.Keyboard.";
    private const VirtualKey OemComma = (VirtualKey)188;

    private static readonly AppKeyboardShortcut[] Entries =
    {
        new(AppShortcutId.Library, AppShortcutGroup.Navigation, AppShortcutScope.Window,
            NavPrefix + "Nav.Library", null, new[] { "Ctrl+1" },
            VirtualKey.Number1, VirtualKeyModifiers.Control, null),
        new(AppShortcutId.Search, AppShortcutGroup.Navigation, AppShortcutScope.Window,
            NavPrefix + "Nav.Search", null, new[] { "Ctrl+2" },
            VirtualKey.Number2, VirtualKeyModifiers.Control, null),
        new(AppShortcutId.Settings, AppShortcutGroup.Navigation, AppShortcutScope.Window,
            NavPrefix + "Nav.Settings", null, new[] { "Ctrl+," },
            OemComma, VirtualKeyModifiers.Control, null),
        new(AppShortcutId.FocusSearch, AppShortcutGroup.Navigation, AppShortcutScope.Library | AppShortcutScope.Search,
            NavPrefix + "SearchPage", null, new[] { "Ctrl+F" },
            VirtualKey.F, VirtualKeyModifiers.Control, null),
        new(AppShortcutId.Refresh, AppShortcutGroup.Navigation, AppShortcutScope.Library | AppShortcutScope.Search,
            NavPrefix + "RefreshPage", null, new[] { "Ctrl+R", "F5" },
            VirtualKey.R, VirtualKeyModifiers.Control, VirtualKey.F5),

        new(AppShortcutId.AddTorrentFile, AppShortcutGroup.Library, AppShortcutScope.Library,
            NavPrefix + "Library.AddFile", null, new[] { "Ctrl+O" },
            VirtualKey.O, VirtualKeyModifiers.Control, null),
        new(AppShortcutId.AddMagnet, AppShortcutGroup.Library, AppShortcutScope.Library,
            NavPrefix + "Library.AddMagnet", NavPrefix + "Library.AddMagnet.Description", new[] { "Ctrl+L" },
            VirtualKey.L, VirtualKeyModifiers.Control, null),
        new(AppShortcutId.SelectAll, AppShortcutGroup.Library, AppShortcutScope.Library,
            NavPrefix + "Library.SelectAll", NavPrefix + "Library.SelectAll.Description", new[] { "Ctrl+A" },
            null, VirtualKeyModifiers.None, null, IsNativeControlShortcut: true),
        new(AppShortcutId.RemoveSelection, AppShortcutGroup.Library, AppShortcutScope.Library,
            NavPrefix + "Library.RemoveSelected", NavPrefix + "Library.RemoveSelected.Description", new[] { "Delete" },
            null, VirtualKeyModifiers.None, VirtualKey.Delete),
        new(AppShortcutId.Escape, AppShortcutGroup.Library, AppShortcutScope.Library,
            NavPrefix + "Library.CancelRemoval", null, new[] { "Escape" },
            null, VirtualKeyModifiers.None, VirtualKey.Escape),

        new(AppShortcutId.ViewList, AppShortcutGroup.LibraryView, AppShortcutScope.Library,
            NavPrefix + "LibraryView.List", null, new[] { "Ctrl+Alt+1" },
            VirtualKey.Number1, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, null),
        new(AppShortcutId.ViewPosters, AppShortcutGroup.LibraryView, AppShortcutScope.Library,
            NavPrefix + "LibraryView.Posters", null, new[] { "Ctrl+Alt+2" },
            VirtualKey.Number2, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, null),
        new(AppShortcutId.ViewCards, AppShortcutGroup.LibraryView, AppShortcutScope.Library,
            NavPrefix + "LibraryView.Cards", null, new[] { "Ctrl+Alt+3" },
            VirtualKey.Number3, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, null),
    };

    public static IReadOnlyList<AppKeyboardShortcut> All => Entries;

    public static IReadOnlyList<AppShortcutGroup> Groups { get; } =
        new[] { AppShortcutGroup.Navigation, AppShortcutGroup.Library, AppShortcutGroup.LibraryView };

    public static string GroupTitleKey(AppShortcutGroup group) => group switch
    {
        AppShortcutGroup.Navigation => NavPrefix + "AppNavigation",
        AppShortcutGroup.Library => NavPrefix + "Library.Title",
        AppShortcutGroup.LibraryView => NavPrefix + "LibraryView.Title",
        _ => NavPrefix + "AppNavigation",
    };

    public static IEnumerable<AppKeyboardShortcut> ForGroup(AppShortcutGroup group)
    {
        foreach (var entry in Entries)
        {
            if (entry.Group == group) yield return entry;
        }
    }

    public static bool TryMatchBareKey(AppShortcutScope scope, VirtualKey key, out AppShortcutId id)
    {
        foreach (var entry in Entries)
        {
            if ((entry.Scope & scope) != 0 && entry.BareKey == key)
            {
                id = entry.Id;
                return true;
            }
        }
        id = default;
        return false;
    }

    /// <summary>
    /// Registers the model's accelerators for one scope. Native control
    /// shortcuts (ListView Ctrl+A) and bare keys (F5, Delete, Escape) are
    /// intentionally not registered as KeyboardAccelerators.
    /// </summary>
    public static void RegisterAccelerators(
        IList<KeyboardAccelerator> target,
        AppShortcutScope scope,
        Action<AppShortcutId> onInvoked)
    {
        foreach (var entry in Entries)
        {
            if ((entry.Scope & scope) == 0) continue;
            if (entry.IsNativeControlShortcut || entry.AcceleratorKey is not { } key) continue;
            var id = entry.Id;
            var accelerator = new KeyboardAccelerator
            {
                Key = key,
                Modifiers = entry.AcceleratorModifiers,
            };
            accelerator.Invoked += (sender, args) =>
            {
                args.Handled = true;
                try
                {
                    onInvoked(id);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AppKeyboardShortcuts] handler failed id={id} error={ex.GetType().Name}");
                }
            };
            target.Add(accelerator);
        }
    }
}
