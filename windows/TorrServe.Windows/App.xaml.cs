using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Windows.AppLifecycle;
using TorrServe.Windows.Composition;
using TorrServe.Windows.Services.SystemTray;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows;

public partial class App : Application
{
    private Window? _window;
    private WindowsAppActivationService? _activationService;
    private SystemTrayController? _tray;
    private TorrServe.Windows.Services.AppNotifications.INotificationDispatcher? _notifications;
    private IBackendLogger _logger = NullBackendLogger.Instance;

    /// <summary>
    /// Composition root for the W08 Library vertical slice. Built once
    /// in <see cref="OnLaunched"/> before <see cref="MainWindow"/> is
    /// constructed; consumed by pages via constructor injection of
    /// <see cref="IServiceProvider"/>.
    /// </summary>
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>
    /// The single <see cref="MainWindow"/> instance, exposed so the
    /// Library page's file-picker handler can pass its HWND to
    /// <c>WinRT.Interop.InitializeWithWindow.Initialize</c> in
    /// unpackaged WinAppSDK 2.6.5 mode.
    /// </summary>
    public static Window MainWindowInstance => ((App)Current)._window!;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Services = AppServices.Build();
        _logger = Services.GetRequiredService<IBackendLogger>();
        _logger.Information("App", $"startup version={TorrServe.Windows.Services.AppUpdates.AppUpdateStartup.CurrentVersion()}");
        if (Program.StartupRecoveryError is { } recoveryError)
            _logger.Warning("App", $"startup update recovery failed error={recoveryError}");

        // W07.4 / F-01: the single-instance gate (FindOrRegisterForKey +
        // RedirectActivationToAsync + Environment.Exit for a second launch)
        // now runs in Program.Main before settings load or AppServices.Build,
        // so OnLaunched only executes for the primary instance. This method
        // just subscribes to redirected activations from any future second
        // launch. The event fires after RedirectActivationToAsync hands the
        // payload to this instance; we route through the same
        // WindowsAppActivationService the cold launch uses so the Library VM
        // receives every activation through one path.
        var keyInstance = Program.KeyInstance
            ?? Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(Program.InstanceKey);
        _activationService = Services.GetService(typeof(WindowsAppActivationService)) as WindowsAppActivationService;
        keyInstance.Activated += OnRedirectedActivation;

        // W09.12: Windows app notification delivery. Start after the
        // single-instance gate so a second instance never touches the
        // primary's registration. A click on the app's toast brings the main
        // window back, same as a redirected second launch.
        _notifications = Services.GetRequiredService<TorrServe.Windows.Services.AppNotifications.INotificationDispatcher>();
        _notifications.NotificationActivated += OnNotificationActivated;
        _notifications.Start();

        _window = new MainWindow(Services);
        _window.Activate();

        // PM-006: after the window is up, confirm a pending self-update so the
        // exit helper keeps the new files; failures before this roll back.
        try
        {
            TorrServe.Windows.Services.AppUpdates.AppUpdateStartup.ConfirmLaunchIfPending();
        }
        catch (Exception ex)
        {
            _logger.Warning("App", $"update launch confirmation failed error={ex.GetType().Name}", ex);
        }

        // W10.28: system tray (Windows counterpart of the macOS menu bar).
        // Load the persisted tray preferences first so the close-to-tray
        // behaviour in MainWindow sees the saved value even before Settings
        // has ever been opened; the controller shows the icon immediately
        // from the in-code default and re-applies on MenuBarPreferencesChanged.
        _ = Services.GetRequiredService<SettingsViewModel>().LoadMenuBarPreferencesAsync();
        _tray = new SystemTrayController(Services, (MainWindow)_window);
        _tray.Start();

