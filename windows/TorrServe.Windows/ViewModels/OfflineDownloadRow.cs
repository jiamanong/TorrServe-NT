using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media;
using TorrServe.Core.Models;
using TorrServe.Windows.Converters;
using TorrServe.Windows.Services;

namespace TorrServe.Windows.ViewModels;

/// <summary>
/// View-side wrapper around <see cref="OfflineDownloadSnapshot"/> that
/// exposes UI-bound computed properties (glyph, brush, status text,
/// progress, button visibility flags). The Core record stays free of
/// any presentation-layer types and any WinUI dependency; this wrapper
/// lives in the Windows ViewModels namespace and is what the OfflinePage
/// row template binds to.
///
/// Implements <see cref="INotifyPropertyChanged"/> so the row template's
/// OneWay bindings (notably the ProgressBar Value bound to
/// <see cref="ProgressFraction"/>) can refresh without the XAML compiler
/// complaining. The coordinator now mutates the existing row's
/// <see cref="Snapshot"/> in place via <see cref="UpdateSnapshot"/>
/// (S-F review-fix #2) instead of replacing the OfflineDownloadRow
/// instance — that kept ProgressBar flickering back to 0 because
/// x:Bind re-targeted a fresh container with a freshly-initialised
/// Snapshot during the OneWay pass. INPC is fired for every computed
/// property so the OneWay bindings on the same container refresh.
/// </summary>
public sealed class OfflineDownloadRow : INotifyPropertyChanged
{
    // S-F review-fix #2: backing field + private setter so the coordinator
    // can mutate the existing row's Snapshot in place. The record itself
    // stays immutable (sealed record in Core); we only swap the field.
    private OfflineDownloadSnapshot _snapshot;
    public OfflineDownloadSnapshot Snapshot
    {
        get => _snapshot;
        private set => _snapshot = value;
    }

    public OfflineDownloadRow(OfflineDownloadSnapshot snapshot)
    {
        _snapshot = snapshot;
        // Fire PropertyChanged for every computed property once on
        // construction so a binding attached at template realization sees
        // a coherent initial state (and the XAML compiler accepts the
        // OneWay mode without warning).
        RaiseAllSnapshotBindings();
    }

    // S-F review-fix #2: in-place mutation entry point for the coordinator.
    // Reassigns the Snapshot field and raises INPC for every property
    // derived from Snapshot. No ObservableCollection.Replace — the row
    // instance stays alive so x:Bind does not re-target an empty
    // ProgressFraction. Caller must marshal to the UI thread.
    internal void UpdateSnapshot(OfflineDownloadSnapshot newSnapshot)
    {
        _snapshot = newSnapshot;
        // shortcut: IsConfirmingRemove is independent of Snapshot; clear it on transitions
        // out of the remove-eligible set so the Confirm strip doesn't paint over a fresh
        // Idle strip + ProgressBar when the row leaves Completed/Failed/Cancelled.
        if (_isConfirmingRemove
            && newSnapshot.Status != OfflineDownloadStatus.Completed
            && newSnapshot.Status != OfflineDownloadStatus.Failed
            && newSnapshot.Status != OfflineDownloadStatus.Cancelled)
        {
            _isConfirmingRemove = false;
            OnPropertyChanged(nameof(IsConfirmingRemove));
        }
        RaiseAllSnapshotBindings();
    }

