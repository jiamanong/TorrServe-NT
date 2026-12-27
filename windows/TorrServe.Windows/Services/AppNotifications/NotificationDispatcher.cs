using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Windows.Settings;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Services.AppNotifications;

/// <summary>
/// Mirrors <c>AppNotificationSetting</c>. Read from
/// <c>AppNotificationManager.Default.Setting</c> after <c>Register()</c>.
/// </summary>
public enum NotificationPermissionState
{
    Enabled,
    DisabledForApplication,
    DisabledForUser,
    DisabledByGroupPolicy,
    DisabledByManifest,
    Unsupported,
}

public interface INotificationDispatcher
{
    /// <summary>Raised when the user clicks one of the app's notifications.</summary>
    event EventHandler? NotificationActivated;

    /// <summary>Load preferences, subscribe event sources, register with the OS.</summary>
    void Start();

    /// <summary>Unsubscribe sources and unregister from the OS before exit.</summary>
    void Unregister();

    void UpdatePreferences(AppNotificationPreferences preferences);

    NotificationPermissionState GetPermissionState();

    /// <summary>Auto-start at launch must not announce "Server started".</summary>
    void SuppressNextServerStarted();

    /// <summary>Drop the pending suppression when the start never produced a state change.</summary>
    void ClearSuppressedServerStarted();

    /// <summary>Update install restarts the server; suppress started/stopped noise.</summary>
    void SetServerLifecycleSuppressed(bool suppressed);

    void NotifyTorrServerUpdated(string? version);

    /// <summary>Unexpected failure (update rollback, download, installer).</summary>
    void NotifyCriticalError(string? message);
}

/// <summary>
/// W09.12: Windows App SDK app notification delivery, macOS
/// <c>NotificationController</c> parity. One singleton owns the OS
/// registration, the master + per-event gates, the sound decision and the
/// event sources. Windows has no API to grant or revoke notification
/// permission for an unpackaged app, so the master toggle only suppresses
/// delivery inside the app.
/// </summary>
public sealed class NotificationDispatcher : INotificationDispatcher
{
    private readonly IAppSettingsStore _store;
    private readonly TorrServerProcessManager _processManager;
    private readonly OfflineDownloadCoordinator _offlineCoordinator;
    private readonly object _gate = new();
    private readonly Dictionary<string, OfflineDownloadStatus> _offlineStatuses = new(StringComparer.OrdinalIgnoreCase);

    private AppNotificationPreferences _preferences = AppNotificationPreferences.Default;
    private DispatcherQueue? _dispatcher;
    private bool _started;
    private bool _supported;
    private bool _registered;
    // macOS AppDelegate+Monitoring.swift tracks hasAnnouncedRunningState so a
    // repeated Running state cannot re-announce.
    private bool _announcedRunning;
    private bool _suppressNextStarted;
    private bool _suppressServerLifecycle;

    public NotificationDispatcher(
        IAppSettingsStore store,
        TorrServerProcessManager processManager,
        OfflineDownloadCoordinator offlineCoordinator)
    {
        _store = store;
        _processManager = processManager;
        _offlineCoordinator = offlineCoordinator;
    }

