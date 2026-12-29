using System;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media;
using TorrServe.Core.Models;
using TorrServe.Core.Abstractions;
using TorrServe.Windows.Controls;
using TorrServe.Windows.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace TorrServe.Windows.Views;

public sealed partial class LibraryPage : Page
{
    private readonly LibraryViewModel _viewModel;

    // LIB-6-rf6: per-file two-step Remove state, keyed hash::fileId. The page
    // is cached (NavigationCacheMode="Required"), so this survives every
    // repaint. The row visual is always derived from this set inside
    // ApplyFileRowVisual - no handler toggles named elements directly - so a
    // cache revision, a stats tick or a re-materialization cannot drop the
    // pending confirm of one file.
    private readonly HashSet<string> _pendingFileRemoval = new();

    // W10.24: the master-column selection set, mirrored from ListViewBase
    // SelectedItems by OnTorrentsSelectionChanged (List/Posters carry
    // NativeTorrent items, Cards carries CardViewModel). It exists only so
    // a removal request knows every selected row: the detail pane keeps
    // reading the single SelectedTorrent anchor, like macOS selectedTorrent
    // next to selectedTorrentIDs.
    private readonly List<NativeTorrent> _selectedTorrents = new();

    // W10.24: a removal request waiting for Confirm/Cancel. Null when no
    // confirmation strip is open. The page is cached, so the strip state
    // lives here rather than in a row visual.
    private List<NativeTorrent>? _pendingRemoval;

    // W09.14: guards the async picker rebuild against an older store read
    // painting over a newer one.
    private int _playerPickerPopulateGeneration;

    // PM-064: playlist-capable players (detected known + saved capable custom
    // paths), refreshed alongside the player picker so BuildTorrentContextFlyout
    // stays synchronous and still lists user custom players.
    private System.Collections.Generic.List<(string DisplayName, string Path)> _playlistCapablePlayers = new();

    public LibraryViewModel ViewModel => _viewModel;

    public LibraryPage()
        : this(App.Services.GetRequiredService<LibraryViewModel>())
    {
    }

    public LibraryPage(LibraryViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        // Singleton VM outlives navigation (AppServices.cs:127-131): no
        // page-level Dispose. With NavigationCacheMode=Required the page
        // instance is cached; Unloaded fires on every navigation away,
        // so we only unsubscribe events here and let OnLoaded re-attach
        // the footer subscription when the page re-enters the tree.
        Unloaded += OnUnloaded;
        // W10.29-rf6: converter- and code-behind-bound Library brushes are
        // mutable proxies; a live theme switch only repaints them via Refresh.
        ActualThemeChanged += (_, _) => Converters.ThemeBrushProxy.Refresh();
        // W10.29-rf8: the Library card item styles draw their own rounded
        // FocusRing Border and disable the system focus rectangle, so the
        // FocusStates group is switched from here (same as OfflinePage).
        GotFocus += OnPageControlGotFocus;
        LostFocus += OnPageControlLostFocus;
        // Footer item count is computed from the public FilteredTorrents
        // collection (ObservableCollection<NativeTorrent>). x:Bind cannot
        // observe .Count directly because it is not a property with INPC;
        // subscribing to CollectionChanged here is the smallest change
        // that keeps the count live without adding a new VM property.
        // Subscribe BEFORE OnLoaded fires RefreshAsync so the first
        // refresh sees the handler attached.
        _viewModel.FilteredTorrents.CollectionChanged += OnFilteredTorrentsChanged;
        // S-F.1 rf12.2: re-subscribe to per-container materialization so
        // per-file ProgressBar / Cancel visuals get refreshed on phase
        // Realized. rf12.1 removed the previous ContainerContentChanging
        // hook because the QueuedBadge it was bound to was deleted; we
        // need it back for the per-file visuals so newly-materialized
        // rows pick up cache state immediately (OnNavigatedTo fires
        // before the visual tree is built, the walker no-ops, and
        // OfflineFileCacheRevision does not bump again until a state
        // change).
        if (FileRowsList is not null) FileRowsList.ContainerContentChanging += OnFileRowContainerContentChanging;
        // W11-rf1: the footer label is composed here ("Items: {0}"), not via a
        // loc:Loc.Uid element, so Loc.Refresh cannot reach it; re-format it
        // when the interface language changes live.
        TorrServe.Windows.Settings.AppLanguageSettings.Changed += (_, _) => UpdateFooterStatus();
        UpdateFooterStatus();
        RegisterKeyboardAccelerators();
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

    // W10.23: keyboard parity for the macOS AppKeyboardShortcuts menu
    // (Sources/App/Navigation/AppKeyboardShortcuts.swift). Registered in code,
    // not markup: a <Page.KeyboardAccelerators> block crashed the app at
    // startup with 0xC000027B inside Microsoft.UI.Xaml.dll - the same
    // markup-set-DP failure documented for IsChecked in W10.10. Page-scoped
    // accelerators are active only while this page is in the visual tree, so
    // the cached (NavigationCacheMode=Required) instance cannot fire from
    // another page. Delete was absent in W10.23 because the Windows remove
    // path had no confirmation; W10.24 adds one (the footer strip), so
    // Delete now requests removal of the selection - it still removes
    // nothing by itself. Enter stays out: the rows already carry a Watch
    // button and a page-wide Enter would race text entry.
    private void RegisterKeyboardAccelerators()
        => TorrServe.Windows.Services.Keyboard.AppKeyboardShortcuts.RegisterAccelerators(
            KeyboardAccelerators,
            TorrServe.Windows.Services.Keyboard.AppShortcutScope.Library,
            OnAppShortcutInvoked);

    // Page-level keys: bare Escape (macOS Esc), bare F5 and bare Delete.
    // WinUI does not invoke a KeyboardAccelerator for a bare key, so these
    // go through OnKeyDown and are matched against the shared shortcut model.
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (!TorrServe.Windows.Services.Keyboard.AppKeyboardShortcuts.TryMatchBareKey(
                TorrServe.Windows.Services.Keyboard.AppShortcutScope.Library, e.Key, out var shortcutId))
        {
            return;
        }
        switch (shortcutId)
        {
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.Escape:
                // W10.24: an open removal confirmation is the innermost state -
                // Escape cancels it before it touches the search text or the
                // selection (macOS cancelRemoval).
                if (_pendingRemoval is not null)
                {
                    ClearPendingRemoval();
                }
                else
                {
                    ClearSearchOrSelection();
                }
                e.Handled = true;
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.Refresh:
                OnRefreshClick(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.RemoveSelection:
                // macOS Delete asks first; the confirmation strip does the asking.
                RequestRemovalOfSelection();
                e.Handled = true;
                break;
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

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Tear down ONLY the page's subscription to the VM's collection.
        // Loaded / Unloaded handlers stay attached for the cached page's
        // lifetime (NavigationCacheMode="Required" at LibraryPage.xaml:11)
        // so OnLoaded can re-attach the CollectionChanged subscription,
        // refresh the footer count, and run UpdateLayout on every
        // navigation back (H13 review-fix #3). Do NOT Dispose _viewModel:
        // it is a process-lifetime singleton (AppServices.cs:127-131).
        _viewModel.FilteredTorrents.CollectionChanged -= OnFilteredTorrentsChanged;
        // W09.x: detach the PropertyChanged handler too so re-navigation
        // re-attaches fresh (idempotent -= in OnLoaded guards against
        // double-attach on the cached page).
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        // W10.27: a drag that is still hovering when the page leaves the
        // tree never raises DragLeave, so clear the singleton VM flag here
        // instead of leaving the dashed accept border stuck on return.
        _viewModel.IsDropTargeted = false;
        // S-F.1 rf12.2: detach the per-container materialization handler
        // so re-navigation re-attaches fresh. Mirror of the += in ctor.
        if (FileRowsList is not null) FileRowsList.ContainerContentChanging -= OnFileRowContainerContentChanging;
    }

    // Footer item-count composition. The TextBlock's content comes from
    // the resource key LibraryPage.Footer.ItemCount.Text ("Items: {0}");
    // we fill {0} at code-behind level so the localized label stays in
    // the .resw while the integer comes from the live FilteredTorrents
    // collection (no new VM property added).
    private void OnFilteredTorrentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => UpdateFooterStatus();

    private void UpdateFooterStatus()
    {
        if (FooterStatus is null) return; // InitializeComponent not yet run
        var count = _viewModel.FilteredTorrents.Count;
        var format = LoadFooterFormat();
        // W10.9: GetString returned null on a fresh unpackaged Release
        // build (observed 2026-11-29: the footer rendered a bare "0").
        // Render the en-US template as fallback so the label is never a
        // bare integer; W11 translations still win whenever MRT resolves.
        if (string.IsNullOrEmpty(format))
        {
            format = Localization.Loc.Get("LibraryPage.Footer.ItemCount.Text", "Items: {0}");
        }
        FooterStatus.Text = string.Format(CultureInfo.InvariantCulture, format, count);
    }

    // W10.27: the footer drop hint flips to the accent colour while a file
    // drag is over the page (LibraryView.swift:303).
    private void UpdateDropHintForeground()
    {
        if (FooterDropHintIcon is null || FooterDropHintText is null) return;
        var key = _viewModel.IsDropTargeted ? "AccentTextFillColorPrimaryBrush" : "LibrarySecondaryTextBrush";
        var brush = Converters.ThemeBrushProxy.Get(key);
        FooterDropHintIcon.Foreground = brush;
        FooterDropHintText.Foreground = brush;
    }

    /// <summary>
    /// Resolves the localized footer template ("Items: {0}" or its
    /// W09 ru / zh-CN translation) from <c>Resources.resw</c>. Returns
    /// <c>null</c> when the resource cannot be resolved — the caller
    /// is responsible for the safe-degradation path (render the count
    /// alone). The hard-coded English string is intentionally NOT
    /// used as a fallback because it would silently violate the
    /// W09 localization contract when the .pri is missing.
    /// </summary>
    private static string? LoadFooterFormat()
    {
        // W11-rf1: Loc handles the path-form lookup and the active language.
        var value = Localization.Loc.Get("LibraryPage.Footer.ItemCount.Text");
        return string.IsNullOrEmpty(value) ? null : value;
    }

    // All event handlers funnel through this helper so that any
    // exception escaping the VM's internal try/catch (e.g. a picker
    // initialization failure, a WinRT COMException from a torn-down
    // dispatcher) is routed to the existing InfoBar surface via
    // VM.ReportError instead of crashing the WinUI dispatcher via
    // async-void propagation.
    private async void RunSafelyAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // Cancellation is normal: navigation away, user-pressed
            // Refresh twice, or VM shutdown. Not an error.
        }
        catch (Exception ex)
        {
            _viewModel.ReportError(ex.Message);
        }
    }

