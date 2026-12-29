using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Windows.System;

namespace TorrServe.Windows.Views;

public sealed partial class SettingsPage : Page
{
    private readonly ViewModels.SettingsViewModel _viewModel;

    // Block 4: the Server card mirrors the macOS status / address / version
    // rows (MainWindowView.swift:66-135), so it reads the same singleton the
    // shell status view uses instead of keeping a second copy of lifecycle
    // state.
    internal ViewModels.TorrServerStatusViewModel TorrServerStatus { get; } =
        App.Services.GetRequiredService<ViewModels.TorrServerStatusViewModel>();
    // W12-settings-sources: shared SearchViewModel singleton drives the Settings
    // search-source panel (mode, providers, Jackett) and the Search flyout alike.
    internal ViewModels.SearchViewModel SearchSources { get; } =
        App.Services.GetRequiredService<ViewModels.SearchViewModel>();
    private System.Threading.CancellationTokenSource? _browseProbeCts;
    // W09.10: Playback player picker state. "custom" is a UI-only sentinel that
    // opens the .exe picker; every other non-system option stores its path.
    private const string PlaybackCustomPickerMode = "custom";
    private bool _syncingPlaybackPlayer;
    private bool _syncingLanguage;
    private int _playerLoadGeneration;
    // Label carrier for the picker, same shape as MetadataSourceOption: the
    // ComboBox shows ToString() so no ItemTemplate or converter is needed.
    private sealed class PlaybackPlayerOption
    {
        public PlaybackPlayerOption(string mode, string? path, string label)
        {
            Mode = mode;
            Path = path;
            Label = label;
        }

        public string Mode { get; }

        public string? Path { get; }

        public string Label { get; }

        public override string ToString() => Label;
    }

    public ViewModels.SettingsViewModel ViewModel => _viewModel;

    public SettingsPage()
        : this(App.Services.GetRequiredService<ViewModels.SettingsViewModel>())
    {
    }

    public SettingsPage(ViewModels.SettingsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        BuildKeyboardShortcutReference();
        // PM-008: seed the category selection from the stable category ID;
        // a fresh page lands on General (SettingsCategoryCatalog.DefaultCategory).
        CategoryList.SelectedIndex = Math.Max(0,
            TorrServe.Windows.Settings.SettingsCategoryCatalog.IndexOf(_viewModel.SelectedCategoryRequest));
        // W11-rf1: seed the language picker from the active language (a
        // "system" preference shows the resolved language, like macOS).
        _syncingLanguage = true;
        SelectActiveLanguage();
        _syncingLanguage = false;
        TorrServe.Windows.Settings.AppLanguageSettings.Changed += OnAppLanguageChanged;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        // W09.9: the lookup-order panel is only meaningful in Combined mode.
        // The VM raises the flag, the page owns the Visibility (same split as
        // the per-category bodies above) so the panel stays in the same visual
        // tree and keeps its rendered rows across category switches.
        _viewModel.PropertyChanged += OnSettingsViewModelPropertyChanged;
        // S-G: the Updates category persists the new executable path inside the
        // VM; the page mirrors it into the Server card and the status VM.
        _viewModel.TorrServerExecutableChanged += OnTorrServerExecutableChanged;
        // TSB-2: the sidebar update notice asks the cached page to show Updates.
        _viewModel.CategoryRequested += OnCategoryRequested;
    }

    private void OnCategoryRequested(
        object? sender,
        TorrServe.Windows.Settings.SettingsCategoryId category)
    {
        if (!string.IsNullOrEmpty(CategorySearchBox.Text))
            CategorySearchBox.Text = string.Empty;
        var index = TorrServe.Windows.Settings.SettingsCategoryCatalog.IndexOf(category);
        if (index >= 0 && index < CategoryList.Items.Count)
            CategoryList.SelectedIndex = index;
    }