    private void RaiseAllSnapshotBindings()
    {
        OnPropertyChanged(nameof(Snapshot));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Request));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(Checkpoint));
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(CompletedPath));
        OnPropertyChanged(nameof(CompletedAt));
        OnPropertyChanged(nameof(StatusGlyph));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ContentVerification));
        OnPropertyChanged(nameof(ContentVerificationText));
        OnPropertyChanged(nameof(ProgressFraction));
        OnPropertyChanged(nameof(ShowProgress));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanRemove));
        // S-F: Watch affordance + two-step confirm strip.
        OnPropertyChanged(nameof(CanWatch));
        OnPropertyChanged(nameof(IsFileAvailable));
        OnPropertyChanged(nameof(ShowActiveControls));
        OnPropertyChanged(nameof(ShowConfirmStrip));
        // V-08 (D4): row title / tooltip derive from the live path.
        OnPropertyChanged(nameof(FullPath));
        OnPropertyChanged(nameof(DisplayName));
        // IsConfirmingRemove is independent of Snapshot - not raised here.
    }

    // Convenience pass-through properties so the row template can bind
    // to fields by name without going through Snapshot.X.
    public OfflineDownloadStatus Status => Snapshot.Status;
    public OfflineDownloadRequest? Request => Snapshot.Request;
    public OfflineDownloadProgress? Progress => Snapshot.Progress;
    public OfflineDownloadCheckpoint? Checkpoint => Snapshot.Checkpoint;
    public string? Error => Snapshot.Error;
    public string? CompletedPath => Snapshot.CompletedPath;
    public DateTimeOffset? CompletedAt => Snapshot.CompletedAt;
    public OfflineContentVerification ContentVerification => Snapshot.ContentVerification;
    public string ContentVerificationText => ContentVerification switch
    {
        OfflineContentVerification.Verified => Localization.Loc.Get("OfflineDownload.Content.Verified", "Verified"),
        OfflineContentVerification.Failed => Localization.Loc.Get("OfflineDownload.Content.Failed", "Verification failed"),
        _ => Localization.Loc.Get("OfflineDownload.Content.Unverified", "Unverified"),
    };

    // V-08 (D4): physical path stays the same (tooltip + actions);
    // DisplayName drops the extension and the downloader's "{file.Id}_"
    // prefix for the row title only.
    public string FullPath => CompletedPath ?? Request?.DestinationPath ?? string.Empty;
    public string DisplayName => PathToFileNameConverter.DisplayName(FullPath);

    // V-08: shares OfflineViewModel.LoadString so the ResourceManager lookup
    // path is the same as the group labels.
    private static string FileUnavailableMessage => OfflineViewModel.LoadString(
        "OfflinePage.Row.FileUnavailable",
        "File unavailable — check the folder or reconnect the drive");

    // Glyph (Segoe MDL2 Assets codepoint) per the status enum.
    public string StatusGlyph => Status switch
    {
        OfflineDownloadStatus.Idle => "\xE7C3",
        OfflineDownloadStatus.Queued => "\xE916",
        OfflineDownloadStatus.Preparing => "\xE895",
        OfflineDownloadStatus.Resuming => "\xE895",
        OfflineDownloadStatus.Downloading => "\xE896",
        OfflineDownloadStatus.Pausing => "\xE769",
        OfflineDownloadStatus.Paused => "\xE768",
        OfflineDownloadStatus.Cancelling => "\xE711",
        OfflineDownloadStatus.Completed => "\xE73E",
        OfflineDownloadStatus.Cancelled => "\xE10A",
        OfflineDownloadStatus.Failed => "\xE783",
        _ => "\xE7C3"
    };

    public Brush StatusBrush
    {
        get
        {
            var app = Microsoft.UI.Xaml.Application.Current;
            return Status switch
            {
                OfflineDownloadStatus.Completed => (Brush)app.Resources["SystemFillColorSuccessBrush"],
                OfflineDownloadStatus.Failed => (Brush)app.Resources["SystemFillColorCriticalBrush"],
                OfflineDownloadStatus.Downloading or OfflineDownloadStatus.Preparing or OfflineDownloadStatus.Resuming => (Brush)app.Resources["AccentFillColorDefaultBrush"],
                _ => (Brush)app.Resources["TextFillColorSecondaryBrush"]
            };
        }
    }

    private static readonly LongToByteSizeConverter ByteSizeConverter = new();

    public string StatusText
    {
        get
        {
            if (Status == OfflineDownloadStatus.Completed && !IsFileAvailable)
                return FileUnavailableMessage;
            return Status switch
            {
                OfflineDownloadStatus.Queued => Localization.Loc.Get("OfflinePage.Status.Queued", "Queued"),
                OfflineDownloadStatus.Preparing => Localization.Loc.Get("OfflinePage.Status.Preparing", "Preparing..."),
                OfflineDownloadStatus.Resuming => Localization.Loc.Get("OfflinePage.Status.Resuming", "Resuming..."),
                OfflineDownloadStatus.Downloading => Progress is not null
                    ? $"{Progress.BytesWritten * 100.0 / Math.Max(1, Progress.TotalBytes):0.#}%"
                    : Localization.Loc.Get("OfflinePage.Status.Downloading0", "Downloading 0%"),
                OfflineDownloadStatus.Pausing => Localization.Loc.Get("OfflinePage.Status.Pausing", "Pausing..."),
                OfflineDownloadStatus.Paused => Localization.Loc.Get("OfflinePage.Status.Paused", "Paused"),
                OfflineDownloadStatus.Cancelling => Localization.Loc.Get("OfflinePage.Status.Cancelling", "Cancelling..."),
                // V-07: macOS shows the completed file size (ByteCountFormatter,
                // OfflineDownloadsView.swift:212-214); fall back to "Completed" for
                // pre-rf2 rows that have no ExpectedLength. R-25 A0 appends the
                // content-verification outcome next to the size.
                OfflineDownloadStatus.Completed => CompletedStatusText(),
                OfflineDownloadStatus.Cancelled => Localization.Loc.Get("OfflinePage.Status.Cancelled", "Cancelled"),
                OfflineDownloadStatus.Failed => Error is not null
                    ? Localization.Loc.Format("OfflinePage.Status.FailedWithError", "Failed: {0}", Error)
                    : Localization.Loc.Get("OfflinePage.Status.Failed", "Failed"),
                _ => string.Empty
            };
        }
    }

    private string CompletedStatusText()
    {
        var size = Request?.ExpectedLength is long expectedLength && expectedLength > 0
            ? ByteSizeConverter.Convert(expectedLength, typeof(string), null!, string.Empty) as string
            : null;
        var completed = size ?? Localization.Loc.Get("OfflinePage.Status.Completed", "Completed");
        return $"{completed} \u00B7 {ContentVerificationText}";
    }

    public double ProgressFraction => Progress is { } p && p.TotalBytes > 0
        ? Math.Min(1.0, (double)p.BytesWritten / p.TotalBytes)
        : 0.0;

    public bool ShowProgress => Status is OfflineDownloadStatus.Downloading
        or OfflineDownloadStatus.Pausing
        or OfflineDownloadStatus.Paused
        or OfflineDownloadStatus.Resuming;

    public bool CanCancel => Status is OfflineDownloadStatus.Queued
        or OfflineDownloadStatus.Preparing
        or OfflineDownloadStatus.Resuming
        or OfflineDownloadStatus.Downloading
        or OfflineDownloadStatus.Paused
        or OfflineDownloadStatus.Pausing
        or OfflineDownloadStatus.Cancelling;

    public bool CanRetry => Status is OfflineDownloadStatus.Failed
        or OfflineDownloadStatus.Cancelled;

    public bool CanRemove => Status is OfflineDownloadStatus.Completed
        or OfflineDownloadStatus.Failed
        or OfflineDownloadStatus.Cancelled;

    // S-F: Watch is available only for completed rows whose local file
    // is known to still exist on disk. The file guard mirrors the macOS
    // completedDestination(sourceURL:expectedLength:) check at
    // OfflineDownloadsView.swift:201 — without it, Watch would attempt
    // to launch a non-existent path through Process.Start.
    // S-F-B: hardened to also require File.Exists — a Completed row whose
    // file was moved/deleted between sessions must not expose Watch, the
    // launcher would surface a generic NoHandler / Failed InfoBar noise.
    // S1.2: require the same allowlist (scheme + extension) the launcher
    // applies. Prevents a completed row pointing at a .lnk / .exe / .bat
    // (renamed file, hostile metadata, etc.) from exposing Watch at all.
    public bool CanWatch => Status == OfflineDownloadStatus.Completed
        && !string.IsNullOrEmpty(CompletedPath)
        && IsFileAvailable
        && ExplicitPathVideoPlayerLauncher.IsSupportedLocalFile(CompletedPath);

    public bool IsFileAvailable => !string.IsNullOrEmpty(CompletedPath)
        && CompletedDownloadFile.IsValid(CompletedPath, Request);

    // OD-1: re-run the disk-backed checks and notify the bindings. Called
    // when the Offline page is re-entered and when a Watch/Reveal attempt
    // finds the file gone, so IsFileAvailable/CanWatch/StatusText never keep
    // a stale enabled state.
    public void RefreshFileAvailability()
    {
        OnPropertyChanged(nameof(IsFileAvailable));
        OnPropertyChanged(nameof(CanWatch));
        OnPropertyChanged(nameof(StatusText));
    }

    // rf3: detail pane renders Completed rows from Saved-downloads groups; Cancel,
    // Retry, and the two-step Confirm strip only make sense on active downloads
    // (Library owns the active workflow — see macOS OfflineDownloadsView.swift:199-254).
    public bool ShowActiveControls => Status != OfflineDownloadStatus.Completed;

    // rf12.3: rf4 two-step confirm works for Completed rows (rf3 design moved
    // them to a separate Saved section but Trash stays accessible via CanRemove).
    // Old AND-gate with ShowActiveControls made ShowConfirmStrip permanently
    // false for Completed, hiding the Confirm/Cancel pair after Trash click.
    public bool ShowConfirmStrip => CanRemove && IsConfirmingRemove;

    // S-F: inline two-step confirm pattern (NOT ContentDialog — known to
    // crash on unpackaged WinAppSDK per W10.22 review-fix #2 and the
    // SearchPage.xaml.cs:175-187 precedent). First click flips to true,
    // the row swaps the action strip to a Confirm/Cancel pair; second
    // click calls the coordinator with confirmed:true.
    // S-F-B: backing-field + INPC so the OneWay Visibility bindings on
    // the two StackPanels (XAML OfflinePage.xaml:91,123) actually toggle
    // on the first click. Without INPC the row template stays bound to
    // the construction-time value (false) and the Confirm/Cancel strip
    // never appears.
    private bool _isConfirmingRemove;
    public bool IsConfirmingRemove
    {
        get => _isConfirmingRemove;
        set
        {
            if (_isConfirmingRemove == value) return;
            _isConfirmingRemove = value;
            OnPropertyChanged();                          // "IsConfirmingRemove" — idle strip (inverse)
            OnPropertyChanged(nameof(ShowConfirmStrip));  // confirm strip OneWay binding
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
