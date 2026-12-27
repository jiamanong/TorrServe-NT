using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TorrServe.Core.Models;
using TorrServe.Windows.Models;
using TorrServe.Windows.Settings;
using TorrServe.Windows.ViewModels;
using Windows.ApplicationModel.Resources;
using Windows.System;

namespace TorrServe.Windows.Views;

public sealed partial class SearchPage : Page
{
    private readonly SearchViewModel _viewModel;
    private bool _preferencesLoaded;

    public SearchViewModel ViewModel => _viewModel;

    public SearchPage()
        : this(App.Services.GetRequiredService<SearchViewModel>())
    {
    }

    public SearchPage(SearchViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        // W08 H11: OnLoaded runs BodyGrid.UpdateLayout() so the
        // AdaptiveTrigger first-evaluation passes after a cold launch.
        // Same workaround as LibraryPage.xaml.cs:178-188 (H7-r2 rule).
        // No Unloaded subscription is wired: NavigationCacheMode is
        // now Required, so the page instance is cached across
        // navigations and the singleton VM outlives every navigation
        // away from Search. Dispose() runs at process exit.
        Loaded += OnLoaded;
        // Visual polish: the results card style draws its own rounded
        // FocusRing Border and disables the system focus rectangle, so the
        // FocusStates group is switched from here (same as LibraryPage and
        // OfflinePage).
        GotFocus += OnPageControlGotFocus;
        LostFocus += OnPageControlLostFocus;
        // W10.23: Ctrl+F focuses the query field, Ctrl+R re-runs the current
        // query (macOS Cmd+F / Cmd+R). Code registration for the same reason
        // as LibraryPage - markup accelerators crashed startup with
        // 0xC000027B. Bare F5 goes through OnKeyDown below, since WinUI does
        // not invoke a KeyboardAccelerator for a modifier-less key.
        AddKeyboardAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, OnFocusSearchAccelerator);
        AddKeyboardAccelerator(VirtualKey.R, VirtualKeyModifiers.Control, OnRefreshAccelerator);
        _viewModel.SourcesConfigurationRequested += OnSourcesConfigurationRequested;
        AppLanguageSettings.Changed += OnAppLanguageChanged;
    }

    private void OnPageControlGotFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Control c && c.FocusState != FocusState.Pointer)
            VisualStateManager.GoToState(c, "Focused", false);
    }

    private void OnPageControlLostFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Control c)
            VisualStateManager.GoToState(c, "Unfocused", false);
    }

    private void OnAppLanguageChanged(object? sender, EventArgs e) => _viewModel.RefreshLocalizedStrings();

    private void OnSourcesConfigurationRequested() => ShowSourcesFlyout();

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == VirtualKey.F5)
        {
            OnSearchClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void AddKeyboardAccelerator(
        VirtualKey key,
        VirtualKeyModifiers modifiers,
        global::Windows.Foundation.TypedEventHandler<KeyboardAccelerator, KeyboardAcceleratorInvokedEventArgs> handler)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += handler;
        KeyboardAccelerators.Add(accelerator);
    }

    // Funnel through this helper so an exception escaping the VM's
    // try/catch (e.g. dispatcher-thread COMException) does not crash
    // the WinUI async-void dispatcher.
    private async void RunSafelyAsync(Task work)
    {
        try { await work; }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            _viewModel.ReportError(Localization.Loc.Format("SearchPage.Error", "Error: {0}", ex.Message));
        }
    }

    private void OnSearchClick(object sender, RoutedEventArgs e)
        => RunSafelyAsync(_viewModel.SearchAsync());

    // W10.23: macOS Cmd+F / Cmd+R in AppKeyboardShortcuts.swift.
    private void OnFocusSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        QueryInput.Focus(FocusState.Programmatic);
    }

    private void OnRefreshAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OnSearchClick(this, new RoutedEventArgs());
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            RunSafelyAsync(_viewModel.SearchAsync());
        }
    }

    // W10.22 review-fix #2: per-row Add button was removed (matches
    // macOS SearchResultViews.swift:4-80 — no Add button in the row;
    // adds happen from the detail pane via OnDetailAddClick below).
    // The OnAddClick handler from rf1 is intentionally absent so the
    // XAML compiler would surface any stale binding before the next
    // build. Add rows via the detail pane Add button.

    // W08 H11 / SP-11: detail-pane Add button handler. The button's Tag is
    // x:Bound to ViewModel.SelectedResult so the row is already resolved;
    // the VM handles magnet vs HTTP-only download resolution.
    private void OnDetailAddClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is SearchResultRow row)
        {
            RunSafelyAsync(_viewModel.AddResultAsync(row));
        }
    }

    // W10.20: detail-pane Open source button handler. The button is
    // hidden when the selected row has no DetailsUrl, so by the time
    // we get here the URL is non-empty. Launcher.LaunchUriAsync is the
    // documented WinAppSDK path for opening a URL in the user's
    // default browser; it survives the page being unloaded while the
    // browser is still launching.
    private void OnOpenSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not SearchResultRow row) return;
        if (string.IsNullOrWhiteSpace(row.DetailsUrl)) return;
        try
        {
            var uri = new Uri(row.DetailsUrl);
            _ = Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            _viewModel.ReportError(Localization.Loc.Format("SearchPage.OpenSourceFailed", "Open source failed: {0}", ex.Message));
        }
    }

    // W10.20-rf1: detail-pane Remove from Library button handler.
    // Routes through SearchViewModel.RemoveSelectedFromLibraryAsync,
    // which calls ITorrServerClient.RemoveTorrentAsync(hash) with the
    // server-echoed hash captured on add. The button is only visible
    // when SelectedCanRemove is true (row added in this session AND
    // server hash cached), so the handler can rely on the VM path
    // without re-validating the row.
    private void OnDetailRemoveClick(object sender, RoutedEventArgs e)
    {
        RunSafelyAsync(_viewModel.RemoveSelectedFromLibraryAsync());
    }

    // W08 H11: AdaptiveTrigger first-evaluation workaround. Mirrors
    // LibraryPage.xaml.cs:178-188. Without UpdateLayout here the
    // NarrowState VisualState may stay active on cold launch even
    // when the window is wider than 641 px, leaving DetailColumn.Width
    // at its XAML default of 0 and the detail pane invisible.
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        BodyGrid.UpdateLayout();
        if (_preferencesLoaded) return;
        _preferencesLoaded = true;
        RunSafelyAsync(_viewModel.LoadPreferencesAsync());
    }

    // W10.20: detail-pane Add-failed InfoBar dismiss handler. The
    // InfoBar.IsOpen is OneWay-bound to LastAddError, so closing the
    // bar must clear the message in the VM; otherwise the next add
    // attempt for the SAME selection could re-surface a stale error.
    // The selection change handler already clears LastAddError, so
    // this is the only place that needs to handle an explicit
    // user-initiated dismiss on the currently selected row.
    private void OnAddFailedBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        // SP-13/N-1: clear the VM error so the bar hides and leaves Failed
        // status (back to Idle) instead of re-surfacing a stale message.
        _viewModel.ClearLastAddError();
    }

    // W10.22 integration: detail-pane Watch button handler. Routes
    // through SearchViewModel.WatchSelectedAsync, which mirrors the
    // macOS SearchViewModel.add(_:language:serverIsRunning:watch:true)
    // path at Sources/Features/Search/ViewModels/SearchViewModel.swift:407-417.
    private void OnDetailWatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is SearchResultRow)
        {
            RunSafelyAsync(_viewModel.WatchSelectedAsync());
        }
    }

    // W10.22 integration: results-header sort menu handlers. Each
    // MenuFlyoutItem in the sort DropDownButton routes here; the
    // handler updates the VM, which in turn raises SortedResults for
    // the ListView to pick up. Mirrors macOS SearchView.swift:278-316.
    private void OnSortBySeedsClick(object sender, RoutedEventArgs e)
        => _viewModel.SortField = SearchSortField.Seeders;

    private void OnSortByPeersClick(object sender, RoutedEventArgs e)
        => _viewModel.SortField = SearchSortField.Peers;

    private void OnSortBySizeClick(object sender, RoutedEventArgs e)
        => _viewModel.SortField = SearchSortField.Size;

    private void OnSortAscendingClick(object sender, RoutedEventArgs e)
        => _viewModel.SortAscending = true;

    private void OnSortDescendingClick(object sender, RoutedEventArgs e)
        => _viewModel.SortAscending = false;

    // W12 search-sources slice: the toolbar slider button opens the
    // Search Sources flyout (Button.Flyout opens on click; the handler
    // refreshes the saved Jackett server first). The setup overlay's
    // "Configure Search…" button and the VM's SourcesConfigurationRequested
    // event route through ShowSourcesFlyout, which opens the same flyout
    // explicitly.
    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        RunSafelyAsync(_viewModel.LoadJackettConfigurationAsync());
    }

    private void OnConfigureSourcesClick(object sender, RoutedEventArgs e) => ShowSourcesFlyout();

    private void ShowSourcesFlyout() => RunSafelyAsync(ShowSourcesFlyoutAsync());

    private async Task ShowSourcesFlyoutAsync()
    {
        await _viewModel.LoadJackettConfigurationAsync();
        SettingsButton.Flyout?.ShowAt(SettingsButton);
    }

    private void OnSourcesDoneClick(object sender, RoutedEventArgs e)
        => SettingsButton.Flyout?.Hide();

    private void OnSaveJackettClick(object sender, RoutedEventArgs e)
        => RunSafelyAsync(_viewModel.SaveJackettAsync());

    private void OnOpenJackettClick(object sender, RoutedEventArgs e)
        => _viewModel.OpenJackett();

    private void OnUseTorrentSearchClick(object sender, RoutedEventArgs e)
        => _viewModel.Mode = TorrentSearchMode.TorrentSearch;

    private void OnAboutTorrentSearchClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var uri = new Uri("https://github.com/prajwalch/TorrentSearch");
            _ = Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            _viewModel.ReportError(Localization.Loc.Format("SearchPage.OpenSourceFailed", "Open source failed: {0}", ex.Message));
        }
    }
}
