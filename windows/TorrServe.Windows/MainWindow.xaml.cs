using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TorrServe.Windows.AppLifecycle;
using WinRT;

namespace TorrServe.Windows;

public sealed partial class MainWindow : Window
{
    private readonly IServiceProvider _services;
    private readonly TorrServe.Windows.ViewModels.SettingsViewModel _settings;
    private readonly global::Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private readonly global::Windows.UI.ViewManagement.AccessibilitySettings _accessibilitySettings = new();
    private readonly SolidColorBrush _titleBarAccentBrush = new();
    private bool _backdropUnsupported;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private const byte TitleBarAccentAlphaLight = 0x2E;
    private const byte TitleBarAccentAlphaDark = 0x4D;

    public MainWindow(IServiceProvider services)
    {
        _services = services;
        InitializeComponent();

        // Title bar icon. The csproj's <ApplicationIcon> only embeds the
        // icon into the EXE manifest (visible in File Explorer / taskbar /
        // Alt-Tab); WinUI 3 windows do not auto-display the EXE manifest
        // icon in the title bar. AppWindow.SetIcon (WinAppSDK 1.0+; this
        // project uses 2.6.5) takes a file path to an .ico and rebinds
        // the title-bar system icon at runtime.
        //
        // For unpackaged apps (WindowsPackageType=None) AppContext.BaseDirectory
        // resolves to the build output folder that holds the EXE. The .ico
        // is deployed there by the WinUI SDK implicit content glob (and
        // also by an explicit <Content Include="..." CopyToOutputDirectory>
        // entry added in this same change set as a forward-safety net).
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        ConfigureWindowChrome();

        // Default launch size: 1280x800 DIPs guarantees the body region crosses
        // the WideState threshold (>=960) even at 150% DPI on a 1280-px monitor.
        // Without an explicit size, WinUI 3 picks ~800x600 or 1024x768 at 100% DPI
        // which lands in MediumState or NarrowState and collapses the detail column.
        AppWindow.Resize(new global::Windows.Graphics.SizeInt32(1280, 800));

        // W10.28: close-to-tray. When the tray icon is enabled, closing the
        // main window hides it instead of exiting (macOS parity:
        // applicationShouldTerminateAfterLastWindowClosed returns false and the
        // status item keeps the app reachable). With the tray icon disabled the
        // window close exits as before so the process cannot become unreachable.
        AppWindow.Closing += OnAppWindowClosing;

        AppNavigation.SelectedItem = AppNavigation.MenuItems[0];
        // W11-rf3: suppress the startup keyboard focus ring on the Library
        // nav item (see OnStartupNavItemGotFocus).
        ((NavigationViewItem)AppNavigation.MenuItems[0]).GotFocus += OnStartupNavItemGotFocus;
        // Navigate to the Library page on launch. The W08 vertical slice
        // ships Library only; Search and Offline menu items remain in the
        // NavigationView but resolve to no page until W08 follow-ups land.
        ContentFrame.Navigate(typeof(TorrServe.Windows.Views.LibraryPage), _services);
        RegisterKeyboardAccelerators();

        // W09.8: sidebar section visibility (Settings -> Interface & Search).
        // The shell owns the NavigationView, so it applies the persisted
        // show/hide state; the Settings page only writes the preference.
        // Library is never hideable, so the launch page above stays valid.
        _settings = _services.GetRequiredService<TorrServe.Windows.ViewModels.SettingsViewModel>();
        _settings.NavigationVisibilityChanged += OnNavigationVisibilityChanged;
        UpdateNotice.DetailsRequested += OnUpdateNoticeDetailsRequested;
        _ = _settings.LoadNavigationPreferencesAsync();

        // W10.7: kick the persisted executable path load on the singleton
        // TorrServerStatusViewModel on first window activation. WinUI 3's
        // Window class does not expose a virtual OnActivated (unlike UWP),
        // so subscribe to the Activated event and run InitializeAsync once.
        // The actual await happens on a background thread; SetExecutablePath
        // inside InitializeAsync marshals back to UI.
        Activated += OnFirstActivated;
        // W09.12: re-read the per-app notification permission whenever the
        // window regains focus, so returning from Windows Settings updates
        // the General tab caption without a restart.
        Activated += OnWindowActivatedRefreshNotifications;
        // PM-022: activation trigger for the TorrServer update scheduler
        // (deduped/coalesced by the scheduler; never awaited on the UI thread).
        Activated += OnWindowActivatedUpdateCheck;

        // W07.4: drain cold-launch activations. The first launch arrives
        // here as an ordinary Activated event; the runtime has already
        // populated AppInstance.GetCurrent().GetActivatedEventArgs() with
        // the same payload App.xaml.cs would have read had we processed it
        // there. Route through the activation service so the Library
        // sees the magnet / .torrent workflow on the first paint.
        // Reactivation is handled by OnRedirectedActivation below — the
        // runtime raises the same Activated event on the main instance
        // after RedirectActivationToAsync from the second instance.
        var activation = _services.GetRequiredService<WindowsAppActivationService>();
        _ = DrainActivationAsync(activation);
    }

