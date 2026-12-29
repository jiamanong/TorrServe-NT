using System;
using System.ComponentModel;
using System.Threading;
using Microsoft.UI.Dispatching;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Services.SystemTray;

/// <summary>
/// S2-DEF-01: single refresh owner for the tray icon and the popover. Status
/// and update-related settings events refresh the icon once and refresh the
/// popover only while it is visible; a same-burst PropertyChanged storm is
/// coalesced into one queued refresh. The popover refreshes itself when shown.
/// </summary>
internal sealed class SystemTrayRefreshDispatcher : IDisposable
{
    private readonly TorrServerStatusViewModel _status;
    private readonly SettingsViewModel _settings;
    private readonly Action<Action> _schedule;
    private readonly Action _refreshTray;
    private readonly Func<bool> _isWidgetVisible;
    private readonly Action _refreshWidget;
    private int _pending;
    private bool _disposed;

    public SystemTrayRefreshDispatcher(
        TorrServerStatusViewModel status,
        SettingsViewModel settings,
        DispatcherQueue? dispatcher,
        Action refreshTray,
        Func<bool> isWidgetVisible,
        Action refreshWidget)
        : this(status, settings, BuildScheduler(dispatcher), refreshTray, isWidgetVisible, refreshWidget)
    {
    }

    internal SystemTrayRefreshDispatcher(
        TorrServerStatusViewModel status,
        SettingsViewModel settings,
        Action<Action> schedule,
        Action refreshTray,
        Func<bool> isWidgetVisible,
        Action refreshWidget)
    {
        _status = status;
        _settings = settings;
        _schedule = schedule;
        _refreshTray = refreshTray;
        _isWidgetVisible = isWidgetVisible;
        _refreshWidget = refreshWidget;
        _status.PropertyChanged += OnStatusPropertyChanged;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    private static Action<Action> BuildScheduler(DispatcherQueue? dispatcher)
    {
        // Always defer through the dispatcher queue so synchronous bursts of
        // PropertyChanged calls collapse into one refresh on the next turn.
        // If the queue is shutting down the callback is dropped rather than
        // touching WinUI objects from a background thread.
        if (dispatcher is null) return action => action();
        return action => dispatcher.TryEnqueue(() => action());
    }

    internal void OnStatusPropertyChanged(object? sender, PropertyChangedEventArgs e) => RequestRefresh();

    internal void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.UpdatesInstalledVersion)
            or nameof(SettingsViewModel.AvailableTorrServerUpdate)
            or nameof(SettingsViewModel.TorrServerUpdateActivity)
            or nameof(SettingsViewModel.IsCheckingForTorrServerUpdates)
            or nameof(SettingsViewModel.IsInstallingTorrServerUpdate)
            or null
            or "")
        {
            RequestRefresh();
        }
    }

    private void RequestRefresh()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;
        _schedule(() =>
        {
            Interlocked.Exchange(ref _pending, 0);
            if (_disposed) return;
            _refreshTray();
            if (_isWidgetVisible()) _refreshWidget();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _status.PropertyChanged -= OnStatusPropertyChanged;
        _settings.PropertyChanged -= OnSettingsPropertyChanged;
    }
}