    public event EventHandler? NotificationActivated;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        try
        {
            // Safe on the UI thread: AppNotificationPreferences.LoadAsync and
            // JsonAppSettingsStore use ConfigureAwait(false) on every await.
            _preferences = AppNotificationPreferences.LoadAsync(_store).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NotificationDispatcher] Load preferences failed: {ex.GetType().Name}");
        }

        _processManager.StateChanged += OnProcessStateChanged;
        _offlineCoordinator.SnapshotChanged += OnOfflineSnapshotChanged;
        SeedOfflineStatuses();

        try
        {
            _supported = AppNotificationManager.IsSupported();
            if (_supported)
            {
                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnNotificationInvoked;
                manager.Register();
                _registered = true;
            }
        }
        catch (Exception ex)
        {
            _supported = false;
            _registered = false;
            Debug.WriteLine($"[NotificationDispatcher] Register failed: {ex.GetType().Name}: {ex.Message}");
        }

        Debug.WriteLine(
            $"[NotificationDispatcher] Start supported={_supported} registered={_registered} " +
            $"permission={GetPermissionState()} enabled={_preferences.Enabled}");
    }

    public void Unregister()
    {
        if (!_started) return;
        _started = false;
        _processManager.StateChanged -= OnProcessStateChanged;
        _offlineCoordinator.SnapshotChanged -= OnOfflineSnapshotChanged;
        try
        {
            if (_registered)
            {
                AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
                AppNotificationManager.Default.Unregister();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NotificationDispatcher] Unregister failed: {ex.GetType().Name}: {ex.Message}");
        }
        _registered = false;
    }

    public void UpdatePreferences(AppNotificationPreferences preferences)
    {
        lock (_gate)
        {
            _preferences = preferences;
        }
    }

    public NotificationPermissionState GetPermissionState()
    {
        if (!_started || !_supported) return NotificationPermissionState.Unsupported;
        try
        {
            return AppNotificationManager.Default.Setting switch
            {
                AppNotificationSetting.Enabled => NotificationPermissionState.Enabled,
                AppNotificationSetting.DisabledForApplication => NotificationPermissionState.DisabledForApplication,
                AppNotificationSetting.DisabledForUser => NotificationPermissionState.DisabledForUser,
                AppNotificationSetting.DisabledByGroupPolicy => NotificationPermissionState.DisabledByGroupPolicy,
                AppNotificationSetting.DisabledByManifest => NotificationPermissionState.DisabledByManifest,
                _ => NotificationPermissionState.Unsupported,
            };
        }
        catch
        {
            return NotificationPermissionState.Unsupported;
        }
    }

    public void SuppressNextServerStarted()
    {
        lock (_gate)
        {
            _suppressNextStarted = true;
        }
    }

    public void ClearSuppressedServerStarted()
    {
        lock (_gate)
        {
            _suppressNextStarted = false;
        }
    }

    public void SetServerLifecycleSuppressed(bool suppressed)
    {
        // Read outside _gate: the process manager raises StateChanged under
        // its own lock, and the handler takes _gate.
        var wasRunning = _processManager.IsRunning;
        lock (_gate)
        {
            // macOS resyncs hasAnnouncedRunningState = processController.isRunning
            // when update activation ends (AppDelegate+Actions.swift:206), so a
            // suppressed restart cannot emit a false "Server started" later.
            if (_suppressServerLifecycle && !suppressed)
                _announcedRunning = wasRunning;
            _suppressServerLifecycle = suppressed;
        }
    }

    public void NotifyTorrServerUpdated(string? version)
    {
        var body = string.IsNullOrWhiteSpace(version)
            ? Localization.Loc.Get("Notification.TorrServerUpdated.NoVersion", "TorrServer was updated.")
            : Localization.Loc.Format("Notification.TorrServerUpdated.Version", "TorrServer {0} was installed.", version);
        Dispatch(
            AppNotificationEvent.TorrServerUpdated,
            Localization.Loc.Get("Notification.UpdateInstalled.Title", "Update installed"),
            body);
    }

    public void NotifyCriticalError(string? message)
    {
        Dispatch(
            AppNotificationEvent.CriticalError,
            Localization.Loc.Get("Notification.ServerError.Title", "TorrServer error"),
            string.IsNullOrWhiteSpace(message) ? Localization.Loc.Get("Notification.ServerError.Body", "TorrServer failed to start.") : message);
    }

    private void OnNotificationInvoked(
        AppNotificationManager sender,
        AppNotificationActivatedEventArgs args)
        => NotificationActivated?.Invoke(this, EventArgs.Empty);

    private void OnProcessStateChanged(object? sender, TorrServerProcessState state)
    {
        lock (_gate)
        {
            if (_suppressServerLifecycle) return;
        }

        switch (state.Status)
        {
            case TorrServerProcessStatus.Running:
            {
                var announce = false;
                lock (_gate)
                {
                    var suppressed = _suppressNextStarted;
                    _suppressNextStarted = false;
                    if (!suppressed && !_announcedRunning)
                    {
                        _announcedRunning = true;
                        announce = true;
                    }
                }
                if (announce)
                {
                    Dispatch(
                        AppNotificationEvent.ServerStarted,
                        Localization.Loc.Get("Notification.ServerStarted.Title", "TorrServer started"),
                        Localization.Loc.Get("Notification.ServerStarted.Body", "The server is ready."));
                }
                break;
            }
            case TorrServerProcessStatus.Failed:
            {
                lock (_gate)
                {
                    _announcedRunning = false;
                    _suppressNextStarted = false;
                }
                // Only the process manager's Failed state trips criticalError;
                // a probe Unreachable never publishes this state.
                Dispatch(
                    AppNotificationEvent.CriticalError,
                    Localization.Loc.Get("Notification.ServerError.Title", "TorrServer error"),
                    string.IsNullOrWhiteSpace(state.Error) ? Localization.Loc.Get("Notification.ServerError.Body", "TorrServer failed to start.") : state.Error);
                break;
            }
            case TorrServerProcessStatus.Stopped:
            {
                var announce = false;
                lock (_gate)
                {
                    _suppressNextStarted = false;
                    if (_announcedRunning)
                    {
                        _announcedRunning = false;
                        announce = true;
                    }
                }
                if (announce)
                {
                    Dispatch(
                        AppNotificationEvent.ServerStopped,
                        Localization.Loc.Get("Notification.ServerStopped.Title", "TorrServer stopped"),
                        Localization.Loc.Get("Notification.ServerStopped.Body", "The server has stopped."));
                }
                break;
            }
            case TorrServerProcessStatus.Stopping:
                break;
        }
    }

    private void SeedOfflineStatuses()
    {
        try
        {
            // Rows is mutated on the UI thread; Start runs there too.
            foreach (var row in _offlineCoordinator.Rows)
            {
                var path = row.Request?.DestinationPath ?? row.CompletedPath;
                if (string.IsNullOrEmpty(path)) continue;
                lock (_gate)
                {
                    _offlineStatuses[path] = row.Status;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NotificationDispatcher] Seed offline rows failed: {ex.GetType().Name}");
        }
    }

    private void OnOfflineSnapshotChanged(object? sender, OfflineDownloadRow row)
    {
        var path = row.Request?.DestinationPath ?? row.CompletedPath;
        if (string.IsNullOrEmpty(path)) return;

        var status = row.Status;
        var completed = false;
        var failed = false;
        lock (_gate)
        {
            var seen = _offlineStatuses.TryGetValue(path, out var previous);
            _offlineStatuses[path] = status;
            // First observation only seeds the baseline: rows restored at
            // launch arrive already Completed and must not notify.
            if (!seen || previous == status) return;
            if (status == OfflineDownloadStatus.Completed) completed = true;
            else if (status == OfflineDownloadStatus.Failed) failed = true;
        }

        if (completed)
        {
            Dispatch(
                AppNotificationEvent.OfflineDownloadCompleted,
                Localization.Loc.Get("Notification.OfflineCompleted.Title", "Offline download completed"),
                Path.GetFileName(path));
        }
        else if (failed)
        {
            var name = Path.GetFileName(path);
            Dispatch(
                AppNotificationEvent.OfflineDownloadFailed,
                Localization.Loc.Get("Notification.OfflineFailed.Title", "Offline download failed"),
                string.IsNullOrWhiteSpace(row.Error) ? name : $"{name}: {row.Error}");
        }
    }

    private void Dispatch(AppNotificationEvent @event, string title, string body)
    {
        AppNotificationPreferences preferences;
        lock (_gate)
        {
            preferences = _preferences;
        }

        if (!preferences.Enabled)
        {
            Debug.WriteLine($"[NotificationDispatcher] suppressed master-off event={@event}");
            return;
        }
        if (!preferences.IsEnabled(@event))
        {
            Debug.WriteLine($"[NotificationDispatcher] suppressed event-off event={@event}");
            return;
        }
        if (!_registered)
        {
            Debug.WriteLine($"[NotificationDispatcher] suppressed not-registered event={@event}");
            return;
        }

        var sound = preferences.PlaysSound;
        var dispatcher = _dispatcher;
        if (dispatcher is not null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() => Show(@event, title, body, sound));
        }
        else
        {
            Show(@event, title, body, sound);
        }
    }

    private void Show(AppNotificationEvent @event, string title, string body, bool sound)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddText(title)
                .AddText(body);
            if (sound) builder.SetAudioEvent(AppNotificationSoundEvent.Default);
            else builder.MuteAudio();

            AppNotificationManager.Default.Show(builder.BuildNotification());
            Debug.WriteLine(
                $"[NotificationDispatcher] shown event={@event} sound={sound} permission={GetPermissionState()}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"[NotificationDispatcher] Show failed event={@event}: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