        // PM-022: load the persisted TorrServer update preference before
        // starting the scheduler so the launch check evaluates the real
        // setting instead of the in-memory default.
        _ = StartUpdateSchedulerAsync();
    }

    private async System.Threading.Tasks.Task StartUpdateSchedulerAsync()
    {
        try
        {
            var settings = Services.GetRequiredService<SettingsViewModel>();
            await settings.LoadAutoUpdatePreferenceAsync();
            if (System.Threading.Volatile.Read(ref _shutdownStarted) != 0) return;
            Services.GetRequiredService<TorrServe.Windows.Services.TorrServerUpdateScheduler>().Start();
        }
        catch (Exception ex)
        {
            _logger.Warning("App", $"update scheduler start failed error={ex.GetType().Name}", ex);
        }
    }

    private int _shutdownStarted;

    /// <summary>
    /// SP-57 / D2: single graceful exit shared by the tray Quit command and
    /// the tray-off window close. Pauses an active offline download through
    /// the checkpoint path (~2 s budget), asks the engine-owned TorrServer
    /// child to stop (~3 s budget, then a forced kill), unregisters
    /// notifications and removes the tray icon, then exits. Idempotent.
    /// </summary>
    public static System.Threading.Tasks.Task ShutdownAsync()
        => ((App)Current).ShutdownCoreAsync();

    private async System.Threading.Tasks.Task ShutdownCoreAsync()
    {
        if (System.Threading.Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;
        _logger.Information("App", "shutdown requested");
        try
        {
            try
            {
                if (Services.GetService(typeof(TorrServe.Windows.Services.OfflineDownloadCoordinator)) is TorrServe.Windows.Services.OfflineDownloadCoordinator coordinator)
                    await coordinator.PauseForShutdownAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                _logger.Warning("App", $"shutdown offline pause failed error={ex.GetType().Name}", ex);
            }

            // RR-007: stop the scheduler and cancel an in-flight update or
            // downgrade before touching the TorrServer process, so the
            // coordinator can finish its rollback/restore while the app is
            // still alive. All waits are bounded.
            try
            {
                if (Services.GetService(typeof(TorrServe.Windows.Services.TorrServerUpdateScheduler)) is TorrServe.Windows.Services.TorrServerUpdateScheduler scheduler)
                {
                    try
                    {
                        await scheduler.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException ex)
                    {
                        _logger.Warning("App", "shutdown update scheduler stop timed out", ex);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning("App", $"shutdown update scheduler stop failed error={ex.GetType().Name}", ex);
                    }
                    finally
                    {
                        try { scheduler.Dispose(); }
                        catch (Exception ex) { _logger.Warning("App", $"shutdown update scheduler dispose failed error={ex.GetType().Name}", ex); }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning("App", $"shutdown update scheduler failed error={ex.GetType().Name}", ex);
            }

            try
            {
                if (Services.GetService(typeof(SettingsViewModel)) is SettingsViewModel settings)
                {
                    var completed = await settings.ShutdownUpdateOperationsAsync(TimeSpan.FromSeconds(13));
                    if (!completed)
                        _logger.Warning("App", "shutdown update operations still running after timeout");
                }
            }
            catch (Exception ex)
            {
                _logger.Warning("App", $"shutdown update operations failed error={ex.GetType().Name}", ex);
            }

            try
            {
                if (Services.GetService(typeof(TorrServe.Windows.Services.TorrServerProcessManager)) is TorrServe.Windows.Services.TorrServerProcessManager processManager)
                {
                    try
                    {
                        // S7.17.1: StopAsync(3s) first waits up to 3s of passive
                        // grace BEFORE killing the child, so the outer bound must
                        // be strictly larger than that grace window. A 3s outer
                        // bound timed out on every live child and fell back to
                        // processManager.Dispose(), which blocks while racing the
                        // still-running StopAsync (app never exited).
                        await processManager.StopAsync(TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(6));
                    }
                    catch (TimeoutException ex)
                    {
                        _logger.Warning("App", "shutdown TorrServer stop timed out, forcing kill", ex);
                        try
                        {
                            if (processManager.ProcessId is int pid)
                            {
                                using var child = System.Diagnostics.Process.GetProcessById(pid);
                                child.Kill(entireProcessTree: true);
                            }
                        }
                        catch (Exception killEx)
                        {
                            _logger.Warning("App", $"shutdown TorrServer force kill failed error={killEx.GetType().Name}", killEx);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning("App", $"shutdown TorrServer stop failed error={ex.GetType().Name}", ex);
            }

            try { _notifications?.NotificationActivated -= OnNotificationActivated; } catch { }
            try { _notifications?.Unregister(); } catch { }
            try { _tray?.Dispose(); } catch { }
        }
        finally
        {
            _logger.Information("App", "shutdown complete");
            try { await _logger.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            // Tray Quit previously called Environment.Exit directly; the
            // process still terminates the same way after the bounded work.
            Environment.Exit(0);
        }
    }

    private void OnNotificationActivated(object? sender, EventArgs e)
    {
        if (_window is not MainWindow mainWindow) return;
        var dispatcher = mainWindow.DispatcherQueue;
        if (dispatcher is not null && !dispatcher.HasThreadAccess)
            dispatcher.TryEnqueue(mainWindow.ShowMainWindow);
        else
            mainWindow.ShowMainWindow();
    }

    private void OnRedirectedActivation(object? sender, Microsoft.Windows.AppLifecycle.AppActivationArguments args)
    {
        // W07.4 review-fix #1: use the redirected args DIRECTLY instead of
        // re-querying AppInstance.GetCurrent().GetActivatedEventArgs(). The
        // running instance's GetActivatedEventArgs returns the args the
        // running process was started with, not the redirected payload that
        // just arrived over IPC — so the previous code processed the
        // original cold-launch argv on every warm activation, silently
        // dropping each new magnet/.torrent the user triggered.
        //
        // The runtime also forwards the original Activated event to the
        // main window that already exists; the second instance exits via
        // Environment.Exit(0) after RedirectActivationToAsync completes
        // synchronously, so by the time this handler runs there is exactly
        // one MainWindow bound to the redirected payload.
        // W10.28: a second launch while the main window is hidden to the tray
        // must bring the existing window back instead of staying invisible.
        if (_window is MainWindow mainWindow)
        {
            var dispatcher = mainWindow.DispatcherQueue;
            if (dispatcher is not null && !dispatcher.HasThreadAccess)
                dispatcher.TryEnqueue(mainWindow.ShowMainWindow);
            else
                mainWindow.ShowMainWindow();
        }

        var service = _activationService;
        if (service is null) return;
        var router = Services.GetService(typeof(TorrServe.Core.Abstractions.IAppActivationRouter))
            as TorrServe.Core.Abstractions.IAppActivationRouter;
        if (router is null) return;
        // W07.7 review-fix: RouteAsync's Task is fire-and-forget from this
        // event-handler signature, so any unobserved exception (router
        // threw before LibraryViewModel.AddMagnetAsync / AddTorrentFileAsync
        // could catch it, or an I/O failure outside those try/catch blocks)
        // would otherwise vanish with no Debug trace and no user-visible
        // feedback. The router itself surfaces known failures through
        // LibraryViewModel.ReportError; we only log anything that escapes
        // the router to keep a diagnostic trail for W07.7 verification.
        _ = RouteRedirectedAsync(service, router, args);
    }

    private async System.Threading.Tasks.Task RouteRedirectedAsync(
        WindowsAppActivationService service,
        TorrServe.Core.Abstractions.IAppActivationRouter router,
        Microsoft.Windows.AppLifecycle.AppActivationArguments args)
    {
        try
        {
            // W07.7 review-fix: emit a kind-only log entry BEFORE handing
            // off so a future W07.7 warm run can prove the primary instance
            // actually received the redirected activation (and not just
            // that the second process exited via RedirectActivationToAsync).
            // No payload is logged - only args.Kind and the parser's verdict
            // (request count and per-request Kind), so magnet URIs and
            // .torrent paths do not leak into the backend log.
            var requests = service.CaptureRedirected(args);
            _logger.Information(
                "App",
                $"redirected activation kind={args.Kind} routed={requests.Count} requests=[{string.Join(",", requests.Select(r => r.Kind.ToString()))}]");
            await service.RouteAsync(router, requests).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.Warning("App", $"redirected activation route failed error={ex.GetType().Name}", ex);
        }
    }
}