    /// <summary>
    /// Refresh the torrent list whenever the user navigates INTO this
    /// page — both cold launch AND return navigations. Single refresh
    /// hook for the page. With <see cref="Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required"/>
    /// (declared on the page at LibraryPage.xaml:11) the page instance
    /// is cached, so <see cref="OnLoaded"/> only fires on the very first
    /// navigation; subsequent returns go through this method. After
    /// Search.Add or other cross-page mutations the user expects the
    /// Library list to reflect the current TorrServer state — this hook
    /// matches Swift parity where <c>LibraryViewModel.addMagnet</c>
    /// calls <c>refreshImmediately</c>
    /// (Sources/Features/Library/ViewModels/LibraryViewModel.swift:264).
    ///
    /// Do NOT skip <see cref="NavigationMode.New"/>: <c>MainWindow</c>
    /// uses only <c>Frame.Navigate</c> (no GoBack), so every
    /// Search→Library round-trip raises <c>New</c>. An early-return on
    /// New would silently swallow the refresh on every return and the
    /// Library list would be stale after Search.Add unless the user
    /// restarts. Microsoft Learn confirms <c>OnNavigatedTo</c> runs
    /// before <c>OnLoaded</c>, so this is the single-source-of-truth
    /// for cold launch; <c>OnLoaded</c> keeps only the layout pass.
    /// </summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // W06.2 review-fix #2: refresh the per-file offline-status cache so
        // badges reflect any Cancel / Retry / Remove the user performed on
        // the Offline page while Library was not in the visual tree.
        _viewModel.RefreshOfflineFileStatusCache();
        // S-F.1 rf12.2: re-kick the offline refresh timer if the
        // currently-selected torrent has any in-flight or just-completed
        // (latch window) activity. The timer self-stops on
        // HasActiveOfflineDownload==false, so without this kick a return
        // navigation after the timer stopped leaves the material
        // ProgressBar stuck on its last value.
        if (_viewModel.HasActiveOfflineDownload)
        {
            _viewModel.StartOfflineRefreshTimer();
        }
        // S-F.1 rf6 Stream A: paint the per-file ProgressBar / Cancel
        // button for the freshly-cached snapshots so the user sees
        // progress immediately on navigation (no need to wait for the
        // first DispatcherQueueTimer tick).
        UpdateFileRowVisualsForAllRows();
        RunSafelyAsync(async () =>
        {
            await _viewModel.RefreshAsync();
            // LIB-6-rf4: RefreshAsync clears Torrents (SelectedTorrent goes
            // null, so the walker above paints the XAML default Download) and
            // only then restores the selection and rebuilds SelectedFiles.
            // The restored rows are re-bound from the same TorrentFile records
            // without a new ContainerContentChanging pass, so they keep that
            // default. One deferred walk after the refresh has landed repaints
            // them from the current offline cache.
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                UpdateFileRowVisualsForAllRows);
        });
        // LIB-5 rf1: keep rows live while the page is on screen (2 s poll).
        _viewModel.StartStatsRefreshTimer();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        // LIB-5 rf1: the VM is a singleton and outlives this page, so the
        // live-stats poll is stopped on real navigation only (not on the
        // window-minimize Unloaded that the cached page also raises).
        _viewModel.StopStatsRefreshTimer();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // AdaptiveTrigger may skip its first evaluation when the page is
        // navigated into AFTER the Window has already finalized its size.
        // UpdateLayout forces the layout pass that re-checks every
        // AdaptiveTrigger.MinWindowWidth against the current effective
        // width and applies the matching DetailColumn.Width setter.
        // Refresh is intentionally NOT kicked here — OnNavigatedTo is the
        // single refresh hook (it runs first per Microsoft Learn).
        BodyGrid.UpdateLayout();
        // OnUnloaded tears down the footer subscription; re-attach it
        // here and refresh the count immediately so the footer is
        // correct on return navigation even before the next snapshot
        // mutation. Idempotent -= before += is safe whether or not
        // the ctor subscription is still attached.
        _viewModel.FilteredTorrents.CollectionChanged -= OnFilteredTorrentsChanged;
        _viewModel.FilteredTorrents.CollectionChanged += OnFilteredTorrentsChanged;
        UpdateFooterStatus();
        UpdateDropHintForeground();
        // W09.x: populate the player picker flyout once the page is in
        // the visual tree (the named MenuFlyout only exists after
        // InitializeComponent). The VM PropertyChanged subscription
        // below keeps the flyout in sync if the active player changes
        // (e.g. user picks a new path or the first-run fallback kicks
        // in late). Idempotent -= before += survives re-entry.
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _ = PopulatePlayerPickerFlyoutAsync();
        // W10.13: paint the view-mode switcher from the current VM
        // value. Done here (not in ctor) because the named ToggleButtons
        // only exist after InitializeComponent, and the W10.10 0xC000027B
        // crash defence requires the markup IsChecked attribute to stay
        // absent — active state is applied imperatively from code.
        ApplyViewModeButtonStyles();
        // W10.10: Posters/Cards render full width like the macOS
        // visualLibrary (LibraryView.swift:321-461, no detail pane), while
        // List keeps the adaptive master/detail split.
        ApplyViewModeLayout();
    }

    // V-08 (D1): the switcher markup and active-paint logic moved into the
    // shared DisplayModePicker control. These handlers keep their W10.13
    // names and map the picker's three modes onto the LibraryViewModel
    // enum; the control repaints its own segments from SelectedMode.
    private void OnViewModeChecked(object sender, RoutedEventArgs e)
    {
        _viewModel.DisplayMode = ViewModePicker.SelectedMode switch
        {
            DisplayMode.Posters => LibraryViewModel.LibraryDisplayMode.Posters,
            DisplayMode.Cards => LibraryViewModel.LibraryDisplayMode.Cards,
            _ => LibraryViewModel.LibraryDisplayMode.List,
        };
        ApplyViewModeButtonStyles();
        ApplyViewModeLayout();
    }

    private void OnViewModeUnchecked(object sender, RoutedEventArgs e)
    {
        // Unchecked fires for the segment the user just left (including a
        // second click on the active segment). The control re-checks the
        // active segment itself; refresh its paint without pushing the
        // not-yet-updated VM value back into the picker.
        ViewModePicker?.RefreshSelection();
    }

    // V-08 (D1): sync the shared picker with the VM (cold load and the
    // Ctrl/Cmd+1/2/3 accelerators). The control applies the active paint
    // and IsChecked state from SelectedMode, keeping the W10.10
    // 0xC000027B defence (IsChecked stays out of markup).
    private void ApplyViewModeButtonStyles()
    {
        if (ViewModePicker is null) return;
        ViewModePicker.SetSelectedMode(_viewModel.DisplayMode switch
        {
            LibraryViewModel.LibraryDisplayMode.Posters => DisplayMode.Posters,
            LibraryViewModel.LibraryDisplayMode.Cards => DisplayMode.Cards,
            _ => DisplayMode.Compact,
        });
    }

    // W10.10: macOS renders Posters/Cards as a full-width visual library
    // (LibraryView.swift:321-461: header row, divider, then the poster grid
    // or the card list - no detail pane and no footer), while List keeps the
    // adaptive master/detail split. The adaptive VisualStateGroup owns
    // ListColumn/DetailColumn/divider widths, so none of those are touched
    // here: the master column is simply allowed to span all three columns and
    // the detail side is hidden. Decoupling the override from the group means
    // a window resize across a breakpoint cannot resurrect the detail pane.
    private void ApplyViewModeLayout()
    {
        if (MasterHost is null || DetailHost is null) return;
        var visual = _viewModel.DisplayMode != LibraryViewModel.LibraryDisplayMode.List;
        Grid.SetColumnSpan(MasterHost, visual ? 3 : 1);
        DetailHost.Visibility = visual ? Visibility.Collapsed : Visibility.Visible;
        MasterDetailDivider.Visibility = visual ? Visibility.Collapsed : Visibility.Visible;
        // The footer's Visibility belongs to the adaptive states (Collapsed
        // on Narrow, Visible above), so the footer is hidden by collapsing its
        // row instead - a property the VisualStateManager never sets.
        MasterFooterRow.Height = visual ? new GridLength(0) : GridLength.Auto;
    }
    // Library parity: Swift `LazyVGrid(columns: [GridItem(.adaptive(minimum:
    // 150), spacing: 14)], spacing: 16)` stretches the cards across the
    // available width. ItemsWrapGrid has no stretch mode, so the width is
    // measured here and projected onto the items (NativeTorrent.PosterCardWidth);
    // the card keeps the macOS 2:3 poster ratio by deriving its height.
    private void OnPostersGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not GridView grid) return;
        // Reserve the vertical scrollbar gutter: the item panel is laid out
        // inside the viewport, so counting the scrollbar width would fit one
        // column too many and wrap a row early.
        var width = grid.ActualWidth - grid.Padding.Left - grid.Padding.Right - 16;
        if (width <= 0) return;
        const double gap = 14;      // macOS column spacing
        const double minCard = 150; // GridItem(.adaptive(minimum:))
        var columns = Math.Max(1, (int)((width + gap) / (minCard + gap)));
        var cardWidth = Math.Max(minCard, Math.Floor(width / columns) - gap);
        _viewModel.SetPosterCardWidth(cardWidth);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RunSafelyAsync(() => _viewModel.RefreshAsync());
    }

    // PM-080: shared model drives every library shortcut. Each action forwards
    // to the same method the visible control uses, so a shortcut can never
    // diverge from the button behaviour.
    private void OnAppShortcutInvoked(TorrServe.Windows.Services.Keyboard.AppShortcutId id)
    {
        switch (id)
        {
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.Refresh:
                OnRefreshClick(this, new RoutedEventArgs());
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.AddTorrentFile:
                OnAddTorrentFileClick(this, new RoutedEventArgs());
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.AddMagnet:
                // macOS Cmd+L opens the magnet prompt. On Windows the magnet
                // field lives inside the Add flyout, so open it and focus the
                // field once the flyout content has been realized.
                AddTorrentButton.Flyout?.ShowAt(AddTorrentButton);
                DispatcherQueue.TryEnqueue(() => MagnetInputBox.Focus(FocusState.Programmatic));
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.FocusSearch:
                // Two search boxes exist (inline for Posters/Cards, full width
                // for List); focus the one the current mode shows.
                var box = _viewModel.ShowsList ? LibrarySearchBox : LibrarySearchInlineBox;
                box.Focus(FocusState.Programmatic);
                break;
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.ViewList:
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.ViewPosters:
            case TorrServe.Windows.Services.Keyboard.AppShortcutId.ViewCards:
                _viewModel.DisplayMode = id switch
                {
                    TorrServe.Windows.Services.Keyboard.AppShortcutId.ViewList => LibraryViewModel.LibraryDisplayMode.List,
                    TorrServe.Windows.Services.Keyboard.AppShortcutId.ViewPosters => LibraryViewModel.LibraryDisplayMode.Posters,
                    _ => LibraryViewModel.LibraryDisplayMode.Cards,
                };
                ApplyViewModeButtonStyles();
                ApplyViewModeLayout();
                break;
        }
    }

    // macOS Esc leaves the search or clears the selection. Search text wins:
    // while a filter is active, clearing it is what the user means.
    private void ClearSearchOrSelection()
    {
        if (!string.IsNullOrEmpty(_viewModel.SearchText))
        {
            _viewModel.SearchText = string.Empty;
            return;
        }
        // W10.24: SelectedItems.Clear(), not SelectedItem = null. With
        // SelectionMode=Extended the latter only drops one of several
        // selected rows, which would leave a partial selection behind.
        if (_viewModel.ShowsList)
        {
            TorrentsList.SelectedItems.Clear();
        }
        else if (_viewModel.ShowsPosters)
        {
            TorrentsGrid.SelectedItems.Clear();
        }
        else
        {
            TorrentsCardsList.SelectedItems.Clear();
        }
    }

    // W06.1: per-file Play button in the detail-pane files ListView. The
    // button is gated by IsPlayable (XAML visibility binding) so only
    // video/audio files ever raise this click. Outcome is funnelled back
    // to the existing InfoBar via VM.ReportError.
    private void OnPlayFileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        RunSafelyAsync(async () => ReportPlaybackOutcome(await _viewModel.PlayFileAsync(file)));
    }

    // W10.16: Posters card Watch. macOS plays the card's first playable
    // file without changing the selection (LibraryViewModel+Playback.swift
    // playFirstFile), so the VM takes the torrent explicitly.
    private void OnPlayPosterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not NativeTorrent torrent) return;
        var file = torrent.PlayableFiles.FirstOrDefault();
        if (file is null) return;
        RunSafelyAsync(async () => ReportPlaybackOutcome(await _viewModel.PlayFileAsync(torrent, file)));
    }

    // W10.19 review-fix #1: Cards-mode Watch. Mirrors OnPlayPosterClick
    // (macOS playFirstFile): the card's projection carries the torrent
    // reference, so the click plays the first playable file of THAT
    // torrent without mutating the master/detail selection. The Tag is
    // the CardViewModel itself (set via `Tag="{x:Bind}"` in the template)
    // so we unwrap through the .Torrent property rather than casting
    // the native torrent directly.
    private void OnPlayCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrServe.Windows.ViewModels.CardViewModel card) return;
        var torrent = card.Torrent;
        var file = torrent.PlayableFiles.FirstOrDefault();
        if (file is null) return;
        RunSafelyAsync(async () => ReportPlaybackOutcome(await _viewModel.PlayFileAsync(torrent, file)));
    }

    private void ReportPlaybackOutcome(PlaybackOutcome outcome)
    {
        if (outcome == PlaybackOutcome.Launched) return;
        _viewModel.ReportError(outcome switch
        {
            PlaybackOutcome.NoHandler => Localization.Loc.Get("OfflinePage.Error.NoHandler.Message", "No video player is configured. Pick a player in Settings → Playback to choose one."),
            PlaybackOutcome.Cancelled => Localization.Loc.Get("LibraryPage.Playback.Cancelled", "Playback cancelled."),
            _ => Localization.Loc.Get("LibraryPage.Playback.Failed", "Playback failed."),
        });
    }

    // W06.2: per-file Download button in the file-row template. Always
    // visible (no IsPlayable gate — any file can be downloaded). Outcome
    // funnels through RunSafelyAsync so exceptions surface via the VM's
    // ReportError instead of tearing down the dispatcher. The visible
    // feedback for the click is the queued-download InfoBar at the bottom
    // of the left column (see LibraryPage.xaml:290+).
    private void OnDownloadFileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        RunSafelyAsync(() => _viewModel.EnqueueOfflineDownloadAsync(file));
    }

    // S-F.1 rf6 Stream A: per-file Cancel button in the file-row template.
    // Tag is the file itself (set via Tag="{x:Bind}" on the button).
    // Funnels through RunSafelyAsync so OperationCanceledException +
    // any other escape surfaces via VM.ReportError rather than crashing
    // the dispatcher. Cancellation is user-initiated, so we swallow
    // OperationCanceledException silently.
    private void OnCancelFileDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        RunSafelyAsync(() => _viewModel.CancelOfflineDownloadAsync(file));
    }

    // LIB-2-rf1: per-file Pause click handler. Mirrors the Cancel handler
    // above (Tag carries the file; exceptions funnel through VM.ReportError
    // via RunSafelyAsync). The VM wrapper resolves the destination path
    // and calls _downloader.PauseAsync(path). The coordinator surfaces
    // .Pausing then .Paused and preserves the .torrserve-part.
    private void OnPauseFileDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        RunSafelyAsync(() => _viewModel.PauseOfflineDownloadAsync(file));
    }

    // LIB-2-rf1: per-file Resume click handler. Mirrors the Cancel handler
    // above. The VM wrapper calls _downloader.ResumeAsync(path). The
    // coordinator re-validates the .torrserve-part on disk and either
    // flips the row to .Resuming + .Downloading or marks it .Failed if
    // the partial is missing or its size does not match the checkpoint.
    private void OnResumeFileDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        RunSafelyAsync(() => _viewModel.ResumeOfflineDownloadAsync(file));
    }

    // LIB-6-rf6: first click on the per-file Trash. No coordinator call here -
    // the Remove runs from OnConfirmRemoveFileDownloadClick after the user
    // sees Confirm/Cancel (NOT a ContentDialog: it is known to crash on
    // unpackaged WinAppSDK, W10.22 review-fix #2 / SearchPage.xaml.cs:175-187).
    // The pending flag lives in _pendingFileRemoval keyed by this file and
    // the visual is re-derived for THIS row only; TorrentFile therefore keeps
    // no UI state (a Core record stays a Core record).
    private void OnRemoveFileDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        if (ResolveFileRowRoot(fe, file) is not { } root) return;
        var hash = _viewModel.SelectedTorrent?.Hash;
        if (string.IsNullOrEmpty(hash)) return;
        _pendingFileRemoval.Add(FileRemovalKey(hash, file.Id));
        ApplyFileRowVisual(root, file);
    }

    // LIB-6-rf6: confirm the per-file Remove. The VM wrapper
    // (LibraryViewModel.RemoveOfflineDownloadAsync) calls
    // _downloader.RemoveAsync(destinationPath), which fans out through
    // OfflineDownloader -> OfflineDownloadCoordinator.RemoveAsync
    // (confirmed:true) - Recycle Bin + history drop + row removal, unchanged.
    // On failure the pending flag is cleared and only this row is repainted,
    // so the user is left with the trash button instead of a stuck confirm.
    private async void OnConfirmRemoveFileDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        var root = ResolveFileRowRoot(fe, file);
        var hash = _viewModel.SelectedTorrent?.Hash;
        await _viewModel.RemoveOfflineDownloadAsync(file);
        if (string.IsNullOrEmpty(hash)) return;
        _pendingFileRemoval.Remove(FileRemovalKey(hash, file.Id));
        // Repaint this row either way: on success the file/row is going away
        // on the next cache revision, on failure the trash button must come
        // back in this row only.
        if (root is not null) ApplyFileRowVisual(root, file);
    }

    // LIB-6-rf6: cancel the per-file confirm. Clears the pending flag for this
    // file and repaints this row only - the trash button comes back, nothing
    // is deleted.
    private void OnCancelRemoveFileDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TorrentFile file) return;
        if (ResolveFileRowRoot(fe, file) is not { } root) return;
        var hash = _viewModel.SelectedTorrent?.Hash;
        if (string.IsNullOrEmpty(hash)) return;
        _pendingFileRemoval.Remove(FileRemovalKey(hash, file.Id));
        ApplyFileRowVisual(root, file);
    }

    // S-F.1 rf6 Stream A: material-level Cancel button (LibraryPage.xaml
    // detail pane Row 2). Tag carries the SelectedTorrent (not a single
    // file) because the coordinator runs ONE active slot at a time
    // (OfflineDownloadCoordinator.cs:64); we resolve the active file by
    // scanning the torrent's PlayableFiles for the one whose offline
    // status is currently in-flight. Matches macOS per-material Cancel
    // which targets the active download at TorrentDetailView.swift:194-199.
    private void OnCancelMaterialDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not NativeTorrent torrent) return;
        RunSafelyAsync(async () =>
        {
            foreach (var file in torrent.PlayableFiles)
            {
                var status = _viewModel.GetOfflineStatus(torrent.Hash, file.Id);
                if (status is OfflineDownloadStatus.Queued
                    or OfflineDownloadStatus.Preparing
                    or OfflineDownloadStatus.Resuming
                    or OfflineDownloadStatus.Downloading
                    or OfflineDownloadStatus.Pausing
                    or OfflineDownloadStatus.Paused)
                {
                    await _viewModel.CancelOfflineDownloadAsync(file);
                    return;
                }
            }
        });
    }

    // S-F.1 rf6 Stream A: per-file progress bar + Cancel button visibility
    // walker. Targets the DETAIL-pane files ListView (FileRowsList) — the
    // master column's TorrentsList has TorrentFile content only via the
    // file-row template which is rendered inside the inner files ListView.
    // Each materialized ListViewItem exposes named FileProgressBar +
    // FileCancelButton elements; we read their state from the VM via
    // above but targets the DETAIL-pane files ListView (FileRowsList) — the
    // master column's TorrentsList has TorrentFile content only via the
    // file-row template which is rendered inside the inner files ListView.
    // Each materialized ListViewItem exposes named FileProgressBar +
    // FileCancelButton elements; we read their state from the VM via
    // GetOfflineProgress + GetOfflineStatus. The ProgressBar visibility
    // is "Visible" only when status is in-flight AND a Progress payload
    // with TotalBytes > 0 is present; the Cancel button is "Visible" for
    // every in-flight / queued / paused state.
    private void UpdateFileRowVisualsForAllRows()
    {
        if (FileRowsList is null) return;
        for (var i = 0; i < FileRowsList.Items.Count; i++)
        {
            if (FileRowsList.ContainerFromIndex(i) is not ListViewItem lvi) continue;
            if (lvi.ContentTemplateRoot is not FrameworkElement root) continue;
            if (lvi.Content is not TorrentFile file)
            {
                SetFileRowVisual(root, showProgress: false, progressValue: 0, cancelVisible: false, trashVisible: false,
                    downloadVisible: true, pauseVisible: false, resumeVisible: false, watchCompact: false,
                confirmRemoveVisible: false);
                continue;
            }
            ApplyFileRowVisual(root, file);
        }
    }

    // S-F.1 rf12.2: per-file visual update extracted from
    // UpdateFileRowVisualsForAllRows so the per-container
    // ContainerContentChanging hook can reuse the exact same logic when
    // a freshly-materialized ListViewItem enters phase Realized (the
    // OnNavigatedTo walker no-ops because the visual tree is not yet
    // built at that point).
    private void ApplyFileRowVisual(FrameworkElement root, TorrentFile file)
    {
        var hash = _viewModel.SelectedTorrent?.Hash;
        if (string.IsNullOrEmpty(hash))
        {
            SetFileRowVisual(root, showProgress: false, progressValue: 0, cancelVisible: false, trashVisible: false,
                downloadVisible: true, pauseVisible: false, resumeVisible: false, watchCompact: false,
                confirmRemoveVisible: false);
            return;
        }
        var status = _viewModel.GetOfflineStatus(hash, file.Id);
        var showCancel = status is OfflineDownloadStatus.Queued
            or OfflineDownloadStatus.Preparing
            or OfflineDownloadStatus.Resuming
            or OfflineDownloadStatus.Downloading
            or OfflineDownloadStatus.Pausing
            or OfflineDownloadStatus.Paused;
        var progress = _viewModel.GetOfflineProgress(hash, file.Id);
        var showProgress = showCancel && progress is { TotalBytes: > 0 };
        var value = progress is { TotalBytes: > 0 }
            ? Math.Clamp((double)progress.BytesWritten / progress.TotalBytes, 0, 1)
            : 0;
        // LIB-6-rf4: the completed control is gated on a valid file on
        // disk (exists + expected length), the rule macOS
        // offlineDownloadState(torrent:file:) uses to return .completed
        // (TorrentDetailView.swift:109-141 -> completedFileIsValid). It
        // does not also require the live status cache to say Completed:
        // that cache lags the history rows on a cold start, and the
        // material badge already reads the same completed path, so gating
        // on the file keeps the material indicator and the file row from
        // disagreeing. Hidden while a download is in flight so progress
        // and trash never share the row.
        var trashVisible = !showCancel
            && _viewModel.IsFileDownloaded(hash, file.Id, file.Length);
        // LIB-6-rf6: the confirm strip replaces the trash button in its own
        // slot and is read from the page-level pending set, so any repaint of
        // this row keeps the confirm open instead of resetting it.
        var confirmRemoveVisible = trashVisible
            && _pendingFileRemoval.Contains(FileRemovalKey(hash, file.Id));
        trashVisible = trashVisible && !confirmRemoveVisible;
        // LIB-2-rf1: per-state affordance matrix. Download is shown on
        // idle / cancelled / (Completed when file vanished from disk →
        // falls through to .Completed + !trashVisible). Pause is .Downloading
        // only. Resume is .Paused only. Watch collapses to compact icon-only
        // for any "active" state (queued/preparing/resuming/downloading/
        // pausing/paused/cancelling/failed) so the row layout stays compact
        // while work is in flight; idle/completed/cancelled keep the full
        // "▶ Watch" pill per macOS usesCompactWatchButton (TorrentDetailView
        // .swift:579-588).
        // LIB-6-rf4: never alongside the completed control - the file on
        // disk wins over a stale/missing status entry.
        var downloadVisible = !trashVisible && !confirmRemoveVisible
            && (status is null
                || status == OfflineDownloadStatus.Idle
                || status == OfflineDownloadStatus.Cancelled
                || status == OfflineDownloadStatus.Failed
                || status == OfflineDownloadStatus.Completed);
        var pauseVisible = status == OfflineDownloadStatus.Downloading;
        var resumeVisible = status == OfflineDownloadStatus.Paused;
        var watchCompact = status is OfflineDownloadStatus.Queued or OfflineDownloadStatus.Preparing
            or OfflineDownloadStatus.Resuming or OfflineDownloadStatus.Downloading
            or OfflineDownloadStatus.Pausing or OfflineDownloadStatus.Paused
            or OfflineDownloadStatus.Cancelling or OfflineDownloadStatus.Failed;
        SetFileRowVisual(root, showProgress, value, showCancel, trashVisible,
            downloadVisible, pauseVisible, resumeVisible, watchCompact, confirmRemoveVisible);
    }

    // LIB-6-rf6: per-row-half key for the pending Remove set.
    private static string FileRemovalKey(string hash, int fileId) => $"{hash}::{fileId}";

    // LIB-6-rf6: resolve the row root from the clicked control instead of
    // searching the window for a named FileIdleStrip/FileConfirmRemoveStrip -
    // those names repeat in every item template, so a window-scoped search
    // landed on the first row and opened the confirm strip on somebody else's
    // episode. Walks up to the owning ListViewItem and accepts it only when
    // its content is the same TorrentFile the handler was given.
    private static FrameworkElement? ResolveFileRowRoot(FrameworkElement source, TorrentFile file)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is ListViewItem item)
            {
                return item.Content is TorrentFile itemFile
                    && (ReferenceEquals(itemFile, file) || itemFile.Equals(file))
                    && item.ContentTemplateRoot is FrameworkElement root
                    ? root
                    : null;
            }
            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    // S-F.1 rf12.2: per-container materialization hook. Fires when each
    // ListViewItem in FileRowsList transitions to phase Realized. We
    // apply the per-file visual there so newly-realized rows pick up
    // the current cache state even when OfflineFileCacheRevision has not
    // bumped since they were bound.
    private void OnFileRowContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue) return;
        // LIB-6-rf4: ContainerContentChanging starts at phase 0 and reaches
        // phase 1 only when the handler asks for it; without this call the
        // `args.Phase != 1` guard below made the whole hook dead code, so a
        // materialized file row kept its XAML defaults (Download visible,
        // Trash collapsed) until some later revision bump walked it. The
        // navigation-time and revision-time walkers both run before the
        // detail rows exist, so a cold start never applied anything and a
        // completed episode still offered Download.
        if (args.Phase == 0)
        {
            args.RegisterUpdateCallback(OnFileRowContainerContentChanging);
            return;
        }
        const uint RealizedPhase = 1;
        if (args.Phase != RealizedPhase) return;
        if (args.ItemContainer?.ContentTemplateRoot is not FrameworkElement root) return;
        if (args.Item is not TorrentFile file) return;
        ApplyFileRowVisual(root, file);
    }

    private static void SetFileRowVisual(
        FrameworkElement root,
        bool showProgress, double progressValue,
        bool cancelVisible, bool trashVisible,
        bool downloadVisible, bool pauseVisible, bool resumeVisible, bool watchCompact,
        bool confirmRemoveVisible)
    {
        if (FindVisualChild<ProgressBar>(root, "FileProgressBar") is { } bar)
        {
            bar.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
            if (showProgress) bar.Value = progressValue;
        }
        // LIB-2-rf2: per-file integer percent sibling of FileProgressBar.
        // Reads from the same showProgress + progressValue that drive the
        // bar, so the two cannot diverge. Empty + Collapsed when bar is
        // hidden so a freshly-realized container never flashes "0 %".
        if (FindVisualChild<TextBlock>(root, "FilePercentText") is { } pct)
        {
            pct.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
            pct.Text = showProgress
                ? Localization.Loc.Format("LibraryPage.FileRow.Percent", "{0} %", (progressValue * 100).ToString("0", CultureInfo.InvariantCulture))
                : "";
        }
        if (FindVisualChild<Button>(root, "FileCancelButton") is { } btn)
        {
            btn.Visibility = cancelVisible ? Visibility.Visible : Visibility.Collapsed;
        }
        // LIB-2 Item A: Trash button on the per-file row. Shown only
        // when the coordinator reports Completed AND the file is
        // still on disk (ApplyFileRowVisual). Hide the Idle strip's
        // Download + Progress + Cancel in the same pass so a stale
        // Cancel button does not ghost over the Trash. Reset the
        // Confirm strip to Collapsed - it only flips to Visible from
        // OnRemoveFileDownloadClick.
        if (FindVisualChild<Button>(root, "FileTrashButton") is { } trash)
        {
            trash.Visibility = trashVisible ? Visibility.Visible : Visibility.Collapsed;
        }
        // LIB-2-rf1: Download / Pause / Resume / Watch-label visibility.
        // Download mirrors macOS slot A (arrow.down.to.line in
        // TorrentDetailView.swift:497-498, 563-564) — shown on
        // idle / cancelled / Completed-but-file-missing; hidden on
        // Completed-with-file-on-disk (so it does not ghost over
        // the Trash) and on every in-flight state. Pause shown
        // during .Downloading (matches macOS pause.fill at
        // TorrentDetailView.swift:511-515). Resume shown during
        // .Paused (matches macOS play.fill at :521-528). Watch
        // collapses to compact icon-only by hiding the inner label
        // TextBlock while leaving the green pill background + Play
        // glyph visible (matches macOS usesCompactWatchButton at
        // :579-588 — active states use a bare play.fill glyph).
        if (FindVisualChild<Button>(root, "FileDownloadButton") is { } dl)
            dl.Visibility = downloadVisible ? Visibility.Visible : Visibility.Collapsed;
        if (FindVisualChild<Button>(root, "FilePauseButton") is { } pause)
            pause.Visibility = pauseVisible ? Visibility.Visible : Visibility.Collapsed;
        if (FindVisualChild<Button>(root, "FileResumeButton") is { } resume)
            resume.Visibility = resumeVisible ? Visibility.Visible : Visibility.Collapsed;
        if (FindVisualChild<TextBlock>(root, "FileWatchLabel") is { } watch)
            watch.Visibility = watchCompact ? Visibility.Collapsed : Visibility.Visible;
        // LIB-2-rf2 / LIB-6-rf6: strip state comes from the caller's
        // per-file confirm flag, never from what a previous click left
        // behind. The idle strip (progress + cancel + trash) and the
        // confirm strip share one Grid cell, so collapsing the idle strip
        // puts Confirm/Cancel into the exact slot the trash button had.
        if (FindVisualChild<StackPanel>(root, "FileIdleStrip") is { } idleStrip)
            idleStrip.Visibility = confirmRemoveVisible ? Visibility.Collapsed : Visibility.Visible;
        if (FindVisualChild<StackPanel>(root, "FileConfirmRemoveStrip") is { } confirmStrip)
            confirmStrip.Visibility = confirmRemoveVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static T? FindVisualChild<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match && match.Name == name) return match;
            if (child is FrameworkElement fe)
            {
                var found = FindVisualChild<T>(fe, name);
                if (found is not null) return found;
            }
        }
        return null;
    }

    // W09.14: custom path label matches Settings' CustomPlayerLabel (file name
    // without extension, else the raw path).
    private static string CustomPlayerLabel(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    // W09.x: populate the Library player picker flyout. Called from
    // OnLoaded (so the menu items exist when the user opens the
    // dropdown) and again after a picker event so the "Reset to default"
    // item appears once a path is configured. The flyout is cleared and
    // rebuilt each call — items are cheap, and the menu does not need to
    // remember prior selection state.
    private async System.Threading.Tasks.Task PopulatePlayerPickerFlyoutAsync()
    {
        var generation = ++_playerPickerPopulateGeneration;
        try
        {
            var store = App.Services.GetRequiredService<IAppSettingsStore>();
            var mode = await TorrServe.Windows.Settings.PlayerSettings.GetModeAsync(store);
            var path = await TorrServe.Windows.Settings.PlayerSettings.GetAsync(store);
            var saved = await TorrServe.Windows.Settings.PlayerSettings.GetCustomPathsAsync(store);
            if (generation != _playerPickerPopulateGeneration) return;

            var detected = TorrServe.Windows.Services.KnownPlayers.DetectInstalled();
            var customPaths = TorrServe.Windows.Settings.PlayerSettings.GetPickerCustomPaths(
                mode, path, saved, detected);
            _playlistCapablePlayers = TorrServe.Windows.Settings.PlayerSettings.GetPlaylistCapablePlayers(
                mode, path, saved, detected);

            PlayerPickerFlyout.Items.Clear();
            void AddItem(string text, string playerPath)
            {
                var item = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem
                {
                    Text = text,
                    Tag = playerPath,
                };
                item.Click += OnSelectPlayerClick;
                PlayerPickerFlyout.Items.Add(item);
            }
            foreach (var player in detected)
            {
                AddItem(player.DisplayName, player.Path);
            }
            // W09.14: saved custom players stay listed independently of the
            // active default, same source as Settings -> Playback.
            foreach (var customPath in customPaths)
            {
                AddItem(CustomPlayerLabel(customPath), customPath);
            }

            PlayerPickerFlyout.Items.Add(new Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator());

            var chooseAnother = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem
            {
                Text = Localization.Loc.Get("LibraryPage.PlayerPicker.ChooseAnother.Text", "Choose another app…"),
            };
            chooseAnother.Click += OnChoosePlayerClick;
            PlayerPickerFlyout.Items.Add(chooseAnother);

            if (!string.IsNullOrEmpty(_viewModel.ActivePlayerPath) && !_viewModel.ActivePlayerIsFallback)
            {
                PlayerPickerFlyout.Items.Add(new Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator());
                var reset = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem
                {
                    Text = Localization.Loc.Get("LibraryPage.PlayerPicker.Reset.Text", "Reset to MPC-BE default"),
                };
                reset.Click += OnResetPlayerClick;
                PlayerPickerFlyout.Items.Add(reset);
            }
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LibraryPage] populate player picker failed: {ex.GetType().Name}");
        }
    }

    // W09.x: re-populate the flyout whenever the active player changes
    // (e.g. Settings page writes the path, or first-run fallback kicks
    // in after ctor's fire-and-forget RefreshActivePlayerAsync resolves).
    // W06.2 review-fix #2: also refresh the queued-download badge cache
    // whenever the offline cache revision bumps (post-enqueue, post-cancel,
    // post-retry) or when the selected torrent changes.
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibraryViewModel.ActivePlayerPath)
            || e.PropertyName == nameof(LibraryViewModel.ActivePlayerIsFallback))
        {
            _ = PopulatePlayerPickerFlyoutAsync();
            return;
        }
        if (e.PropertyName == nameof(LibraryViewModel.IsDropTargeted))
        {
            UpdateDropHintForeground();
            return;
        }
        // S-F.1 rf12.2: kick the offline refresh timer the moment
        // HasActiveOfflineDownload flips true (a new download starts) so
        // the material ProgressBar picks up live updates without waiting
        // for the next OnNavigatedTo or manual refresh. Also re-walk the
        // per-file visuals in case the activity gate change should
        // surface a newly-active row.
        if (e.PropertyName == nameof(LibraryViewModel.HasActiveOfflineDownload))
        {
            if (_viewModel.HasActiveOfflineDownload)
            {
                _viewModel.StartOfflineRefreshTimer();
            }
            UpdateFileRowVisualsForAllRows();
            return;
        }
        if (e.PropertyName == nameof(LibraryViewModel.OfflineFileCacheRevision)
            || e.PropertyName == nameof(LibraryViewModel.SelectedTorrent))
        {
            // LIB-6-rf6: a pending confirm belongs to the row the user opened
            // it on; switching material drops it rather than waiting to
            // reappear when the same torrent is selected again. Cache
            // revisions deliberately do NOT clear it - a repaint must keep
            // the confirm of the same file open.
            if (e.PropertyName == nameof(LibraryViewModel.SelectedTorrent))
            {
                _pendingFileRemoval.Clear();
            }
            // S-F.1 rf6 Stream A: refresh the per-file ProgressBar +
            // Cancel button visuals on the same cache revision bump so
            // the DispatcherQueueTimer-driven RefreshOfflineFileStatusCache
            // paints the rows at the same 500-ms cadence. The walker
            // short-circuits silently when FileRowsList is null
            // (initial paint before InitializeComponent finishes) so
            // it is safe to call from the property-change handler.
            UpdateFileRowVisualsForAllRows();
        }
    }

    private async void OnSelectPlayerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Microsoft.UI.Xaml.Controls.MenuFlyoutItem mfi && mfi.Tag is string path)
            {
                await _viewModel.SetActivePlayerAsync(path);
                await PopulatePlayerPickerFlyoutAsync();
            }
        }
        catch (System.OperationCanceledException) { }
    }

    private async void OnChoosePlayerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // FileOpenPicker / PickerLocationId are imported at the top of
            // this file (line 14) and used by OnAddTorrentFileClick. The
            // fully-qualified Windows.Storage.Pickers prefix collides with
            // the local TorrServe.Windows.Storage namespace, so keep the
            // short names here.
            var picker = new FileOpenPicker();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeFilter.Add(".exe");
            picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            await _viewModel.SetActivePlayerAsync(file.Path);
            await PopulatePlayerPickerFlyoutAsync();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LibraryPage] OnChoosePlayerClick failed: {ex.GetType().Name}");
        }
    }

    private async void OnResetPlayerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.ClearActivePlayerAsync();
            await PopulatePlayerPickerFlyoutAsync();
        }
        catch (System.OperationCanceledException) { }
    }

    private void OnAddMagnetClick(object sender, RoutedEventArgs e)
    {
        RunSafelyAsync(() => _viewModel.AddMagnetAsync());
    }

    private void OnMagnetKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && _viewModel.CanSubmitMagnet)
        {
            e.Handled = true;
            RunSafelyAsync(() => _viewModel.AddMagnetAsync());
        }
    }

