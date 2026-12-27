using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Windows.ApplicationModel.Resources;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
// shortcut: rf6 Stream B added the OfflineDisplayMode enum + INPC; persistence
// was deferred because `Windows.Storage.ApplicationData` WinRT projection
// triggers a CS0234 cascade through the WinAppSDK 2.6.5 XAML compiler on this
// TFM (verified: baseline HEAD f504369 builds 0/0; adding the using line
// causes 38 WMC0001 cascade errors unrelated to OfflineViewModel). S-F.5
// re-introduces persistence via `IAppSettingsStore` (the file-based
// JsonAppSettingsStore already used by 4 other settings keys; no XAML-
// compiler coupling, safe in this code path).

namespace TorrServe.Windows.ViewModels;

// rf2: one Saved-downloads group per media item (or per destination
// folder for pre-rf2 history rows that pre-date the Media field). The
// page binds MediaGroups and the inner ItemsControl binds FileRows;
// both projections reuse the SAME OfflineDownloadRow instances that
// the coordinator exposes so rf7's ProgressBar binding keeps a stable
// container (matches the RebuildCompletedRows MembershipEquals guard).
// rf12.3: IsConfirmingGroupRemove flag powers the detail-pane "Remove group"
// two-step confirm pattern (Windows extension, no macOS parity — macOS has no
// group-level remove per sf1rf123-explorer-macos.md §6). Was a record in the
// first rf12.3 pass; converted to an INPC class because the in-template
// x:Bind OneWay bindings on RemoveButtonVisibility / ConfirmStripVisibility
// emitted WMC1506 ("OneWay bindings require at least one of their steps to
// support raising notifications") — the compiler warning was the honest
// signal that toggling the flag would NOT repaint the Confirm strip. Raising
// PropertyChanged(nameof(SelectedGroup)) on the VM was insufficient because
// ContentControl.Content keeps the same reference (DP does not change → the
// template is not recreated). With INPC on the group the in-template OneWay
// bindings refresh directly.
public sealed class OfflineMediaFileSection
{
    public string HeaderText { get; }
    public IReadOnlyList<OfflineDownloadRow> FileRows { get; }

    public OfflineMediaFileSection(string HeaderText, IReadOnlyList<OfflineDownloadRow> FileRows)
    {
        this.HeaderText = HeaderText;
        this.FileRows = FileRows;
    }
}

public sealed class OfflineMediaGroup : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; }
    public string Title { get; }
    public string? PosterUrl { get; }
    public bool IsSeries { get; }
    public long TotalBytes { get; }
    public string KindText { get; }
    public string DescriptionText { get; }
    // V-08 iter3: macOS OfflineMediaArtwork placeholder (OfflineMediaCard.swift:10):
    // "tv" for series, "film" for movie. E7F4 = TVMonitor, E8F1 = film.
    public string PlaceholderGlyph => IsSeries ? "\uE7F4" : "\uE8F1";
    // V-08 iter3: wide-card "Open files" link label; macOS OfflineMediaCard.swift:96.
    public string OpenFilesLabel => OfflineViewModel.LoadString("OfflinePage.Group.OpenFiles", "Open files");
    // V-08 iter4: card/tile accessibility label mirrors macOS
    // .accessibilityLabel("\(group.title), \(description)") (OfflineMediaCard.swift:45).
    public string AccessibilityLabel => Title + ", " + DescriptionText;
    public IReadOnlyList<OfflineDownloadRow> FileRows { get; }
    // V-08 (Block C): mirrors macOS OfflineMediaGroup.fileSections - series
    // split by season (SxxExx / NxN in the filename), others one "Files" section.
    public IReadOnlyList<OfflineMediaFileSection> FileSections { get; }

    private static readonly Regex EpisodeExpression = new(
        @"(?i)(?:\bS(\d{1,2})[ ._-]*E(\d{1,3})\b|\b(\d{1,2})x(\d{1,3})\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // V-08: same regex as macOS OfflineMediaLibrary.episodeExpression.
    public static int? SeasonInFileName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string name;
        try { name = Path.GetFileName(path); }
        catch (ArgumentException) { return null; }
        if (string.IsNullOrEmpty(name)) return null;
        Match match = EpisodeExpression.Match(name);
        if (!match.Success) return null;
        if (match.Groups[1].Success && int.TryParse(match.Groups[1].Value, out int s1)) return s1;
        if (match.Groups[3].Success && int.TryParse(match.Groups[3].Value, out int s2)) return s2;
        return null;
    }

    private static IReadOnlyList<OfflineMediaFileSection> BuildFileSections(
        bool isSeries, IReadOnlyList<OfflineDownloadRow> rows)
    {
        string filesLabel = OfflineViewModel.LoadString("OfflinePage.Group.Section.Files", "Files");
        if (!isSeries)
        {
            return new[] { new OfflineMediaFileSection(filesLabel, rows) };
        }
        // int.MaxValue marks rows without a season marker so they sort last;
        // the regex only reads two digits, so no season number can collide.
        const int NoSeason = int.MaxValue;
        var order = new List<int>();
        var bySeason = new Dictionary<int, List<OfflineDownloadRow>>();
        foreach (var row in rows)
        {
            int season = SeasonInFileName(row.FullPath) ?? NoSeason;
            if (!bySeason.TryGetValue(season, out var list))
            {
                list = new List<OfflineDownloadRow>();
                bySeason[season] = list;
                order.Add(season);
            }
            list.Add(row);
        }
        order.Sort();
        string seasonFormat = OfflineViewModel.LoadString("OfflinePage.Group.Section.SeasonFormat", "Season {0}");
        var sections = new List<OfflineMediaFileSection>(order.Count);
        foreach (int season in order)
        {
            string header = season != NoSeason
                ? string.Format(CultureInfo.CurrentCulture, seasonFormat, season)
                : filesLabel;
            sections.Add(new OfflineMediaFileSection(header, bySeason[season]));
        }
        return sections;
    }

    public OfflineMediaGroup(
        string Id,
        string Title,
        string? PosterUrl,
        bool IsSeries,
        long TotalBytes,
        string KindText,
        string DescriptionText,
        IReadOnlyList<OfflineDownloadRow> FileRows)
    {
        this.Id = Id;
        this.Title = Title;
        this.PosterUrl = PosterUrl;
        this.IsSeries = IsSeries;
        this.TotalBytes = TotalBytes;
        this.KindText = KindText;
        this.DescriptionText = DescriptionText;
        this.FileRows = FileRows;
        this.FileSections = BuildFileSections(IsSeries, FileRows);
    }

    // rf12.3: per-group Confirm flag. Backing-field setter raises INPC for the
    // flag itself and for both Visibility properties computed from it, so the
    // in-template OneWay bindings repaint on the first click (no ContentControl
    // re-template needed).
    private bool _isConfirmingGroupRemove;
    public bool IsConfirmingGroupRemove
    {
        get => _isConfirmingGroupRemove;
        set
        {
            if (_isConfirmingGroupRemove == value) return;
            _isConfirmingGroupRemove = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsConfirmingGroupRemove)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(RemoveButtonVisibility)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ConfirmStripVisibility)));
        }
    }

    // rf12.3: Visibility helpers used by OfflineMediaGroupTemplate. Computed
    // from IsConfirmingGroupRemove; the setter above raises INPC for them.
    public Microsoft.UI.Xaml.Visibility RemoveButtonVisibility
        => IsConfirmingGroupRemove
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;
    public Microsoft.UI.Xaml.Visibility ConfirmStripVisibility
        => IsConfirmingGroupRemove
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