    // W10.28: tray widget "Window" / "Settings" / "Updates" actions and the
    // hide-to-tray close handler.
    public void ShowMainWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter
            && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }
        Activate();
    }

    public void OpenSettingsCategory(TorrServe.Windows.Settings.SettingsCategoryId category)
    {
        _settings.RequestCategory(category);
        ShowMainWindow();
        OpenSettings();
    }

    private bool _closingPromptOpen;

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // W10.28: tray-on close hides the window instead of exiting.
        if (_settings.MenuBarIconVisible)
        {
            args.Cancel = true;
            sender.Hide();
            return;
        }
        // D2: tray-off close is asynchronous (prompt or graceful shutdown), so
        // keep the window alive here and exit through App.ShutdownAsync.
        args.Cancel = true;
        if (_closingPromptOpen) return;
        var coordinator = _services.GetService(typeof(TorrServe.Windows.Services.OfflineDownloadCoordinator))
            as TorrServe.Windows.Services.OfflineDownloadCoordinator;
        if (coordinator is null || !coordinator.HasActiveDownload)
        {
            await App.ShutdownAsync();
            return;
        }
        _closingPromptOpen = true;
        try
        {
            // Two-button ContentDialog on unpackaged WinAppSDK is known to
            // crash (W10.22 review-fix #2); if ShowAsync throws, fall back to
            // Pause & Exit so the download still checkpoints cleanly.
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = TorrServe.Windows.Localization.Loc.Get("OfflineDownload.ConfirmClose.Title", "Close TorrServe?"),
                Content = TorrServe.Windows.Localization.Loc.Get("OfflineDownload.ConfirmClose.Message", "An offline download is still in progress. Pause and exit, or keep the window open?"),
                PrimaryButtonText = TorrServe.Windows.Localization.Loc.Get("OfflineDownload.ConfirmClose.PauseAndExit", "Pause & Exit"),
                CloseButtonText = TorrServe.Windows.Localization.Loc.Get("OfflineDownload.ConfirmClose.Stay", "Stay"),
                DefaultButton = ContentDialogButton.Close,
            };
            ContentDialogResult result;
            try
            {
                result = await dialog.ShowAsync();
            }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainWindow] Close prompt failed; pausing and exiting: {ex.GetType().Name}: {ex.Message}");
                result = ContentDialogResult.Primary;
            }
            if (result == ContentDialogResult.Primary)
            {
                sender.Hide();
                await App.ShutdownAsync();
            }
        }
        finally
        {
            _closingPromptOpen = false;
        }
    }

    private bool _activationDrained;
    private async System.Threading.Tasks.Task DrainActivationAsync(WindowsAppActivationService activation)
    {
        if (_activationDrained) return;
        _activationDrained = true;
        try
        {
            // W07.4 review-fix #1: pull the cold-launch args from the
            // current AppInstance and hand them to Capture explicitly.
            // Capture no longer queries GetActivatedEventArgs internally,
            // so the cold-launch path (MainWindow constructor) and the
            // warm-launch path (App.OnRedirectedActivation) supply the
            // exact args they observed instead of relying on the running
            // instance's GetActivatedEventArgs to be the right thing
            // twice in a row.
            var args = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent()
                .GetActivatedEventArgs();
            var router = _services.GetRequiredService<TorrServe.Core.Abstractions.IAppActivationRouter>();
            var requests = activation.Capture(args);
            await activation.RouteAsync(router, requests).ConfigureAwait(true);
        }
        catch (System.Exception ex)
        {
            // Activation is best-effort. The user can still paste a
            // magnet or add a .torrent file from the in-app UI; we never
            // want a shell payload to bring down the dispatcher.
            System.Diagnostics.Debug.WriteLine(
                $"[MainWindow] Activation drain failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private bool _initializeKicked;
    private void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_initializeKicked) return;
        _initializeKicked = true;
        _ = InitializeServerAsync();
    }

    // W11-rf3: keyboard-driven startup (Enter in Explorer / Run) makes
    // XAML focus the first focusable element - the Library nav item - with
    // FocusState.Keyboard, painting the black system focus rectangle over
    // the selected pill. The first time that item receives focus (the
    // automatic startup focus), re-assert the same focus as Pointer so no
    // ring is drawn; Tab/arrows set Keyboard again and the ring returns.
    private bool _startupFocusNormalized;
    private void OnStartupNavItemGotFocus(object sender, RoutedEventArgs e)
    {
        if (_startupFocusNormalized) return;
        _startupFocusNormalized = true;
        if (sender is NavigationViewItem item && item.FocusState == FocusState.Keyboard)
        {
            item.Focus(FocusState.Pointer);
        }
    }

    private void OnWindowActivatedRefreshNotifications(object sender, WindowActivatedEventArgs args)
        => _settings.RefreshNotificationPermission();

    private void OnWindowActivatedUpdateCheck(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) return;
        try
        {
            _ = _services.GetRequiredService<TorrServe.Windows.Services.TorrServerUpdateScheduler>()
                .NotifyActivationAsync();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MainWindow] update scheduler activation trigger failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// W09.7: the persisted executable-path load, plus the General-tab
    /// "Start TorrServer when the app opens" preference. macOS counterpart is
    /// <c>applicationDidFinishLaunching</c> scheduling <c>startServer</c> 0.2 s
    /// after launch (AppDelegate.swift:198-202).
    /// <para>
    /// <see cref="TorrServe.Windows.ViewModels.TorrServerStatusViewModel.RefreshAsync"/>
    /// runs first so an externally running TorrServer lands in
    /// <c>ExternalRunning</c> and <c>CanStart</c> stays false - the same
    /// duplicate-process guard the status probe uses on every tick. Auto-start
    /// never overrides an explicit Start/Stop choice: it runs once, at startup.
    /// </para>
    /// </summary>
    private async System.Threading.Tasks.Task InitializeServerAsync()
    {
        try
        {
            var status = _services.GetRequiredService<TorrServe.Windows.ViewModels.TorrServerStatusViewModel>();
            await status.InitializeAsync();

            var store = _services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            if (!await TorrServe.Windows.Settings.AppBehaviorSettings
                    .GetAutoStartServerAsync(store).ConfigureAwait(true))
            {
                return;
            }

            await status.RefreshAsync();
            if (!status.CanStart) return;
            // W09.12: auto-start at launch must not raise a "Server started"
            // notification; only an explicit Start does. Running is raised
            // inside StartLifecycleAsync, so clearing afterwards only drops a
            // flag left by a start that failed before any state change.
            var notifications = _services.GetService<TorrServe.Windows.Services.AppNotifications.INotificationDispatcher>();
            notifications?.SuppressNextServerStarted();
            try
            {
                await status.StartLifecycleAsync();
            }
            finally
            {
                notifications?.ClearSuppressedServerStarted();
            }
        }
        catch (System.Exception ex)
        {
            // Startup is best-effort: the user can still press Start.
            System.Diagnostics.Debug.WriteLine(
                $"[MainWindow] Auto-start failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // W10.18 review-fix #1: the custom toggle switches the NavigationView
    // between the accepted always-expanded Left mode and LeftMinimal
    // (icon-only). Selection and ContentFrame are untouched; the button
    // lives in the root Grid's pane-width column, so it stays visible in
    // both states and follows the pane edge on resize.
    private bool _paneExpanded = true;

    private void OnTogglePaneClick(object sender, RoutedEventArgs e)
    {
        _paneExpanded = !_paneExpanded;
        AppNavigation.PaneDisplayMode = _paneExpanded
            ? NavigationViewPaneDisplayMode.Left
            : NavigationViewPaneDisplayMode.LeftMinimal;
        PaneDividerLeftColumn.Width = new GridLength(_paneExpanded ? 214 : 47);
        // LeftMinimal gives the whole window to the page; reserve the
        // 48-DIP rail for the toggle button so it cannot cover the header.
        ContentFrame.Margin = _paneExpanded
            ? new Thickness(0)
            : new Thickness(48, 0, 0, 0);
        // rf8: PaneFooter items don't participate in MUX's
        // PaneAndTopLevelItemStates, so SettingsNavItem keeps its
        // expanded geometry. Hide it in LeftMinimal so the 48-DIP rail
        // stays clean (just the toggle button above + TorrServer card
        // below).
        SettingsNavItem.Visibility = _paneExpanded
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnNavigationSelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        // W10.13 r5: Settings lives in PaneFooter as a standalone
        // NavigationViewItem (SettingsNavItem) so its position between
        // the flex gap and the TorrServer card is structural, not
        // framework-order-dependent. It is NOT part of MenuItems, so
        // its selection state is synchronised manually: any primary-nav
        // selection clears the Settings row's chrome and restores the
        // selection indicators hidden by OnSettingsNavItemTapped.
        if (args.SelectedItem is NavigationViewItem)
        {
            SettingsNavItem.IsSelected = false;
            SetSelectionIndicatorsVisible(AppNavigation, true);
        }

        if (args.SelectedItem is not NavigationViewItem item) return;
        if (item.Tag is not string tag) return;

        Type? target = tag switch
        {
            "Library" => typeof(TorrServe.Windows.Views.LibraryPage),
            "Search" => typeof(TorrServe.Windows.Views.SearchPage),
            "Offline" => typeof(TorrServe.Windows.Views.OfflinePage),
            "Settings" => typeof(TorrServe.Windows.Views.SettingsPage),
            _ => null,
        };
        if (target is null) return;

        // Avoid redundant re-navigation when re-selecting the current page.
        if (ContentFrame.CurrentSourcePageType == target) return;
        ContentFrame.Navigate(target, _services);
    }

    /// <summary>
    /// W10.13 r5: Settings row in PaneFooter. NavigationViewItem outside
    /// MenuItems / FooterMenuItems does not participate in the
    /// NavigationView selection model, so tap handling is manual: mark
    /// the row selected, clear the primary-nav selection (which removes
    /// the blue chrome from Library / Search / Offline), and navigate
    /// the ContentFrame to SettingsPage. Routing stays symmetrical with
    /// the Tag-based switch above.
    /// </summary>
    private void OnSettingsNavItemTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
        => OpenSettings();

    // TSB-2: sidebar update notice details link opens Settings -> Updates.
    private void OnUpdateNoticeDetailsRequested(object? sender, System.EventArgs e)
    {
        _settings.RequestCategory(TorrServe.Windows.Settings.SettingsDeepLinks.UpdateNotice);
        OpenSettings();
    }

    /// <summary>
    /// W10.23: body shared by the Settings row tap and the Ctrl+, accelerator.
    /// </summary>
    private void OpenSettings()
    {
        // WinUI 3 quirk: SelectedItem = null hides the selected pill but
        // leaves the per-item selection INDICATOR element visible on the
        // last selected MenuItems row (observed as a thin blue sliver on
        // Library while Settings is active). Assigning SelectedItem =
        // SettingsNavItem is silently ignored by the framework (the
        // PaneFooter item is outside MenuItems / FooterMenuItems), so
        // selection is manual: clear SelectedItem, collapse every
        // SelectionIndicator element in the visual tree (restored by
        // OnNavigationSelectionChanged when a primary item is picked),
        // then paint the Settings row's own chrome.
        AppNavigation.SelectedItem = null;
        foreach (var entry in AppNavigation.MenuItems)
        {
            if (entry is NavigationViewItem nvi) nvi.IsSelected = false;
        }
        SetSelectionIndicatorsVisible(AppNavigation, false);
        SettingsNavItem.IsSelected = true;
        if (ContentFrame.CurrentSourcePageType == typeof(TorrServe.Windows.Views.SettingsPage)) return;
        ContentFrame.Navigate(typeof(TorrServe.Windows.Views.SettingsPage), _services);
    }

    /// <summary>
    /// Keyboard parity for the PaneFooter Settings row: Tapped covers
    /// mouse / touch / pen, but a standalone NavigationViewItem outside
    /// the selection model does not invoke on Enter / Space. Route both
    /// keys through the same handler so keyboard users keep the
    /// MenuItems-era activation path.
    /// </summary>
    private void OnSettingsNavItemKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.Enter
            || e.Key == global::Windows.System.VirtualKey.Space)
        {
            OnSettingsNavItemTapped(sender, null!);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Walks the visual tree and toggles every element named
    /// "SelectionIndicator" (the per-item leading bar inside the WinUI 3
    /// NavigationViewItemPresenter template). Used to remove the
    /// stranded indicator the framework leaves on the last selected
    /// MenuItems row after SelectedItem = null, and to restore default
    /// behaviour when the primary nav regains selection.
    /// shortcut: depends on the internal template part name
    /// "SelectionIndicator"; if a future WinAppSDK renames it, the
    /// sliver regression returns - upgrade by re-testing Settings
    /// selection on the new SDK and re-mapping the part name.
    /// </summary>
    private static void SetSelectionIndicatorsVisible(DependencyObject root, bool visible)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == "SelectionIndicator")
            {
                fe.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
            SetSelectionIndicatorsVisible(child, visible);
        }
    }

    /// <summary>
    /// W09.8: applies the persisted "Show Search" / "Show Offline" choices to
    /// the NavigationView, then makes sure the frame is not left showing a
    /// page whose entry was just hidden. macOS does the same in two places -
    /// setJackettEnabled / setShowsOfflineSection redirect to Library
    /// (AppDelegate+Actions.swift:527-529, 536-538) and ApplicationRootView's
    /// onChange handlers repeat the guard for bindings that change elsewhere
    /// (ApplicationRootView.swift:63-75).
    /// </summary>
    private void ApplyNavigationVisibility()
    {
        var showSearch = _settings.ShowSearchSection;
        var showOffline = _settings.ShowOfflineSection;

        SearchNavItem.Visibility = showSearch ? Visibility.Visible : Visibility.Collapsed;
        OfflineNavItem.Visibility = showOffline ? Visibility.Visible : Visibility.Collapsed;

        // Collapsed items cannot be clicked or reached by keyboard, so the
        // only way onto a hidden page is the frame already showing it.
        var current = ContentFrame.CurrentSourcePageType;
        var hiddenPageIsOpen =
            (!showSearch && current == typeof(TorrServe.Windows.Views.SearchPage))
            || (!showOffline && current == typeof(TorrServe.Windows.Views.OfflinePage));
        if (hiddenPageIsOpen)
        {
            NavigateToLibrary();
        }
    }

    private void OnNavigationVisibilityChanged(object? sender, System.EventArgs e)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(ApplyNavigationVisibility);
            return;
        }

        ApplyNavigationVisibility();
    }

    /// <summary>
    /// W06.2 review-fix #1: programmatic navigation from LibraryPage's
    /// "Download queued" InfoBar action button to the Offline downloads
    /// page. Finds the Offline NavigationViewItem by its literal
    /// <c>Tag="Offline"</c> (declared at MainWindow.xaml:58) and assigns
    /// it as the selected item. The existing OnNavigationSelectionChanged
    /// handler picks the assignment up and routes to OfflinePage via
    /// the ContentFrame.
    /// </summary>
    public void NavigateToOffline()
    {
        // W09.8: Offline downloads is a hideable section. An explicit request
        // to see the downloads re-enables it instead of dead-ending on a
        // missing nav item - the same shape as macOS onOpenOfflinePreview
        // (AppDelegate+Window.swift:107-112), which sets the section visible
        // before selecting it.
        if (!_settings.ShowOfflineSection)
        {
            _settings.ShowOfflineSection = true;
        }

        foreach (var item in AppNavigation.MenuItems)
        {
            if (item is Microsoft.UI.Xaml.Controls.NavigationViewItem nvi
                && nvi.Tag?.ToString() == "Offline")
            {
                AppNavigation.SelectedItem = nvi;
                return;
            }
        }
    }

    /// <summary>
    /// S-F.1 rf6 Stream B: programmatic navigation from the Offline
    /// page's "Open Library" CTA to the Library page. Mirrors
    /// <see cref="NavigateToOffline"/> — finds the Library
    /// NavigationViewItem by its literal <c>Tag="Library"</c> (declared
    /// at MainWindow.xaml:134) and assigns it as the selected item.
    /// The existing OnNavigationSelectionChanged handler picks the
    /// assignment up and routes to LibraryPage via the ContentFrame.
    /// </summary>
    public void NavigateToLibrary()
    {
        // shortcut: mirrors NavigateToOffline above. rf6 Stream B
        // supersedes the rf4/rf5 S-F.5 deferral because rf6 IS the
        // consumer (the Open Library CTA in OfflinePage toolbar).
        foreach (var item in AppNavigation.MenuItems)
        {
            if (item is Microsoft.UI.Xaml.Controls.NavigationViewItem nvi
                && nvi.Tag?.ToString() == "Library")
            {
                AppNavigation.SelectedItem = nvi;
                return;
            }
        }
    }

    // PM-080: window-level navigation shortcuts come from the shared
    // AppKeyboardShortcuts model (same source as the Keyboard settings
    // reference). Registered in code on the always-present NavigationView so
    // they stay active on every page; markup accelerators crashed startup
    // with 0xC000027B.
    private void RegisterKeyboardAccelerators()
        => TorrServe.Windows.Services.Keyboard.AppKeyboardShortcuts.RegisterAccelerators(
            AppNavigation.KeyboardAccelerators,
            TorrServe.Windows.Services.Keyboard.AppShortcutScope.Window,
            OnAppShortcutInvoked);

    private void OnAppShortcutInvoked(TorrServe.Windows.Services.Keyboard.AppShortcutId id)
    {
        switch (id)
        {
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.Library:
                NavigateToLibrary();
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.Search:
                SelectPrimaryNavItem("Search");
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.Settings:
                OpenSettings();
                break;
        }
    }

    private void SelectPrimaryNavItem(string tag)
    {
        foreach (var item in AppNavigation.MenuItems)
        {
            if (item is Microsoft.UI.Xaml.Controls.NavigationViewItem nvi
                && nvi.Tag?.ToString() == tag)
            {
                AppNavigation.SelectedItem = nvi;
                return;
            }
        }
    }

    // Window acrylic slice: transparent title row, DesktopAcrylicBackdrop with a
    // solid SurfaceWindowBrush layer as the fallback, caption colors and a
    // neutral (theme-colored) window border. See
    // reports/window-acrylic-2026-12-22.md.
    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        RootGrid.Loaded += (_, _) => ApplyWindowChrome();
        RootGrid.ActualThemeChanged += (_, _) => ApplyWindowChrome();
        try
        {
            _uiSettings.AdvancedEffectsEnabledChanged += (_, _) =>
                DispatcherQueue.TryEnqueue(ApplyWindowBackdrop);
            _uiSettings.ColorValuesChanged += (_, _) =>
                DispatcherQueue.TryEnqueue(ApplyWindowChrome);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[MainWindow] UISettings subscribe failed: {ex.GetType().Name}: {ex.Message}");
        }
        try
        {
            _accessibilitySettings.HighContrastChanged += (_, _) =>
                DispatcherQueue.TryEnqueue(ApplyWindowChrome);
        }
        catch (System.Exception ex)
        {
            // Unpackaged apps: 0x80070490 on subscription (observed); the HighContrast
            // getter still works and ColorValuesChanged re-checks it.
            System.Diagnostics.Debug.WriteLine(
                $"[MainWindow] HighContrastChanged subscribe failed: {ex.GetType().Name}: {ex.Message}");
        }

        ApplyWindowChrome();
    }

    private void ApplyWindowChrome()
    {
        // Central live-theme refresh for converter/code-behind bound brushes
        // (Library status words, metadata chip, drop hint, display-mode picker,
        // Search/Settings health chips). RootGrid stays alive across cached
        // pages and the tray, unlike a single page's ActualThemeChanged.
        Converters.ThemeBrushProxy.Refresh(RootGrid.ActualTheme, IsHighContrast());
        ApplyTitleBarAccent();
        ApplyTitleBarColors();
        ApplyWindowBorder();
        ApplyWindowBackdrop();
        SquareNavigationPaneCorners();
    }

    // W10.29-rf5: taskbar-like accent tint over the existing DesktopAcrylicBackdrop.
    // High Contrast uses the opaque system window token; solid mode composites the
    // same translucent tint over SolidBackgroundLayer.
    private void ApplyTitleBarAccent()
    {
        if (IsHighContrast())
        {
            SetTitleBarAccentFallback();
            return;
        }
        try
        {
            var accent = _uiSettings.GetColorValue(
                global::Windows.UI.ViewManagement.UIColorType.Accent);
            var alpha = RootGrid.ActualTheme == ElementTheme.Dark
                ? TitleBarAccentAlphaDark
                : TitleBarAccentAlphaLight;
            _titleBarAccentBrush.Color = global::Windows.UI.Color.FromArgb(
                alpha, accent.R, accent.G, accent.B);
            TitleBarDragRegion.Background = _titleBarAccentBrush;
        }
        catch (System.Exception ex)
        {
            SetTitleBarAccentFallback();
            System.Diagnostics.Debug.WriteLine(
                $"[MainWindow] UISettings accent read failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void SetTitleBarAccentFallback()
    {
        if (ResolveThemeBrush("TitleBarAccentBrush") is { } brush)
        {
            TitleBarDragRegion.Background = brush;
        }
    }

    // W10.29-rf5: stock NavigationView rounds RootSplitView's right corners via
    // OverlayCornerRadius; at the title hairline / divider junction the 8-DIP arc
    // exposed raw DesktopAcrylicBackdrop (bright on light wallpapers). The matching
    // ContentGrid corner is squared by NavigationViewContentGridCornerRadius in App.xaml.
    private void SquareNavigationPaneCorners()
    {
        if (FindNamedDescendant(AppNavigation, "RootSplitView") is SplitView splitView)
        {
            splitView.CornerRadius = new CornerRadius(0);
        }
    }

    private static FrameworkElement? FindNamedDescendant(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name)
            {
                return element;
            }
            if (FindNamedDescendant(child, name) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }

    private bool IsHighContrast()
    {
        try
        {
            return _accessibilitySettings.HighContrast;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    // W12-acrylic-tune: DesktopAcrylicController renders blur -> luminosity layer ->
    // tint layer, so LuminosityOpacity is the knob that covers the blurred desktop
    // (measured: 0.85 leaves 15 percent show-through, 0 leaves 100 percent visible
    // luminance) and TintOpacity only tints that show-through. The NavigationView
    // pane/content backgrounds read as raw acrylic on screen (the WindowSidebar/
    // ContentLayerBrush veils in App.xaml only paint the Settings rail), so the
    // acrylic carries the target. Same recipe as TrayPopupBackdrop.Tint (15 percent
    // blurred wallpaper + 85 percent tint). Light: TintColor #EAEAEA. Dark: #1F1F22.
    private void ApplyWindowBackdrop()
    {
        var solid = Program.SolidBackground
            || _backdropUnsupported
            || IsHighContrast()
            || !_uiSettings.AdvancedEffectsEnabled;

        if (solid)
        {
            ReleaseAcrylic();
            SolidBackgroundLayer.Visibility = Visibility.Visible;
            return;
        }

        if (_acrylicController is null)
        {
            try
            {
                if (!DesktopAcrylicController.IsSupported())
                {
                    _backdropUnsupported = true;
                }
                else
                {
                    var config = new SystemBackdropConfiguration { IsInputActive = true };
                    var controller = new DesktopAcrylicController();
                    controller.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
                    controller.SetSystemBackdropConfiguration(config);
                    _backdropConfig = config;
                    _acrylicController = controller;
                }
            }
            catch (System.Exception ex)
            {
                _backdropUnsupported = true;
                ReleaseAcrylic();
                System.Diagnostics.Debug.WriteLine(
                    $"[MainWindow] DesktopAcrylicController unavailable, using solid background: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (_acrylicController is not null && _backdropConfig is not null)
        {
            var dark = RootGrid.ActualTheme == ElementTheme.Dark;
            _backdropConfig.Theme = dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
            if (dark)
            {
                _acrylicController.TintColor = global::Windows.UI.Color.FromArgb(255, 0x1F, 0x1F, 0x22);
                _acrylicController.TintOpacity = 0.85f;
                _acrylicController.LuminosityOpacity = 0.85f;
            }
            else
            {
                _acrylicController.TintColor = global::Windows.UI.Color.FromArgb(255, 0xEA, 0xEA, 0xEA);
                _acrylicController.TintOpacity = 0.85f;
                _acrylicController.LuminosityOpacity = 0.85f;
            }
        }

        SolidBackgroundLayer.Visibility = _acrylicController is null
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ReleaseAcrylic()
    {
        if (_acrylicController is not null)
        {
            try
            {
                _acrylicController.Dispose();
            }
            catch (System.Exception)
            {
                // Dispose on a detached/hidden window may throw; the backdrop is
                // being torn down anyway and the solid layer covers the window.
            }
            _acrylicController = null;
            _backdropConfig = null;
        }
        SystemBackdrop = null;
    }

    private void ApplyTitleBarColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        try
        {
            var titleBar = AppWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            if (ResolveThemeColor("TitleBarForegroundBrush") is { } foreground)
            {
                titleBar.ButtonForegroundColor = foreground;
                titleBar.ButtonHoverForegroundColor = foreground;
                titleBar.ButtonPressedForegroundColor = foreground;
            }
            if (ResolveThemeColor("TitleBarInactiveForegroundBrush") is { } inactiveForeground)
            {
                titleBar.ButtonInactiveForegroundColor = inactiveForeground;
            }
            // High Contrast swaps hover/pressed glyphs to SystemColorHighlightTextColor
            // over the SystemColorHighlightColor button background.
            if (ResolveThemeColor("TitleBarButtonHoverForegroundBrush") is { } hoverForeground)
            {
                titleBar.ButtonHoverForegroundColor = hoverForeground;
            }
            if (ResolveThemeColor("TitleBarButtonPressedForegroundBrush") is { } pressedForeground)
            {
                titleBar.ButtonPressedForegroundColor = pressedForeground;
            }
            if (ResolveThemeColor("TitleBarButtonHoverBackgroundBrush") is { } hover)
            {
                titleBar.ButtonHoverBackgroundColor = hover;
            }
            if (ResolveThemeColor("TitleBarButtonPressedBackgroundBrush") is { } pressed)
            {
                titleBar.ButtonPressedBackgroundColor = pressed;
            }
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[MainWindow] Title bar colors failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private SolidColorBrush? ResolveThemeBrush(string key)
    {
        var themeKey = IsHighContrast()
            ? "HighContrast"
            : RootGrid.ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        // App.xaml hosts its ThemeDictionaries inside a merged dictionary, so
        // Application.Resources.ThemeDictionaries is empty; walk the merges.
        return FindThemeBrush(Application.Current.Resources, themeKey, key);
    }

    private global::Windows.UI.Color? ResolveThemeColor(string key)
        => ResolveThemeBrush(key)?.Color;

    private static SolidColorBrush? FindThemeBrush(ResourceDictionary root, string themeKey, string key)
    {
        var themes = root.ThemeDictionaries;
        if (themes is not null
            && themes.ContainsKey(themeKey)
            && themes[themeKey] is ResourceDictionary theme
            && theme.ContainsKey(key)
            && theme[key] is SolidColorBrush brush)
        {
            return brush;
        }
        foreach (var merged in root.MergedDictionaries)
        {
            if (FindThemeBrush(merged, themeKey, key) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    private const int DwmwaBorderColor = 34;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // Replaces the system accent frame (ColorPrevalence) with the neutral theme
    // token. DWMWA_COLOR_NONE is not used: on this build it leaves a white 1 px
    // top row where the border used to be.
    private void ApplyWindowBorder()
    {
        if (ResolveThemeColor("WindowBorderBrush") is not { } color) return;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            // COLORREF is 0x00BBGGRR; alpha must stay 0 (high bit set means DWMWA_COLOR_NONE).
            var colorRef = color.R | (color.G << 8) | (color.B << 16);
            var hr = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref colorRef, sizeof(int));
            if (hr != 0)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[MainWindow] DWMWA_BORDER_COLOR failed: 0x{hr:X8}");
            }
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[MainWindow] DWMWA_BORDER_COLOR failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}