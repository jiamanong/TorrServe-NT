using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using TorrServe.Core.Abstractions;
using Windows.System;
using TorrServe.Windows.Controls;
using TorrServe.Windows.Services;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Views;

public sealed partial class OfflinePage : Page
{
    private readonly OfflineViewModel _viewModel;

    public OfflineViewModel ViewModel => _viewModel;

    public OfflinePage()
        : this(App.Services.GetRequiredService<OfflineViewModel>())
    {
    }

    public OfflinePage(OfflineViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        Loaded += OnPageLoaded;
        KeyDown += OnPageKeyDown;
        // V-08 iter4: WinUI 3 Button/ListViewItem templates drive only
        // CommonStates; focus is normally a rectangular system visual. The
        // Offline tile styles disable the system focus visual and draw their
        // own rounded FocusRing Border, so the FocusStates group is switched
        // here for keyboard/programmatic focus (pointer focus shows hover).
        GotFocus += OnPageControlGotFocus;
        LostFocus += OnPageControlLostFocus;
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

    // V-08 iter3: Windows addition — Esc/Backspace clears the selected group
    // (same effect as the toolbar "All downloads" back button).
    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_viewModel.SelectedGroup is null) return;
        if (e.Key != VirtualKey.Escape && e.Key != VirtualKey.Back) return;
        _viewModel.SelectedGroup = null;
        e.Handled = true;
    }

    // V-08 (Block A): sync the shared DisplayModePicker with the VM on load.
    private void OnPageLoaded(object sender, RoutedEventArgs e)
        => SyncPickerFromViewModel();

    // OD-1: re-check each row's file on re-entry so a legacy or modern row
    // whose file disappeared/changed never keeps a stale enabled Watch/Reveal.
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _viewModel.RefreshFileAvailability();
    }

    private void SyncPickerFromViewModel()
    {
        if (ViewModePicker is null) return;
        ViewModePicker.SetSelectedMode(_viewModel.DisplayMode switch
        {
            OfflineDisplayMode.Posters => DisplayMode.Posters,
            OfflineDisplayMode.Cards => DisplayMode.Cards,
            _ => DisplayMode.Compact,
        });
    }

    // V-08 (Block A): the picker control owns its segment paint and
    // IsChecked state (W10.10 defence); map the chosen mode onto the VM.
    // The VM setter resets SelectedGroup (macOS onChange at
    // OfflineDownloadsView.swift:46) and persists the mode.
    private void OnPickerModeChecked(object sender, RoutedEventArgs e)
    {
        _viewModel.DisplayMode = ViewModePicker.SelectedMode switch
        {
            DisplayMode.Posters => OfflineDisplayMode.Posters,
            DisplayMode.Cards => OfflineDisplayMode.Cards,
            _ => OfflineDisplayMode.Compact,
        };
    }

    private void OnPickerModeUnchecked(object sender, RoutedEventArgs e)
    {
        // Unchecked fires for the segment the user just left; let the
        // control re-check the active segment without pushing the old VM
        // value back into the picker (same as LibraryPage.xaml.cs:416-423).
        ViewModePicker?.RefreshSelection();
    }

    // V-08 (Block A): "All downloads" back button in the toolbar
    // (OfflineDownloadsView.swift:84-88) closes the Posters/Cards detail.
    private void OnAllDownloadsClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SelectedGroup = null;
    }

    // V-08 iter4: click handler for the Posters/Cards gallery Button. Sets
    // SelectedGroup so the detail pane (OfflineGroupTemplateSelector)
    // replaces the gallery. Button gives keyboard activation (Enter/Space)
    // and focus for free; it replaced the S-F.5 Tapped Border.
    private void OnGalleryCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineMediaGroup group) return;
        _viewModel.SelectedGroup = group;
    }

    // Per-row action handlers read the OfflineDownloadRow from the
    // Button.Tag (set via x:Bind on the row template) and forward to the
    // coordinator via the downloader. We use the ViewModel as the entry
    // point — the coordinator and downloader are private to it.

    private async void OnCancelDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineDownloadRow row) return;
        if (row.Request is null) return;
        await _viewModel.CancelAsync(row.Request.DestinationPath);
    }

    private async void OnRetryDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineDownloadRow row) return;
        if (row.Request is null) return;
        await _viewModel.RetryAsync(row.Request.DestinationPath);
    }

    // S-F: first-click of the two-step confirm strip. We DO NOT call the
    // coordinator here — that happens in OnConfirmRemoveClick after the
    // user sees the Confirm Remove / Cancel pair (NOT a ContentDialog —
    // known to crash on unpackaged WinAppSDK per W10.22 review-fix #2 and
    // the SearchPage.xaml.cs:175-187 precedent).
    private void OnRemoveDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineDownloadRow row) return;
        row.IsConfirmingRemove = true;
    }

    private void OnConfirmRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineDownloadRow row) return;
        var target = row.CompletedPath ?? row.Request?.DestinationPath;
        if (target is null) { row.IsConfirmingRemove = false; return; }
        // ConfirmRemoveAsync -> coordinator.RemoveAsync(..., confirmed: true).
        // Fire-and-forget — the coordinator removes the row from Rows on
        // the UI thread and raises SnapshotChanged, which re-binds the
        // ItemsControl and discards the now-confirming row automatically.
        _ = _viewModel.ConfirmRemoveAsync(target);
        // Defensive: if the coordinator refuses (active-download guard at
        // OfflineDownloadCoordinator.cs:455-461 or recycle failure at
        // :485-492) the row stays in Rows and the user would be left
        // staring at a stuck Confirm strip. Reset the flag so the Idle
        // strip reappears immediately.
        row.IsConfirmingRemove = false;
    }

    private void OnCancelRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineDownloadRow row) return;
        row.IsConfirmingRemove = false;
    }

    private async void OnWatchDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineDownloadRow row) return;
        var target = row.CompletedPath ?? row.Request?.DestinationPath;
        if (string.IsNullOrEmpty(target)) return;
        // OD-1: same shared predicate as the row's IsFileAvailable/CanWatch,
        // HasStaleRows, Purge, WatchAsync and Reveal.
        if (!CompletedDownloadFile.IsValid(target, row.Request))
        {
            _viewModel.ReportFileUnavailable();
            row.RefreshFileAvailability();
            return;
        }
        var outcome = await _viewModel.WatchAsync(target, row.Request);
        if (outcome == PlaybackOutcome.Launched) _viewModel.DismissError();
        else if (!row.IsFileAvailable)
        {
            _viewModel.ReportFileUnavailable();
            row.RefreshFileAvailability();
        }
        else _viewModel.ReportPlaybackOutcome(outcome);
    }

    private void OnRevealDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not OfflineDownloadRow row) return;
        var target = row.CompletedPath ?? row.Request?.DestinationPath;
        if (string.IsNullOrEmpty(target)) return;
        _viewModel.Reveal(target, row.Request);
        row.RefreshFileAvailability();
    }

    private void OnErrorBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
        => _viewModel.DismissError();

    // S-F.1 rf6 Stream B: Open Library CTA. Originally lived on the rf6
    // Saved-materials toolbar; rf7 moved it into the empty-state placeholder
    // but reused this handler. Routes to MainWindow.NavigateToLibrary
    // (added in rf6, mirrors how MainWindow.NavigateToOffline is invoked
    // from the Library "Download queued" InfoBar at
    // LibraryPage.xaml.cs:541-548).
    private void OnOpenLibraryClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is TorrServe.Windows.MainWindow mw)
            mw.NavigateToLibrary();
    }

    // S-F.1 rf7: bulk-action entry point. Awaits the VM which walks
    // Coordinator.Rows for Status==Completed && !File.Exists and removes
    // each via _coordinator.RemoveAsync(confirmed:true). Swallows all
    // exceptions so the Click handler never throws into the void.
    private async void OnPurgeStaleClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.PurgeStaleRowsAsync();
        }
        catch (System.Exception)
        {
            // The VM reports failures via ReportError; nothing to do here.
        }
    }

    // rf12.3: Windows extension — detail-pane "Remove group" two-step confirm.
    // macOS has no group-level remove (per sf1rf123-explorer-macos.md §6).
    // The XAML stores the group's Id in Button.Tag (x:Bind Id, Mode=OneTime);
    // the VM helper flips IsConfirmingGroupRemove on the matching record
    // instance and raises PropertyChanged(nameof(SelectedGroup)) so the
    // inline Confirm/Cancel strip on the detail pane becomes visible.
    private void OnRemoveGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string groupId) return;
        _viewModel.BeginRemoveGroup(groupId);
    }

    // rf12.3: Confirm click — invokes the VM's group-level Recycle loop.
    // Fire-and-forget; the VM reports success/failure counts via ReportError
    // and clears the Confirm flag once coordinator.RemoveAsync resolves for
    // every Completed file in the group.
    private void OnConfirmRemoveGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string groupId) return;
        _ = _viewModel.ConfirmRemoveGroupAsync(groupId);
    }

    // rf12.3: Cancel click — clears the Confirm flag and rebinds.
    private void OnCancelRemoveGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string groupId) return;
        _viewModel.CancelRemoveGroup(groupId);
    }
}