#pragma warning disable CS8209 // async void is the standard WinUI 3 event-handler pattern
    private async void OnAddTorrentFileClick(object sender, RoutedEventArgs e)
    {
        // Picker initialization (HWND wire-up) and PickSingleFileAsync can
        // throw COMException 0x80070005 if the picker is not parented,
        // UnauthorizedAccessException from OpenStreamForReadAsync, or
        // ObjectDisposedException if the user navigates away mid-call.
        // Wrap the entire block so any escape surfaces via the InfoBar
        // instead of crashing the dispatcher.
        Stream? buffer = null;
        try
        {
            // Unpackaged WinAppSDK 2.6.5 (WindowsPackageType=None) requires
            // explicit IInitializeWithWindow wiring; without it the picker
            // throws COMException 0x80070005.
            var picker = new FileOpenPicker();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeFilter.Add(".torrent");

            var file = await picker.PickSingleFileAsync();
            if (file is null) return; // user cancelled

            // Read bytes via the picker-granted handle; never persist a temp
            // path. Buffer into a MemoryStream and drop the picker reference
            // before the upload call.
            await using var source = await file.OpenStreamForReadAsync();
            buffer = new MemoryStream();
            await source.CopyToAsync(buffer);
            buffer.Position = 0;

            await _viewModel.AddTorrentFileAsync(buffer, file.Name);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _viewModel.ReportError(ex.Message);
        }
        finally
        {
            buffer?.Dispose();
        }
    }