    // H17-A: keep Loaded subscribed across navigations. With
    // NavigationCacheMode=Required the same SettingsPage instance is
    // reused, but Loaded still fires on every re-mount. Re-reading
    // PlayerSettings.GetAsync on each visit is cheap (semaphore-gated
    // JSON file) and ensures PlayerPathDisplay reflects the latest
    // persisted path even if the user picked a player via some other
    // surface (or updated it via the Settings clear flow).
    //
    // Idempotent against double-fire within the same mount: the
    // underlying PlayerSettings.GetAsync reads the JSON file each
    // call, so even simultaneous fires produce the same value.
    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // W09.2 review-fix: wire the Func<bool> callback that gates
            // CanSaveTmdbKey / CanTestTmdbKey on PasswordBox non-empty.
            // The callback reads PasswordBox.Password directly so the
            // plaintext never lands on the VM.
            _viewModel.SetTmdbApiKeyProvider(() => !string.IsNullOrEmpty(TmdbKeyInput?.Password));
            _viewModel.SetOmdbApiKeyProvider(() => !string.IsNullOrEmpty(OmdbKeyInput?.Password));
            _viewModel.SetKinopoiskApiKeyProvider(() => !string.IsNullOrEmpty(KinopoiskKeyInput?.Password));
            await LoadPlayerPathAsync();
            await LoadTorrServerBinaryPathAsync();
            // W09.5: load persisted metadata language + AniList toggle.
            await _viewModel.LoadMetadataPreferencesAsync();
            // W12-settings-sources: restore search mode, enabled providers and
            // the saved Jackett server without dropping Search page results.
            await SearchSources.LoadPreferencesAsync(clearSnapshot: false);
            SearchSources.RefreshLocalizedStrings();
            // W09.9: the load above also restores the source mode, so sync the
            // lookup-order panel after it rather than relying on the property
            // change to arrive before the first paint.
            ApplyMetadataLookupOrderVisibility();
            // W09.7: load the General-tab startup toggles (auto-start from the
            // settings file, launch-at-sign-in from the HKCU Run entry).
            await _viewModel.LoadBehaviorPreferencesAsync();
            // W09.12: load the General-tab notification toggles and re-read
            // the Windows per-app permission state.
            await _viewModel.LoadNotificationPreferencesAsync();
            // W09.8: load the Interface & Search sidebar visibility toggles and
            // let the shell re-apply nav item visibility for this mount.
            await _viewModel.LoadNavigationPreferencesAsync();
            // W10.28: load the Menu Bar (system tray) preferences.
            await _viewModel.LoadMenuBarPreferencesAsync();
            // S-G: load the Updates auto-update toggle and installed version.
            await _viewModel.LoadUpdatePreferencesAsync();
            // PM-006: load the app self-update state and pending What's New.
            await _viewModel.LoadAppUpdateStateAsync();
            // S-B: load storage metrics once on first Settings mount so
            // the user sees real numbers without clicking Refresh.
            // Subsequent manual Refreshes use the VM's own CancellationTokenSource.
            await _viewModel.LoadStorageAsync();
            // S-C: load TorrServer cache settings on first Settings mount.
            // All HTTP I/O goes through ITorrServerClient.GetSettingsAsync;
            // failure surfaces in the page-level InfoBar and keeps the
            // edit controls disabled (CanEditCacheSettings gates on
            // HasLoadedServerSettings).
            await _viewModel.LoadServerSettingsAsync();
        }
        catch (System.OperationCanceledException) { }
    }

    // W09.2 review-fix: clear the PasswordBox + reset the VM Func<bool>
    // gate when the page unloads, so the plaintext does not linger in
    // the page or VM across navigation. Best-effort — unload must not
    // throw. Mirrors the H17-A Loaded re-run pattern.
    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ClearPasswordBoxLocal();
            ClearOmdbKeyInputLocal();
            ClearKinopoiskKeyInputLocal();
            _viewModel.ClearTmdbApiKeyProvider();
            _viewModel.ClearOmdbApiKeyProvider();
            _viewModel.ClearKinopoiskApiKeyProvider();
        }
        catch
        {
            // swallow: unloading is best-effort
        }
    }

    // W09.9: source mode / lookup order. The panel is Collapsed in XAML so the
    // first paint of the Server category never flashes an order list.
    private void OnSettingsViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.SettingsViewModel.IsCombinedMetadataSource))
        {
            ApplyMetadataLookupOrderVisibility();
        }
    }

    private void ApplyMetadataLookupOrderVisibility()
    {
        if (MetadataLookupOrderPanel is null) return;
        MetadataLookupOrderPanel.Visibility = _viewModel.IsCombinedMetadataSource
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // W12-metadata-order: chip strip reorder handlers (drag drop and
    // Alt+Left/Right), same contract as the Menu Bar chip cloud below.
    private void OnMetadataOrderChanged(object? sender, System.EventArgs e)
        => _viewModel.CommitMetadataProviderOrder();

    private void OnMetadataOrderAnnounce(object? sender, string message)
    {
        if (!string.IsNullOrEmpty(message)) MetadataOrderLiveText.Text = message;
    }

    // W10.28-rf1: Menu Bar popover section order (MenuBarPopoverSectionOrder).
    // W10.28-rf6: replaced the up/down row list with the macOS-style chip
    // cloud. The Default (Reset) button is the only handler retained on the
    // page; reorder goes through OnMenuBarOrderChanged below.
    private void OnResetMenuBarSectionOrderClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ResetMenuBarSectionOrder();
    }

    // W10.28-rf6: Menu Bar chip cloud reorder handlers.
    private void OnMenuBarOrderChanged(object? sender, System.EventArgs e) => _viewModel.CommitMenuBarSectionOrder();

    private void OnMenuBarOrderAnnounce(object? sender, string message)
    {
        if (!string.IsNullOrEmpty(message)) MenuBarOrderLiveText.Text = message;
    }

    // W10.28-rf6: instance so x:Bind can resolve it as a method on the page
    // (the brief's static shape is not bindable through x:Bind's dot path).
    private Visibility VisibleWhen(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private async System.Threading.Tasks.Task LoadPlayerPathAsync()
    {
        var generation = ++_playerLoadGeneration;
        try
        {
            var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            var mode = await TorrServe.Windows.Settings.PlayerSettings.GetModeAsync(store);
            var path = await TorrServe.Windows.Settings.PlayerSettings.GetAsync(store);
            var customPaths = await TorrServe.Windows.Settings.PlayerSettings.GetCustomPathsAsync(store);
            // V-15-rf1: a read that started before a newer load/write must not
            // repaint the picker and Server rows with the previous player.
            if (generation != _playerLoadGeneration) return;
            ApplyPlaybackPlayerChoices(mode, path, customPaths);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] load player path failed: {ex.Message}");
        }
    }

    // V-15-rf1: the Server card and the Playback picker label a custom path the
    // same way (file name without extension, else the raw path).
    private static string CustomPlayerLabel(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    // W09.10: rebuild the picker from the players this PC actually has, then
    // select the persisted choice. macOS builds the same list from
    // PlayerDetector.detectFeaturedPlayers() (LibraryPlayerSupport.swift:5-17).
    // V-15-rf2: saved custom players (PlayerSettings.CustomPathsKey) are listed
    // in both the picker and the Server card independently of the default.
    private void ApplyPlaybackPlayerChoices(
        string? mode,
        string? path,
        System.Collections.Generic.IReadOnlyList<string> savedCustomPaths)
    {
        string systemLabel = TorrServe.Windows.Localization.Loc.Get("SettingsPage.Playback.SystemDefault.Text", "System default (Windows)");
        string otherLabel = TorrServe.Windows.Localization.Loc.Get("SettingsPage.Playback.OtherApp.Text", "Other app...");

        bool systemPreferred = TorrServe.Windows.Settings.PlayerSettings.IsSystemDefault(mode);
        var installed = TorrServe.Windows.Services.KnownPlayers.DetectInstalled();
        var customPaths = TorrServe.Windows.Settings.PlayerSettings.GetPickerCustomPaths(
            mode, path, savedCustomPaths, installed);

        var options = new System.Collections.Generic.List<PlaybackPlayerOption>
        {
            new(TorrServe.Windows.Settings.PlayerSettings.ModeSystem, null, systemLabel),
        };
        foreach (var player in installed)
        {
            options.Add(new PlaybackPlayerOption(
                TorrServe.Windows.Settings.PlayerSettings.ModePath, player.Path, player.DisplayName));
        }
        foreach (var customPath in customPaths)
        {
            options.Add(new PlaybackPlayerOption(
                TorrServe.Windows.Settings.PlayerSettings.ModePath, customPath, CustomPlayerLabel(customPath)));
        }
        options.Add(new PlaybackPlayerOption(PlaybackCustomPickerMode, null, otherLabel));

        _syncingPlaybackPlayer = true;
        PlaybackPlayerCombo.ItemsSource = options;
        if (systemPreferred)
        {
            PlaybackPlayerCombo.SelectedItem = options[0];
        }
        else
        {
            PlaybackPlayerCombo.SelectedItem = options.Find(o =>
                o.Path is not null && TorrServe.Windows.Settings.PlayerSettings.SamePath(o.Path, path));
            // No stored path (cleared): the path row below shows the hint.
            if (PlaybackPlayerCombo.SelectedItem is null && !string.IsNullOrWhiteSpace(path))
            {
                PlaybackPlayerCombo.SelectedItem = options[^1];
            }
        }
        _syncingPlaybackPlayer = false;

        UpdatePlayerPathDisplay(path, mode);

        // V-15: rebuild the Server "Playback apps" card from the same read.
        // Preferred = currently persisted choice; detected rows are the players
        // found on this PC. System default is always first, and saved custom
        // players (V-15-rf2) follow the detected rows so they stay visible when
        // the default moves elsewhere.
        string defaultText = TorrServe.Windows.Localization.Loc.Get("SettingsPage.Server.Players.Default.Text");
        if (string.IsNullOrEmpty(defaultText)) defaultText = "Default";
        string installedText = TorrServe.Windows.Localization.Loc.Get("SettingsPage.Server.Players.Installed.Text");
        if (string.IsNullOrEmpty(installedText)) installedText = "Installed";
        string availableText = TorrServe.Windows.Localization.Loc.Get("SettingsPage.Server.Players.Available.Text");
        if (string.IsNullOrEmpty(availableText)) availableText = "Available";

        const string checkGlyph = "\uEC61";
        const string chevronGlyph = "\uE76C";
        var rows = new System.Collections.Generic.List<ViewModels.ServerPlayerRow>
        {
            new(systemLabel,
                TorrServe.Windows.Settings.PlayerSettings.ModeSystem,
                null,
                "\uE770",
                systemPreferred ? defaultText : availableText,
                systemPreferred ? checkGlyph : chevronGlyph,
                systemPreferred,
                false),
        };
        foreach (var player in installed)
        {
            bool preferred = !systemPreferred && TorrServe.Windows.Settings.PlayerSettings.SamePath(player.Path, path);
            rows.Add(new ViewModels.ServerPlayerRow(
                player.DisplayName,
                TorrServe.Windows.Settings.PlayerSettings.ModePath,
                player.Path,
                "\uE768",
                preferred ? defaultText : installedText,
                preferred ? checkGlyph : chevronGlyph,
                preferred,
                true));
        }
        foreach (var customPath in customPaths)
        {
            bool preferred = !systemPreferred && TorrServe.Windows.Settings.PlayerSettings.SamePath(customPath, path);
            bool onDisk = System.IO.File.Exists(customPath);
            rows.Add(new ViewModels.ServerPlayerRow(
                CustomPlayerLabel(customPath),
                TorrServe.Windows.Settings.PlayerSettings.ModePath,
                customPath,
                "\uE768",
                preferred ? defaultText : (onDisk ? installedText : availableText),
                preferred ? checkGlyph : chevronGlyph,
                preferred,
                true));
        }
        ServerPlayersList.ItemsSource = rows;
    }

    private async void OnTestConnectionClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.TestConnectionAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.SaveAsync(); }
        catch (System.OperationCanceledException) { }
    }

    // W07.6: Register TorrServe NT as a per-user magnet: + .torrent
    // handler. The ActivationRegistrar wraps the documented
    // Microsoft.Windows.AppLifecycle.ActivationRegistrationManager API;
    // HKCU only, UserChoice preserved, idempotent. The handler card on the
    // right pane tells the user explicitly that registration does not make
    // TorrServe NT the Windows default for these schemes — the user must
    // still pick it via "Open with" / Settings the first time.
    private void OnRegisterHandlerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var exePath = TorrServe.Windows.Services.ActivationRegistrar
                .TryRegisterMagnetAndTorrent();
            if (string.IsNullOrEmpty(exePath))
            {
                _viewModel.HandlerStatus = Localization.Loc.Get("SettingsPage.Handler.Status.ResolveExeFailed", "(registration failed: could not resolve the EXE path)");
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                    Localization.Loc.Get("SettingsPage.Handler.Title.Text", "Default app handler"),
                    Localization.Loc.Get("SettingsPage.Handler.Feedback.ResolveFailed", "Could not resolve the current EXE path. The handler was not registered."));
                return;
            }
            _viewModel.HandlerStatus = Localization.Loc.Format("SettingsPage.Handler.Status.Registered", "Registered as a handler candidate for: magnet:, .torrent -> {0}", exePath);
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success,
                Localization.Loc.Get("SettingsPage.Handler.Title.Text", "Default app handler"),
                Localization.Loc.Get("SettingsPage.Handler.Feedback.Registered", "TorrServe NT is now a candidate handler for magnet: links and .torrent files. Open a magnet link or .torrent file once and pick 'TorrServe NT' from the 'Open with' dialog to make it the default."));
        }
        catch (System.Exception ex)
        {
            _viewModel.HandlerStatus = Localization.Loc.Format("SettingsPage.Handler.Status.RegisterFailed", "Registration failed: {0}", ex.Message);
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Handler.Title.Text", "Default app handler"),
                ex.Message);
        }
    }

    private void OnUnregisterHandlerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!TorrServe.Windows.Services.ActivationRegistrar.UnregisterMagnetAndTorrent())
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.Handler.Title.Text", "Default app handler"),
                    Localization.Loc.Get(
                        "SettingsPage.Handler.Feedback.UnregisterPreserved",
                        "Some TorrServe NT handler entries were left unchanged because they could not be verified as belonging to this installation. Foreign and legacy entries were not modified."));
                return;
            }
            _viewModel.HandlerStatus = null;
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success,
                Localization.Loc.Get("SettingsPage.Handler.Title.Text", "Default app handler"),
                Localization.Loc.Get("SettingsPage.Handler.Feedback.Unregistered", "TorrServe NT handler registration removed. Existing default-app choices (UserChoice) for magnet: and .torrent are untouched, so any other app you had selected as default stays selected."));
        }
        catch (System.Exception ex)
        {
            _viewModel.HandlerStatus = Localization.Loc.Format("SettingsPage.Handler.Status.UnregisterFailed", "Unregister failed: {0}", ex.Message);
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Handler.Title.Text", "Default app handler"),
                ex.Message);
        }
    }

    // PM-105 / PM-110: uninstall cleanup uses an inline two-step confirm
    // because ContentDialog crashes the unpackaged WinAppSDK build.
    private void OnUninstallCleanupClick(object sender, RoutedEventArgs e)
    {
        UninstallCleanupButton.Visibility = Visibility.Collapsed;
        UninstallCleanupConfirmPanel.Visibility = Visibility.Visible;
    }

    private void OnCancelUninstallCleanupClick(object sender, RoutedEventArgs e)
    {
        UninstallCleanupConfirmPanel.Visibility = Visibility.Collapsed;
        UninstallCleanupButton.Visibility = Visibility.Visible;
    }

    private void OnConfirmUninstallCleanupClick(object sender, RoutedEventArgs e)
    {
        UninstallCleanupConfirmPanel.Visibility = Visibility.Collapsed;
        UninstallCleanupButton.Visibility = Visibility.Visible;
        try
        {
            var result = TorrServe.Windows.Services.IntegrationCleanup.Run();
            if (result.HandlerEntriesClean)
            {
                _viewModel.HandlerStatus = null;
            }
            _ = _viewModel.LoadBehaviorPreferencesAsync();
            _viewModel.ReportFeedback(
                result.Completed
                    ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success
                    : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                Localization.Loc.Get("SettingsPage.Uninstall.Feedback.Title", "Uninstall cleanup"),
                result.Completed
                    ? Localization.Loc.Get(
                        "SettingsPage.Uninstall.Feedback.Removed",
                        "TorrServe NT startup and handler entries were removed. Settings, library, and downloads were not changed.")
                    : Localization.Loc.Get(
                        "SettingsPage.Uninstall.Feedback.Preserved",
                        "Some entries were left unchanged because they could not be verified as belonging to TorrServe NT. Foreign and legacy entries were not modified."));
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Uninstall.Feedback.Title", "Uninstall cleanup"),
                ex.Message);
        }
    }

    private async void OnBrowsePlayerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            await PickPlaybackPlayerAsync(store);
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Playback.Feedback.BrowseFailed", "Browse player failed"),
                ex.Message);
        }
    }

    private async void OnClearPlayerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            // V-15-rf2: keep a legacy custom default in the list so Clear
            // never loses it.
            await TorrServe.Windows.Settings.PlayerSettings.RememberCurrentDefaultAsync(store);
            await TorrServe.Windows.Settings.PlayerSettings.ClearAsync(store);
            // W09.10: clearing drops the "System default" choice as well, so the
            // next Watch shows the NoHandler hint instead of opening the browser.
            await TorrServe.Windows.Settings.PlayerSettings.SetModeAsync(
                store, TorrServe.Windows.Settings.PlayerSettings.ModePath);
            await LoadPlayerPathAsync();
            // No RefreshLibraryPlayerAsync here: LibraryViewModel's
            // RefreshActivePlayerAsync re-applies its MPC-BE fallback when the
            // path is empty (and persists it), which would undo this Clear on
            // the spot. The Library button keeps its previous label until the
            // next app start, exactly as it did before this slice.
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Playback.Feedback.ClearFailed", "Clear player failed"),
                ex.Message);
        }
    }

    // W09.10: the picker row and the Browse button share this. The .exe file
    // filter is not a validation boundary (a renamed executable passes it), so
    // existence and extension are checked before the path reaches Process.Start.
    private async System.Threading.Tasks.Task PickPlaybackPlayerAsync(TorrServe.Core.Abstractions.IAppSettingsStore store)
    {
        var picker = new FileOpenPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add(".exe");

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            // Cancel: put the picker back on the persisted selection.
            await LoadPlayerPathAsync();
            return;
        }
        if (!System.IO.File.Exists(file.Path)
            || !file.Path.EndsWith(".exe", System.StringComparison.OrdinalIgnoreCase))
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                Localization.Loc.Get("SettingsPage.Playback.Feedback.PlayerNotSelected.Title", "Player not selected"),
                Localization.Loc.Get("SettingsPage.Playback.Feedback.PlayerNotSelected.Message", "Choose a player .exe."));
            await LoadPlayerPathAsync();
            return;
        }

        // V-15-rf2: keep the picked (and any legacy current) executable listed
        // after the default moves.
        await TorrServe.Windows.Settings.PlayerSettings.RememberCurrentDefaultAsync(store);
        await TorrServe.Windows.Settings.PlayerSettings.RememberCustomPathAsync(store, file.Path);
        await TorrServe.Windows.Settings.PlayerSettings.SetModeAsync(
            store, TorrServe.Windows.Settings.PlayerSettings.ModePath);
        await TorrServe.Windows.Settings.PlayerSettings.SetAsync(store, file.Path);
        await LoadPlayerPathAsync();
        await _viewModel.RefreshLibraryPlayerAsync();
    }

    private async void OnPlaybackPlayerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlaybackPlayer) return;
        if (PlaybackPlayerCombo.SelectedItem is not PlaybackPlayerOption option) return;
        try
        {
            if (option.Mode == PlaybackCustomPickerMode)
            {
                var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
                await PickPlaybackPlayerAsync(store);
                return;
            }
            await SelectPlaybackPlayerAsync(option.Mode, option.Path);
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Playback.Feedback.PlayerSelectionFailed", "Player selection failed"),
                ex.Message);
            await LoadPlayerPathAsync();
        }
    }

    // V-15: shared persistence path for the Playback picker and the Server
    // "Playback apps" rows. Writes PlayerSettings, then re-reads it so the
    // picker, the path row, and the Server card show the same state.
    private async System.Threading.Tasks.Task SelectPlaybackPlayerAsync(string mode, string? path)
    {
        var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
        // V-15-rf2: the default path is about to be replaced; save a custom
        // default into the custom list first so switching never drops it.
        await TorrServe.Windows.Settings.PlayerSettings.RememberCurrentDefaultAsync(store);
        if (TorrServe.Windows.Settings.PlayerSettings.IsSystemDefault(mode))
        {
            await TorrServe.Windows.Settings.PlayerSettings.SetModeAsync(
                store, TorrServe.Windows.Settings.PlayerSettings.ModeSystem);
        }
        else
        {
            if (path is null || !System.IO.File.Exists(path))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.Playback.Feedback.PlayerUnavailable.Title", "Player unavailable"),
                    Localization.Loc.Get("SettingsPage.Playback.Feedback.PlayerUnavailable.Message", "The selected player is no longer on disk. Pick another app."));
                await LoadPlayerPathAsync();
                return;
            }
            await TorrServe.Windows.Settings.PlayerSettings.SetModeAsync(
                store, TorrServe.Windows.Settings.PlayerSettings.ModePath);
            await TorrServe.Windows.Settings.PlayerSettings.SetAsync(store, path);
        }
        await LoadPlayerPathAsync();
        await _viewModel.RefreshLibraryPlayerAsync();
    }

    private async void OnServerPlayerClick(object sender, RoutedEventArgs e)
    {
        if ((sender as Microsoft.UI.Xaml.Controls.Button)?.Tag is not ViewModels.ServerPlayerRow row) return;
        try
        {
            await SelectPlaybackPlayerAsync(row.Mode, row.Path);
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Playback.Feedback.PlayerSelectionFailed", "Player selection failed"),
                ex.Message);
            await LoadPlayerPathAsync();
        }
    }

    // W10.7 review-fix #1: TorrServer executable picker. Two-step
    // validation: (1) fast PE-header check rejects renamed .txt/.log
    // (~10 ms), (2) TorrServerBinaryManager.GetInstalledVersionAsync
    // spawns <picked>.exe --version with a 5 s ceiling and accepts only
    // MatriX.NNN output, so a renamed-but-valid PE (e.g. Notepad.exe)
    // is also rejected. On failure the previously persisted path is
    // untouched; the user sees an InfoBar Warning. _browseProbeCts
    // cancels any in-flight probe if the user clicks Clear or picks
    // again before the previous probe completes.
    private async void OnBrowseTorrServerBinaryClick(object sender, RoutedEventArgs e)
    {
        var browseButton = sender as Microsoft.UI.Xaml.Controls.Button;
        var progress = FindName("BrowseTorrServerProgress") as Microsoft.UI.Xaml.Controls.ProgressRing;
        _browseProbeCts?.Cancel();
        _browseProbeCts = new System.Threading.CancellationTokenSource();
        var token = _browseProbeCts.Token;

        if (browseButton is not null) browseButton.IsEnabled = false;
        if (progress is not null) progress.IsActive = true;
        try
        {
            var picker = new FileOpenPicker();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeFilter.Add(".exe");
            picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var path = file.Path;

            // W10.7 review-fix #1: pre-save validation.
            // Step 1: fast PE check (rejects renamed .txt/.log; ~10 ms).
            if (!await ValidateTorrServerExecutableAsync(path))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.TorrServer.Binary.Feedback.Title", "TorrServer binary"),
                    Localization.Loc.Get("SettingsPage.TorrServer.Binary.Feedback.NotValidExe", "The selected file is not a valid Windows x64 executable."));
                return;
            }

            // Step 2: real probe via TorrServerBinaryManager.GetInstalledVersionAsync.
            // Spawns <picked>.exe --version with 5 s ceiling, hidden console, no shell.
            // Accepts iff output matches (?i)matrix\.[0-9]+ — rejects Notepad and any
            // renamed-but-valid PE.
            var binaryManager = App.Services.GetRequiredService<TorrServe.Windows.Services.TorrServerBinaryManager>();
            var version = await binaryManager.GetInstalledVersionAsync(path, token).ConfigureAwait(true);
            if (token.IsCancellationRequested) return;
            if (version is null)
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.TorrServer.Binary.Feedback.Title", "TorrServer binary"),
                    Localization.Loc.Get("SettingsPage.TorrServer.Binary.Feedback.NotTorrServer", "The selected file is not a TorrServer executable. Expected a MatriX.NNN build."));
                return;
            }

            var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            await TorrServe.Windows.Settings.TorrServerBinarySettings.SetAsync(store, path);
            UpdateTorrServerBinaryPathDisplay(path);

            var status = App.Services.GetRequiredService<TorrServe.Windows.ViewModels.TorrServerStatusViewModel>();
            status.SetExecutablePath(path);
            // SP-56: the cached server settings belong to the previous executable.
            _viewModel.InvalidateLoadedServerSettings();
        }
        catch (System.OperationCanceledException) { /* user-initiated cancel */ }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.TorrServer.Binary.Feedback.BrowseFailed", "Browse TorrServer binary failed"),
                ex.Message);
        }
        finally
        {
            if (browseButton is not null) browseButton.IsEnabled = true;
            if (progress is not null) progress.IsActive = false;
        }
    }

    // W10.7 review-fix #1: Step 1 of the two-step picker validation —
    // fast PE-header check (MZ + PE\0\0 + AMD64 magic). Rejects renamed
    // .txt/.log files in ~10 ms without spawning the picked binary.
    // Accepts any valid Windows x64 PE; Step 2 in OnBrowseTorrServerBinaryClick
    // calls TorrServerBinaryManager.GetInstalledVersionAsync to confirm
    // the file is actually a MatriX.NNN TorrServer build.
    private static async System.Threading.Tasks.Task<bool> ValidateTorrServerExecutableAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return false;
        if (!string.Equals(System.IO.Path.GetExtension(path), ".exe", System.StringComparison.OrdinalIgnoreCase)) return false;
        await using var stream = System.IO.File.OpenRead(path);
        var buf = new byte[64];
        if (await stream.ReadAsync(buf.AsMemory(0, 64)).ConfigureAwait(false) < 64) return false;
        if (buf[0] != (byte)'M' || buf[1] != (byte)'Z') return false;
        var peOffset = BitConverter.ToInt32(buf, 0x3c);
        if (peOffset < 64 || peOffset > stream.Length - 6) return false;
        stream.Position = peOffset;
        var pe = new byte[6];
        if (await stream.ReadAsync(pe.AsMemory(0, 6)).ConfigureAwait(false) < 6) return false;
        return pe[0] == (byte)'P' && pe[1] == (byte)'E' && pe[2] == 0 && pe[3] == 0
            && BitConverter.ToUInt16(pe, 4) == 0x8664;
    }

    private async void OnClearTorrServerBinaryClick(object sender, RoutedEventArgs e)
    {
        // Cancel any in-flight Browse probe before clearing the store.
        _browseProbeCts?.Cancel();
        try
        {
            var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            await TorrServe.Windows.Settings.TorrServerBinarySettings.ClearAsync(store);
            UpdateTorrServerBinaryPathDisplay(null);

            var status = App.Services.GetRequiredService<TorrServe.Windows.ViewModels.TorrServerStatusViewModel>();
            status.SetExecutablePath(null);
            _viewModel.InvalidateLoadedServerSettings();
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.TorrServer.Binary.Feedback.ClearFailed", "Clear TorrServer binary failed"),
                ex.Message);
        }
    }

    private void UpdateTorrServerBinaryPathDisplay(string? path)
    {
        TorrServerBinaryPathDisplay.Text = string.IsNullOrWhiteSpace(path)
            ? TorrServe.Windows.Localization.Loc.Get("SettingsPage.TorrServer.BinarySection.NoBinarySelected")
            : path;
        RefreshInstalledTorrServerVersion(path);
    }

    // S-G: the Updates category installed a new executable through the VM.
    // Mirror the selection everywhere the old path was shown: Server card
    // binary row plus the singleton status VM that gates Start.
    private void OnTorrServerExecutableChanged(object? sender, string path)
    {
        UpdateTorrServerBinaryPathDisplay(path);
        TorrServerStatus.SetExecutablePath(path);
    }

    private async void OnCheckForTorrServerUpdatesClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.CheckForTorrServerUpdatesAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            // F-07 defense-in-depth: this is an async void handler and the app
            // has no UnhandledException sink, so an unexpected failure must not
            // tear down the process.
            System.Diagnostics.Debug.WriteLine($"[Settings] TorrServer update check failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void OnInstallTorrServerUpdateClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.InstallAvailableTorrServerUpdateAsync(); }
        catch (System.OperationCanceledException) { }
    }

    // PM-023: Downgrade MatriX card handlers. All destructive work is in the
    // VM/controller; the page only forwards clicks (async void guarded like
    // the existing update handlers).
    private async void OnFindOlderMatrixReleasesClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.LoadOlderMatrixReleasesAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] load older TorrServer versions failed: {ex.GetType().Name}");
        }
    }

    private void OnMatrixDowngradeClick(object sender, RoutedEventArgs e)
    {
        try { _viewModel.RequestMatrixDowngrade(); }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] request TorrServer downgrade failed: {ex.GetType().Name}");
        }
    }

    private async void OnConfirmMatrixDowngradeClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ConfirmMatrixDowngradeAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] confirm TorrServer downgrade failed: {ex.GetType().Name}");
        }
    }

    private void OnCancelMatrixDowngradeConfirmClick(object sender, RoutedEventArgs e)
        => _viewModel.CancelMatrixDowngradeConfirm();

    private void OnCancelMatrixDowngradeClick(object sender, RoutedEventArgs e)
        => _viewModel.CancelMatrixDowngrade();

    private void OnEndDowngradeTestModeClick(object sender, RoutedEventArgs e)
    {
        try { _viewModel.IsMatrixDowngradeTestMode = false; }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] end downgrade test mode failed: {ex.GetType().Name}");
        }
    }

    private async void OnCheckForAppUpdateClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.CheckForAppUpdateAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] App update check failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void OnDownloadAndInstallAppUpdateClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.DownloadAndInstallAppUpdateAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] App update download failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void OnApplyPendingAppUpdateClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ApplyPendingAppUpdateAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] App update apply failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void OnRetryIncompleteRollbackClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.RetryIncompleteRollbackAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] App update rollback retry failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnConfirmManualRestoreClick(object sender, RoutedEventArgs e)
    {
        try { _viewModel.ConfirmManualRollbackRecovery(); }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] App update manual restore confirmation failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void OnAcknowledgeWhatsNewClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.AcknowledgeWhatsNewAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] What's New acknowledgement failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // macOS MainWindowView.swift:131-135 shows the installed TorrServer version
    // in the status group. The version comes from the configured binary, so it
    // is refreshed wherever that path changes (page load, browse, clear).
    private async void RefreshInstalledTorrServerVersion(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            TorrServerVersionValue.Text = "—";
            return;
        }

        try
        {
            var manager = App.Services.GetRequiredService<TorrServe.Windows.Services.TorrServerBinaryManager>();
            var version = await manager.GetInstalledVersionAsync(path);
            TorrServerVersionValue.Text = string.IsNullOrWhiteSpace(version?.DisplayName)
                ? "—"
                : version!.DisplayName;
        }
        catch (System.Exception ex)
        {
            // A binary that cannot answer --version is a display problem only.
            TorrServerVersionValue.Text = "—";
            System.Diagnostics.Debug.WriteLine($"[Settings] read TorrServer version failed: {ex.Message}");
        }
    }

    private async System.Threading.Tasks.Task LoadTorrServerBinaryPathAsync()
    {
        try
        {
            var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            var path = await TorrServe.Windows.Settings.TorrServerBinarySettings.GetAsync(store);
            UpdateTorrServerBinaryPathDisplay(path);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] load TorrServer binary path failed: {ex.Message}");
        }
    }

    // S-B (Settings → Server → Storage metrics + Clear cache): all three
    // storage click handlers are one-line forwarders to the VM. The VM
    // owns the snapshot state, busy flags, confirm stack and the
    // InfoBar feedback, mirroring the macOS AppDelegate+Diagnostics
    // refreshStorage/clearTorrServerCache composition. The VM uses its
    // own CancellationTokenSource so a manual Refresh while another is
    // in flight cancels the in-flight one (no stale overwrite).
    private async void OnRefreshStorageClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.LoadStorageAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        _viewModel.BeginClearCache();
    }

    private void OnCancelClearCacheClick(object sender, RoutedEventArgs e)
    {
        _viewModel.CancelClearCache();
    }

    private async void OnConfirmClearCacheClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ConfirmClearCacheAsync(); }
        catch (System.OperationCanceledException) { }
    }

    // S-C: Cache Settings (Settings → Server → cache size / read-ahead /
    // preload / use disk / cache folder / remove cache on drop / save /
    // defaults). Forwarders to the VM; the VM owns snapshot state,
    // busy flags, normalization and the InfoBar feedback. Mirrors
    // macOS AppDelegate+ServerSettings loadTorrServerSettings /
    // saveTorrServerSettings / chooseServerCacheFolder.
    private async void OnLoadServerSettingsClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.LoadServerSettingsAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private async void OnSaveServerSettingsClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.SaveServerSettingsAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private void OnResetServerSettingsClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ResetServerSettingsToDefaults();
    }

    // Windows folder picker. Unpackaged WinAppSDK 2.6.5 requires explicit
    // InitializeWithWindow (mirrors OnBrowsePlayerClick / OnAddTorrentFileClick).
    // Cancellation (user closed the picker) is a no-op — the VM retains
    // its existing draft, so the user's edits are never lost.
    private async void OnChooseCacheFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            _viewModel.ApplyCacheFolderFromPicker(folder.Path);
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.CacheSettings.Feedback.BrowseFailed", "Browse cache folder failed"),
                ex.Message);
        }
    }

    // S-E (D1): Settings → Downloads → folder picker. Mirrors
    // OnChooseCacheFolderClick above. NSOpenPanel cancel is a no-op —
    // the existing offline-download destination is preserved.
    private async void OnChooseOfflineDownloadFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return; // macOS parity: NSOpenPanel cancel is a no-op.
            await _viewModel.ApplyOfflineDownloadDirectoryFromPickerAsync(folder.Path);
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Downloads.Feedback.BrowseFailed", "Browse downloads folder failed"),
                ex.Message);
        }
    }

    private async void OnResetOfflineDownloadFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.ClearOfflineDownloadDirectoryAsync();
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Downloads.Feedback.ResetFailed", "Reset downloads folder failed"),
                ex.Message);
        }
    }

    // W09.13: Downloaded Movies row actions. The row instance travels in Tag
    // (x:Bind); Watch/Delete are forwarded to the VM, which owns the coordinator
    // and player-launcher calls and reports failures through the page InfoBar.
    private async void OnWatchCompletedDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ViewModels.OfflineDownloadRow row) return;
        var target = row.CompletedPath ?? row.Request?.DestinationPath;
        if (string.IsNullOrEmpty(target)) return;
        try
        {
            await _viewModel.WatchCompletedDownloadAsync(target);
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Downloads.Feedback.OpenFailed.Title", "Could not open movie"),
                ex.Message);
        }
    }

    private void OnDeleteCompletedDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ViewModels.OfflineDownloadRow row) return;
        var target = row.CompletedPath ?? row.Request?.DestinationPath;
        if (string.IsNullOrEmpty(target)) return;
        _viewModel.RequestDeleteCompletedDownload(target);
    }

    private async void OnConfirmDeleteCompletedDownloadClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.ConfirmDeleteCompletedDownloadAsync();
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Downloads.Feedback.DeleteFailed.Title", "Could not delete movie"),
                ex.Message);
        }
    }

    private void OnCancelDeleteCompletedDownloadClick(object sender, RoutedEventArgs e)
        => _viewModel.CancelDeleteCompletedDownload();

    // S-D-1 (Settings → Server → Diagnostics): forwarders to the VM.
    // All diagnostics actions own no UI thread work beyond InfoBar
    // updates; the VM's IsAnyDiagnosticsBusy flag gates every button so
    // a user can't fire two diagnostics in parallel.
    private async void OnCheckPortClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.CheckPortAsync(); }
        catch (System.OperationCanceledException) { }
    }

    // S-D-3: Run full TorrServer check. Mirrors macOS
    // AppDelegate+Diagnostics.swift:81-87 runFullDiagnostics. The VM
    // owns the diagnosticsRevision counter, the per-run CTS, and the
    // parallel fan-out to the four checks. Cancelled on page Unloaded
    // via the linked-shutdown CTS the page wires up.
    private async void OnRunFullDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.RunFullDiagnosticsAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private async void OnCheckExecutableClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.CheckExecutableAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private async void OnTestAllApiKeysClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.TestAllApiKeysAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private async void OnFindExternalProcessesClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.FindExternalProcessesAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private async void OnCopyDiagnosticReportClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.CopyDiagnosticReportAsync(); }
        catch (System.OperationCanceledException) { }
    }

    // Save-report uses FileSavePicker; same HWND wire-up as the other
    // pickers in this page (unpackaged WinAppSDK 2.6.5 requires it).
    private async void OnSaveDiagnosticReportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "TorrServer-Diagnostics"
            };
            picker.FileTypeChoices.Add(Localization.Loc.Get("SettingsPage.Diagnostics.SaveReport.PlainText", "Plain text"), new[] { ".txt" });
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            var text = _viewModel.BuildDiagnosticReport();
            await global::Windows.Storage.FileIO.WriteTextAsync(file, text);
            _viewModel.ApplySavedReport(file.Path);
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Diagnostics.Report.SaveFailedTitle", "Save report failed"),
                ex.Message);
        }
    }

    private async void OnDownloadLatestTorrServerClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.DownloadLatestTorrServerAsync(); }
        catch (System.OperationCanceledException) { }
    }

    // S-D-2: per-instance "Stop external TorrServer copies" handlers.
    // Tag on the Stop Button carries the ExternalTorrServerProcess row;
    // the VM rejects the stage if it is somehow the self or managed
    // process. No Kill is issued here — only the Confirm handler below
    // can run the kill, and only after a fresh re-scan confirms the
    // same PID + StartTime.
    private void OnStopExternalProcessClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Microsoft.UI.Xaml.Controls.Button button) return;
        if (button.Tag is not ViewModels.ExternalTorrServerProcess process) return;
        _viewModel.BeginStopExternalProcess(process);
    }

    private void OnCancelStopExternalProcessClick(object sender, RoutedEventArgs e)
    {
        _viewModel.CancelStopExternalProcess();
    }

    private async void OnConfirmStopExternalProcessClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ConfirmStopExternalProcessAsync(); }
        catch (System.OperationCanceledException) { }
    }

    private void UpdatePlayerPathDisplay(string? path, string? mode)
    {
        if (TorrServe.Windows.Settings.PlayerSettings.IsSystemDefault(mode))
        {
            PlayerPathDisplay.Text = TorrServe.Windows.Localization.Loc.Get("SettingsPage.Playback.SystemDefault.Text", "System default (Windows)");
            return;
        }
        // W09.10 review-fix: GetString throws (COMException "NamedResource not found")
        // for this key on a cleared path, and the throw used to abort the whole
        // ApplyPlaybackPlayerChoices call, leaving the previous path on screen after
        // Clear. Same SafeGet + literal fallback as the System default branch above.
        if (string.IsNullOrWhiteSpace(path))
        {
            PlayerPathDisplay.Text = TorrServe.Windows.Localization.Loc.Get("SettingsPage.Player.NoPlayerSelected.Text", "No player selected. Choose a video player.");
            return;
        }
        PlayerPathDisplay.Text = path;
    }

    private void OnFeedbackBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        // W10.29-rf7: clear the flag so the collapsed row releases its bottom margin.
        _viewModel.DismissFeedback();
    }

    // W09.2: TMDB card click handlers. The plaintext key never lands on any
    // VM property — it flows: PasswordBox.Password -> local string ->
    // ICredentialStore.SetSecretAsync (DPAPI-encrypted). It is not echoed in
    // any InfoBar message, any Debug.WriteLine, or any return-value that
    // crosses the VM boundary. After Save / Clear, the local string is
    // cleared via ClearPasswordBoxLocal(). Test deliberately does NOT clear
    // the PasswordBox: after a successful Test the user should be able to
    // click Save immediately with the same key, without re-pasting.
    private async void OnTestTmdbClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var apiKey = TmdbKeyInput.Password;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"),
                    Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.PasteBeforeTest", "Paste your TMDB v3 API key before testing."));
                return;
            }
            await _viewModel.TestTmdbKeyAsync(apiKey, System.Threading.CancellationToken.None);
        }
        catch (System.OperationCanceledException) { }
        // No ClearPasswordBoxLocal() here — Test preserves the input for Save.
    }

    private async void OnSaveTmdbClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var apiKey = TmdbKeyInput.Password;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"),
                    Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.PasteBeforeSave", "Paste your TMDB v3 API key before saving."));
                return;
            }
            await _viewModel.SaveTmdbKeyAsync(apiKey, System.Threading.CancellationToken.None);
        }
        catch (System.OperationCanceledException) { }
        finally
        {
            // Clear the local PasswordBox after Save so a re-render of the
            // page (or navigation back to Settings) does not retain the
            // plaintext input. The persisted key is encrypted in DPAPI and
            // is the security boundary's responsibility, not the UI's.
            ClearPasswordBoxLocal();
        }
    }

    private async void OnClearTmdbClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.ClearTmdbKeyAsync(System.Threading.CancellationToken.None);
        }
        catch (System.OperationCanceledException) { }
        finally
        {
            ClearPasswordBoxLocal();
        }
    }

    private void ClearPasswordBoxLocal()
    {
        // WinRT PasswordBox does not expose a SecureString API; setting
        // Password to "" is the documented clear path. After this the
        // managed string is interned; the runtime will GC it eventually.
        TmdbKeyInput.Password = string.Empty;
    }

    // W09.3: OMDb card click handlers. Same plaintext-isolation rules as
    // the TMDB handlers — PasswordBox.Password never lands on any VM
    // property, never appears in any InfoBar message.
    private async void OnTestOmdbClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var apiKey = OmdbKeyInput.Password;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"),
                    Localization.Loc.Get("SettingsPage.ApiKey.Omdb.PasteBeforeTest", "Paste your OMDb API key before testing."));
                return;
            }
            await _viewModel.TestOmdbKeyAsync(apiKey, System.Threading.CancellationToken.None);
        }
        catch (System.OperationCanceledException) { }
    }

    private async void OnSaveOmdbClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var apiKey = OmdbKeyInput.Password;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"),
                    Localization.Loc.Get("SettingsPage.ApiKey.Omdb.PasteBeforeSave", "Paste your OMDb API key before saving."));
                return;
            }
            await _viewModel.SaveOmdbKeyAsync(apiKey, System.Threading.CancellationToken.None);
        }
        catch (System.OperationCanceledException) { }
        finally { ClearOmdbKeyInputLocal(); }
    }

    private async void OnClearOmdbClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ClearOmdbKeyAsync(System.Threading.CancellationToken.None); }
        catch (System.OperationCanceledException) { }
        finally { ClearOmdbKeyInputLocal(); }
    }

    private void ClearOmdbKeyInputLocal() { OmdbKeyInput.Password = string.Empty; }

    // W09.3: Kinopoisk card click handlers. Same plaintext-isolation
    // rules as the TMDB handlers.
    private async void OnTestKinopoiskClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var apiKey = KinopoiskKeyInput.Password;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"),
                    Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.PasteBeforeTest", "Paste your Kinopoisk API key before testing."));
                return;
            }
            await _viewModel.TestKinopoiskKeyAsync(apiKey, System.Threading.CancellationToken.None);
        }
        catch (System.OperationCanceledException) { }
    }

    private async void OnSaveKinopoiskClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var apiKey = KinopoiskKeyInput.Password;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _viewModel.ReportFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"),
                    Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.PasteBeforeSave", "Paste your Kinopoisk API key before saving."));
                return;
            }
            await _viewModel.SaveKinopoiskKeyAsync(apiKey, System.Threading.CancellationToken.None);
        }
        catch (System.OperationCanceledException) { }
        finally { ClearKinopoiskKeyInputLocal(); }
    }

    private async void OnClearKinopoiskClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.ClearKinopoiskKeyAsync(System.Threading.CancellationToken.None); }
        catch (System.OperationCanceledException) { }
        finally { ClearKinopoiskKeyInputLocal(); }
    }

    private void ClearKinopoiskKeyInputLocal() { KinopoiskKeyInput.Password = string.Empty; }

    // W12-settings-sources: Settings -> Interface & Search edits the shared
    // SearchViewModel directly (same contract as the Search toolbar flyout).
    private async void OnSourcesSaveJackettClick(object sender, RoutedEventArgs e)
    {
        try { await SearchSources.SaveJackettAsync(); }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Jackett.Title", "Jackett"),
                ex.Message);
        }
    }

    private void OnSourcesOpenJackettClick(object sender, RoutedEventArgs e)
        => SearchSources.OpenJackett();

    private void OnAboutTorrentSearchClick(object sender, RoutedEventArgs e)
    {
        try { _ = Launcher.LaunchUriAsync(new System.Uri("https://github.com/prajwalch/TorrentSearch")); }
        catch (System.Exception) { }
    }

    private void OnTmdbKeyKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        // Enter on the PasswordBox fires Test, matching the Swift
        // onSubmit pattern (SettingsView.swift:1039 commitDraft on Return).
        if (e.Key == VirtualKey.Enter)
        {
            OnTestTmdbClick(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    // W09.4: swap the right-pane header and the visible body based on
    // the selected category index. Resource lookups go through
    // ResourceLoader so the localized strings track the en-US .resw
    // today and the future ru-RU / zh-CN .resw without code changes.
    // Visibility toggling keeps the PasswordBox state alive across
    // Metadata re-selections — collapsed controls retain their XAML
    // state (including Password) because only Visibility flips.
    private TorrServe.Windows.Settings.SettingsCategoryId SelectedCategoryId =>
        TorrServe.Windows.Settings.SettingsCategoryCatalog.GetAt(CategoryList.SelectedIndex);

    private void ApplyCategoryHeader()
    {
        var descriptor = TorrServe.Windows.Settings.SettingsCategoryCatalog.ResolveVisible(SelectedCategoryId);
        CategoryTitle.Text = TorrServe.Windows.Localization.Loc.Get(descriptor.TitleKey + ".Text");
        CategorySubtitle.Text = TorrServe.Windows.Localization.Loc.Get(descriptor.SubtitleKey + ".Text");
    }

    private void OnCategorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var id = SelectedCategoryId;
        var bodyName = TorrServe.Windows.Settings.SettingsCategoryCatalog
            .ResolveVisible(id).BodyName;
        ApplyCategoryHeader();

        // Hide every body, then show only the selected one.
        GeneralBody.Visibility = Visibility.Collapsed;
        ServerBody.Visibility = Visibility.Collapsed;
        InterfaceSearchBody.Visibility = Visibility.Collapsed;
        MenuBarBody.Visibility = Visibility.Collapsed;
        UpdatesBody.Visibility = Visibility.Collapsed;
        PlaybackBody.Visibility = Visibility.Collapsed;
        DownloadsBody.Visibility = Visibility.Collapsed;
        MetadataBody.Visibility = Visibility.Collapsed;
        KeyboardBody.Visibility = Visibility.Collapsed;
        switch (bodyName)
        {
            case nameof(GeneralBody): GeneralBody.Visibility = Visibility.Visible; break;
            case nameof(ServerBody): ServerBody.Visibility = Visibility.Visible; break;
            case nameof(InterfaceSearchBody): InterfaceSearchBody.Visibility = Visibility.Visible; break;
            case nameof(MenuBarBody): MenuBarBody.Visibility = Visibility.Visible; break;
            case nameof(UpdatesBody): UpdatesBody.Visibility = Visibility.Visible; break;
            case nameof(PlaybackBody): PlaybackBody.Visibility = Visibility.Visible; break;
            case nameof(DownloadsBody):
                DownloadsBody.Visibility = Visibility.Visible;
                // W09.13: pick up completed rows written while on another tab
                // (coordinator can change without the Settings page observing it).
                _viewModel.RefreshCompletedDownloads();
                break;
            case nameof(MetadataBody): MetadataBody.Visibility = Visibility.Visible; break;
            case nameof(KeyboardBody): KeyboardBody.Visibility = Visibility.Visible; break;
        }
    }

    // PM-010: row-index settings search over the rendered tree. While the query
    // is non-empty the results replace the category rail; clearing it restores
    // the categories. Opening a result switches by stable category ID, expands
    // enclosing Expanders, scrolls the row into view and focuses it.
    private System.Collections.Generic.List<TorrServe.Windows.Services.SettingsSearchEntry>? _searchEntries;

    private void OnCategorySearchTextChanged(object sender, TextChangedEventArgs e)
        => RefreshSearchResults((sender as TextBox)?.Text ?? string.Empty);

    private void OnCategorySearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CategorySearchBox.Text = string.Empty;
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Enter
            && SearchResultsList.Items.Count > 0
            && SearchResultsList.Items[0] is ListViewItem
            {
                Tag: TorrServe.Windows.Services.SettingsSearchEntry first
            })
        {
            OpenSearchResult(first);
            e.Handled = true;
        }
    }

    private void RefreshSearchResults(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            ExitSearchMode();
            return;
        }

        var results = TorrServe.Windows.Services.SettingsSearchIndex.Search(query, GetSearchEntries());
        SearchResultsList.Items.Clear();
        foreach (var entry in results)
        {
            var title = new TextBlock
            {
                Text = entry.Title,
                TextWrapping = TextWrapping.Wrap,
            };
            var location = new TextBlock
            {
                Text = SearchResultLocation(entry),
                Style = TryGetPageStyle("SettingsCaptionTextStyle"),
                TextWrapping = TextWrapping.Wrap,
            };
            var labels = new StackPanel { Spacing = 2 };
            labels.Children.Add(title);
            labels.Children.Add(location);
            SearchResultsList.Items.Add(new ListViewItem
            {
                Content = labels,
                Tag = entry,
            });
        }

        var hasResults = results.Count > 0;
        SearchResultsList.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        SearchNoResultsText.Visibility = hasResults ? Visibility.Collapsed : Visibility.Visible;
        CategoryList.Visibility = Visibility.Collapsed;
    }

    private Style? TryGetPageStyle(string key)
    {
        if (Resources.TryGetValue(key, out var value) && value is Style style) return style;
        if (Application.Current?.Resources is { } appResources
            && appResources.TryGetValue(key, out var appValue)
            && appValue is Style appStyle)
        {
            return appStyle;
        }
        return null;
    }

    private System.Collections.Generic.IReadOnlyList<TorrServe.Windows.Services.SettingsSearchEntry> GetSearchEntries()
    {
        if (_searchEntries is not null) return _searchEntries;
        static TorrServe.Windows.Settings.SettingsCategoryDescriptor Descriptor(
            TorrServe.Windows.Settings.SettingsCategoryId id)
            => TorrServe.Windows.Settings.SettingsCategoryCatalog.ResolveVisible(id);
        var styles = new TorrServe.Windows.Services.SettingsSearchStyles(
            TryGetPageStyle("SettingsSectionTitleTextStyle"),
            TryGetPageStyle("SettingsRowStyle"),
            TryGetPageStyle("SettingsRowLabelTextStyle"),
            TryGetPageStyle("SettingsToggleRowHeaderTextStyle"),
            TryGetPageStyle("SettingsCaptionTextStyle"),
            TryGetPageStyle("SettingsToggleRowDescriptionTextStyle"));
        var bodies = new System.Collections.Generic.List<(
            TorrServe.Windows.Settings.SettingsCategoryDescriptor,
            Panel)>
        {
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.General), GeneralBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.Server), ServerBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.Interface), InterfaceSearchBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.MenuBar), MenuBarBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.Updates), UpdatesBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.Playback), PlaybackBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.Downloads), DownloadsBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.Metadata), MetadataBody),
            (Descriptor(TorrServe.Windows.Settings.SettingsCategoryId.Keyboard), KeyboardBody),
        };
        _searchEntries = new System.Collections.Generic.List<TorrServe.Windows.Services.SettingsSearchEntry>(
            TorrServe.Windows.Services.SettingsSearchBuilder.Build(bodies, styles));
        return _searchEntries;
    }

    private static string SearchResultLocation(TorrServe.Windows.Services.SettingsSearchEntry entry)
        => string.IsNullOrEmpty(entry.Group)
            ? entry.CategoryName
            : entry.CategoryName + " > " + entry.Group;

    private void OnSearchResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ListViewItem
            {
                Tag: TorrServe.Windows.Services.SettingsSearchEntry entry
            })
        {
            OpenSearchResult(entry);
        }
    }

    private void OpenSearchResult(TorrServe.Windows.Services.SettingsSearchEntry entry)
    {
        var index = TorrServe.Windows.Settings.SettingsCategoryCatalog.IndexOf(entry.CategoryId);
        if (index >= 0) CategoryList.SelectedIndex = index;
        if (!string.IsNullOrEmpty(CategorySearchBox.Text)) CategorySearchBox.Text = string.Empty;
        if (entry.Target is FrameworkElement target)
        {
            RevealSearchTarget(target);
        }
    }

    private void RevealSearchTarget(FrameworkElement target)
    {
        Microsoft.UI.Xaml.DependencyObject? node = target;
        while (node is not null)
        {
            if (node is Expander expander) expander.IsExpanded = true;
            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node)
                ?? (node as FrameworkElement)?.Parent;
        }
        DispatcherQueue.TryEnqueue(() =>
        {
            target.UpdateLayout();
            target.StartBringIntoView();
            if (target is Control control)
            {
                control.Focus(FocusState.Programmatic);
            }
        });
    }

    private void ExitSearchMode()
    {
        SearchResultsList.Visibility = Visibility.Collapsed;
        SearchResultsList.Items.Clear();
        SearchNoResultsText.Visibility = Visibility.Collapsed;
        CategoryList.Visibility = Visibility.Visible;
    }

    // ---- Server card helpers (x:Bind function sources) -------------------
    //
    // macOS MainWindowView.swift:499-506 maps the status kind to a glyph.
    // SP-68: switches on the typed StatusKind instead of the localized
    // StatusText, so the glyph is correct in every language. Segoe Fluent
    // has no hourglass, so the Working state uses the stopwatch glyph.
    public string StatusGlyph(ViewModels.TorrServerStatusKind kind) => kind switch
    {
        ViewModels.TorrServerStatusKind.Running => "\uE73E",
        ViewModels.TorrServerStatusKind.Working => "\uE916",
        ViewModels.TorrServerStatusKind.Failed => "\uE7BA",
        _ => "\uE7E8",
    };

    // The Start face is visible whenever the manager is not the running owner,
    // so an external or failed server still shows a disabled Start, exactly like
    // macOS (`canStop ? stop : start` + `.disabled(!(canStart || canStop))`).
    public Visibility StartVisibility(bool canStop) =>
        canStop ? Visibility.Collapsed : Visibility.Visible;

    public Visibility StopVisibility(bool canStop) =>
        canStop ? Visibility.Visible : Visibility.Collapsed;

    // Address row value: the macOS row shows the endpoint authority
    // ("localhost:8090"); here it follows the configured endpoint instead of
    // hardcoding the macOS default host.
    public string EndpointHostPort(string endpointInput)
    {
        var text = (endpointInput ?? string.Empty).Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return text;
        return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
    }

    // Web UI pill: clickable only when the endpoint is an absolute http(s) URI.
    public bool CanOpenWeb(string endpointInput) =>
        Uri.TryCreate((endpointInput ?? string.Empty).Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async void OnTorrServerPowerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (TorrServerStatus.CanStop) await TorrServerStatus.StopLifecycleAsync();
            else await TorrServerStatus.StartLifecycleAsync();
        }
        catch (System.Exception ex)
        {
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Server.Feedback.PowerActionFailed", "TorrServer power action failed"),
                ex.Message);
        }
    }

    private async void OnOpenWebUiClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Uri.TryCreate(_viewModel.EndpointInput?.Trim(), UriKind.Absolute, out var uri))
            {
                await Launcher.LaunchUriAsync(uri);
            }
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] open Web UI failed: {ex.Message}");
        }
    }

    // W09.12: ms-settings:notifications is the documented per-user page; the
    // per-app page is unreachable without package identity. Permission is
    // re-read when the window regains focus (MainWindow.Activated).
    private async void OnOpenNotificationSettingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await Launcher.LaunchUriAsync(new System.Uri("ms-settings:notifications"));
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] open notification settings failed: {ex.Message}");
        }
    }

    // W11-rf1: selects the picker entry matching the language on disk
    // (a "system" preference shows the resolved language). Caller holds
    // _syncingLanguage so the change does not re-enter the save handler.
    private void SelectActiveLanguage()
    {
        var activeLanguage = TorrServe.Windows.Settings.AppLanguageSettings.ResolvedLanguage;
        foreach (var item in LanguageCombo.Items)
        {
            if (item is ComboBoxItem { Tag: string tag }
                && string.Equals(tag, activeLanguage, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedItem = item;
                return;
            }
        }
    }

    // W11-rf1: interface language picker handler. AppLanguageSettings.SetAsync
    // persists the AppLanguage key in settings.json first, then applies the
    // language immediately (Loc.Refresh + Changed); a failed save reverts the
    // selection so the picker keeps matching the file on disk.
    private async void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLanguage) return;
        if (LanguageCombo.SelectedItem is not ComboBoxItem { Tag: string preference }) return;
        try
        {
            var store = App.Services.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>();
            await TorrServe.Windows.Settings.AppLanguageSettings.SetAsync(store, preference);
        }
        catch (System.Exception ex)
        {
            _syncingLanguage = true;
            try { SelectActiveLanguage(); }
            finally { _syncingLanguage = false; }
            _viewModel.ReportFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.InterfaceSearch.Language.Header.Text", "Language"),
                ex.Message);
        }
    }

    // W11-rf1: live language switch. Loc.Refresh() re-applies every
    // loc:Loc.Uid element across the window trees; the code-composed texts on
    // this cached page are rebuilt here.
    private void OnAppLanguageChanged(object? sender, System.EventArgs e)
    {
        if (DispatcherQueue is not null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RefreshLocalizedUi);
            return;
        }
        RefreshLocalizedUi();
    }

    private void RefreshLocalizedUi()
    {
        ApplyCategoryHeader();
        BuildKeyboardShortcutReference();
        _searchEntries = null;
        if (!string.IsNullOrWhiteSpace(CategorySearchBox?.Text))
        {
            RefreshSearchResults(CategorySearchBox.Text);
        }
        _viewModel.RefreshLocalizedStrings();
        SearchSources.RefreshLocalizedStrings();
        _ = LoadPlayerPathAsync();
        _ = LoadTorrServerBinaryPathAsync();
    }

    // PM-080: the Keyboard reference is generated from the same shared
    // AppKeyboardShortcuts model that registers the accelerators, so the
    // displayed list cannot drift from the wired actions.
    private void BuildKeyboardShortcutReference()
    {
        if (KeyboardReferenceHost is null) return;
        KeyboardReferenceHost.Children.Clear();
        foreach (var group in TorrServe.Windows.Services.Keyboard.AppKeyboardShortcuts.Groups)
        {
            KeyboardReferenceHost.Children.Add(new TextBlock
            {
                Text = TorrServe.Windows.Localization.Loc.Get(
                    TorrServe.Windows.Services.Keyboard.AppKeyboardShortcuts.GroupTitleKey(group) + ".Text"),
                Style = TryGetPageStyle("SettingsSectionTitleTextStyle"),
            });

            var rows = new StackPanel();
            var first = true;
            foreach (var entry in TorrServe.Windows.Services.Keyboard.AppKeyboardShortcuts.ForGroup(group))
            {
                if (!first)
                {
                    rows.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
                    {
                        Style = TryGetPageStyle("SettingsHairlineStyle"),
                    });
                }
                first = false;

                var row = new Grid { Style = TryGetPageStyle("SettingsRowStyle") };
                row.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star),
                });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(new TextBlock
                {
                    Text = TorrServe.Windows.Localization.Loc.Get(entry.TitleKey + ".Text"),
                    Style = TryGetPageStyle("SettingsShortcutLabelTextStyle"),
                });
                if (!string.IsNullOrEmpty(entry.DescriptionKey))
                {
                    labels.Children.Add(new TextBlock
                    {
                        Text = TorrServe.Windows.Localization.Loc.Get(entry.DescriptionKey! + ".Text"),
                        Style = TryGetPageStyle("SettingsCaptionTextStyle"),
                    });
                }
                Grid.SetColumn(labels, 0);
                row.Children.Add(labels);

                var keys = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                foreach (var key in entry.DisplayKeys)
                {
                    keys.Children.Add(new Border
                    {
                        Style = TryGetPageStyle("SettingsKeycapBorderStyle"),
                        Child = new TextBlock
                        {
                            Text = key,
                            Style = TryGetPageStyle("SettingsKeycapTextStyle"),
                        },
                    });
                }
                Grid.SetColumn(keys, 1);
                row.Children.Add(keys);
                rows.Children.Add(row);
            }

            KeyboardReferenceHost.Children.Add(new Border
            {
                Style = TryGetPageStyle("SettingsCardRowsStyle"),
                Child = rows,
            });
        }
    }
}
