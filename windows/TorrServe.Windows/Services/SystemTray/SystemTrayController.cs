using System;
using System.ComponentModel;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using TorrServe.Windows.ViewModels;
using TorrServe.Windows.Views;

namespace TorrServe.Windows.Services.SystemTray;

/// <summary>
/// W10.28: connects the existing status/settings singletons with the tray icon
/// and the compact widget window. No new polling loop: the icon and tooltip
/// follow PropertyChanged on the shared singletons.
/// </summary>
public sealed class SystemTrayController : IDisposable
{
    private readonly IServiceProvider _services;
    private readonly TorrServerStatusViewModel _status;
    private readonly SettingsViewModel _settings;
    private readonly SystemTrayService _tray;
    private readonly DispatcherQueue _dispatcher;
    private SystemTrayWidgetWindow? _widget;
    private bool _disposed;

    public SystemTrayController(IServiceProvider services, MainWindow mainWindow)
    {
        _services = services;
        _status = services.GetRequiredService<TorrServerStatusViewModel>();
        _settings = services.GetRequiredService<SettingsViewModel>();
        _dispatcher = mainWindow.DispatcherQueue;
        _tray = new SystemTrayService();
        _tray.Clicked += OnTrayClicked;
        _status.PropertyChanged += OnStatusPropertyChanged;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        _settings.MenuBarPreferencesChanged += OnMenuBarPreferencesChanged;
    }

    public void Start() => ApplyTrayVisibility();

    private void ApplyTrayVisibility()
    {
        if (_disposed) return;
        if (!_settings.MenuBarIconVisible)
        {
            _tray.Remove();
            _widget?.HideWidget();
            return;
        }
        RefreshTray();
    }

    private void RefreshTray()
    {
        if (_disposed || !_settings.MenuBarIconVisible) return;
        _tray.Update(ResolveIconPath(), Localization.Loc.Format("Tray.TooltipPrefix", "TorrServe — {0}", _status.SidebarStatusText));
    }

    private string ResolveIconPath()
    {
        // SP-68: switch on the typed status; never compare localized captions.
        var variant = _status.StatusKind switch
        {
            TorrServerStatusKind.Failed => "error",
            TorrServerStatusKind.Working => "working",
            TorrServerStatusKind.Running =>
                _status.LifecycleKind == TorrServerLifecycleKind.ExternalRunning ? "external" : "running",
            _ => "stopped",
        };

        return Path.Combine(AppContext.BaseDirectory, "Assets", "tray", $"tray-{variant}.ico");
    }

    private void OnStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
        => OnUi(() =>
        {
            RefreshTray();
            _widget?.RefreshWidget();
        });

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.UpdatesInstalledVersion)
            or nameof(SettingsViewModel.AvailableTorrServerUpdate)
            or nameof(SettingsViewModel.TorrServerUpdateActivity)
            or nameof(SettingsViewModel.IsCheckingForTorrServerUpdates)
            or nameof(SettingsViewModel.IsInstallingTorrServerUpdate)
            or null
            or "")
        {
            OnUi(() =>
            {
                RefreshTray();
                _widget?.RefreshWidget();
            });
        }
    }

    private void OnMenuBarPreferencesChanged(object? sender, EventArgs e)
        => OnUi(ApplyTrayVisibility);

    private void OnTrayClicked(object? sender, EventArgs e)
    {
        if (_disposed || !_settings.MenuBarIconVisible) return;
        OnUi(ToggleWidget);
    }

    private void ToggleWidget()
    {
        _widget ??= new SystemTrayWidgetWindow(_services, Quit);
        if (_widget.IsShownNow)
        {
            _widget.HideWidget();
            return;
        }
        // Clicking the tray icon deactivates (hides) the popup first; that click
        // must close the popup, not reopen it.
        if (_widget.WasHiddenByDeactivationRecently) return;
        _widget.ShowNearCursor();
    }

    private void OnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    private void Quit()
    {
        // SP-57: tray Quit uses the single graceful shutdown path: pause any
        // active offline download, stop the manager-owned TorrServer child,
        // release notifications + the tray icon, then exit. An external
        // TorrServer is not tracked by TorrServerProcessManager and is left
        // running.
        _ = App.ShutdownAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tray.Clicked -= OnTrayClicked;
        _status.PropertyChanged -= OnStatusPropertyChanged;
        _settings.PropertyChanged -= OnSettingsPropertyChanged;
        _settings.MenuBarPreferencesChanged -= OnMenuBarPreferencesChanged;
        _tray.Dispose();
    }
}