#pragma warning restore CS8209

    // W10.27: drag-and-drop of .torrent files, macOS parity
    // (LibraryView.swift:65-69, 572-604, LibraryViewModel.swift:271-290).
    // DragOver accepts any StorageItems package (Swift's .onDrop checks
    // only the fileURL type too); the .torrent extension filter runs in
    // OnLibraryDrop, and each accepted file reuses AddTorrentFileAsync.
    private void OnLibraryDragOver(object sender, DragEventArgs e)
    {
        if (_viewModel.IsAdding || _viewModel.IsServerUnreachable
            || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            _viewModel.IsDropTargeted = false;
            e.Handled = true;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is not null)
        {
            e.DragUIOverride.Caption = Localization.Loc.Get("LibraryPage.Drag.AddTorrent", "Add torrent");
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;
            e.DragUIOverride.IsGlyphVisible = false;
        }
        _viewModel.IsDropTargeted = true;
        e.Handled = true;
    }

    private void OnLibraryDragLeave(object sender, DragEventArgs e)
    {
        _viewModel.IsDropTargeted = false;
    }

#pragma warning disable CS8209 // async void is the standard WinUI 3 event-handler pattern
    private async void OnLibraryDrop(object sender, DragEventArgs e)
    {
        _viewModel.IsDropTargeted = false;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.Handled = true;

        // Release the drag source right after reading the item list; the
        // uploads below must not hold Explorer's drag operation open.
        IReadOnlyList<IStorageItem> items;
        var deferral = e.GetDeferral();
        try
        {
            items = await e.DataView.GetStorageItemsAsync();
        }
        catch (Exception ex)
        {
            _viewModel.ReportError(ex.Message);
            return;
        }
        finally
        {
            deferral.Complete();
        }

        foreach (IStorageItem item in items)
        {
            if (item is StorageFile file
                && string.Equals(Path.GetExtension(file.Name), ".torrent", StringComparison.OrdinalIgnoreCase))
            {
                await AddDroppedTorrentFileAsync(file);
            }
        }
    }