// S-F.1 rf6 Stream B: persisted display-mode picker for the Offline
// page's Saved-materials toolbar. Mirrors the macOS
// @AppStorage("OfflineLibraryDisplayMode") in OfflineDownloadsView.swift:15.
// Only Compact is functional in rf6; Posters and Cards ship disabled
// with the honest "Скоро в S-F.5" tooltip until S-F.5 lands the
// grid / wide-card templates. The enum lives in the ViewModel
// namespace (NOT Core.Models) per rf6 Cross-stream invariant #5.
public enum OfflineDisplayMode
{
    Compact,
    Posters,
    Cards,
}

/// <summary>
/// ViewModel for the Offline downloads page. Surfaces the singleton
/// <see cref="OfflineDownloadCoordinator"/>'s live <see cref="Rows"/>
/// collection (UI binds directly to the proxy) and forwards status
/// updates from the shared <see cref="TorrServerStatusViewModel"/>.
///
/// Registered as a singleton so the row collection survives navigation
/// away/back (mirrors <see cref="LibraryViewModel"/> / <see cref="SearchViewModel"/>
/// lifetime policy from H13). The coordinator itself is also a singleton;
/// the VM is the thin View-side adapter.
/// </summary>
public sealed class OfflineViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly OfflineDownloadCoordinator _coordinator;
    private readonly TorrServerStatusViewModel _status;
    // S-F: per-row Watch launcher. Mirrors LibraryViewModel.cs:63,96 — the
    // platform IVideoPlayerLauncher already accepts any URI (file://
    // included), so a completed-download Watch on a local file is the
    // same shell-exec call as a stream-URI Watch.
    private readonly IVideoPlayerLauncher _playerLauncher;
    // S-F.5: persisted picker mode lives in JsonAppSettingsStore. May be
    // null only in tests that don't wire the store; null is tolerated
    // because we default to Compact and skip persistence on setter write.
    private readonly IAppSettingsStore? _appSettingsStore;
    // V-08 (C1): Library metadata merged into Offline groups by torrent hash
    // so a material with metadata shows the same title and poster.
    private readonly ILibraryMetadataStore? _metadataStore;
    private readonly Dictionary<string, LibraryMetadata> _metadataCache = new(StringComparer.OrdinalIgnoreCase);
    // S-F.5: static mirror of the active mode so OfflineGroupTemplateSelector
    // (a static XAML resource) can read the current selection without a
    // binding. Updated by the DisplayMode setter (instance thread, UI) —
    // safe because DataTemplateSelector runs on the UI thread.
    public static OfflineDisplayMode CurrentDisplayMode { get; private set; } = OfflineDisplayMode.Compact;
    // S-F: secondary list backing the "Saved downloads" section. The
    // ObservableCollection is rebuilt on every Rows.CollectionChanged so
    // the active list and the completed section stay in lock-step.
    private readonly ObservableCollection<OfflineDownloadRow> _completedRows = new();
    public ReadOnlyObservableCollection<OfflineDownloadRow> CompletedRows { get; }
    // S-F: filtered projection of Rows excluding Completed, so the active
    // ItemsControl does not duplicate rows that the Completed list shows.
    private readonly ObservableCollection<OfflineDownloadRow> _activeRows = new();
    public ReadOnlyObservableCollection<OfflineDownloadRow> ActiveRows { get; }

    public OfflineViewModel(
        OfflineDownloadCoordinator coordinator,
        TorrServerStatusViewModel status,
        IVideoPlayerLauncher playerLauncher,
        IAppSettingsStore appSettingsStore,
        ILibraryMetadataStore? metadataStore = null)
    {
        _coordinator = coordinator;
        _status = status;
        _playerLauncher = playerLauncher;
        _appSettingsStore = appSettingsStore;
        _metadataStore = metadataStore;
        CompletedRows = new ReadOnlyObservableCollection<OfflineDownloadRow>(_completedRows);
        ActiveRows = new ReadOnlyObservableCollection<OfflineDownloadRow>(_activeRows);
        RebuildCompletedRows();
        RebuildActiveRows();
        RebuildMediaGroups();
        _ = ReloadMetadataAsync();
        _coordinator.SnapshotChanged += OnCoordinatorSnapshotChanged;
        _coordinator.Rows.CollectionChanged += OnRowsCollectionChanged;
        _status.PropertyChanged += OnStatusPropertyChanged;
        // W11-rf1: live language switch; the group labels and the footer
        // format are composed in code from resw.
        TorrServe.Windows.Settings.AppLanguageSettings.Changed += (_, _) => RefreshLocalizedStrings();

        // S-F.5: sync-load the persisted picker mode via IAppSettingsStore.
        // Mirrors the macOS @AppStorage("OfflineLibraryDisplayMode") default
        // of .compact at OfflineDownloadsView.swift:15. Swallowed failure:
        // any host without the store keeps the Compact default. Sync read
        // is safe — JsonAppSettingsStore uses ConfigureAwait(false) over a
        // SemaphoreSlim (see OfflineDownloadSettings.IsConfigured precedent).
        if (appSettingsStore is not null)
        {
            try
            {
                _displayMode = OfflinePageSettings.GetAsync(appSettingsStore).AsTask().GetAwaiter().GetResult();
                CurrentDisplayMode = _displayMode;
            }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"OfflineViewModel: failed to load persisted display mode — {ex.Message}");
            }
        }
    }

    public ObservableCollection<OfflineDownloadRow> Rows => _coordinator.Rows;

    // rf2: grouped projection of Completed rows for the Saved-downloads
    // section. Each group is one media item (or one destination folder
    // for pre-rf2 rows where Media is null). Mutated by RebuildMediaGroups
    // only; no external callers should add/remove from this collection.
    public ObservableCollection<OfflineMediaGroup> MediaGroups { get; } = new();

    // S-F.1 rf6 Stream B: display-mode picker for the Saved-materials
    // toolbar. Persists to IAppSettingsStore["OfflineLibraryDisplayMode"]
    // and resets the master/detail selection on change (matches macOS
    // .onChange(of: displayMode) { _, _ in selectedGroupID = nil } at
    // OfflineDownloadsView.swift:46). S-F.5 ships three functional modes;
    // the setter raises INPC for the IsCompact/IsPosters/IsCards bool
    // projections used by the picker button paint pass.
    private OfflineDisplayMode _displayMode = OfflineDisplayMode.Compact;
    public OfflineDisplayMode DisplayMode
    {
        get => _displayMode;
        set
        {
            if (_displayMode == value) return;
            _displayMode = value;
            CurrentDisplayMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCompactVisible));
            OnPropertyChanged(nameof(IsPostersVisible));
            OnPropertyChanged(nameof(IsCardsVisible));
            OnPropertyChanged(nameof(ShowCompactDivider));
            OnPropertyChanged(nameof(ShowToolbarAllDownloads));
            OnPropertyChanged(nameof(ShowToolbarSavedDownloads));
            // S-F.5: persist via IAppSettingsStore. Fire-and-forget — the
            // settings file write is queued and the next read will pick up
            // the value on the next page load. Matches the precedent of
            // TorrServerStatusViewModel endpoint persistence.
            if (_appSettingsStore is not null)
                _ = OfflinePageSettings.SetAsync(_appSettingsStore, value);
            SelectedGroup = null; // master pane layout switch invalidates the selection
        }
    }

    // S-F.5: rf12.3 precedent — pre-computed bool projections (mirror
    // LibraryViewModel.ShowsList/Posters/Cards at :543-545 and
    // OfflineMediaGroup.RemoveButtonVisibility at :92-99). Used by the
    // picker button paint pass and the master-pane visibility bindings.
    public bool IsCompactVisible => _displayMode == OfflineDisplayMode.Compact;
    public bool IsPostersVisible => _displayMode == OfflineDisplayMode.Posters;
    public bool IsCardsVisible => _displayMode == OfflineDisplayMode.Cards;

    // W10.29-rf6: the divider is hoisted to a page-root overlay so it spans the
    // full section height (no gap under the toolbar, none above the footer).
    public bool ShowCompactDivider => IsCompactVisible && MediaGroups.Count > 0;

    // rf3: master/detail selection state. Two-way bound from the master ListView's
    // SelectedItem; selection-stability on rebuild keeps the same Id selected
    // through SnapshotChanged churn so the nested ItemsControl doesn't lose its
    // place. DetailVisibility collapses the placeholder when a group is picked.
    private OfflineMediaGroup? _selectedGroup;
    public OfflineMediaGroup? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (ReferenceEquals(_selectedGroup, value)) return;
            _selectedGroup = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DetailVisibility));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(ShowToolbarAllDownloads));
            OnPropertyChanged(nameof(ShowToolbarSavedDownloads));
        }
    }

    public bool DetailVisibility => _selectedGroup is not null;
    public bool HasSelection => _selectedGroup is not null;

    // V-08 (Block A): macOS toolbar swaps "Saved Downloads" for an
    // "All downloads" back button when a gallery item is open
    // (OfflineDownloadsView.swift:84-92).
    public bool ShowToolbarAllDownloads => _selectedGroup is not null && _displayMode != OfflineDisplayMode.Compact;
    public bool ShowToolbarSavedDownloads => !ShowToolbarAllDownloads;

    // V-08 (C1): reload Library metadata and rebuild groups. Called at
    // construction and on Offline page load so metadata resolved in Library
    // shows the same title/poster here.
    public async Task ReloadMetadataAsync(CancellationToken cancellationToken = default)
    {
        if (_metadataStore is null) return;
        try
        {
            IReadOnlyDictionary<string, LibraryMetadata> all =
                await _metadataStore.LoadAllAsync(cancellationToken).ConfigureAwait(true);
            _metadataCache.Clear();
            foreach (KeyValuePair<string, LibraryMetadata> pair in all)
            {
                if (!string.IsNullOrEmpty(pair.Key)) _metadataCache[pair.Key] = pair.Value;
            }
            RebuildMediaGroups();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"OfflineViewModel: failed to load library metadata - {ex.Message}");
        }
    }

    // rf2: footer summary numbers — surfaced via the LongToByteSizeConverter
    // and the inline "{groups} · {files}" TextBlock on OfflinePage.xaml.
    // Recomputed inside RebuildMediaGroups; raised as INPC so the footer
    // refreshes whenever a group is added / removed or a file completes.
    private long _totalCompletedBytes;
    public long TotalCompletedBytes
    {
        get => _totalCompletedBytes;
        private set { if (_totalCompletedBytes == value) return; _totalCompletedBytes = value; OnPropertyChanged(); }
    }
    private int _totalFileCount;
    public int TotalFileCount
    {
        get => _totalFileCount;
        private set { if (_totalFileCount == value) return; _totalFileCount = value; OnPropertyChanged(); }
    }

    // V-08 iter3: footer summary mirrors macOS OfflineDownloadsView.swift:113
    // ("Items: N · Files: N" / "Материалов: N · Файлов: N").
    public string FooterSummary => string.Format(
        CultureInfo.CurrentCulture,
        LoadString("OfflinePage.Footer.SummaryFormat", "Items: {0} · Files: {1}"),
        MediaGroups.Count,
        TotalFileCount);

    // W11-rf1: re-applies the code-composed strings after a live language
    // switch. RebuildMediaGroups recomposes group kind/file labels and keeps
    // the master-pane selection; the footer format is a getter over resw.
    public void RefreshLocalizedStrings()
    {
        RebuildMediaGroups();
        OnPropertyChanged(nameof(FooterSummary));
    }

    public string HealthSummary => _status.StatusText;

    // S-F.1 rf7: true when at least one Completed row points at a file
    // that no longer exists on disk (manual delete, drive disconnect, etc).
    // Drives the visibility of the bulk "Purge stale records" button on
    // OfflinePage.xaml. Recomputed on Rows.CollectionChanged and on
    // SnapshotChanged (single-row updates can flip a row's file presence).
    public bool HasStaleRows => HasStaleRowsCore();

    private bool HasStaleRowsCore()
    {
        foreach (var row in _coordinator.Rows)
        {
            if (row.Status == OfflineDownloadStatus.Completed
                && !string.IsNullOrEmpty(row.CompletedPath)
                && !CompletedDownloadFile.IsValid(row.CompletedPath, row.Request))
            {
                return true;
            }
        }
        return false;
    }

    // OD-1: called when the Offline page is re-entered so each row re-reads
    // disk-backed availability instead of keeping a stale enabled state.
    public void RefreshFileAvailability()
    {
        foreach (var row in _coordinator.Rows) row.RefreshFileAvailability();
        OnPropertyChanged(nameof(HasStaleRows));
    }

    // ---- Per-row actions (UI buttons forward here) ----
    // The coordinator's destination-path-keyed methods are the public API;
    // the page code-behind resolves the row's destination path from the
    // Button.Tag (the OfflineDownloadRow) and forwards it.

    public Task CancelAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.CancelAsync(destinationPath, cancellationToken);

    public Task RetryAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.RetryAsync(destinationPath, cancellationToken);

    public Task RemoveAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.RemoveAsync(destinationPath, cancellationToken);

    // S-F: entry point for the second-click of the two-step confirm
    // strip. The page code-behind flips row.IsConfirmingRemove = true on
    // the first Remove click, then calls this on Confirm Remove. Marks
    // confirmed:true so future audit hooks can distinguish confirm-gated
    // removes from any future programmatic callers.
    public Task ConfirmRemoveAsync(string destinationPath, CancellationToken cancellationToken = default)
        => _coordinator.RemoveAsync(destinationPath, cancellationToken, confirmed: true);

    // rf12.3: Windows-only extension — detail-pane "Remove group" two-step
    // confirm. macOS has no group-level remove (per sf1rf123-explorer-macos.md
    // §6 — header has no "Удалить всё", OfflineMediaCard has no context menu,
    // 0 matches for deleteAllCompleted/clearAll/purgeAll). The user explicitly
    // requested this addition on UAT rf12.2.
    // Recycles every Completed file in the group through the existing
    // per-file RemoveAsync path so the coordinator's recycle / history / INPC
    // invariants are reused (no coordinator changes needed).
    public async Task ConfirmRemoveGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupId)) return;
        var group = MediaGroups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (group is null) return;
        var targets = group.FileRows
            .Where(r => r.Status == OfflineDownloadStatus.Completed)
            .Select(r => r.CompletedPath ?? r.Request?.DestinationPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!)
            .ToList();
        int removed = 0;
        int failed = 0;
        foreach (var path in targets)
        {
            if (cancellationToken.IsCancellationRequested) break;
            try
            {
                await _coordinator.RemoveAsync(path, cancellationToken, confirmed: true)
                    .ConfigureAwait(true);
                removed++;
            }
            catch (System.Exception)
            {
                failed++;
            }
        }
        // rf12.3: clear the Confirm flag so a subsequent rebuild re-renders the
        // Idle toolbar even when at least one row failed (recycle failure
        // surfaces as a no-op row that survives in Rows).
        if (group.IsConfirmingGroupRemove)
        {
            group.IsConfirmingGroupRemove = false;
            OnPropertyChanged(nameof(SelectedGroup));
        }
        if (removed > 0 && failed == 0)
        {
            ReportError(Localization.Loc.Format("OfflinePage.GroupRemove.Removed", "Removed {0} file(s) from «{1}»", removed, group.Title));
        }
        else if (removed > 0 && failed > 0)
        {
            ReportError(Localization.Loc.Format("OfflinePage.GroupRemove.RemovedMixed", "Removed {0} from «{1}»; {2} failed (check logs)", removed, group.Title, failed));
        }
        else if (failed > 0)
        {
            ReportError(Localization.Loc.Format("OfflinePage.GroupRemove.Failed", "Failed to remove «{0}»: {1} file(s) failed", group.Title, failed));
        }
    }

    // rf12.3: helper for the first-click of the per-group Confirm strip.
    // Sets the flag on the matching record instance and raises
    // PropertyChanged(nameof(SelectedGroup)) so x:Bind OneWay bindings on the
    // detail pane re-evaluate. Called from OnRemoveGroupClick.
    public void BeginRemoveGroup(string groupId)
    {
        if (string.IsNullOrEmpty(groupId)) return;
        var group = MediaGroups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (group is null || group.IsConfirmingGroupRemove) return;
        group.IsConfirmingGroupRemove = true;
        OnPropertyChanged(nameof(SelectedGroup));
    }

    // rf12.3: helper for the Cancel-click of the per-group Confirm strip.
    // Clears the flag and raises PropertyChanged(nameof(SelectedGroup)).
    public void CancelRemoveGroup(string groupId)
    {
        if (string.IsNullOrEmpty(groupId)) return;
        var group = MediaGroups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (group is null || !group.IsConfirmingGroupRemove) return;
        group.IsConfirmingGroupRemove = false;
        OnPropertyChanged(nameof(SelectedGroup));
    }

    // S-F: Watch on a completed download. macOS parity:
    // libraryModel.playOfflineFile(url) -> ExternalPlayerLauncher.open(url).
    // Windows equivalent: IVideoPlayerLauncher.LaunchAsync(new Uri(localPath)).
    // No stream URL re-resolution (contrast with Library's Watch, which
    // resolves via TorrServer's /stream/ endpoint). The local file path
    // IS the source of truth.
    // S-F-B: hardened against bad paths — File.Exists + IsNullOrWhiteSpace
    // catch the common cases, but `new Uri(...)` can still throw
    // UriFormatException / ArgumentException for paths with control chars
    // or other shell-illegal sequences. Treat any failure as Failed so the
    // caller (Library's InfoBar pattern) sees the same outcome enum and
    // no exception escapes into the void Click handler.
    public async Task<PlaybackOutcome> WatchAsync(string localPath, OfflineDownloadRequest? request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !CompletedDownloadFile.IsValid(localPath, request))
            return PlaybackOutcome.Failed;
        // S1.2: shared allowlist gate. Rejects local files with dangerous
        // extensions (.lnk / .exe / .bat) and double-extension tricks before
        // the launcher would hand them to the shell. Mirrors the check inside
        // ExplicitPathVideoPlayerLauncher.IsSupportedLocalFile.
        if (!ExplicitPathVideoPlayerLauncher.IsSupportedLocalFile(localPath))
            return PlaybackOutcome.Failed;
        System.Uri uri;
        try
        {
            uri = new Uri(localPath);
        }
        catch (System.UriFormatException) { return PlaybackOutcome.Failed; }
        catch (System.ArgumentException) { return PlaybackOutcome.Failed; }
        return await _playerLauncher.LaunchAsync(uri, cancellationToken)
            .ConfigureAwait(true);
    }

    private void OnCoordinatorSnapshotChanged(object? sender, OfflineDownloadRow e)
    {
        // Rows is the same ObservableCollection instance the UI binds to;
        // the coordinator already mutated the collection on the UI thread
        // before raising this event. Re-raise PropertyChanged(nameof(Rows))
        // so dependents (e.g. the CountToVisibility bindings) refresh.
        OnPropertyChanged(nameof(Rows));
        // S-F: SnapshotChanged fires after every row's status updates, so
        // the section split (active vs completed) stays in sync without
        // a separate CollectionChanged handler for each row.
        RebuildCompletedRows();
        RebuildActiveRows();
        // rf2: grouped Saved-downloads projection mirrors the same trigger.
        RebuildMediaGroups();
        // S-F.1 rf7: row snapshot may flip CompletedPath on completion;
        // re-evaluate the bulk-action visibility.
        OnPropertyChanged(nameof(HasStaleRows));
    }

    private void OnRowsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Defensive: rebuild on raw collection changes too (initial load,
        // row replacement). The coordinator normally signals via
        // SnapshotChanged but Rows is exposed directly so consumers can
        // mutate it.
        RebuildCompletedRows();
        RebuildActiveRows();
        RebuildMediaGroups();
        // S-F.1 rf7: row additions / removals may shift the stale set.
        OnPropertyChanged(nameof(HasStaleRows));
    }

    private void RebuildCompletedRows()
    {
        var next = _coordinator.Rows
            .Where(r => r.Status == OfflineDownloadStatus.Completed)
            .ToList();
        // Guard: identical membership skips Clear+Add churn that would
        // Reset the ItemsControl and visibly roll back ProgressBar to 0.
        if (MembershipEquals(_completedRows, next)) return;
        _completedRows.Clear();
        foreach (var row in next) _completedRows.Add(row);
    }

    private void RebuildActiveRows()
    {
        var next = _coordinator.Rows
            .Where(r => r.Status != OfflineDownloadStatus.Completed)
            .ToList();
        // Guard: identical membership skips Clear+Add churn that would
        // Reset the ItemsControl and visibly roll back ProgressBar to 0.
        if (MembershipEquals(_activeRows, next)) return;
        _activeRows.Clear();
        foreach (var row in next) _activeRows.Add(row);
    }

    // rf2: group Completed rows by Media.Id (or destination folder for
    // pre-rf2 records where Media is null). Reuses the SAME
    // OfflineDownloadRow instances the coordinator exposes so the nested
    // ItemsControl's ItemTemplate keeps a stable x:Bind target — mirrors
    // the RebuildCompletedRows MembershipEquals guard to avoid rolling
    // ProgressBar back to 0.
    private void RebuildMediaGroups()
    {
        var completed = _coordinator.Rows
            .Where(r => r.Status == OfflineDownloadStatus.Completed)
            .ToList();

        // Preserve row order within each group: stable iteration matches
        // the coordinator's Rows ordering, which is the user's accepted
        // sort (most-recent-first via CompletedAt ordering in the store).
        var byKey = new Dictionary<string, List<OfflineDownloadRow>>(StringComparer.Ordinal);
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        var posters = new Dictionary<string, string?>(StringComparer.Ordinal);
        var isSeries = new Dictionary<string, bool>(StringComparer.Ordinal);
        var orderedKeys = new List<string>();

        foreach (var row in completed)
        {
            var media = row.Request?.Media;
            // V-08 (C1): merge Library metadata by lower-cased torrent hash.
            LibraryMetadata? meta = null;
            string hash = (media?.TorrentHash ?? string.Empty).Trim().ToLowerInvariant();
            if (hash.Length > 0) _metadataCache.TryGetValue(hash, out meta);
            bool knownSeries = media?.IsSeries == true
                || OfflineMediaGroup.SeasonInFileName(row.Request?.DestinationPath) is not null;
            bool metaSeries = meta is not null
                && (meta.MediaKind == MediaKind.Tv || meta.Season is not null);
            // macOS: a movie metadata mismatch must not override known episode files.
            if (meta is not null && knownSeries && !metaSeries) meta = null;
            string key;
            if (media is not null && !string.IsNullOrEmpty(media.Id))
            {
                key = media.Id;
                if (!titles.ContainsKey(key))
                {
                    string? metaTitle = meta is not null && !string.IsNullOrWhiteSpace(meta.DisplayTitle)
                        ? meta.DisplayTitle
                        : null;
                    string? metaPoster = meta is not null && !string.IsNullOrWhiteSpace(meta.PosterUrl)
                        ? meta.PosterUrl
                        : null;
                    titles[key] = metaTitle
                        ?? (!string.IsNullOrEmpty(media.Title)
                            ? media.Title
                            : Path.GetFileName(row.Request?.DestinationPath ?? string.Empty));
                    posters[key] = metaPoster ?? media.PosterUrl;
                    isSeries[key] = knownSeries || (meta is not null ? metaSeries : media.IsSeries);
                }
            }
            else
            {
                // Pre-rf2 record: no Media. Group by normalised destination
                // folder so multiple files from the same torrent share a
                // group. Title falls back to the folder name.
                var dir = row.Request?.DestinationPath is { } p
                    ? SafeGetDirectoryName(p)
                    : string.Empty;
                key = "dir:" + dir;
                if (!titles.ContainsKey(key))
                {
                    titles[key] = string.IsNullOrEmpty(dir) ? LoadString("OfflinePage.Group.DefaultTitle", "Offline downloads") : Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    posters[key] = null;
                    isSeries[key] = false;
                }
            }
            if (!byKey.TryGetValue(key, out var list))
            {
                list = new List<OfflineDownloadRow>();
                byKey[key] = list;
                orderedKeys.Add(key);
            }
            list.Add(row);
        }

        var nextGroups = orderedKeys
            .Select(k =>
            {
                // V-07: macOS picks Series/Movie by language (OfflineMediaCard.swift:25);
                // the literals used to be hard-coded Russian. Resource-bound so W11 can
                // translate the same keys later without code changes.
                // V-08: macOS also treats a group as a series when any file
                // name carries a season/episode marker.
                bool groupIsSeries = isSeries[k]
                    || byKey[k].Any(r => OfflineMediaGroup.SeasonInFileName(r.FullPath) is not null);
                string kindText = groupIsSeries
                    ? LoadString("OfflinePage.Group.Kind.Series", "Series")
                    : LoadString("OfflinePage.Group.Kind.Movie", "Movie");
                return new OfflineMediaGroup(
                    Id: k,
                    Title: titles[k],
                    PosterUrl: posters[k],
                    IsSeries: groupIsSeries,
                    TotalBytes: byKey[k].Sum(r => r.Snapshot.Request?.ExpectedLength ?? 0),
                    KindText: kindText,
                    DescriptionText: kindText + " · " + LoadString("OfflinePage.Group.FilesLabel", "Files: ") + byKey[k].Count,
                    FileRows: byKey[k])
                {
                    // rf12.3: preserve the per-group Confirm flag across row churn so
                    // the Confirm strip doesn't disappear when coordinator mutates a
                    // row's Snapshot mid-confirm.
                    IsConfirmingGroupRemove = MediaGroups.FirstOrDefault(g => g.Id == k)?.IsConfirmingGroupRemove ?? false,
                };
            })
            .ToList();

        // Guard: if every existing group is member-equivalent (same Id,
        // same row instances in the same order), skip Clear+Add churn so
        // the nested ItemsControl does not re-target ProgressBar bindings.
        // This is the rf6-style MembershipEquals guard, applied at the
        // group level rather than the row level.
        if (GroupMembershipEquals(MediaGroups, nextGroups)) return;
        MediaGroups.Clear();
        foreach (var g in nextGroups) MediaGroups.Add(g);

        // rf3 selection-stability: if the previously-selected group was
        // rebuilt (same Id, new instance), re-select the new instance so
        // the master pane stays selected through SnapshotChanged churn.
        // If the Id is gone, drop the selection. Matches macOS
        // OfflineDownloadsView.swift:43-45 onChange(of: groups.map(\.id)).
        if (_selectedGroup is not null)
        {
            var replacement = MediaGroups.FirstOrDefault(g => g.Id == _selectedGroup.Id);
            _selectedGroup = replacement; // may be null if group was removed
        }
        OnPropertyChanged(nameof(MediaGroups));
        OnPropertyChanged(nameof(ShowCompactDivider));
        OnPropertyChanged(nameof(SelectedGroup));
        OnPropertyChanged(nameof(DetailVisibility));
        OnPropertyChanged(nameof(HasSelection));

        long totalBytes = 0;
        int totalFiles = 0;
        foreach (var g in nextGroups)
        {
            totalFiles += g.FileRows.Count;
            foreach (var row in g.FileRows)
            {
                var p = row.Snapshot.Request?.ExpectedLength ?? 0;
                totalBytes += p;
            }
        }
        TotalFileCount = totalFiles;
        TotalCompletedBytes = totalBytes;
        OnPropertyChanged(nameof(FooterSummary));
    }

    // V-07: resw loader for the Offline group kind/description labels. W11-rf1:
    // centralized in Loc so the active language and live switches apply here too;
    // the fallback keeps the UI legible when a key is missing.
    internal static string LoadString(string key, string fallback)
        => Localization.Loc.Get(key, fallback);

    private static bool GroupMembershipEquals(
        ObservableCollection<OfflineMediaGroup> current,
        IList<OfflineMediaGroup> next)
    {
        if (current.Count != next.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = next[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)) return false;
            // V-08 (C1): metadata-driven title/poster/kind must rebuild groups.
            if (!string.Equals(a.Title, b.Title, StringComparison.Ordinal)) return false;
            if (!string.Equals(a.PosterUrl, b.PosterUrl, StringComparison.Ordinal)) return false;
            if (a.IsSeries != b.IsSeries) return false;
            if (a.TotalBytes != b.TotalBytes) return false;
            if (!string.Equals(a.KindText, b.KindText, StringComparison.Ordinal)) return false;
            if (!string.Equals(a.DescriptionText, b.DescriptionText, StringComparison.Ordinal)) return false;
            if (a.FileRows.Count != b.FileRows.Count) return false;
            for (var j = 0; j < a.FileRows.Count; j++)
            {
                if (!ReferenceEquals(a.FileRows[j], b.FileRows[j])) return false;
            }
        }
        return true;
    }

    private static string SafeGetDirectoryName(string path)
    {
        try { return Path.GetDirectoryName(path) ?? string.Empty; }
        catch (ArgumentException) { return string.Empty; }
        catch (PathTooLongException) { return string.Empty; }
    }

    private static bool MembershipEquals(
        ObservableCollection<OfflineDownloadRow> current, List<OfflineDownloadRow> next)
    {
        if (current.Count != next.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            if (!ReferenceEquals(current[i], next[i])) return false;
        }
        return true;
    }

    private void OnStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TorrServerStatusViewModel.StatusText)
            || string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(nameof(HealthSummary));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        _coordinator.SnapshotChanged -= OnCoordinatorSnapshotChanged;
        _coordinator.Rows.CollectionChanged -= OnRowsCollectionChanged;
        _status.PropertyChanged -= OnStatusPropertyChanged;
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (_errorMessage == value) return;
            _errorMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }
    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public void DismissError() => ErrorMessage = null;

    public void ReportError(string? message) => ErrorMessage = message;

    public void ReportPlaybackOutcome(PlaybackOutcome outcome)
    {
        ReportError(outcome switch
        {
            PlaybackOutcome.NoHandler => LoadString("OfflinePage.Error.NoHandler.Message", "No video player is configured. Pick a player in Settings → Playback to choose one."),
            PlaybackOutcome.Failed => LoadString("OfflinePage.Error.NoPlayer.Message", "Couldn't open the downloaded file in the default video player."),
            _ => null,
        });
    }

    public void ReportFileUnavailable()
    {
        ReportError(LoadString("OfflinePage.Row.FileUnavailable", "File unavailable — check the folder or reconnect the drive"));
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPath(string pszPath);

    [DllImport("shell32.dll")]
    private static extern void SHOpenFolderAndSelectItems(
        IntPtr pidlFolder, uint cidl,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    public void Reveal(string path, OfflineDownloadRequest? request)
    {
        // shortcut: rf1 StatusText fallback reused verbatim so the user sees the same
        // message whether the file is missing at row-render time (visible-but-disabled)
        // or becomes incomplete/inaccessible between render and click (this race).
        // Do NOT remove the ILCreateFromPath Zero branch below - it still catches
        // invalid-char paths.
        if (!CompletedDownloadFile.IsValid(path, request))
        {
            ReportFileUnavailable();
            return;
        }
        // shortcut: explorer.exe /select,<path> mis-parses commas and quoted
        // segments, falling through to Documents; SHOpenFolderAndSelectItems
        // is the canonical robust API and the only path used here.
        IntPtr folderPidl = IntPtr.Zero;
        IntPtr filePidl = IntPtr.Zero;
        try
        {
            var folder = System.IO.Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(folder))
            {
                ReportError(LoadString("OfflinePage.Reveal.NoFolder", "Couldn't determine the file's folder."));
                return;
            }
            folderPidl = ILCreateFromPath(folder);
            filePidl = ILCreateFromPath(path);
            if (folderPidl == IntPtr.Zero || filePidl == IntPtr.Zero)
            {
                ReportError(LoadString("OfflinePage.Reveal.NoPath", "Couldn't resolve the file path."));
                return;
            }
            SHOpenFolderAndSelectItems(folderPidl, 1, new[] { filePidl }, 0);
        }
        catch (System.Exception ex)
        {
            ReportError(Localization.Loc.Format("OfflinePage.Reveal.Failed", "Couldn't open the file location: {0}", ex.Message));
        }
        finally
        {
            if (folderPidl != IntPtr.Zero) ILFree(folderPidl);
            if (filePidl != IntPtr.Zero) ILFree(filePidl);
        }
    }

    // S-F.1 rf7: bulk-action that removes every Completed row whose file
    // no longer exists on disk. macOS does NOT auto-purge but Windows users
    // notice stale "File unavailable" rows because the row stays visible
    // without an obvious cleanup affordance. Reports the result via
    // ReportError so the InfoBar surfaces success / failure counts.
    public async Task PurgeStaleRowsAsync(CancellationToken cancellationToken = default)
    {
        int removed = 0;
        int failed = 0;
        // Snapshot the targets first so the RemoveAsync callbacks do not
        // race against the live Rows iteration.
        var targets = _coordinator.Rows
            .Where(r => r.Status == OfflineDownloadStatus.Completed
                && !string.IsNullOrEmpty(r.CompletedPath)
                && !CompletedDownloadFile.IsValid(r.CompletedPath, r.Request))
            .Select(r => r.CompletedPath!)
            .ToList();
        foreach (var path in targets)
        {
            if (cancellationToken.IsCancellationRequested) break;
            try
            {
                await _coordinator.RemoveAsync(path, cancellationToken, confirmed: true)
                    .ConfigureAwait(true);
                removed++;
            }
            catch (System.Exception)
            {
                failed++;
            }
        }
        if (removed > 0 && failed == 0)
        {
            ReportError(Localization.Loc.Format("OfflinePage.StaleRemove.Removed", "Removed {0} stale record(s)", removed));
        }
        else if (removed > 0 && failed > 0)
        {
            ReportError(Localization.Loc.Format("OfflinePage.StaleRemove.RemovedMixed", "Removed {0}; {1} failed (check logs)", removed, failed));
        }
        else if (failed > 0)
        {
            ReportError(Localization.Loc.Format("OfflinePage.StaleRemove.Failed", "Failed to remove {0} stale record(s)", failed));
        }
        OnPropertyChanged(nameof(HasStaleRows));
    }
}
