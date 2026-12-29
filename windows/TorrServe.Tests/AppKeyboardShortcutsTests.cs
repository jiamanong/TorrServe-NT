using System.Linq;
using TorrServe.Windows.Services.Keyboard;
using Windows.System;
using Xunit;

namespace TorrServe.Tests;

public sealed class AppKeyboardShortcutsTests
{
    [Fact]
    public void Catalog_HasUniqueNonEmptyEntries()
    {
        var all = AppKeyboardShortcuts.All;
        Assert.Equal(13, all.Count);
        Assert.Equal(all.Count, all.Select(entry => entry.Id).Distinct().Count());
        foreach (var entry in all)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.TitleKey));
            Assert.NotEmpty(entry.DisplayKeys);
            Assert.NotEqual(AppShortcutScope.None, entry.Scope);
        }
    }

    [Fact]
    public void Catalog_CoversExactlyTheWiredNavigationLibraryAndViewShortcuts()
    {
        var ids = AppKeyboardShortcuts.All.Select(entry => entry.Id).ToArray();
        Assert.Equal(
            new[]
            {
                AppShortcutId.Library,
                AppShortcutId.Search,
                AppShortcutId.Settings,
                AppShortcutId.FocusSearch,
                AppShortcutId.Refresh,
                AppShortcutId.AddTorrentFile,
                AppShortcutId.AddMagnet,
                AppShortcutId.SelectAll,
                AppShortcutId.RemoveSelection,
                AppShortcutId.Escape,
                AppShortcutId.ViewList,
                AppShortcutId.ViewPosters,
                AppShortcutId.ViewCards,
            },
            ids);
    }

    [Fact]
    public void EveryEntryIsEitherAnAcceleratorOrAnExplicitlyHandledKey()
    {
        foreach (var entry in AppKeyboardShortcuts.All)
        {
            if (entry.AcceleratorKey is not null) continue;
            Assert.True(
                entry.IsNativeControlShortcut || entry.BareKey is not null,
                $"Entry {entry.Id} is listed but neither registered nor handled.");
        }
    }

    [Fact]
    public void NativeControlShortcut_IsOnlySelectAll()
    {
        var native = AppKeyboardShortcuts.All.Where(entry => entry.IsNativeControlShortcut).ToArray();
        Assert.Single(native);
        Assert.Equal(AppShortcutId.SelectAll, native[0].Id);
        Assert.Null(native[0].AcceleratorKey);
    }

    [Fact]
    public void Groups_CoverAllEntriesOnce()
    {
        var grouped = AppKeyboardShortcuts.Groups
            .SelectMany(group => AppKeyboardShortcuts.ForGroup(group))
            .ToArray();
        Assert.Equal(AppKeyboardShortcuts.All.Count, grouped.Length);
        Assert.Equal(AppKeyboardShortcuts.All.Count, grouped.Select(entry => entry.Id).Distinct().Count());
        foreach (var group in AppKeyboardShortcuts.Groups)
        {
            Assert.False(string.IsNullOrWhiteSpace(AppKeyboardShortcuts.GroupTitleKey(group)));
        }
    }

    [Fact]
    public void TryMatchBareKey_IsScoped()
    {
        Assert.True(AppKeyboardShortcuts.TryMatchBareKey(
            AppShortcutScope.Library, VirtualKey.F5, out var libraryRefresh));
        Assert.Equal(AppShortcutId.Refresh, libraryRefresh);

        Assert.True(AppKeyboardShortcuts.TryMatchBareKey(
            AppShortcutScope.Library, VirtualKey.Delete, out var remove));
        Assert.Equal(AppShortcutId.RemoveSelection, remove);

        Assert.True(AppKeyboardShortcuts.TryMatchBareKey(
            AppShortcutScope.Library, VirtualKey.Escape, out var escape));
        Assert.Equal(AppShortcutId.Escape, escape);

        Assert.True(AppKeyboardShortcuts.TryMatchBareKey(
            AppShortcutScope.Search, VirtualKey.F5, out var searchRefresh));
        Assert.Equal(AppShortcutId.Refresh, searchRefresh);

        Assert.False(AppKeyboardShortcuts.TryMatchBareKey(
            AppShortcutScope.Search, VirtualKey.Delete, out _));
        Assert.False(AppKeyboardShortcuts.TryMatchBareKey(
            AppShortcutScope.Window, VirtualKey.F5, out _));
    }

    [Fact]
    public void WindowNavigationAccelerators_KeepCtrl1Ctrl2CtrlComma()
    {
        var window = AppKeyboardShortcuts.All
            .Where(entry => (entry.Scope & AppShortcutScope.Window) != 0)
            .ToDictionary(entry => entry.Id);
        Assert.Equal(VirtualKey.Number1, window[AppShortcutId.Library].AcceleratorKey);
        Assert.Equal(VirtualKey.Number2, window[AppShortcutId.Search].AcceleratorKey);
        Assert.Equal((VirtualKey)188, window[AppShortcutId.Settings].AcceleratorKey);
        Assert.Equal(VirtualKeyModifiers.Control, window[AppShortcutId.Library].AcceleratorModifiers);
    }
}