#pragma warning restore CS8209

    // Same Stream -> MemoryStream -> VM path as OnAddTorrentFileClick
    // (LibraryPage.xaml.cs:1159-1167). AddTorrentFileAsync already routes
    // upload errors to the InfoBar; the catch here covers a file that
    // cannot be opened, so the rest of the dropped batch still runs.
    private async Task AddDroppedTorrentFileAsync(StorageFile file)
    {
        try
        {
            await using var source = await file.OpenStreamForReadAsync();
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer);
            buffer.Position = 0;
            await _viewModel.AddTorrentFileAsync(buffer, file.Name);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _viewModel.ReportError(ex.Message);
        }
    }

    // W10.24: the master-column selection changed. Mirrors the selection set
    // macOS keeps in LibraryViewModel.selectedTorrentIDs; the detail pane
    // still follows the single SelectedItem anchor (ViewModel.SelectedTorrent
    // / SelectedCard), so this only records what a removal would cover.
    private void OnTorrentsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListViewBase list) return;
        // macOS shows the removal alert modally, so its selection cannot move
        // while the question is up. This strip is not modal, so a selection
        // change has to drop the queued request - otherwise Confirm would
        // remove a set the user no longer sees selected.
        if (_pendingRemoval is not null)
        {
            ClearPendingRemoval();
        }
        _selectedTorrents.Clear();
        foreach (object? item in list.SelectedItems)
        {
            if (item is NativeTorrent torrent)
            {
                _selectedTorrents.Add(torrent);
            }
            else if (item is CardViewModel card)
            {
                _selectedTorrents.Add(card.Torrent);
            }
        }
    }

    // W10.24: opens the confirmation strip instead of removing anything.
    // macOS TorrentDetailView trash -> requestRemovalOfSelection and
    // LibraryView Delete -> requestRemovalOfSelection; Windows detail-pane
    // trash and the Delete key land here. Falls back to the SelectedTorrent
    // anchor when SelectionChanged has not reported the set yet.
    private void RequestRemovalOfSelection()
    {
        if (_selectedTorrents.Count > 0)
        {
            RequestRemoval(new List<NativeTorrent>(_selectedTorrents));
        }
        else if (_viewModel.SelectedTorrent is { } selected)
        {
            RequestRemoval(new List<NativeTorrent> { selected });
        }
    }

    // macOS TorrentContextMenu Remove -> requestRemoval(of: torrent): the
    // context menu always acts on the row it was opened on, not the set.
    private void RequestRemovalOf(NativeTorrent torrent)
        => RequestRemoval(new List<NativeTorrent> { torrent });

    private void RequestRemoval(List<NativeTorrent> targets)
    {
        if (targets.Count == 0 || _viewModel.IsRemoving) return;
        _pendingRemoval = targets;
        // macOS LibraryTexts.removeMaterialQuestion / removeMaterialHint.
        // Literals stay here until W11 moves them into Resources.resw.
        bool many = targets.Count > 1;
        RemoveConfirmQuestion.Text = many
            ? Localization.Loc.Get("LibraryPage.RemoveConfirm.Title.Many", "Remove selected items?")
            : Localization.Loc.Get("LibraryPage.RemoveConfirm.Title.Single", "Remove this item?");
        RemoveConfirmHint.Text = many
            ? Localization.Loc.Format("LibraryPage.RemoveConfirm.Hint.Many", "Selected items: {0}. They will be removed from the TorrServer library.", targets.Count)
            : Localization.Loc.Get("LibraryPage.RemoveConfirm.Hint.Single", "This item will be removed from the TorrServer library.");
        FooterIdle.Visibility = Visibility.Collapsed;
        FooterRemoveConfirm.Visibility = Visibility.Visible;
    }

    // W10.24: macOS confirmRemoval. One RemoveAsync call for the whole set;
    // the VM drops every hash and refreshes once, so the list settles in a
    // single snapshot instead of one per row.
    private void OnConfirmRemoveSelectionClick(object sender, RoutedEventArgs e)
    {
        List<NativeTorrent>? pending = _pendingRemoval;
        ClearPendingRemoval();
        if (pending is null || pending.Count == 0) return;
        // A refresh may have dropped a row since the request; removing a
        // hash TorrServer no longer lists would surface as an error.
        List<NativeTorrent> alive = pending
            .Where(p => _viewModel.Torrents.Any(t => string.Equals(t.Hash, p.Hash, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (alive.Count == 0) return;
        RunSafelyAsync(() => _viewModel.RemoveAsync(alive));
    }

    // W10.24: macOS cancelRemoval - nothing is removed, the footer goes back
    // to the item count and the drop hint.
    private void OnCancelRemoveSelectionClick(object sender, RoutedEventArgs e)
        => ClearPendingRemoval();

    private void ClearPendingRemoval()
    {
        _pendingRemoval = null;
        if (FooterRemoveConfirm is null || FooterIdle is null) return;
        FooterRemoveConfirm.Visibility = Visibility.Collapsed;
        FooterIdle.Visibility = Visibility.Visible;
    }

    // W10.24: the detail-pane trash now requests removal of the whole
    // selection (macOS requestRemovalOfSelection) and the confirmation strip
    // does the removing. RemoveAsync still delegates to
    // ITorrServerClient.RemoveTorrentAsync(hash) - unlink-only, files on disk
    // are NOT touched (matches v2.10.1 macOS default).
    private void OnRemoveClick(object sender, RoutedEventArgs e)
        => RequestRemovalOfSelection();

    // W10.22 integration: per-row context menu "Remove" entry. Wired
    // on the Border.ContextFlyout of both TorrentsList (List) and
    // TorrentsGrid (Posters) DataTemplates via
    // LibraryPage.xaml:498/668. The Tag on the MenuFlyoutItem is the
    // row's NativeTorrent (set via {x:Bind} on the DataTemplate), so
    // this handler is safe to share between the two templates — both
    // bind the same x:DataType="models:NativeTorrent". W10.24: it opens the
    // confirmation for THAT row (macOS requestRemoval(of:)), so a right-click
    // on one row never removes a multi-row selection.
    private void OnContextRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is NativeTorrent torrent)
        {
            RequestRemovalOf(torrent);
        }
    }

    // W10.22 integration: full per-row context menu (Play / Open in
    // another player / Download / Copy stream URL / Open source / Show
    // files / Remove) for List, Posters, and Cards. Mirrors macOS
    // Sources/Features/Library/Views/LibraryControls.swift:134-198
    // (TorrentContextMenu).
    //
    // Implementation note: the menu is built in code-behind (not
    // inline XAML) because the "Open in another player" submenu needs
    // to be populated from KnownPlayers.DetectInstalled() at the time
    // of the right-click. ContextRequested on the three master lists
    // (TorrentsList / TorrentsGrid / TorrentsCardsList) fires the builder
    // for mouse right-click anywhere on a row, keyboard Shift+F10 / Menu
    // key, and pen barrel-button, matching macOS .contextMenu.
    // Each MenuFlyoutItem carries the torrent on its Tag so handlers
    // apply to the right-clicked row regardless of the current
    // selection (mirrors macOS: .contextMenu lives on the row, not on
    // the selection).
    //
    // "Refresh metadata" is wired to LibraryViewModel.RefreshMetadata
    // (force re-resolve, bypassing the retry-after backoff).

    // W10.27-rf1: the request is caught on the list, not on the row
    // Border. A Border with no Background is not hit-testable in its blank
    // area (the right side of a Card, the free space of a List row), so a
    // per-Border handler never saw right-clicks there; and a keyboard
    // request (Shift+F10 / Menu key) starts on the focused ListViewItem,
    // an ancestor of the Border, so it bubbled past the Border as well.
    // The list sees every request from any point of a row; the row is
    // resolved from the container that owns the hit or focused element.
    private void OnTorrentsContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not ListViewBase list) return;
        if (!TryGetTorrentFromContextSource(list, e, out var container, out var torrent)) return;
        var flyout = BuildTorrentContextFlyout(torrent);
        // When the request came from a pointer, use the click point;
        // keyboard requests have no pointer position — let the framework
        // anchor at the row's top-left so the menu still lands next
        // to the row the user has focus on.
        var point = e.TryGetPosition(container, out var p) ? p : new global::Windows.Foundation.Point(0, 0);
        flyout.ShowAt(container, point);
        e.Handled = true;
    }

    // Builds a fresh MenuFlyout for the given torrent. Items:
    //   1. Play (first playable file)
    //   2. Open in another player (submenu of KnownPlayers.DetectInstalled)
    //   3. Download for offline
    //   4. Copy stream URL
    //   5. Open source (metadata SourceUrl)
    //   6. ---
    //   7. Show files
    //   8. Refresh metadata (force re-resolve)
    //   9. ---
    //  10. Remove (destructive, critical-brush foreground)
    // Disabled when the predicate is false; hidden by XAML never —
    // every action either applies or is disabled so the menu shape is
    // predictable across rows.
    private MenuFlyout BuildTorrentContextFlyout(NativeTorrent torrent)
    {
        // W10.22: This builder is intentionally a near-verbatim copy of
        // the W10.22 WIP builder that was first verified on this
        // workstation (commit f82c328 uncommitted state, the first
        // working iteration the user referenced). After the verifier hit
        // an L0 native crash inside WinUI 3's MenuFlyoutPresenter when
        // the menu was built detached, multiple "fix" attempts (avoiding
        // object initializers, swapping FontIcon -> SymbolIcon, eager
        // XamlRoot, lazy ResourceLoader, try/catch wrapping every line)
        // were tried. None unblocked the crash. The likely culprit is
        // the WinUI 3 detached-flyout failure mode specific to this
        // host's runtime; the working shape is the WIP default. The
        // only W10.22 deltas added on top of the WIP are (a) Refresh
        // metadata item between Show files and the separator and (b) a
        // DestructiveMenuBrush on the Remove item so the destructive
        // affordance is visually distinct. Both use the same
        // construction pattern (object initializer + FontIcon) as the
        // WIP baseline.
        var hasPlayable = torrent.PlayableFiles.Count > 0;
        var hasSource = _viewModel.HasSourceURL(torrent);

        var flyout = new MenuFlyout();

        var play = new MenuFlyoutItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.Play.Text", "Play"),
            Tag = torrent,
            IsEnabled = hasPlayable,
        };
        play.Icon = new FontIcon { Glyph = "\uE768" }; // Play
        play.Click += OnContextPlayClick;
        flyout.Items.Add(play);

        // Open in another player — submenu populated from KnownPlayers.
        var openInPlayer = new MenuFlyoutSubItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.OpenInPlayer.Text", "Open in another player"),
            IsEnabled = hasPlayable,
        };
        openInPlayer.Icon = new FontIcon { Glyph = "\uE93C" }; // PlayBadge
        var detected = TorrServe.Windows.Services.KnownPlayers.DetectInstalled();
        if (detected.Length == 0)
        {
            var none = new MenuFlyoutItem
            {
                Text = Localization.Loc.Get("LibraryPage.ContextMenu.NoPlayersDetected.Text", "No players detected"),
                IsEnabled = false,
            };
            openInPlayer.Items.Add(none);
        }
        else
        {
            foreach (var player in detected)
            {
                var item = new MenuFlyoutItem
                {
                    Text = player.DisplayName,
                    Tag = player.Path,
                    DataContext = torrent,
                };
                item.Click += OnContextOpenInPlayerClick;
                openInPlayer.Items.Add(item);
            }
        }
        flyout.Items.Add(openInPlayer);

        // PM-063/064: playlist submenus. Only playlist-capable players are
        // offered (system default and unknown custom players are excluded).
        var playlistPlayers = _playlistCapablePlayers.Count > 0
            ? _playlistCapablePlayers
            : detected.Where(p => p.SupportsPlaylist)
                      .Select(p => (p.DisplayName, p.Path))
                      .ToList();
        AddPlaylistMenu(flyout, torrent, hasPlayable, playlistPlayers,
            "LibraryPage.ContextMenu.FullPlaylist.Text", "Full playlist", OnContextPlayFullPlaylistClick);
        AddPlaylistMenu(flyout, torrent, hasPlayable, playlistPlayers,
            "LibraryPage.ContextMenu.FromFurthestViewed.Text", "From furthest viewed", OnContextPlayFurthestViewedPlaylistClick);

        var download = new MenuFlyoutItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.Download.Text", "Download for offline viewing"),
            Tag = torrent,
            IsEnabled = hasPlayable,
        };
        download.Icon = new FontIcon { Glyph = "\uE896" }; // Download
        download.Click += OnContextDownloadClick;
        flyout.Items.Add(download);

        var copyUrl = new MenuFlyoutItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.CopyStreamURL.Text", "Copy stream URL"),
            Tag = torrent,
            IsEnabled = hasPlayable,
        };
        copyUrl.Icon = new FontIcon { Glyph = "\uE71B" }; // Link
        copyUrl.Click += OnContextCopyStreamURLClick;
        flyout.Items.Add(copyUrl);

        var openSource = new MenuFlyoutItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.OpenSource.Text", "Open source"),
            Tag = torrent,
            IsEnabled = hasSource,
        };
        openSource.Icon = new FontIcon { Glyph = "\uE774" }; // Globe
        openSource.Click += OnContextOpenSourceClick;
        flyout.Items.Add(openSource);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var showFiles = new MenuFlyoutItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.ShowFiles.Text", "Show files"),
            Tag = torrent,
        };
        showFiles.Icon = new FontIcon { Glyph = "\uE8FD" }; // PageList
        showFiles.Click += OnContextShowFilesClick;
        flyout.Items.Add(showFiles);

        // W10.22: Refresh metadata (force re-resolve via
        // LibraryViewModel.RefreshMetadata).
        var refresh = new MenuFlyoutItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.RefreshMetadata.Text", "Refresh metadata"),
            Tag = torrent,
        };
        refresh.Icon = new FontIcon { Glyph = "\uE72C" }; // Refresh
        refresh.Click += OnContextRefreshMetadataClick;
        flyout.Items.Add(refresh);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // W10.22: destructive affordance via DestructiveMenuBrush
        // (Light #C42B1C / Dark #FF6B6B / HC SystemColorHighlightTextColor,
        // declared in App.xaml). WinUI 3 has no MenuFlyoutItem role, so
        // the brush marks text + icon.
        var destructiveBrush = (global::Microsoft.UI.Xaml.Media.Brush)
            global::Microsoft.UI.Xaml.Application.Current.Resources["DestructiveMenuBrush"];
        var remove = new MenuFlyoutItem
        {
            Text = Localization.Loc.Get("LibraryPage.ContextMenu.Remove.Text", "Remove from library"),
            Tag = torrent,
            Foreground = destructiveBrush,
        };
        var trash = new FontIcon { Glyph = "\uE74D", Foreground = destructiveBrush }; // Trash
        remove.Icon = trash;
        remove.Click += OnContextRemoveClick;
        flyout.Items.Add(remove);

        return flyout;
    }

    private void OnContextPlayClick(object sender, RoutedEventArgs e)
    {
        if (TryGetTorrentFromSender(sender, out var torrent))
        {
            var file = torrent.PlayableFiles.FirstOrDefault();
            if (file is null) return;
            RunSafelyAsync(async () => ReportPlaybackOutcome(await _viewModel.PlayFileAsync(torrent, file)));
        }
    }

    private void OnContextCopyStreamURLClick(object sender, RoutedEventArgs e)
    {
        if (TryGetTorrentFromSender(sender, out var torrent))
        {
            _viewModel.CopyStreamURL(torrent);
        }
    }

    private void OnContextDownloadClick(object sender, RoutedEventArgs e)
    {
        if (TryGetTorrentFromSender(sender, out var torrent))
        {
            var file = torrent.PlayableFiles.FirstOrDefault();
            if (file is null) return;
            RunSafelyAsync(() => _viewModel.EnqueueOfflineDownloadAsync(file));
        }
    }

    private void OnContextOpenSourceClick(object sender, RoutedEventArgs e)
    {
        if (TryGetTorrentFromSender(sender, out var torrent))
        {
            _viewModel.OpenSource(torrent);
        }
    }

    // "Show files" — the Windows detail pane already shows the file
    // list whenever SelectedTorrent is set. This handler ensures the
    // right-clicked row IS the selection so the user sees that row's
    // files (right-click does not change SelectedItem by default).
    private void OnContextShowFilesClick(object sender, RoutedEventArgs e)
    {
        if (!TryGetTorrentFromSender(sender, out var torrent)) return;
        _viewModel.SelectedTorrent = torrent;
    }

    private void OnContextRefreshMetadataClick(object sender, RoutedEventArgs e)
    {
        if (TryGetTorrentFromSender(sender, out var torrent))
        {
            _viewModel.RefreshMetadata(torrent);
        }
    }

    // Submenu "Open in another player": the MenuFlyoutItem.Tag carries
    // the player path; the torrent is recovered from the parent's
    // DataContext (set when the submenu was built).
    private void OnContextOpenInPlayerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.Tag is not string playerPath || string.IsNullOrWhiteSpace(playerPath)) return;
        if (fe.DataContext is not NativeTorrent torrent) return;
        var file = torrent.PlayableFiles.FirstOrDefault();
        if (file is null) return;
        RunSafelyAsync(async () => ReportPlaybackOutcome(
            await _viewModel.PlayFileWithPlayerAsync(torrent, file, playerPath)));
    }

    // PM-063/064: one playlist submenu (full / from furthest viewed). Each
    // item carries the player path on Tag and the torrent on DataContext,
    // matching the existing "Open in another player" submenu shape.
    private static void AddPlaylistMenu(
        MenuFlyout flyout,
        NativeTorrent torrent,
        bool hasPlayable,
        System.Collections.Generic.List<(string DisplayName, string Path)> players,
        string labelKey,
        string labelFallback,
        RoutedEventHandler onClick)
    {
        var sub = new MenuFlyoutSubItem
        {
            Text = Localization.Loc.Get(labelKey, labelFallback),
            IsEnabled = hasPlayable,
        };
        sub.Icon = new FontIcon { Glyph = "\uE8FD" }; // PageList
        if (players.Count == 0)
        {
            sub.Items.Add(new MenuFlyoutItem
            {
                Text = Localization.Loc.Get("LibraryPage.ContextMenu.NoPlaylistPlayers.Text", "No playlist-capable player detected"),
                IsEnabled = false,
            });
        }
        else
        {
            foreach (var player in players)
            {
                var item = new MenuFlyoutItem
                {
                    Text = player.DisplayName,
                    Tag = player.Path,
                    DataContext = torrent,
                };
                item.Click += onClick;
                sub.Items.Add(item);
            }
        }
        flyout.Items.Add(sub);
    }

    private void OnContextPlayFullPlaylistClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.Tag is not string playerPath || string.IsNullOrWhiteSpace(playerPath)) return;
        if (fe.DataContext is not NativeTorrent torrent) return;
        // The VM reports its own playlist-specific localized errors; wrapping
        // with ReportPlaybackOutcome would overwrite them with the generic text.
        RunSafelyAsync(() => _viewModel.LaunchPlaylistAsync(torrent, PlaylistMode.Full, playerPath));
    }

    private void OnContextPlayFurthestViewedPlaylistClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.Tag is not string playerPath || string.IsNullOrWhiteSpace(playerPath)) return;
        if (fe.DataContext is not NativeTorrent torrent) return;
        RunSafelyAsync(() => _viewModel.LaunchPlaylistAsync(torrent, PlaylistMode.FromFurthestViewed, playerPath));
    }

    // Helpers ------------------------------------------------------------

    // Resolves the torrent from a MenuFlyoutItem sender. Each item carries
    // the torrent on its Tag (set when the flyout was built) so handlers
    // do not need to know about the row / card distinction.
    private static bool TryGetTorrentFromSender(object sender, out NativeTorrent torrent)
    {
        if (sender is FrameworkElement fe && fe.Tag is NativeTorrent t)
        {
            torrent = t;
            return true;
        }
        torrent = null!;
        return false;
    }

    // Resolves the ListViewItem/GridViewItem and its torrent from the
    // element the context request started on. Pointer requests carry the
    // hit element in OriginalSource; a request without one (keyboard
    // Shift+F10 / Menu) falls back to the focused element. ItemFromContainer
    // rejects a container that is not owned by this list.
    private static bool TryGetTorrentFromContextSource(
        ListViewBase list, ContextRequestedEventArgs e,
        out FrameworkElement container, out NativeTorrent torrent)
    {
        container = null!;
        torrent = null!;
        DependencyObject? node = e.OriginalSource as DependencyObject;
        if (node is null && list.XamlRoot is { } xamlRoot)
        {
            node = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
        }
        while (node is not null)
        {
            if (node is ListViewItem or GridViewItem)
            {
                object? item = list.ItemFromContainer(node);
                torrent = item switch
                {
                    NativeTorrent t => t,
                    TorrServe.Windows.ViewModels.CardViewModel card => card.Torrent,
                    _ => null!,
                };
                if (torrent is null) return false;
                container = (FrameworkElement)node;
                return true;
            }
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    // InfoBar close button -> VM.DismissError. The InfoBar.IsOpen binding
    // is OneWay against HasError; the VM does not observe the visual close
    // gesture on its own. Without this handler the dismiss button looks
    // broken: the bar vanishes but ErrorMessage stays set, so the next
    // RefreshAsync that re-asserts the same error (e.g. TorrServer still
    // unreachable) flips HasError back to true and the bar reappears
    // immediately. DismissError() is already part of the VM surface and
    // is documented as the user-initiated clear path.
    private void OnErrorBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
        => _viewModel.DismissError();

    // H15 review-fix #1 + H16: hide the broken poster when the framework
    // can't load it (HTTP 404, timeout, invalid format) AND surface the
    // placeholder Border so the user sees a fallback instead of an empty
    // 96x128 area.
    //
    // H16 adds the Border.Visibility = Visible line because the
    // placeholder Border's binding (Visibility = !HasPoster) keeps it
    // collapsed when the URL exists but fails to decode — the previous
    // fix only collapsed the Image, leaving the slot empty.
    //
    // Local-only — does NOT touch HasPoster (global flag that also
    // gates the title stack visibility chain) or Source (mutating
    // Source would re-trigger the binding / re-fire ImageFailed).
    //
    // State-machine recovery: on selection change, x:Bind writes the
    // binding target value over both DPs (Image.Visibility = Visible
    // when HasPoster == true, Border.Visibility = Collapsed when
    // HasPoster == true), and ImageFailed re-fires if the new URL also
    // fails. The local set is therefore self-healing on the next torrent
    // switch. NavigationCacheMode="Required" preserves page state across
    // Library -> Search -> Library round-trips.
    private void OnPosterImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Image img)
        {
            img.Visibility = Visibility.Collapsed;
            PosterPlaceholder.Visibility = Visibility.Visible;
        }
    }
}
