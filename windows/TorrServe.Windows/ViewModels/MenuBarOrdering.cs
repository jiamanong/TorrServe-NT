using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TorrServe.Windows.ViewModels;

/// <summary>
/// W10.28-rf6: one chip of the Menu Bar popover section-order cloud.
/// macOS uses a draggable AppKit chip strip (MenuBarSectionOrderView.swift /
/// MenuBarSectionChipView.swift); the WinUI port renders the same chip cloud
/// in <see cref="TorrServe.Windows.Controls.MenuBarSectionOrderCloud"/>. The
/// chip is also a button: Enter/Space are reserved for the future activate
/// action, so focus/keyboard moves use Alt+Arrow. <see cref="IsShown"/> drives
/// the dimmed foreground applied by the control when the matching visibility
/// flag in <see cref="SettingsViewModel"/> is off.
/// </summary>
public sealed class MenuBarSectionOrderItem : INotifyPropertyChanged
{
    private bool _isShown;

    public MenuBarSectionOrderItem(string key, string displayName)
    {
        Key = key;
        DisplayName = displayName;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; }

    public string DisplayName { get; }

    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (_isShown == value) return;
            _isShown = value;
            RaisePropertyChanged();
        }
    }

    private void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
