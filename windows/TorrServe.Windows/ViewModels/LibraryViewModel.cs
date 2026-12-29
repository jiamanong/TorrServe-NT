using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.ApplicationModel.Resources;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using TorrServe.Core.Services.Playlists;
using TorrServe.Windows.Composition;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace TorrServe.Windows.ViewModels;

public sealed class LibraryViewModel : INotifyPropertyChanged, IDisposable
{
    /// <summary>
    /// W10.13: master-column view mode. Default = List (matches the
    /// W10.10 review-fix baseline). The Page owns the visual switch
    /// (ViewModeListButton / ViewModePostersButton); the VM exposes
    /// only the mutually-exclusive Shows* projections so the
    /// per-mode ListView / GridView Visibility bindings stay declarative.
    /// Persisted across navigations because the VM is a process-lifetime
    /// singleton (AppServices.cs:127-131).
    /// </summary>
    // W10.19: Cards joins List/Posters as the third master-column mode
    // (macOS `LibraryDisplayMode.cards`, LibraryPresentationModels.swift:6).
    public enum LibraryDisplayMode
    {
        List,
        Posters,
        Cards
    }

    private readonly ITorrServerClient _client;

    private readonly ILibraryMetadataStore _metadataStore;

    private readonly MetadataResolver _resolver;

    // W09.4: required by the Swift-parity provider fan-out so we can
    // filter out providers whose API key is missing BEFORE issuing the
    // network round-trip. Without this filter, a single missing key
    // poisons the loop with a MetadataProviderException(NotConfigured),
    // which the resolver translates to Unavailable, which the fan-out
    // turns into a 15-minute backoff per hash — incorrect, because the
    // provider isn't transiently down, it's never configured.
    private readonly IMetadataConfigurationProvider _metadataConfiguration;

    // W06.1: per-file playback launcher (DI-resolved platform impl).
    private readonly IVideoPlayerLauncher _playerLauncher;

    // PM-063: selection/launch orchestration for generated M3U playlists.
    private readonly PlaylistLauncherService _playlistLauncher;

    // W06.2: per-file offline download (DI-resolved platform impl).
    private readonly IOfflineDownloader _downloader;

    private readonly Func<DateTimeOffset> _utcNow;

    // W09.x: Library player picker. The Library VM now reads / writes
    // the preferred-player path directly so the in-page picker dropdown
    // can re-pick without routing through Settings.
    private readonly IAppSettingsStore _appSettingsStore;

    // W12: overview translation (mirrors macOS LocalizedOverviewText).
    private readonly TorrServe.Windows.Services.OverviewTranslator _overviewTranslator;
    private readonly TorrServe.Windows.Services.OverviewTranslationCacheStore _overviewTranslationCache;
    private readonly ConcurrentDictionary<string, (string Source, string Translation)> _translatedSummaries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _translationRequests = new(StringComparer.Ordinal);
    private OverviewTranslationMode _overviewTranslationMode = TorrServe.Windows.Settings.MetadataSettings.DefaultOverviewTranslationMode;

    private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

    private bool _disposed;

    private readonly ConcurrentDictionary<string, Task> _resolutionTasks = new ConcurrentDictionary<string, Task>(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, RetryAfterEntry> _retryAfter = new ConcurrentDictionary<string, RetryAfterEntry>(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, LibraryMetadata> _metadataCache = new ConcurrentDictionary<string, LibraryMetadata>(StringComparer.Ordinal);

    // W09.5-r1: hash set populated by MetadataConfigurationChanged to force
    // a re-resolution on the next ApplyServerSnapshotAsync. Mirrors Swift's
    // `metadataRefreshHashes` (LibraryViewModel.swift:43). The byte value
    // is a placeholder — the set itself is what `resolveMetadataIfNeeded`
    // consults first before checking the persisted card's fields.
    private readonly ConcurrentDictionary<string, byte> _refreshHashes = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    // W09.5-r5: replaced per-instance int field with a singleton gate
    // (IMetadataConfigurationGate) so the revision bump and the store's
    // atomic File.Move share a single lock. See LibraryMetadataStore.SaveCoreAsync
    // for the linearization proof.
    private readonly IMetadataConfigurationGate _metadataConfigurationGate;

    private string _searchText = "";

    private string _magnetInput = "";

    private bool _isRefreshing;

    private bool _isAdding;

    private bool _isRemoving;

    private string? _errorMessage;

    private bool _isServerUnreachable;

    private NativeTorrent? _selectedTorrent;

    private LibraryDisplayMode _displayMode = LibraryDisplayMode.List;

    // W10.27: true while a file drag hovers over the Library page
    // (Swift LibraryViewModel.isDropTargeted).
    private bool _isDropTargeted;

    // W10.19 review-fix #1: localized labels for the Cards template. The
    // resw lookup keeps a single resource string per label and only the
    // resw-backed fallback ships today; W11 will load the same keys via
    // the .pri. Mirrors macOS `LibraryTexts.Seeds / Peers / Buffering /
    // min` (LibraryPresentationSupport.swift:97-123) so a future W11
    // localization pass can translate one entry and have both modes
    // follow.
    // Cached per-snapshot metadata language, populated by
    // BuildProviderOrderAsync so MetadataLanguageCode stays cheap inside
    // the per-provider loop. Defaults to "en-US" until the first snapshot
    // runs (matches Swift default at LibraryViewModel.swift:44).
    private string _cachedMetadataLanguage = "en-US";

    private double _posterCardWidth = 172.0;

    // W06.2 review-fix #2: per-file offline status cache so the Library
    // page can show a per-row "Queued" / "Downloading" / "Failed" badge
    // ONLY when the file is genuinely tracked by the offline coordinator.
    // Keyed by "{torrentHash.ToLowerInvariant()}::{file.Id}" (the same
    // identifier the destination path embeds via AppServices.GetDownloadsDirectory
    // + $"{file.Id}_{safeName}"). The dictionary is refreshed from the
    // coordinator on every OnNavigatedTo, and updated in-place after a
    // successful EnqueueOfflineDownloadAsync so the click feedback is
    // visible without waiting for the next navigation.
    private readonly ConcurrentDictionary<string, OfflineDownloadStatus> _offlineStatusByFile = new ConcurrentDictionary<string, OfflineDownloadStatus>(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, OfflineDownloadProgress> _offlineProgressByFile = new ConcurrentDictionary<string, OfflineDownloadProgress>(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, string?> _offlineCompletedPathByFile = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _offlineRefreshTimer;

    private static readonly TimeSpan StatsRefreshInterval = TimeSpan.FromSeconds(2.0);

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _statsRefreshTimer;

    private bool _statsTickInFlight;

    private DateTimeOffset? _lastCompletionShownUtc;

    private static readonly TimeSpan CompletionFlashDuration = TimeSpan.FromMilliseconds(750.0);

    /// <summary>
    /// Monotonic revision counter incremented on every offline-cache
    /// mutation. The page re-evaluates per-row badge Visibility / Text
    /// bindings when this fires (the lookup itself is done via
    /// <see cref="GetOfflineStatus"/> in code-behind). Keeping the binding
    /// surface to a single property avoids per-row INPC plumbing.
    /// </summary>
    private int _offlineFileCacheRevision;

    public CancellationToken ShutdownToken => _shutdownCts.Token;

    public ObservableCollection<NativeTorrent> Torrents { get; } = new ObservableCollection<NativeTorrent>();

    public ObservableCollection<NativeTorrent> FilteredTorrents { get; } = new ObservableCollection<NativeTorrent>();

    public string SearchText
    {
        get
        {
            return _searchText;
        }
        set
        {
            if (!(_searchText == value))
            {
                _searchText = value;
                OnPropertyChanged(nameof(SearchText));
                ApplyFilter();
            }
        }
    }

    public string MagnetInput
    {
        get
        {
            return _magnetInput;
        }
        set
        {
            if (!(_magnetInput == value))
            {
                _magnetInput = value;
                OnPropertyChanged(nameof(MagnetInput));
                OnPropertyChanged(nameof(CanSubmitMagnet));
            }
        }
    }

    public bool CanSubmitMagnet => !string.IsNullOrWhiteSpace(_magnetInput);

    public bool IsRefreshing
    {
        get
        {
            return _isRefreshing;
        }
        private set
        {
            if (_isRefreshing != value)
            {
                _isRefreshing = value;
                OnPropertyChanged(nameof(IsRefreshing));
            }
        }
    }

    public bool IsAdding
    {
        get
        {
            return _isAdding;
        }
        private set
        {
            if (_isAdding != value)
            {
                _isAdding = value;
                OnPropertyChanged(nameof(IsAdding));
            }
        }
    }

    public bool IsRemoving
    {
        get
        {
            return _isRemoving;
        }
        private set
        {
            if (_isRemoving != value)
            {
                _isRemoving = value;
                OnPropertyChanged(nameof(IsRemoving));
            }
        }
    }

    public string? ErrorMessage
    {
        get
        {
            return _errorMessage;
        }
        private set
        {
            if (!(_errorMessage == value))
            {
                _errorMessage = value;
                OnPropertyChanged(nameof(ErrorMessage));
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public bool IsServerUnreachable
    {
        get
        {
            return _isServerUnreachable;
        }
        private set
        {
            if (_isServerUnreachable != value)
            {
                _isServerUnreachable = value;
                OnPropertyChanged(nameof(IsServerUnreachable));
                OnPropertyChanged(nameof(ShowsEmpty));
                OnPropertyChanged(nameof(ShowsServerUnavailable));
                OnPropertyChanged(nameof(ShowsServerUnavailableOverlay));
            }
        }
    }

    /// <summary>
    /// The currently selected torrent in the Library list. Bound to
    /// <c>ListView.SelectedItem</c> with TwoWay mode. The setter is
    /// public so the View's TwoWay binding can write back; the page
    /// code-behind can also assign after a successful add to focus
    /// the freshly inserted torrent (see
    /// <see cref="RefreshImmediatelyAsync"/>).
    /// </summary>
    public NativeTorrent? SelectedTorrent
    {
        get
        {
            return _selectedTorrent;
        }
        set
        {
            if (!ReferenceEquals(_selectedTorrent, value))
            {
                _selectedTorrent = value;
                OnPropertyChanged(nameof(SelectedTorrent));
                OnPropertyChanged(nameof(SelectedCard));
                OnPropertyChanged(nameof(SelectedPosterUrl));
                OnPropertyChanged(nameof(SelectedSummary));
                OnPropertyChanged(nameof(ShowSourceSummary));
                OnPropertyChanged(nameof(SelectedTranslatedSummary));
                OnPropertyChanged(nameof(HasTranslatedSummary));
                OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
                OnPropertyChanged(nameof(SelectedBackdropUrl));
                OnPropertyChanged(nameof(SelectedTitleText));
                OnPropertyChanged(nameof(SelectedSubtitleText));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectedFiles));
                OnPropertyChanged(nameof(SelectedSizeText));
                OnPropertyChanged(nameof(SelectedSeedersText));
                OnPropertyChanged(nameof(SelectedPeersText));
                OnPropertyChanged(nameof(SelectedStatusText));
                OnPropertyChanged(nameof(SelectedOriginalTitleText));
                OnPropertyChanged(nameof(HasOriginalTitle));
                OnPropertyChanged(nameof(SelectedFactsText));
                OnPropertyChanged(nameof(HasFacts));
                OnPropertyChanged(nameof(SelectedGenresText));
                OnPropertyChanged(nameof(HasGenres));
                OnPropertyChanged(nameof(HasMetadataProvider));
                OnPropertyChanged(nameof(SelectedMetadataProviderText));
                OnPropertyChanged(nameof(SelectedMetadataChipGlyph));
                OnPropertyChanged(nameof(SelectedStatusKind));
                OnPropertyChanged(nameof(SelectedIsActive));
                OnPropertyChanged(nameof(SelectedDownloadSpeedText));
                OnPropertyChanged(nameof(HasFiles));
                OnPropertyChanged(nameof(HasPoster));
                OnPropertyChanged(nameof(HasSummary));
                OnPropertyChanged(nameof(HasActiveOfflineDownload));
                OnPropertyChanged(nameof(SelectedTorrentAggregateProgressFraction));
                OnPropertyChanged(nameof(SelectedTorrentAggregateProgressText));
                RequestTranslationForSelection();
            }
        }
    }

    /// <summary>
    /// W10.19 review-fix #1: typed selection proxy for the Cards-mode
    /// ListView. ListView.SelectedItem requires the same CLR type as
    /// the ItemsSource element (CardViewModel), and the two-way binding
    /// would otherwise raise WMC1111 or silently no-op when the source
    /// is <see cref="NativeTorrent"/> but the items are wrapped
    /// projections. SelectedCard resolves the wrapped instance by
    /// matching the active <see cref="SelectedTorrent"/> reference; the
    /// setter unwraps back to the underlying torrent and reuses the
    /// SelectedTorrent path so detail-pane notifications still fire.
    /// </summary>
    public CardViewModel? SelectedCard
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return null;
            }
            foreach (CardViewModel card in Cards)
            {
                if (ReferenceEquals(card.Torrent, _selectedTorrent))
                {
                    return card;
                }
            }
            return null;
        }
        set
        {
            SelectedTorrent = value?.Torrent;
        }
    }

    /// <summary>
    /// True iff a torrent is selected. Drives the detail-pane Visibility
    /// binding and the detail-pane Remove button's IsEnabled.
    /// </summary>
    public bool HasSelection => _selectedTorrent is not null;

    /// <summary>
    /// Files for the selected torrent, derived from
    /// <see cref="NativeTorrent.AllFiles"/>. No HTTP fetch is needed —
    /// the torrents list response already populates
    /// <c>FileStats</c> inline.
    /// </summary>
    public IReadOnlyList<TorrentFile> SelectedFiles => _selectedTorrent?.AllFiles ?? Array.Empty<TorrentFile>();

    /// <summary>
    /// Poster URL for the selected torrent. Prefers the inline
    /// <see cref="NativeTorrent.Poster"/> returned by the torrents list;
    /// falls back to <see cref="LibraryMetadata.PosterUrl"/> from the
    /// persisted metadata store when W09 wires providers. Returns
    /// <c>null</c> when neither source has a poster so that the Image
    /// binding collapses to the placeholder Background instead of
    /// passing an empty string through the ImageSource type converter
    /// (which crashes with 0xC000027B at first binding evaluation).
    /// </summary>
    public string? SelectedPosterUrl
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_selectedTorrent?.Poster))
            {
                return _selectedTorrent.Poster;
            }
            if (_selectedTorrent is null)
            {
                return null;
            }
            LibraryMetadata? value;
            return (_metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out value) && !string.IsNullOrWhiteSpace(value.PosterUrl)) ? value.PosterUrl : null;
        }
    }

    /// <summary>
    /// Backdrop URL for the selected torrent. Falls back to
    /// <see cref="LibraryMetadata.BackdropUrl"/> when W09 wires providers.
    /// </summary>
    public string SelectedBackdropUrl
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            LibraryMetadata? value;
            return _metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out value) ? (value.BackdropUrl ?? string.Empty) : string.Empty;
        }
    }

    /// <summary>
    /// Summary / overview for the selected torrent, from the persisted
    /// metadata store. Empty until W09 wires providers.
    /// </summary>
    public string SelectedSummary
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            LibraryMetadata? value;
            return _metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out value) ? (value.Summary ?? string.Empty) : string.Empty;
        }
    }

    /// <summary>
    /// Pre-formatted title/subtitle text for the detail pane. Reads
    /// <see cref="NativeTorrent.DisplayTitle"/> directly. Using a
    /// single computed property (rather than nested
    /// <c>ViewModel.SelectedTorrent.DisplayTitle</c>) avoids the
    /// WinUI 3 WMC1506 warning and the runtime crash that occurs when
    /// x:Bind nested-property mode=OneWay hits a record-typed
    /// inner source without INPC.
    /// </summary>
    public string SelectedTitleText
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            if (_metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out LibraryMetadata? value) && !string.IsNullOrWhiteSpace(value.DisplayTitle))
            {
                return value.DisplayTitle;
            }
            return _selectedTorrent.DisplayTitle;
        }
    }

    /// <summary>
    /// Pre-formatted subtitle for the detail pane (category + status
    /// line). Empty until a torrent is selected.
    /// </summary>
    public string SelectedSubtitleText
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            string category = _selectedTorrent.Category;
            string statString = _selectedTorrent.StatString;
            return string.IsNullOrEmpty(category) ? statString : (string.IsNullOrEmpty(statString) ? category : (category + " · " + statString));
        }
    }

    // W08 H12: stats row in detail pane (size · seeds · peers · status).
    // Pre-formatted to match the `·`-separated style used in LibraryPage.xaml.
    public string SelectedSizeText => (_selectedTorrent is null) ? string.Empty : FormatBytes(_selectedTorrent.TorrentSize);

    public string SelectedSeedersText => (_selectedTorrent is null) ? string.Empty : $"{_selectedTorrent.ConnectedSeeders} {LoadString("SearchPage.Row.SeedersUnit.Text", "seeders")}";

    public string SelectedPeersText => (_selectedTorrent is null) ? string.Empty : $"{_selectedTorrent.ActivePeers} {LoadString("SearchPage.Row.PeersUnit.Text", "peers")}";

    public string SelectedStatusText => (_selectedTorrent is null) ? string.Empty : _selectedTorrent.StatString;

    // Empty-state for the files section: visible iff AllFiles is empty.
    public bool HasFiles
    {
        get
        {
            NativeTorrent? selectedTorrent = _selectedTorrent;
            return selectedTorrent is not null && selectedTorrent.AllFiles.Count > 0;
        }
    }

    public bool HasPoster => !string.IsNullOrWhiteSpace(SelectedPosterUrl);

    public bool HasSummary => !string.IsNullOrWhiteSpace(SelectedSummary);

    // W12: overview translation (macOS LocalizedOverviewText.swift:80-101).
    // The translated text replaces the source overview while it is available;
    // the label under it names the provider and the engine.
    public string SelectedTranslatedSummary
    {
        get
        {
            if (_selectedTorrent is null || _overviewTranslationMode != OverviewTranslationMode.Automatic)
            {
                return string.Empty;
            }
            string hash = _selectedTorrent.Hash.ToLowerInvariant();
            string summary = SelectedSummary;
            if (string.IsNullOrWhiteSpace(summary)) return string.Empty;
            if (!_translatedSummaries.TryGetValue(hash, out var entry)) return string.Empty;
            return string.Equals(entry.Source, summary, StringComparison.Ordinal) ? entry.Translation : string.Empty;
        }
    }

    public bool HasTranslatedSummary => !string.IsNullOrWhiteSpace(SelectedTranslatedSummary);

    public bool ShowSourceSummary => HasSummary && !HasTranslatedSummary;

    public string SelectedSummaryTranslationLabel
    {
        get
        {
            if (_selectedTorrent is null || !HasTranslatedSummary) return string.Empty;
            _metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out LibraryMetadata? metadata);
            return FormatTranslationLabel(metadata?.MetadataProvider);
        }
    }

    public string SelectedOriginalTitleText
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            LibraryMetadata? value;
            return _metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out value) ? (value.OriginalTitle ?? string.Empty) : string.Empty;
        }
    }

    public bool HasOriginalTitle
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return false;
            }
            if (!_metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out LibraryMetadata? value))
            {
                return false;
            }
            string originalTitle = value.OriginalTitle;
            if (string.IsNullOrWhiteSpace(originalTitle))
            {
                return false;
            }
            return !string.Equals(originalTitle, value.DisplayTitle, StringComparison.Ordinal);
        }
    }

    public string SelectedFactsText
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            if (!_metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out LibraryMetadata? value))
            {
                return string.Empty;
            }
            List<string> list = new List<string>();
            MediaKind? mediaKind = value.MediaKind;
            if (mediaKind.HasValue)
            {
                MediaKind kind = mediaKind.GetValueOrDefault();
                bool isMovie = kind == MediaKind.Movie;
                list.Add(LoadString(isMovie ? "LibraryPage.Metadata.Kind.Movie" : "LibraryPage.Metadata.Kind.Tv", isMovie ? "Movie" : "TV"));
            }
            if (!string.IsNullOrWhiteSpace(value.ReleaseDate))
            {
                list.Add(value.ReleaseDate);
            }
            if (value.Season.HasValue)
            {
                int seasonNumber = value.Season.GetValueOrDefault();
                if (value.Episode.HasValue)
                {
                    list.Add($"S{seasonNumber:D2}E{value.Episode.GetValueOrDefault():D2}");
                }
                else
                {
                    list.Add($"S{seasonNumber:D2}");
                }
            }
            if (value.RuntimeMinutes.HasValue)
            {
                int runtimeMinutes = value.RuntimeMinutes.GetValueOrDefault();
                if (runtimeMinutes > 0)
                {
                    list.Add($"{runtimeMinutes} {RuntimeUnit}");
                }
            }
            double? rating = value.Rating;
            if (rating.HasValue)
            {
                double valueOrDefault5 = rating.GetValueOrDefault();
                if (valueOrDefault5 > 0.0)
                {
                    list.Add($"? {valueOrDefault5:F1}");
                }
            }
            return string.Join(" · ", list);
        }
    }

    public bool HasFacts => !string.IsNullOrWhiteSpace(SelectedFactsText);

    public string SelectedGenresText
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            if (!_metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out LibraryMetadata? value))
            {
                return string.Empty;
            }
            IReadOnlyList<string>? genres = value.Genres;
            return (genres != null && genres.Count > 0) ? string.Join(" · ", genres) : string.Empty;
        }
    }

    public bool HasGenres => !string.IsNullOrWhiteSpace(SelectedGenresText);

    public bool HasMetadataProvider
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return false;
            }
            if (!_metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out LibraryMetadata? value))
            {
                return false;
            }
            MetadataProvider? provider = value.MetadataProvider;
            return provider.HasValue && provider.GetValueOrDefault() != MetadataProvider.None;
        }
    }

    public string SelectedMetadataProviderText
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return string.Empty;
            }
            if (HasMetadataProvider && _metadataCache.TryGetValue(_selectedTorrent.Hash.ToLowerInvariant(), out LibraryMetadata? value))
            {
                string format = LoadString("LibraryPage.Metadata.Indicator.Loaded", "Metadata: {0}");
                return string.Format(CultureInfo.CurrentCulture, format, value.Source);
            }
            return LoadString("LibraryPage.Metadata.Indicator.Missing", "Metadata: none");
        }
    }

    public string SelectedMetadataChipGlyph => HasMetadataProvider ? "\ue73e" : "\ue7c3";

    public TorrentStatusKind SelectedStatusKind => _selectedTorrent?.StatusKind ?? TorrentStatusKind.Unknown;

    public bool SelectedIsActive => _selectedTorrent?.IsActive ?? false;

    public string SelectedDownloadSpeedText =>
        TorrServe.Windows.Settings.SpeedFormatter.Format(
            _selectedTorrent?.DownloadSpeed ?? 0,
            TorrServe.Windows.Settings.SpeedDisplaySettings.Current);

    public bool ShowsEmpty => !_isServerUnreachable && Torrents.Count == 0;

    public bool ShowsServerUnavailable => _isServerUnreachable;

    // VIS-LIB-EMPTY-02: the centered unreachable block spans all MasterHost
    // rows (Grid.RowSpan=4), so it may paint only when the list underneath is
    // empty. A failed Refresh keeps the previous Torrents snapshot
    // (RefreshAsync catch sets IsServerUnreachable without clearing Torrents),
    // so cached rows must stay visible and clickable.
    public bool ShowsServerUnavailableOverlay => _isServerUnreachable && Torrents.Count == 0;

    public LibraryDisplayMode DisplayMode
    {
        get
        {
            return _displayMode;
        }
        set
        {
            if (_displayMode != value)
            {
                _displayMode = value;
                OnPropertyChanged(nameof(DisplayMode));
                OnPropertyChanged(nameof(ShowsList));
                OnPropertyChanged(nameof(ShowsPosters));
                OnPropertyChanged(nameof(ShowsCards));
                OnPropertyChanged(nameof(ShowsDropHighlight));
                LibraryPageSettings.SetAsync(_appSettingsStore, value);
            }
        }
    }

    public bool ShowsList => _displayMode == LibraryDisplayMode.List;

    public bool ShowsPosters => _displayMode == LibraryDisplayMode.Posters;

    public bool ShowsCards => _displayMode == LibraryDisplayMode.Cards;

    // W10.27: drag-over flag set by the Library page's drag handlers. Swift
    // puts the dashed accept stroke on the compact list panel only
    // (LibraryView.swift:192-200), not on visualLibrary.
    public bool IsDropTargeted
    {
        get
        {
            return _isDropTargeted;
        }
        set
        {
            if (_isDropTargeted != value)
            {
                _isDropTargeted = value;
                OnPropertyChanged(nameof(IsDropTargeted));
                OnPropertyChanged(nameof(ShowsDropHighlight));
            }
        }
    }

    public bool ShowsDropHighlight => _isDropTargeted && _displayMode == LibraryDisplayMode.List;

    // W10.19 review-fix #1: Cards-mode projection. The Cards DataTemplate
    // binds only to plain properties on CardViewModel (no function
    // bindings) so MarkupCompilePass2 keeps LocalAssembly and the XAML
    // compiler finishes cleanly under WinAppSDK 2.6.5. Each card is
    // rebuilt on every snapshot refresh via RebuildCards; nothing here
    // touches the network.
    public ObservableCollection<CardViewModel> Cards { get; } = new ObservableCollection<CardViewModel>();

    public string SeedsLabel => LoadString("LibraryPage.Cards.SeedsLabel.Text", "Seeds");

    public string PeersLabel => LoadString("LibraryPage.Cards.PeersLabel.Text", "Peers");

    public string BufferingLabel => LoadString("LibraryPage.Cards.BufferingLabel.Text", "Buffering");

    public string RuntimeUnit => LoadString("LibraryPage.Cards.RuntimeUnit.Text", "min");

    public double SelectedTorrentAggregateProgressFraction
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return 0.0;
            }
            string hash = _selectedTorrent.Hash;
            if (string.IsNullOrEmpty(hash))
            {
                return 0.0;
            }
            string b = hash.ToLowerInvariant();
            long bytesWritten = 0L;
            long bytesTotal = 0L;
            foreach (KeyValuePair<string, OfflineDownloadProgress> item in _offlineProgressByFile)
            {
                if (string.Equals(item.Key.Split("::")[0], b, StringComparison.Ordinal))
                {
                    OfflineDownloadProgress value = item.Value;
                    bytesWritten += value.BytesWritten;
                    bytesTotal += Math.Max(0L, value.TotalBytes);
                }
            }
            if (bytesTotal <= 0)
            {
                return 0.0;
            }
            return Math.Clamp((double)bytesWritten / (double)bytesTotal, 0.0, 1.0);
        }
    }

    public string SelectedTorrentAggregateProgressText
    {
        get
        {
            double selectedTorrentAggregateProgressFraction = SelectedTorrentAggregateProgressFraction;
            return (selectedTorrentAggregateProgressFraction <= 0.0) ? "" : $"{selectedTorrentAggregateProgressFraction * 100.0:0.#}%";
        }
    }

    public bool HasActiveOfflineDownload
    {
        get
        {
            if (_selectedTorrent is null)
            {
                return false;
            }
            string hash = _selectedTorrent.Hash;
            if (string.IsNullOrEmpty(hash))
            {
                return false;
            }
            string b = hash.ToLowerInvariant();
            foreach (KeyValuePair<string, OfflineDownloadStatus> item in _offlineStatusByFile)
            {
                if (string.Equals(item.Key.Split("::")[0], b, StringComparison.Ordinal))
                {
                    OfflineDownloadStatus value = item.Value;
                    if (value is >= OfflineDownloadStatus.Queued and <= OfflineDownloadStatus.Pausing)
                    {
                        return true;
                    }
                }
            }
            DateTimeOffset? lastCompletionShownUtc = _lastCompletionShownUtc;
            if (lastCompletionShownUtc.HasValue)
            {
                DateTimeOffset valueOrDefault = lastCompletionShownUtc.GetValueOrDefault();
                if (_utcNow() - valueOrDefault < CompletionFlashDuration)
                {
                    return true;
                }
            }
            return false;
        }
    }

    public int OfflineFileCacheRevision => _offlineFileCacheRevision;

    // W09.x: Library player picker state. The path is read once at ctor;
    // the page can call RefreshActivePlayerAsync() to re-read after the
    // user picks a new path. Default to MPC-BE fallback if the user has
    // not picked one and the fallback exists.
    // W09.10: the Settings -> Playback "System default" choice is the one
    // state with no path (PlayerSettings.ModeSystem); it shows its own label
    // and never triggers the MPC-BE fallback.
    public string ActivePlayerDisplayName { get; private set; } = LoadString("LibraryViewModel.Player.Choose", "Choose player:");

    public string? ActivePlayerPath { get; private set; }

    public bool ActivePlayerIsFallback { get; private set; }

    public bool HasActivePlayer => !string.IsNullOrEmpty(ActivePlayerPath);

    public event PropertyChangedEventHandler? PropertyChanged;

    public LibraryViewModel(IAppSettingsStore appSettingsStore, ITorrServerClient client, ILibraryMetadataStore metadataStore, MetadataResolver resolver, IMetadataConfigurationProvider metadataConfiguration, IVideoPlayerLauncher playerLauncher, IMetadataConfigurationGate metadataConfigurationGate, IOfflineDownloader downloader, TorrServe.Windows.Services.OverviewTranslator overviewTranslator, TorrServe.Windows.Services.OverviewTranslationCacheStore overviewTranslationCache, Func<DateTimeOffset>? utcNow = null, PlaylistLauncherService? playlistLauncher = null)
    {
        _appSettingsStore = appSettingsStore;
        _client = client;
        _metadataStore = metadataStore;
        _resolver = resolver;
        _metadataConfiguration = metadataConfiguration;
        _playerLauncher = playerLauncher;
        _playlistLauncher = playlistLauncher ?? new PlaylistLauncherService(client, playerLauncher);
        // RR-015: launched playlists are retained for the player and reclaimed
        // by the existing 7-day owned-file pruner, including at startup.
        try { _playlistLauncher.PruneStalePlaylists(DateTime.UtcNow); } catch { }
        _metadataConfigurationGate = metadataConfigurationGate;
        _downloader = downloader;
        _overviewTranslator = overviewTranslator;
        _overviewTranslationCache = overviewTranslationCache;
        _overviewTranslationMode = LoadOverviewTranslationMode();
        _utcNow = utcNow ?? ((Func<DateTimeOffset>)(() => DateTimeOffset.UtcNow));
        _displayMode = LibraryPageSettings.GetAsync(_appSettingsStore).AsTask().GetAwaiter()
            .GetResult();
        ((INotifyCollectionChanged)Torrents).CollectionChanged += delegate
        {
            OnPropertyChanged(nameof(ShowsEmpty));
        };
        RefreshOfflineFileStatusCache();
        _downloader.RowsChanged += OnDownloaderRowsChanged;
        _offlineRefreshTimer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        _offlineRefreshTimer.Interval = TimeSpan.FromMilliseconds(500.0);
        _offlineRefreshTimer.Tick += OnOfflineRefreshTick;
        _offlineRefreshTimer.Start();
        _ = RefreshActivePlayerAsync();
        // W11-rf1: live language switch; the Labels on CardViewModel and the
        // "System default (Windows)" player label are built once from resw.
        TorrServe.Windows.Settings.AppLanguageSettings.Changed += (_, _) => RefreshLocalizedStrings();
        TorrServe.Windows.Settings.SpeedDisplaySettings.Changed += OnSpeedDisplaySettingsChanged;
    }

    private void OnSpeedDisplaySettingsChanged(object? sender, System.EventArgs e) => RefreshSpeedDisplay();

    private void RefreshSpeedDisplay()
    {
        OnPropertyChanged(nameof(SelectedDownloadSpeedText));
        RefreshExistingCards();
        foreach (NativeTorrent torrent in Torrents) torrent.NotifySpeedDisplayChanged();
    }

    // W11-rf1: re-evaluates the texts this VM composes in code after a live
    // language switch. The x:Bind'd property getters refresh themselves; the
    // Cards projection keeps its old strings until Rebuild().
    public void RefreshLocalizedStrings()
    {
        RefreshExistingCards();
        OnPropertyChanged(nameof(SelectedSeedersText));
        OnPropertyChanged(nameof(SelectedPeersText));
        OnPropertyChanged(nameof(SelectedMetadataProviderText));
        OnPropertyChanged(nameof(SelectedFactsText));
        OnPropertyChanged(nameof(SelectedGenresText));
        OnPropertyChanged(nameof(SeedsLabel));
        OnPropertyChanged(nameof(PeersLabel));
        OnPropertyChanged(nameof(BufferingLabel));
        OnPropertyChanged(nameof(RuntimeUnit));
        OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
        RequestTranslationForSelection();
        _ = RefreshActivePlayerAsync();
    }

    private void OnOfflineRefreshTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!HasActiveOfflineDownload)
        {
            _offlineRefreshTimer?.Stop();
        }
        else
        {
            RefreshOfflineFileStatusCache();
        }
    }

    private void OnDownloaderRowsChanged(object? sender, EventArgs e)
    {
        Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().TryEnqueue(RefreshOfflineFileStatusCache);
    }

    // W08 H12: 8-line byte formatter duplicated from
    // windows/.../SearchResultRow.cs:131-141 (Ponytail: no shared utility).
    // W10.19: private -> internal so the Cards-mode page helpers can
    // format the card's size / speed lines without a third copy.
    internal static string FormatBytes(long bytes)
    {
        if (!((double)bytes >= 1073741824.0))
        {
            if (!((double)bytes >= 1048576.0))
            {
                if (!((double)bytes >= 1024.0))
                {
                    return $"{bytes} B";
                }
                return $"{(double)bytes / 1024.0:F1} KB";
            }
            return $"{(double)bytes / 1048576.0:F1} MB";
        }
        return $"{(double)bytes / 1073741824.0:F2} GB";
    }

    // W10.19: per-row metadata lookup for the Cards template. Reads the
    // already-populated _metadataCache only (same source the detail pane
    // uses at SelectedPosterUrl/SelectedSummary above); never triggers a
    // fetch. Returns null when the torrent has no cached metadata so the
    // card can collapse the metadata-dependent rows. Hash-keyed because
    // x:Bind function arguments inside a DataTemplate can only be
    // properties of the data item, not the item itself.
    public LibraryMetadata? GetMetadataForHash(string hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return null;
        }
        LibraryMetadata? value;
        return _metadataCache.TryGetValue(hash.ToLowerInvariant(), out value) ? value : null;
    }

    // W10.19: per-torrent "any playable file completed" check for the
    // card's downloaded indicator, mirroring Swift
    // `isTorrentDownloaded` (LibraryViewModel+OfflineDownload.swift:89-91).
    // Reads the existing per-file offline cache only.
    public bool IsTorrentDownloaded(string hash)
    {
        string hash2 = hash;
        if (string.IsNullOrEmpty(hash2))
        {
            return false;
        }
        NativeTorrent? nativeTorrent = Torrents.FirstOrDefault((NativeTorrent t) => string.Equals(t.Hash, hash2, StringComparison.OrdinalIgnoreCase));
        if (nativeTorrent is null)
        {
            return false;
        }
        foreach (TorrentFile playableFile in nativeTorrent.PlayableFiles)
        {
            string? offlineCompletedPath = GetOfflineCompletedPath(hash2, playableFile.Id);
            if (!string.IsNullOrEmpty(offlineCompletedPath) && CompletedFileIsValid(offlineCompletedPath, playableFile.Length))
            {
                return true;
            }
        }
        return false;
    }

    public bool IsFileDownloaded(string torrentHash, int fileId, long expectedLength)
    {
        string? offlineCompletedPath = GetOfflineCompletedPath(torrentHash, fileId);
        return !string.IsNullOrEmpty(offlineCompletedPath) && CompletedFileIsValid(offlineCompletedPath, expectedLength);
    }

    private static bool CompletedFileIsValid(string path, long expectedLength)
    {
        return CompletedDownloadFile.IsValid(path, expectedLength);
    }

    // W10.19 review-fix #1: resw loader for the four card labels. Same
    // pattern as LibraryPage.LoadFooterFormat — Microsoft.Windows
    // .ApplicationModel.Resources.ResourceLoader never throws for a
    // missing key (returns null) so the fallback is the only thing the
    // UI ever sees today. Surfacing the label fallbacks on the VM
    // means the cards stay legible even when MRT resolution regresses
    // (the same defensive pattern LibraryPage.xaml:1276-1295 already
    // documents for "Files").
    private static string LoadString(string key, string fallback)
        => Localization.Loc.Get(key, fallback);

    // W10.19 review-fix #1: shared metadata + offline-status lookup for
    // CardViewModel. Reads the already-populated _metadataCache and
    // _offlineStatusByFile; never triggers a metadata fetch. Caller
    // supplies the lower-cased hash (matches _metadataCache keying at
    // LibraryViewModel.cs:466 and _offlineStatusByFile at :1493).
    internal void GetMetadataAndOfflineState(NativeTorrent torrent, string hashLower, out LibraryMetadata? metadata, out bool isDownloaded)
    {
        metadata = (_metadataCache.TryGetValue(hashLower, out LibraryMetadata? value) ? value : null);
        isDownloaded = false;
        if (string.IsNullOrEmpty(torrent.Hash))
        {
            return;
        }
        foreach (TorrentFile playableFile in torrent.PlayableFiles)
        {
            string? offlineCompletedPath = GetOfflineCompletedPath(hashLower, playableFile.Id);
            if (!string.IsNullOrEmpty(offlineCompletedPath) && CompletedFileIsValid(offlineCompletedPath, playableFile.Length))
            {
                isDownloaded = true;
                break;
            }
        }
    }

    // W12: overview translation helpers (macOS LocalizedOverviewText.swift).
    // Translation is policy-gated (automatic + Russian UI + OMDb/AniList +
    // non-Russian source), read from the SHA-256 JSON cache first, and
    // otherwise fetched from MyMemory in the background. The cached text is
    // keyed to the source summary so a metadata refresh re-translates.
    internal bool TryGetTranslatedSummary(
        LibraryMetadata? metadata,
        string hashLower,
        out string translated,
        out string label)
    {
        translated = string.Empty;
        label = string.Empty;
        if (_overviewTranslationMode != OverviewTranslationMode.Automatic || metadata is null) return false;
        string summary = metadata.Summary ?? string.Empty;
        if (string.IsNullOrWhiteSpace(summary)) return false;
        if (!_translatedSummaries.TryGetValue(hashLower, out var entry)) return false;
        if (!string.Equals(entry.Source, summary, StringComparison.Ordinal)) return false;
        translated = entry.Translation;
        label = FormatTranslationLabel(metadata.MetadataProvider);
        return !string.IsNullOrWhiteSpace(translated);
    }

    private static string FormatTranslationLabel(MetadataProvider? provider)
    {
        string name = provider switch
        {
            MetadataProvider.Tmdb => "TMDB",
            MetadataProvider.Omdb => "OMDb",
            MetadataProvider.Kinopoisk => "КиноПоиск",
            MetadataProvider.Anilist => "AniList",
            _ => "Metadata",
        };
        return Localization.Loc.Format(
            "LibraryPage.Overview.TranslatedBy",
            "{0} · Переведено MyMemory",
            name);
    }

    public void OverviewTranslationModeChanged(OverviewTranslationMode mode)
    {
        _overviewTranslationMode = mode;
        OnPropertyChanged(nameof(SelectedTranslatedSummary));
        OnPropertyChanged(nameof(HasTranslatedSummary));
        OnPropertyChanged(nameof(ShowSourceSummary));
        OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
        foreach (CardViewModel card in Cards) card.Rebuild();
        RequestTranslationForSelection();
    }

    private OverviewTranslationMode LoadOverviewTranslationMode()
    {
        try
        {
            return TorrServe.Windows.Settings.MetadataSettings
                .GetOverviewTranslationModeAsync(_appSettingsStore)
                .AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            return TorrServe.Windows.Settings.MetadataSettings.DefaultOverviewTranslationMode;
        }
    }

    private void RequestTranslationForSelection()
    {
        _ = RequestTranslationForSelectionAsync();
    }

    private async Task RequestTranslationForSelectionAsync()
    {
        if (_disposed || _selectedTorrent is null) return;
        string hash = (_selectedTorrent.Hash ?? string.Empty).ToLowerInvariant();
        if (hash.Length == 0 || !_metadataCache.TryGetValue(hash, out LibraryMetadata? metadata)) return;
        string summary = metadata.Summary ?? string.Empty;
        MetadataProvider? provider = metadata.MetadataProvider;
        if (provider is null) return;
        if (!OverviewTranslationPolicy.ShouldTranslate(
                summary, provider, Localization.Loc.Language, _overviewTranslationMode))
        {
            return;
        }
        if (_translatedSummaries.TryGetValue(hash, out var existing)
            && string.Equals(existing.Source, summary, StringComparison.Ordinal))
        {
            return;
        }
        string mediaId = metadata.MetadataProviderId ?? string.Empty;
        string requestKey = $"{hash}|{provider.Value}|{mediaId}|{summary}";
        if (!_translationRequests.TryAdd(requestKey, 0)) return;
        try
        {
            string? cached = await _overviewTranslationCache
                .GetAsync(provider.Value, mediaId, summary, "ru", _shutdownCts.Token)
                .ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                ApplyTranslation(hash, summary, cached!);
                return;
            }
            if (!OverviewTranslationPolicy.ShouldTranslate(
                    summary, provider, Localization.Loc.Language, _overviewTranslationMode))
            {
                return;
            }
            string? translated = await _overviewTranslator
                .TranslateAsync(summary, _shutdownCts.Token)
                .ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(translated) || _disposed) return;
            if (_overviewTranslationMode != OverviewTranslationMode.Automatic) return;
            await _overviewTranslationCache
                .SaveAsync(provider.Value, mediaId, summary, translated!, "ru", _shutdownCts.Token)
                .ConfigureAwait(true);
            ApplyTranslation(hash, summary, translated!);
        }
        catch (OperationCanceledException)
        {
            // Shutdown cancelled the request.
        }
        catch (Exception ex)
        {
            // Translation is best-effort: a failure leaves the source overview.
            Debug.WriteLine($"[LibraryViewModel] overview translation failed provider={provider} error={ex.GetType().Name}");
        }
        finally
        {
            _translationRequests.TryRemove(requestKey, out _);
        }
    }

    private void ApplyTranslation(string hash, string source, string translation)
    {
        if (_disposed) return;
        _translatedSummaries[hash] = (source, translation);
        if (string.Equals(_selectedTorrent?.Hash?.ToLowerInvariant(), hash, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(SelectedTranslatedSummary));
            OnPropertyChanged(nameof(HasTranslatedSummary));
            OnPropertyChanged(nameof(ShowSourceSummary));
            OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
        }
        foreach (CardViewModel card in Cards)
        {
            if (string.Equals((card.Hash ?? string.Empty).ToLowerInvariant(), hash, StringComparison.Ordinal))
            {
                card.Rebuild();
                break;
            }
        }
    }

    // W10.19 review-fix #1: rebuild the Cards projection in lock-step
    // with FilteredTorrents so the two list views stay consistent. Old
    // cards are cleared and replaced with freshly-built instances; this
    // matches ApplyServerSnapshotAsync's "replace snapshot atomically"
    // pattern (LibraryViewModel.cs:670-672). Cheap (no network) and
    // only called when a card-bearing mode is visible — guarded by the
    // caller when needed (today the Cards visibility binding keeps the
    // collection out of the realised tree until the user picks the
    // mode, but the projection still has to be live for selection
    // sync).
    private void RebuildCards()
    {
        Cards.Clear();
        foreach (NativeTorrent filteredTorrent in FilteredTorrents)
        {
            CardViewModel cardViewModel = new CardViewModel(this, filteredTorrent);
            filteredTorrent.DisplayPoster = cardViewModel.PosterUrl ?? "";
            filteredTorrent.IsDownloaded = cardViewModel.DownloadedVisible;
            filteredTorrent.PosterCardWidth = _posterCardWidth;
            Cards.Add(cardViewModel);
        }
    }

    // W10.19 review-fix #1: refresh every existing card in place. Called
    // when the metadata cache populates from disk (ApplyServerSnapshotAsync
    // finishes the LoadAllAsync await) so titles/summaries/dates that
    // arrived after the initial projection still reach the UI. Cheaper
    // than rebuild+reset because the selection survives.
    private void RefreshExistingCards()
    {
        foreach (CardViewModel card in Cards)
        {
            card.Rebuild();
            card.Torrent.DisplayPoster = card.PosterUrl ?? "";
            card.Torrent.IsDownloaded = card.DownloadedVisible;
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default(CancellationToken))
    {
        if (_isRefreshing)
        {
            return;
        }
        IsRefreshing = true;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        try
        {
            await ApplyServerSnapshotAsync(await _client.ListTorrentsAsync(token).ConfigureAwait(true), token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex3)
        {
            Exception ex = ex3;
            IsServerUnreachable = true;
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    public async Task AddMagnetAsync(CancellationToken ct = default(CancellationToken))
    {
        string value = MagnetInput.Trim();
        if (!value.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = LoadString("LibraryViewModel.Validation.MagnetPrefix", "The link must start with magnet:?");
            return;
        }
        IsAdding = true;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        try
        {
            NativeTorrent torrent = await _client.AddMagnetAsync(value, "", "", "", token).ConfigureAwait(true);
            MagnetInput = "";
            await RefreshImmediatelyAsync(torrent.Hash, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex3)
        {
            Exception ex = ex3;
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsAdding = false;
        }
    }

    public async Task AddTorrentFileAsync(Stream torrentStream, string fileName, CancellationToken ct = default(CancellationToken))
    {
        // SP-02: VM-level guard mirroring macOS addTorrentFiles
        // (LibraryViewModel.swift:279). Activation can hand us any file name;
        // reject before the upload reaches TorrServer.
        if (!string.Equals(Path.GetExtension(fileName), ".torrent", StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = LoadString("LibraryViewModel.Validation.TorrentExtension", "Only .torrent files can be added.");
            return;
        }
        IsAdding = true;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        try
        {
            string? addedHash = (await _client.UploadTorrentAsync(torrentStream, fileName, "", "", "", token).ConfigureAwait(true)).FirstOrDefault()?.Hash;
            await RefreshImmediatelyAsync(addedHash, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex3)
        {
            Exception ex = ex3;
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsAdding = false;
        }
    }

    public async Task RemoveAsync(IReadOnlyList<NativeTorrent> torrents, CancellationToken ct = default(CancellationToken))
    {
        if (torrents.Count == 0 || _isRemoving)
        {
            return;
        }
        IsRemoving = true;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        try
        {
            foreach (NativeTorrent torrent in torrents)
            {
                await _client.RemoveTorrentAsync(torrent.Hash, token).ConfigureAwait(true);
            }
            await RefreshImmediatelyAsync(null, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex3)
        {
            Exception ex = ex3;
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsRemoving = false;
        }
    }

    public async Task RefreshImmediatelyAsync(string? selectingHash, CancellationToken ct)
    {
        string? selectingHash2 = selectingHash;
        await ApplyServerSnapshotAsync(await _client.ListTorrentsAsync(ct).ConfigureAwait(true), ct).ConfigureAwait(true);
        if (selectingHash2 != null)
        {
            SelectedTorrent = FilteredTorrents.FirstOrDefault((NativeTorrent t) => string.Equals(t.Hash, selectingHash2, StringComparison.OrdinalIgnoreCase));
        }
    }

    // W09.2: called by SettingsViewModel.SaveTmdbKeyAsync when the user
    // saves a new TMDB key. Clears the per-provider retry-after entries
    // for the supplied provider so the next snapshot can resolve metadata
    // immediately instead of waiting out the 15-minute backoff window.
    // W09.2 only registers TmdbClient, so the provider arg is effectively
    // always Tmdb; the generic shape lets W09.x add OMDb/Kinopoisk.
    public void ClearRetryAfterForProvider(MetadataProvider provider)
    {
        foreach (string key in _retryAfter.Keys.ToArray())
        {
            if (_retryAfter.TryGetValue(key, out var value) && (value.Provider == provider || value.Provider == MetadataProvider.None))
            {
                _retryAfter.TryRemove(key, out var _);
            }
        }
    }

    private async Task ApplyServerSnapshotAsync(IReadOnlyList<NativeTorrent> values, CancellationToken ct)
    {
        IsServerUnreachable = false;
        ErrorMessage = null;

        // The snapshot replaces every NativeTorrent instance. Capture the
        // selected hash BEFORE the clear: clearing Torrents makes the TwoWay
        // ListView.SelectedItem binding write null into SelectedTorrent, so
        // _selectedTorrent is already gone by the time the restore step below
        // could read it (confirmed with a temporary setter/snapshot trace -
        // "setter -> null" lands between Torrents.Clear() and ApplyFilter()).
        string? previousHash = _selectedTorrent?.Hash;

        // Replace snapshot atomically.
        Torrents.Clear();
        foreach (NativeTorrent item in values)
        {
            Torrents.Add(item);
        }
        ApplyFilter();

        // Preserve the user's selection across the snapshot by hash.
        // Without this, the TwoWay ListView.SelectedItem binding resets
        // to null when Torrents is cleared, and the master-detail
        // detail pane blanks until the user re-clicks the row.
        NativeTorrent? match = ((previousHash == null) ? null : FilteredTorrents.FirstOrDefault((NativeTorrent t) => string.Equals(t.Hash, previousHash, StringComparison.OrdinalIgnoreCase)));
        if (match is not null)
        {
            if (!ReferenceEquals(match, _selectedTorrent))
            {
                _selectedTorrent = match;
                OnPropertyChanged(nameof(SelectedTorrent));
                OnPropertyChanged(nameof(SelectedCard));
                OnPropertyChanged(nameof(SelectedPosterUrl));
                OnPropertyChanged(nameof(SelectedBackdropUrl));
                OnPropertyChanged(nameof(SelectedSummary));
                OnPropertyChanged(nameof(ShowSourceSummary));
                OnPropertyChanged(nameof(SelectedTranslatedSummary));
                OnPropertyChanged(nameof(HasTranslatedSummary));
                OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
                OnPropertyChanged(nameof(SelectedTitleText));
                OnPropertyChanged(nameof(SelectedSubtitleText));
                OnPropertyChanged(nameof(SelectedFiles));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectedSizeText));
                OnPropertyChanged(nameof(SelectedSeedersText));
                OnPropertyChanged(nameof(SelectedPeersText));
                OnPropertyChanged(nameof(SelectedStatusText));
                OnPropertyChanged(nameof(SelectedOriginalTitleText));
                OnPropertyChanged(nameof(HasOriginalTitle));
                OnPropertyChanged(nameof(SelectedFactsText));
                OnPropertyChanged(nameof(HasFacts));
                OnPropertyChanged(nameof(SelectedGenresText));
                OnPropertyChanged(nameof(HasGenres));
                OnPropertyChanged(nameof(HasMetadataProvider));
                OnPropertyChanged(nameof(SelectedMetadataProviderText));
                OnPropertyChanged(nameof(SelectedMetadataChipGlyph));
                OnPropertyChanged(nameof(SelectedStatusKind));
                OnPropertyChanged(nameof(SelectedIsActive));
                OnPropertyChanged(nameof(SelectedDownloadSpeedText));
                OnPropertyChanged(nameof(HasFiles));
                OnPropertyChanged(nameof(HasPoster));
                OnPropertyChanged(nameof(HasSummary));
            }
        }
        else if (FilteredTorrents.Count > 0)
        {
            _selectedTorrent = FilteredTorrents[0];
            OnPropertyChanged(nameof(SelectedTorrent));
            OnPropertyChanged(nameof(SelectedCard));
            OnPropertyChanged(nameof(SelectedPosterUrl));
            OnPropertyChanged(nameof(SelectedBackdropUrl));
            OnPropertyChanged(nameof(SelectedSummary));
            OnPropertyChanged(nameof(ShowSourceSummary));
            OnPropertyChanged(nameof(SelectedTranslatedSummary));
            OnPropertyChanged(nameof(HasTranslatedSummary));
            OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
            OnPropertyChanged(nameof(SelectedTitleText));
            OnPropertyChanged(nameof(SelectedSubtitleText));
            OnPropertyChanged(nameof(SelectedFiles));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectedSizeText));
            OnPropertyChanged(nameof(SelectedSeedersText));
            OnPropertyChanged(nameof(SelectedPeersText));
            OnPropertyChanged(nameof(SelectedStatusText));
            OnPropertyChanged(nameof(SelectedOriginalTitleText));
            OnPropertyChanged(nameof(HasOriginalTitle));
            OnPropertyChanged(nameof(SelectedFactsText));
            OnPropertyChanged(nameof(HasFacts));
            OnPropertyChanged(nameof(SelectedGenresText));
            OnPropertyChanged(nameof(HasGenres));
            OnPropertyChanged(nameof(HasMetadataProvider));
            OnPropertyChanged(nameof(SelectedMetadataProviderText));
            OnPropertyChanged(nameof(SelectedMetadataChipGlyph));
            OnPropertyChanged(nameof(SelectedStatusKind));
            OnPropertyChanged(nameof(SelectedIsActive));
            OnPropertyChanged(nameof(SelectedDownloadSpeedText));
            OnPropertyChanged(nameof(HasFiles));
            OnPropertyChanged(nameof(HasPoster));
            OnPropertyChanged(nameof(HasSummary));
        }
        IReadOnlyDictionary<string, LibraryMetadata> allMetadata = await _metadataStore.LoadAllAsync(ct).ConfigureAwait(true);
        _metadataCache.Clear();
        foreach (KeyValuePair<string, LibraryMetadata> kv in allMetadata)
        {
            _metadataCache[kv.Key] = kv.Value;
        }
        string? selectedHash = _selectedTorrent?.Hash?.ToLowerInvariant();
        if (selectedHash != null && allMetadata.TryGetValue(selectedHash, out LibraryMetadata? loaded) && (!string.IsNullOrWhiteSpace(loaded.PosterUrl) || !string.IsNullOrWhiteSpace(loaded.Summary)))
        {
            OnPropertyChanged(nameof(SelectedPosterUrl));
            OnPropertyChanged(nameof(SelectedBackdropUrl));
            OnPropertyChanged(nameof(SelectedSummary));
            OnPropertyChanged(nameof(ShowSourceSummary));
            OnPropertyChanged(nameof(SelectedTranslatedSummary));
            OnPropertyChanged(nameof(HasTranslatedSummary));
            OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
            OnPropertyChanged(nameof(HasPoster));
            OnPropertyChanged(nameof(HasSummary));
            OnPropertyChanged(nameof(SelectedOriginalTitleText));
            OnPropertyChanged(nameof(HasOriginalTitle));
            OnPropertyChanged(nameof(SelectedFactsText));
            OnPropertyChanged(nameof(HasFacts));
            OnPropertyChanged(nameof(SelectedGenresText));
            OnPropertyChanged(nameof(HasGenres));
            OnPropertyChanged(nameof(HasMetadataProvider));
            OnPropertyChanged(nameof(SelectedMetadataProviderText));
            OnPropertyChanged(nameof(SelectedMetadataChipGlyph));
            RequestTranslationForSelection();
        }
        RefreshExistingCards();
        if (!_resolver.HasConfiguredProviders)
        {
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        CancellationToken linkedCt = linked.Token;
        string currentLanguage = await MetadataSettings.GetLanguageAsync(_appSettingsStore, linkedCt).ConfigureAwait(true);
        HashSet<MetadataProvider> acceptedProviders = await BuildAcceptedProvidersAsync(linkedCt).ConfigureAwait(true);
        _cachedMetadataLanguage = currentLanguage;
        foreach (NativeTorrent torrent in values)
        {
            string hash = torrent.Hash.ToLowerInvariant();
            if (string.IsNullOrEmpty(hash))
            {
                continue;
            }
            bool upToDate = false;
            if (!_refreshHashes.ContainsKey(hash) && _metadataCache.TryGetValue(hash, out LibraryMetadata? cached))
            {
                MetadataProvider? cachedProvider = cached.MetadataProvider;
                if (cachedProvider.HasValue
                    && acceptedProviders.Contains(cachedProvider.GetValueOrDefault())
                    && cached.MetadataProviderId != null)
                {
                    upToDate = cached.MetadataLanguage == MetadataLanguageCodeFor(cachedProvider.GetValueOrDefault(), currentLanguage);
                }
            }
            if (!upToDate)
            {
                _ = ResolveMetadataAsync(torrent, forceRefresh: false, linkedCt);
            }
        }
        _refreshHashes.Clear();
    }

    // W09.5-r1: build the accepted-provider set for the skip predicate
    // without going through the full BuildProviderOrderAsync (which also
    // wires the language into per-provider tuples and reads API keys).
    // Mirrors the `acceptedProviders` Set construction at
    // LibraryViewModel.swift:431.
    private async Task<HashSet<MetadataProvider>> BuildAcceptedProvidersAsync(CancellationToken ct)
    {
        return new HashSet<MetadataProvider>(await BuildSelectedProvidersAsync(ct).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<MetadataProvider>> BuildSelectedProvidersAsync(CancellationToken ct)
    {
        List<MetadataProvider> selected = new List<MetadataProvider>(4);
        IReadOnlyList<MetadataProvider> providers = await MetadataSettings.GetResolutionProvidersAsync(_appSettingsStore, ct).ConfigureAwait(false);
        if (providers.Count == 0)
        {
            return selected;
        }
        bool aniListEnabled = await MetadataSettings.GetAniListEnabledAsync(_appSettingsStore, ct).ConfigureAwait(false);
        if (aniListEnabled)
        {
            selected.Add(MetadataProvider.Anilist);
        }
        foreach (MetadataProvider provider in providers)
        {
            MetadataProviderConfiguration? config = await _metadataConfiguration.GetConfigurationAsync(provider, ct).ConfigureAwait(false);
            if (config is not null && !string.IsNullOrWhiteSpace(config.ApiKey))
            {
                selected.Add(provider);
            }
        }
        return selected;
    }

    // W09.5-r1: per-snapshot per-provider language code. Mirrors Swift's
    // `metadataLanguageCode(for:)` at LibraryViewModel.swift:421-425.
    // omdb is always en-US; every other provider follows the user choice.
    private static string MetadataLanguageCodeFor(MetadataProvider provider, string language)
    {
        return (provider == MetadataProvider.Omdb) ? "en-US" : language;
    }

    private async Task ResolveMetadataAsync(NativeTorrent torrent, bool forceRefresh, CancellationToken ct)
    {
        string hash = torrent.Hash.ToLowerInvariant();
        if (string.IsNullOrEmpty(hash) || (!forceRefresh && _retryAfter.TryGetValue(hash, out var entry) && entry.ExpiresAt > _utcNow()))
        {
            return;
        }
        Task sentinel = Task.CompletedTask;
        if (!_resolutionTasks.TryAdd(hash, sentinel))
        {
            return;
        }
        IReadOnlyList<string> candidates = BuildCandidates(torrent);
        int revisionAtStart = _metadataConfigurationGate.CurrentRevision;
        Task task = ResolveAndPersistAsync(torrent, hash, candidates, forceRefresh, revisionAtStart, ct);
        _resolutionTasks[hash] = task;
        try
        {
            await task.ConfigureAwait(true);
        }
        finally
        {
            _resolutionTasks.TryRemove(new KeyValuePair<string, Task>(hash, task));
        }
    }

    private async Task ResolveAndPersistAsync(NativeTorrent torrent, string hash, IReadOnlyList<string> candidates, bool forceRefresh, int revisionAtStart, CancellationToken ct)
    {
        IReadOnlyList<(MetadataProvider Provider, string Language)> providersToResolve;
        try
        {
            providersToResolve = await BuildProviderOrderAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex3)
        {
            Exception ex = ex3;
            Debug.WriteLine($"[LibraryViewModel] BuildProviderOrderAsync failed for hash {hash}: {ex.GetType().Name}: {ex.Message}");
            if (!ct.IsCancellationRequested)
            {
                _retryAfter[hash] = new RetryAfterEntry(hash, MetadataProvider.None, _utcNow().AddMinutes(15.0));
            }
            return;
        }
        if (providersToResolve.Count == 0)
        {
            return;
        }
        bool providerWasUnavailable = false;
        MetadataProvider lastUnavailableProvider = MetadataProvider.None;
        foreach (var (provider, language) in providersToResolve)
        {
            ct.ThrowIfCancellationRequested();
            MetadataResolutionResult outcome;
            try
            {
                outcome = await _resolver.ResolveAsync(candidates, provider, language, forceRefresh, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                outcome = new MetadataResolutionResult(MetadataResolutionStatus.Unavailable);
            }
            if (ct.IsCancellationRequested || _metadataConfigurationGate.CurrentRevision != revisionAtStart)
            {
                return;
            }
            switch (outcome.Status)
            {
            case MetadataResolutionStatus.Resolved:
                await PersistResolvedAsync(torrent, hash, outcome.Value!, language, revisionAtStart, ct).ConfigureAwait(true);
                return;
            case MetadataResolutionStatus.Unavailable:
                providerWasUnavailable = true;
                lastUnavailableProvider = provider;
                break;
            }
        }
        if (!ct.IsCancellationRequested)
        {
            DateTimeOffset backoff = (providerWasUnavailable ? _utcNow().AddMinutes(15.0) : _utcNow().AddHours(24.0));
            _retryAfter[hash] = new RetryAfterEntry(hash, lastUnavailableProvider, backoff);
        }
    }

    // W09.5: build the fan-out provider list in the Swift order. AniList
    // goes first when its toggle is on (no API key required). The remaining
    // key-requiring providers follow in the lookup order used by Swift's
    // MetadataProvider.lookupOrderProviders (omdb, kinopoisk, tmdb). Each
    // provider is filtered through IMetadataConfigurationProvider to drop
    // ones the user hasn't configured yet — parity with Swift's isConfigured
    // filter at MetadataSettingsStore.swift:239-242. AniList is always
    // treated as configured (requiresAPIKey == false) when its toggle is on;
    // when the toggle is off, AniList is omitted from the list entirely.
    private async Task<IReadOnlyList<(MetadataProvider Provider, string Language)>> BuildProviderOrderAsync(CancellationToken ct)
    {
        _cachedMetadataLanguage = await MetadataSettings.GetLanguageAsync(_appSettingsStore, ct).ConfigureAwait(false);
        IReadOnlyList<MetadataProvider> selected = await BuildSelectedProvidersAsync(ct).ConfigureAwait(false);
        List<(MetadataProvider, string)> order = new List<(MetadataProvider, string)>(selected.Count);
        foreach (MetadataProvider provider in selected)
        {
            order.Add((provider, MetadataLanguageCode(provider)));
        }
        return order;
    }

    // Swift parity: OMDb always returns en-US regardless of the user's
    // language preference (LibraryViewModel.swift:421-425). All other
    // providers follow the metadata language preference persisted in
    // MetadataSettings (en-US or ru-RU today). AniList still gets the
    // user language string — the AniList client ignores it but Swift
    // passes it through.
    private string MetadataLanguageCode(MetadataProvider provider)
    {
        return (provider == MetadataProvider.Omdb) ? "en-US" : _cachedMetadataLanguage;
    }

    // W09.5-r1: Swift parity for `restartMetadataResolution`
    // (LibraryViewModel.swift:218-234) and `metadataConfigurationChanged`
    // (LibraryViewModel.swift:214-216). Called from SettingsViewModel
    // after a metadata preference change. The default-arg shape mirrors
    // Swift's single overload with optional `affectedProvider`.
    //
    //   * Language / AniList toggle change: `MetadataConfigurationChanged()`
    //     with no arg — every persisted card is re-marked for refresh.
    //   * API key Save / Clear: `MetadataConfigurationChanged(affectedProvider: provider)`
    //     — only cards sourced from that provider (or cards with no
    //     provider yet) are re-marked, mirroring Swift line 226-232.
    //
    // In-flight tasks started under the OLD settings will observe
    // `_metadataConfigurationGate.CurrentRevision != capturedRevision` on
    // their next post-await guard and discard their result without
    // persisting it.
    public void MetadataConfigurationChanged(MetadataProvider? affectedProvider = null)
    {
        _metadataConfigurationGate.BumpRevision();
        if (!affectedProvider.HasValue)
        {
            _retryAfter.Clear();
        }
        else
        {
            ClearRetryAfterForProvider(affectedProvider.Value);
        }
        _resolutionTasks.Clear();
        foreach (KeyValuePair<string, LibraryMetadata> item in _metadataCache)
        {
            MetadataProvider? metadataProvider = item.Value.MetadataProvider;
            if (!affectedProvider.HasValue || !metadataProvider.HasValue || metadataProvider == affectedProvider)
            {
                _refreshHashes.TryAdd(item.Key, 0);
            }
        }
        foreach (NativeTorrent torrent in Torrents)
        {
            string? text = torrent.Hash?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(text))
            {
                LibraryMetadata? value;
                MetadataProvider? metadataProvider2 = (_metadataCache.TryGetValue(text, out value) ? value.MetadataProvider : null);
                if (!affectedProvider.HasValue || !metadataProvider2.HasValue || metadataProvider2 == affectedProvider)
                {
                    _refreshHashes.TryAdd(text, 0);
                }
            }
        }
        DispatchRefreshForMarkedHashes();
    }

    // W09.5-r1: fan-out dispatch mirror of Swift's
    // `resolveMetadataIfNeeded(for: torrents)` at line 233, called from
    // MetadataConfigurationChanged. Uses ShutdownToken as the cancellation
    // surface so the Tasks respect VM disposal.
    private void DispatchRefreshForMarkedHashes()
    {
        if (_disposed)
        {
            return;
        }
        CancellationToken token = _shutdownCts.Token;
        foreach (NativeTorrent torrent in Torrents)
        {
            string? text = torrent.Hash?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(text) && _refreshHashes.ContainsKey(text))
            {
                _ = ResolveMetadataAsync(torrent, forceRefresh: false, token);
            }
        }
    }

    private async Task PersistResolvedAsync(NativeTorrent torrent, string hash, ResolvedMediaMetadata resolved, string language, int revisionAtStart, CancellationToken ct)
    {
        _ = resolved.Metadata;
        IReadOnlyDictionary<string, LibraryMetadata> existing = await _metadataStore.LoadAllAsync(ct).ConfigureAwait(true);
        if (_metadataConfigurationGate.CurrentRevision != revisionAtStart)
        {
            return;
        }
        LibraryMetadata? i;
        LibraryMetadata current = (existing.TryGetValue(hash, out i) ? i : new LibraryMetadata(torrent.DisplayTitle, "", "", ""));
        LibraryMetadata merged = current.Merge(resolved, language);
        if (ct.IsCancellationRequested)
        {
            return;
        }
        await _metadataStore.SaveAsync(hash, merged, revisionAtStart, () => _metadataConfigurationGate.CurrentRevision, _metadataConfigurationGate, ct).ConfigureAwait(true);
        if (ct.IsCancellationRequested || _metadataConfigurationGate.CurrentRevision != revisionAtStart)
        {
            return;
        }
        _metadataCache[hash] = merged;
        string? loweredHash = _selectedTorrent?.Hash?.ToLowerInvariant();
        if (loweredHash == hash)
        {
            OnPropertyChanged(nameof(SelectedPosterUrl));
            OnPropertyChanged(nameof(SelectedBackdropUrl));
            OnPropertyChanged(nameof(SelectedSummary));
            OnPropertyChanged(nameof(ShowSourceSummary));
            OnPropertyChanged(nameof(SelectedTranslatedSummary));
            OnPropertyChanged(nameof(HasTranslatedSummary));
            OnPropertyChanged(nameof(SelectedSummaryTranslationLabel));
            OnPropertyChanged(nameof(HasPoster));
            OnPropertyChanged(nameof(HasSummary));
            OnPropertyChanged(nameof(SelectedOriginalTitleText));
            OnPropertyChanged(nameof(HasOriginalTitle));
            OnPropertyChanged(nameof(SelectedFactsText));
            OnPropertyChanged(nameof(HasFacts));
            OnPropertyChanged(nameof(SelectedGenresText));
            OnPropertyChanged(nameof(HasGenres));
            OnPropertyChanged(nameof(HasMetadataProvider));
            OnPropertyChanged(nameof(SelectedMetadataProviderText));
            OnPropertyChanged(nameof(SelectedMetadataChipGlyph));
            RequestTranslationForSelection();
        }
        _retryAfter.TryRemove(hash, out var _);
        _refreshHashes.TryRemove(hash, out var _);
        foreach (CardViewModel card in Cards)
        {
            if (string.Equals(card.Torrent?.Hash, hash, StringComparison.OrdinalIgnoreCase))
            {
                card.Rebuild();
                break;
            }
        }
    }

    /// <summary>
    /// Build the title candidates fed to <see cref="MetadataResolver"/>,
    /// matching Swift <c>LibraryViewModel.metadataCandidates(for:)</c>
    /// at lines 528-545 of <c>LibraryViewModel.swift</c>: largest
    /// playable file's display name, then torrent display title, then
    /// torrent name, deduplicated case-insensitively.
    /// </summary>
    private static IReadOnlyList<string> BuildCandidates(NativeTorrent torrent)
    {
        List<string> list = new List<string>();
        TorrentFile? torrentFile = torrent.PlayableFiles.MaxBy((TorrentFile f) => f.Length);
        if (torrentFile is not null)
        {
            list.Add(torrentFile.DisplayName);
        }
        list.Add(torrent.DisplayTitle);
        if (!string.IsNullOrEmpty(torrent.Name))
        {
            list.Add(torrent.Name);
        }
        HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> list2 = new List<string>(list.Count);
        foreach (string item in list)
        {
            if (!string.IsNullOrEmpty(item) && hashSet.Add(item))
            {
                list2.Add(item);
            }
        }
        return list2;
    }

    public void SetPosterCardWidth(double width)
    {
        if (width <= 0.0 || Math.Abs(width - _posterCardWidth) < 0.5)
        {
            return;
        }
        _posterCardWidth = width;
        foreach (NativeTorrent torrent in Torrents)
        {
            torrent.PosterCardWidth = width;
        }
    }

    private void ApplyFilter()
    {
        string query = (_searchText ?? string.Empty).Trim();
        FilteredTorrents.Clear();
        foreach (NativeTorrent torrent in Torrents)
        {
            if (MatchesSearch(torrent, query))
            {
                FilteredTorrents.Add(torrent);
            }
        }
        OnPropertyChanged(nameof(ShowsEmpty));
        OnPropertyChanged(nameof(ShowsServerUnavailableOverlay));
        RebuildCards();
    }

    public void DismissError()
    {
        ErrorMessage = null;
    }

    /// <summary>
    /// Reports an error to the user via the existing <see cref="ErrorMessage"/>
    /// surface. Used by the page's <c>async void</c> event handlers to
    /// funnel exceptions that escape the VM's internal try/catch (e.g.
    /// picker initialization failures, dispatcher-thread crashes)
    /// without propagating to the WinUI dispatcher and tearing down
    /// the process.
    /// </summary>
    public void ReportError(string message)
    {
        ErrorMessage = message;
    }

    public Task<PlaybackOutcome> PlayFileAsync(TorrentFile file, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent? selectedTorrent = _selectedTorrent;
        return (selectedTorrent is not null) ? PlayFileAsync(selectedTorrent, file, cancellationToken) : Task.FromResult(PlaybackOutcome.Failed);
    }

    // A-NEW-02 / SP-21: prefer a completed, valid local offline file over the
    // TorrServer stream, mirroring macOS LibraryViewModel+Playback.swift:45-48
    // (completedDestination ?? streamURL). Falls back to the stream URI on any
    // missing/invalid/unsupported local file.
    private Uri? ResolvePlaybackUri(NativeTorrent torrent, TorrentFile file)
    {
        string? completedPath = GetOfflineCompletedPath(torrent.Hash, file.Id);
        if (!string.IsNullOrEmpty(completedPath)
            && CompletedFileIsValid(completedPath, file.Length)
            && ExplicitPathVideoPlayerLauncher.IsSupportedLocalFile(completedPath))
        {
            try
            {
                return new Uri(completedPath);
            }
            catch (UriFormatException)
            {
            }
            catch (ArgumentException)
            {
            }
        }
        return _client.GetStreamUri(torrent, file);
    }

    public async Task<PlaybackOutcome> PlayFileAsync(NativeTorrent torrent, TorrentFile file, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent torrent2 = torrent;
        TorrentFile file2 = file;
        if (torrent2 is null || file2 is null)
        {
            return PlaybackOutcome.Failed;
        }
        if (cancellationToken.IsCancellationRequested || _shutdownCts.IsCancellationRequested)
        {
            return PlaybackOutcome.Cancelled;
        }
        Uri? uri = ResolvePlaybackUri(torrent2, file2);
        if (uri is null)
        {
            return PlaybackOutcome.Failed;
        }
        if (!uri.IsFile)
        {
            _ = Task.Run(async delegate
            {
                try
                {
                    await _client.PreloadAsync(torrent2.Hash, file2.Id, _shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex2)
                {
                    Exception ex = ex2;
                    Debug.WriteLine("[Library] preload failed: " + ex.Message);
                }
            }, _shutdownCts.Token);
        }
        return await _playerLauncher.LaunchAsync(uri, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// W10.22 integration: same as <see cref="PlayFileAsync(NativeTorrent, TorrentFile, CancellationToken)"/>
    /// but launches with an explicit player path, bypassing the user-picked
    /// default. Used by the context-menu "Open in another player" submenu so
    /// the one-shot choice does not overwrite the stored default. Returns
    /// <see cref="PlaybackOutcome.Failed"/> when the torrent has no
    /// playable file (UI gates the menu item, but the VM still defends
    /// against a stale call).
    /// </summary>
    public async Task<PlaybackOutcome> PlayFileWithPlayerAsync(NativeTorrent torrent, TorrentFile file, string playerPath, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent torrent2 = torrent;
        TorrentFile file2 = file;
        if (torrent2 is null || file2 is null)
        {
            return PlaybackOutcome.Failed;
        }
        if (string.IsNullOrWhiteSpace(playerPath))
        {
            return PlaybackOutcome.NoHandler;
        }
        if (cancellationToken.IsCancellationRequested || _shutdownCts.IsCancellationRequested)
        {
            return PlaybackOutcome.Cancelled;
        }
        Uri? uri = ResolvePlaybackUri(torrent2, file2);
        if (uri is null)
        {
            return PlaybackOutcome.Failed;
        }
        if (!uri.IsFile)
        {
            _ = Task.Run(async delegate
            {
                try
                {
                    await _client.PreloadAsync(torrent2.Hash, file2.Id, _shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex2)
                {
                    Exception ex = ex2;
                    Debug.WriteLine("[Library] preload failed: " + ex.Message);
                }
            }, _shutdownCts.Token);
        }
        return await _playerLauncher.LaunchWithPlayerAsync(uri, playerPath, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// PM-063: launch a generated M3U playlist (full or from furthest viewed)
    /// in an explicitly chosen playlist-capable player. The one-shot player
    /// choice never mutates the stored default. Missing/unsupported players
    /// surface a clear localized message instead of launching anything.
    /// </summary>
    public async Task<PlaybackOutcome> LaunchPlaylistAsync(
        NativeTorrent torrent,
        PlaylistMode mode,
        string playerPath,
        CancellationToken cancellationToken = default)
    {
        if (torrent is null) return PlaybackOutcome.Failed;
        if (torrent.PlayableFiles.Count == 0)
        {
            ReportError(Localization.Loc.Get(
                "LibraryViewModel.Playlist.NoPlayableFile",
                "Cannot build playlist: no playable file in this torrent."));
            return PlaybackOutcome.Failed;
        }
        if (string.IsNullOrWhiteSpace(playerPath) || !File.Exists(playerPath))
        {
            ReportError(Localization.Loc.Get(
                "LibraryViewModel.Playlist.NoPlayer",
                "The selected playlist player is unavailable. Pick a playlist-capable player in Settings -> Playback."));
            return PlaybackOutcome.NoHandler;
        }
        if (!KnownPlayers.IsPlaylistCapablePath(playerPath))
        {
            ReportError(Localization.Loc.Get(
                "LibraryViewModel.Playlist.UnsupportedPlayer",
                "This player cannot open M3U playlists. Choose MPC-BE, MPC-HC, VLC, PotPlayer, or SMPlayer."));
            return PlaybackOutcome.Failed;
        }
        if (cancellationToken.IsCancellationRequested || _shutdownCts.IsCancellationRequested)
        {
            return PlaybackOutcome.Cancelled;
        }

        PlaybackOutcome outcome;
        try
        {
            outcome = await _playlistLauncher.LaunchAsync(torrent, mode, playerPath, cancellationToken).ConfigureAwait(true);
        }
        catch (PlaylistBuildException ex)
        {
            ReportError(Localization.Loc.Format(
                "LibraryViewModel.Playlist.BuildFailed",
                "Could not build playlist: {0}",
                ex.Message));
            return PlaybackOutcome.Failed;
        }
        catch (OperationCanceledException)
        {
            return PlaybackOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[Library] playlist launch failed: " + ex.GetType().Name);
            ReportError(Localization.Loc.Get(
                "LibraryViewModel.Playlist.Failed",
                "The playlist could not be opened in the selected player."));
            return PlaybackOutcome.Failed;
        }

        switch (outcome)
        {
            case PlaybackOutcome.Launched:
                break;
            case PlaybackOutcome.NoHandler:
                ReportError(Localization.Loc.Get(
                    "LibraryViewModel.Playlist.NoPlayer",
                    "The selected playlist player is unavailable. Pick a playlist-capable player in Settings -> Playback."));
                break;
            case PlaybackOutcome.Cancelled:
                break;
            default:
                ReportError(Localization.Loc.Get(
                    "LibraryViewModel.Playlist.Failed",
                    "The playlist could not be opened in the selected player."));
                break;
        }
        return outcome;
    }

    /// <summary>
    /// W10.22 integration: copy the stream URL of the first playable file
    /// of <paramref name="torrent"/> to the Windows clipboard. Mirrors
    /// macOS <c>LibraryViewModel.copyStreamURL(for:)</c> at
    /// <c>Sources/Features/Library/ViewModels/LibraryViewModel+Playback.swift:102</c>.
    /// Returns false (and surfaces a StatusText message) when the torrent
    /// has no playable file so the UI gating remains defensive.
    /// </summary>
    public bool CopyStreamURL(NativeTorrent torrent)
    {
        if (torrent is null)
        {
            return false;
        }
        TorrentFile? torrentFile = torrent.PlayableFiles.FirstOrDefault();
        if (torrentFile is null)
        {
            ReportError(Localization.Loc.Get("LibraryViewModel.Stream.NoPlayableFile", "Cannot copy stream URL: no playable file in this torrent."));
            return false;
        }
        Uri? streamUri = _client.GetStreamUri(torrent, torrentFile);
        if (streamUri is null)
        {
            ReportError(Localization.Loc.Get("LibraryViewModel.Stream.NoUri", "Cannot copy stream URL: stream URI is unavailable."));
            return false;
        }
        try
        {
            DataPackage dataPackage = new DataPackage();
            dataPackage.SetText(streamUri.ToString());
            Clipboard.SetContent(dataPackage);
            ReportError(Localization.Loc.Format("LibraryViewModel.Stream.Copied", "Copied stream URL: {0}", streamUri));
            return true;
        }
        catch (Exception ex)
        {
            ReportError(Localization.Loc.Format("LibraryViewModel.Stream.CopyFailed", "Copy stream URL failed: {0}", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// W10.22 integration: open the original source URL from the cached
    /// metadata for <paramref name="torrent"/> in the user's default
    /// browser. Returns false when no metadata URL is known so the
    /// context-menu item can stay disabled. Mirrors macOS
    /// <c>LibraryViewModel.openSource(for:)</c> at
    /// <c>Sources/Features/Library/ViewModels/LibraryViewModel.swift:360</c>.
    /// </summary>
    public bool OpenSource(NativeTorrent torrent)
    {
        if (torrent is null)
        {
            return false;
        }
        string? text = GetMetadataForHash(torrent.Hash)?.SourceUrl;
        if (string.IsNullOrWhiteSpace(text))
        {
            ReportError(Localization.Loc.Get("LibraryViewModel.Open.NoSourceUrl", "No source URL is available for this torrent."));
            return false;
        }
        try
        {
            Uri uri = new Uri(text);
            _ = Launcher.LaunchUriAsync(uri);
            return true;
        }
        catch (Exception ex)
        {
            ReportError(Localization.Loc.Format("LibraryViewModel.Open.SourceFailed", "Open source failed: {0}", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// W10.22 integration: predicate backing the "Open source" context-menu
    /// item. True when the metadata store has a non-empty SourceUrl for
    /// the torrent, so the XAML can hide the entry on cards that have
    /// never been resolved.
    /// </summary>
    public bool HasSourceURL(NativeTorrent torrent)
    {
        if (torrent is null)
        {
            return false;
        }
        return !string.IsNullOrWhiteSpace(GetMetadataForHash(torrent.Hash)?.SourceUrl);
    }

    /// <summary>
    /// W10.22 integration: force a metadata re-resolution for a single
    /// torrent from the context menu. Mirrors macOS
    /// <c>LibraryViewModel.refreshMetadata(for:)</c> at
    /// <c>Sources/Features/Library/ViewModels/LibraryViewModel.swift:373</c>.
    /// Intentional difference: macOS re-fetches the torrent record from
    /// the server first; on Windows the periodic snapshot already does
    /// that, so here we only bypass the retry-after backoff and the
    /// persisted-card skip predicate via <c>forceRefresh: true</c>.
    /// </summary>
    public void RefreshMetadata(NativeTorrent torrent)
    {
        if (torrent is not null)
        {
            if (!_resolver.HasConfiguredProviders)
            {
                ReportError(Localization.Loc.Get("LibraryViewModel.Metadata.NotConfigured", "Metadata providers are not configured. Add an API key in Settings to refresh metadata."));
            }
            else
            {
                _ = ResolveMetadataAsync(torrent, forceRefresh: true, _shutdownCts.Token);
            }
        }
    }

    /// <summary>
    /// W06.2: enqueue an offline download for a single file. The
    /// destination path is <c>%LOCALAPPDATA%\TorrServe NT\TorrServer\Library\Downloads\&lt;hash&gt;\&lt;id&gt;_&lt;name&gt;</c>
    /// so multiple files from the same torrent land in one folder. The
    /// caller's CancellationToken is linked with the VM shutdown token so
    /// navigation away / process exit cancels the in-flight enqueue. The
    /// per-row UI badge on the Library page is static-text for now
    /// ("Queued" placeholder, W07+ will bind it to the coordinator row);
    /// the visible confirmation that the click was received is the
    /// <see cref="HasDownloadQueuedHint"/> InfoBar surfaced at the bottom
    /// of the left column.
    /// </summary>
    public async Task EnqueueOfflineDownloadAsync(TorrentFile file, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent? torrent = _selectedTorrent;
        if (torrent is null || file is null)
        {
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        Uri? sourceUri = _client.GetStreamUri(torrent, file);
        if (sourceUri is null)
        {
            ReportError(Localization.Loc.Get("LibraryViewModel.Download.StartFailed.NoStreamUri", "Failed to start download: stream URI is unavailable for the selected file."));
            return;
        }
        string destinationDir = AppServices.GetDownloadsDirectory(torrent.Hash, _appSettingsStore);
        string? configuredRoot = OfflineDownloadSettings.GetConfiguredRoot(_appSettingsStore);
        if (configuredRoot != null)
        {
            bool rootExists;
            try
            {
                rootExists = Directory.Exists(configuredRoot);
            }
            catch (Exception ex4)
            {
                Exception ex2 = ex4;
                ReportError(Localization.Loc.Format(
                    "LibraryViewModel.Download.StartFailed.FolderInvalid",
                    "Failed to start download: the configured downloads folder path is invalid.\n\nPath: {0}\n\n{1}\n\nOpen Settings → Downloads to choose a different folder, or click Reset to use the default location.",
                    configuredRoot, ex2.Message));
                return;
            }
            if (!rootExists)
            {
                ReportError(Localization.Loc.Format(
                    "LibraryViewModel.Download.StartFailed.FolderMissing",
                    "Failed to start download: the configured downloads folder does not exist.\n\nPath: {0}\n\nOpen Settings → Downloads to choose a different folder, or click Reset to use the default location.",
                    configuredRoot));
                return;
            }
        }
        try
        {
            Directory.CreateDirectory(destinationDir);
        }
        catch (Exception ex3)
        {
            ReportError(Localization.Loc.Format("LibraryViewModel.Download.StartFailed.CannotCreate", "Failed to start download: cannot create {0}: {1}", destinationDir, ex3.Message));
            return;
        }
        // F-02: one Windows-safe helper for the destination component; the
        // {file.Id}_ prefix is kept (ParseFileIdFromDestination depends on it).
        // N-01: the coordinator resolves a " (2)" suffix when this preferred
        // path is already taken on disk or by another live request.
        string destinationPath = Path.Combine(destinationDir, SafeFileName.BuildFileName(file.Id, file.DisplayName));
        string hashKey = torrent.Hash?.ToLowerInvariant() ?? string.Empty;
        _metadataCache.TryGetValue(hashKey, out LibraryMetadata? mediaMeta);
        OfflineDownloadRequest request = new OfflineDownloadRequest(sourceUri, destinationPath, file.Length, new OfflineMediaInfo(torrent.Hash?.ToLowerInvariant() ?? file.Id.ToString(CultureInfo.InvariantCulture), mediaMeta?.Title ?? torrent.DisplayTitle ?? file.DisplayName, mediaMeta?.PosterUrl, IsSeries: false, torrent.Hash), TorrentFilePath: file.Path);
        try
        {
            await _downloader.EnqueueAsync(request, token).ConfigureAwait(true);
            RefreshOfflineFileStatusCache();
        }
        catch (Exception ex)
        {
            ReportError(Localization.Loc.Format("LibraryViewModel.Download.StartFailed.Generic", "Failed to start download: {0}", ex.Message));
        }
    }

    public async Task CancelOfflineDownloadAsync(TorrentFile file, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent? torrent = _selectedTorrent;
        if (torrent is null || file is null)
        {
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        string destinationPath = ResolveOfflineDestinationPath(torrent, file);
        try
        {
            await _downloader.CancelAsync(destinationPath, token).ConfigureAwait(true);
            RefreshOfflineFileStatusCache();
        }
        catch (Exception ex2)
        {
            Exception ex = ex2;
            ReportError(Localization.Loc.Format("LibraryViewModel.Download.CancelFailed", "Failed to cancel download: {0}", ex.Message));
        }
    }

    public async Task<bool> RemoveOfflineDownloadAsync(TorrentFile file, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent? torrent = _selectedTorrent;
        if (torrent is null || file is null)
        {
            return false;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        string destinationPath = ResolveOfflineDestinationPath(torrent, file);
        try
        {
            await _downloader.RemoveAsync(destinationPath, token).ConfigureAwait(true);
            return true;
        }
        catch (Exception ex2)
        {
            Exception ex = ex2;
            ReportError(Localization.Loc.Format("LibraryViewModel.Download.RemoveFailed", "Failed to remove downloaded file: {0}", ex.Message));
            Debug.WriteLine($"[LibraryViewModel] RemoveOfflineDownloadAsync failed for {destinationPath}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public async Task PauseOfflineDownloadAsync(TorrentFile file, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent? torrent = _selectedTorrent;
        if (torrent is null || file is null)
        {
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        string destinationPath = ResolveOfflineDestinationPath(torrent, file);
        try
        {
            await _downloader.PauseAsync(destinationPath, token).ConfigureAwait(true);
            RefreshOfflineFileStatusCache();
        }
        catch (Exception ex2)
        {
            Exception ex = ex2;
            ReportError(Localization.Loc.Format("LibraryViewModel.Download.PauseFailed", "Failed to pause download: {0}", ex.Message));
            Debug.WriteLine($"[LibraryViewModel] PauseOfflineDownloadAsync failed for {destinationPath}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public async Task ResumeOfflineDownloadAsync(TorrentFile file, CancellationToken cancellationToken = default(CancellationToken))
    {
        NativeTorrent? torrent = _selectedTorrent;
        if (torrent is null || file is null)
        {
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        CancellationToken token = linked.Token;
        string destinationPath = ResolveOfflineDestinationPath(torrent, file);
        try
        {
            await _downloader.ResumeAsync(destinationPath, token).ConfigureAwait(true);
            RefreshOfflineFileStatusCache();
        }
        catch (Exception ex2)
        {
            Exception ex = ex2;
            ReportError(Localization.Loc.Format("LibraryViewModel.Download.ResumeFailed", "Failed to resume download: {0}", ex.Message));
            Debug.WriteLine($"[LibraryViewModel] ResumeOfflineDownloadAsync failed for {destinationPath}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // F-02: preferred (sanitized) destination for a file in the selected torrent.
    private string BuildOfflineDestinationPath(NativeTorrent torrent, TorrentFile file)
        => Path.Combine(
            AppServices.GetDownloadsDirectory(torrent.Hash, _appSettingsStore),
            SafeFileName.BuildFileName(file.Id, file.DisplayName));

    /// <summary>
    /// F-02 / N-01: destination recorded by the coordinator for this file.
    /// Enqueue may have chosen a " (2)"-suffixed destination when the
    /// preferred name was already on disk; the last matching snapshot is the
    /// one <see cref="RefreshOfflineFileStatusCache"/> shows for this file.
    /// Falls back to the sanitized preferred path when no row exists.
    /// </summary>
    private string ResolveOfflineDestinationPath(NativeTorrent torrent, TorrentFile file)
    {
        var hash = torrent.Hash ?? string.Empty;
        var snapshots = _downloader.GetCurrentSnapshots();
        for (var i = snapshots.Count - 1; i >= 0; i--)
        {
            var request = snapshots[i].Request;
            if (request is null || ParseFileIdFromDestination(request.DestinationPath) != file.Id) continue;
            if (!string.Equals(request.Media?.TorrentHash ?? string.Empty, hash, StringComparison.OrdinalIgnoreCase)) continue;
            return request.DestinationPath;
        }
        return BuildOfflineDestinationPath(torrent, file);
    }

    public void StartOfflineRefreshTimer()
    {
        _offlineRefreshTimer?.Start();
    }

    public void StartStatsRefreshTimer()
    {
        if (_disposed)
        {
            return;
        }
        if (_statsRefreshTimer is null)
        {
            Microsoft.UI.Dispatching.DispatcherQueue forCurrentThread = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (forCurrentThread is null)
            {
                return;
            }
            _statsRefreshTimer = forCurrentThread.CreateTimer();
            _statsRefreshTimer.Interval = StatsRefreshInterval;
            _statsRefreshTimer.Tick += OnStatsRefreshTick;
        }
        if (!_statsRefreshTimer.IsRunning)
        {
            _statsRefreshTimer.Start();
        }
    }

    public void StopStatsRefreshTimer()
    {
        _statsRefreshTimer?.Stop();
    }

    private void OnStatsRefreshTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (!_disposed && !_shutdownCts.IsCancellationRequested && !_statsTickInFlight && !_isRefreshing && !_isAdding && !_isRemoving)
        {
            _statsTickInFlight = true;
            _ = RefreshLiveStatsAsync(_shutdownCts.Token);
        }
    }

    private async Task RefreshLiveStatsAsync(CancellationToken ct)
    {
        try
        {
            IReadOnlyList<NativeTorrent> values = await _client.ListTorrentsAsync(ct).ConfigureAwait(true);
            if (!_disposed && !_isRefreshing)
            {
                ApplyLiveStats(values);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex3)
        {
            Exception ex = ex3;
            Debug.WriteLine("[LibraryViewModel] live stats refresh failed: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            _statsTickInFlight = false;
        }
    }

    private void ApplyLiveStats(IReadOnlyList<NativeTorrent> values)
    {
        Dictionary<string, NativeTorrent> dictionary = new Dictionary<string, NativeTorrent>(StringComparer.OrdinalIgnoreCase);
        foreach (NativeTorrent value2 in values)
        {
            if (!string.IsNullOrEmpty(value2.Hash))
            {
                dictionary[value2.Hash] = value2;
            }
        }
        bool flag = false;
        bool flag2 = false;
        bool flag3 = false;
        foreach (NativeTorrent torrent in Torrents)
        {
            if (dictionary.TryGetValue(torrent.Hash, out var value) && ApplyLiveFields(torrent, value))
            {
                flag = true;
                if (ReferenceEquals(torrent, _selectedTorrent))
                {
                    flag3 = true;
                }
            }
        }
        HashSet<string> hashSet = new HashSet<string>(Torrents.Select((NativeTorrent t) => t.Hash), StringComparer.OrdinalIgnoreCase);
        string query = (_searchText ?? string.Empty).Trim();
        foreach (NativeTorrent value3 in values)
        {
            if (!string.IsNullOrEmpty(value3.Hash) && hashSet.Add(value3.Hash))
            {
                Torrents.Add(value3);
                value3.PosterCardWidth = _posterCardWidth;
                if (MatchesSearch(value3, query))
                {
                    FilteredTorrents.Add(value3);
                }
                flag = true;
                flag2 = true;
            }
        }
        for (int num = Torrents.Count - 1; num >= 0; num--)
        {
            NativeTorrent? nativeTorrent = Torrents[num];
            if (!dictionary.ContainsKey(nativeTorrent.Hash))
            {
                Torrents.RemoveAt(num);
                FilteredTorrents.Remove(nativeTorrent);
                flag = true;
                flag2 = true;
            }
        }
        if (flag)
        {
            if (flag2)
            {
                OnPropertyChanged(nameof(ShowsEmpty));
                OnPropertyChanged(nameof(ShowsServerUnavailableOverlay));
            }
            if (flag3)
            {
                OnPropertyChanged(nameof(SelectedSubtitleText));
                OnPropertyChanged(nameof(SelectedSizeText));
                OnPropertyChanged(nameof(SelectedSeedersText));
                OnPropertyChanged(nameof(SelectedPeersText));
                OnPropertyChanged(nameof(SelectedStatusText));
                OnPropertyChanged(nameof(SelectedStatusKind));
                OnPropertyChanged(nameof(SelectedIsActive));
                OnPropertyChanged(nameof(SelectedDownloadSpeedText));
            }
            RefreshExistingCards();
        }
    }

    private static bool ApplyLiveFields(NativeTorrent target, NativeTorrent source)
    {
        if (target.Stat == source.Stat && !(target.StatString != source.StatString) && target.LoadedSize == source.LoadedSize && target.TorrentSize == source.TorrentSize && target.PreloadedBytes == source.PreloadedBytes && target.PreloadSize == source.PreloadSize && target.DownloadSpeed == source.DownloadSpeed && target.UploadSpeed == source.UploadSpeed && target.TotalPeers == source.TotalPeers && target.ActivePeers == source.ActivePeers && target.ConnectedSeeders == source.ConnectedSeeders)
        {
            return false;
        }
        target.Stat = source.Stat;
        target.StatString = source.StatString;
        target.LoadedSize = source.LoadedSize;
        target.TorrentSize = source.TorrentSize;
        target.PreloadedBytes = source.PreloadedBytes;
        target.PreloadSize = source.PreloadSize;
        target.DownloadSpeed = source.DownloadSpeed;
        target.UploadSpeed = source.UploadSpeed;
        target.TotalPeers = source.TotalPeers;
        target.ActivePeers = source.ActivePeers;
        target.ConnectedSeeders = source.ConnectedSeeders;
        return true;
    }

    private static bool MatchesSearch(NativeTorrent torrent, string query)
    {
        return query.Length == 0 || torrent.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) || torrent.Category.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns the offline-download status for the given file, or null
    /// when the file is not currently tracked by the coordinator. The
    /// Library page binds its per-row badge Visibility / Text to this.
    /// </summary>
    public OfflineDownloadStatus? GetOfflineStatus(string torrentHash, int fileId)
    {
        if (string.IsNullOrEmpty(torrentHash))
        {
            return null;
        }
        string key = $"{torrentHash.ToLowerInvariant()}::{fileId}";
        OfflineDownloadStatus value;
        return _offlineStatusByFile.TryGetValue(key, out value) ? new OfflineDownloadStatus?(value) : null;
    }

    public OfflineDownloadProgress? GetOfflineProgress(string torrentHash, int fileId)
    {
        string torrentHash2 = torrentHash;
        if (string.IsNullOrEmpty(torrentHash2))
        {
            return null;
        }
        string key = $"{torrentHash2.ToLowerInvariant()}::{fileId}";
        if (_offlineProgressByFile.TryGetValue(key, out OfflineDownloadProgress? value))
        {
            return value;
        }
        return _downloader.GetCurrentSnapshots().FirstOrDefault((OfflineDownloadSnapshot s) => string.Equals(s.Request?.Media?.TorrentHash, torrentHash2, StringComparison.OrdinalIgnoreCase) && ParseFileIdFromDestination(s.Request?.DestinationPath) == fileId)?.Progress;
    }

    public string? GetOfflineCompletedPath(string torrentHash, int fileId)
    {
        if (string.IsNullOrEmpty(torrentHash))
        {
            return null;
        }
        string key = $"{torrentHash.ToLowerInvariant()}::{fileId}";
        string? value;
        return _offlineCompletedPathByFile.TryGetValue(key, out value) ? value : null;
    }

    private bool SelectedTorrentHasActiveFile()
    {
        if (_selectedTorrent is null)
        {
            return false;
        }
        string hash = _selectedTorrent.Hash;
        if (string.IsNullOrEmpty(hash))
        {
            return false;
        }
        string b = hash.ToLowerInvariant();
        foreach (KeyValuePair<string, OfflineDownloadStatus> item in _offlineStatusByFile)
        {
            if (string.Equals(item.Key.Split("::")[0], b, StringComparison.Ordinal))
            {
                OfflineDownloadStatus value = item.Value;
                if (value is >= OfflineDownloadStatus.Queued and <= OfflineDownloadStatus.Pausing)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Rebuild the per-file status cache from the coordinator's current
    /// snapshots. Called from OnNavigatedTo so the badges always reflect
    /// the live state (handles Cancel / Retry / Remove that happened on
    /// the Offline page while the user was away).
    /// </summary>
    public void RefreshOfflineFileStatusCache()
    {
        IReadOnlyList<OfflineDownloadSnapshot> currentSnapshots = _downloader.GetCurrentSnapshots();
        bool flag = SelectedTorrentHasActiveFile();
        _offlineStatusByFile.Clear();
        _offlineProgressByFile.Clear();
        _offlineCompletedPathByFile.Clear();
        foreach (OfflineDownloadSnapshot item in currentSnapshots)
        {
            string? text = item.Request?.Media?.TorrentHash;
            int? num = ParseFileIdFromDestination(item.Request?.DestinationPath);
            if (!string.IsNullOrEmpty(text) && num.HasValue)
            {
                string key = $"{text.ToLowerInvariant()}::{num.Value}";
                _offlineStatusByFile[key] = item.Status;
                OfflineDownloadProgress? progress = item.Progress;
                if (progress is not null)
                {
                    _offlineProgressByFile[key] = progress;
                }
                _offlineCompletedPathByFile[key] = item.CompletedPath;
            }
        }
        bool flag2 = SelectedTorrentHasActiveFile();
        if (flag && !flag2)
        {
            _lastCompletionShownUtc = _utcNow();
        }
        else if (!flag2)
        {
            _lastCompletionShownUtc = null;
        }
        _offlineFileCacheRevision++;
        OnPropertyChanged(nameof(OfflineFileCacheRevision));
        OnPropertyChanged(nameof(SelectedTorrentAggregateProgressFraction));
        OnPropertyChanged(nameof(SelectedTorrentAggregateProgressText));
        OnPropertyChanged(nameof(HasActiveOfflineDownload));
        RefreshExistingCards();
    }

    private static int? ParseFileIdFromDestination(string? destinationPath)
    {
        if (string.IsNullOrEmpty(destinationPath))
        {
            return null;
        }
        string text = Path.GetFileName(destinationPath);
        if (text.EndsWith(".torrserve-part", StringComparison.OrdinalIgnoreCase))
        {
            text = text.Substring(0, text.Length - ".torrserve-part".Length);
        }
        int num = text.IndexOf('_');
        if (num <= 0)
        {
            return null;
        }
        int result;
        return int.TryParse(text.AsSpan(0, num), out result) ? new int?(result) : null;
    }

    public async Task RefreshActivePlayerAsync(CancellationToken cancellationToken = default(CancellationToken))
    {
        try
        {
            string? mode = await PlayerSettings.GetModeAsync(_appSettingsStore, cancellationToken).ConfigureAwait(true);
            if (PlayerSettings.IsSystemDefault(mode))
            {
                ActivePlayerPath = null;
                ActivePlayerIsFallback = false;
                ActivePlayerDisplayName = LoadString("SettingsPage.Playback.SystemDefault.Text", "System default (Windows)");
            }
            else
            {
                string? path = await PlayerSettings.GetAsync(_appSettingsStore, cancellationToken).ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(path))
                {
                    KnownPlayers.DetectedPlayer? fallback = KnownPlayers.DetectMpcBeFallback();
                    KnownPlayers.DetectedPlayer detected = default(KnownPlayers.DetectedPlayer);
                    int num;
                    if (fallback.HasValue)
                    {
                        detected = fallback.GetValueOrDefault();
                        num = 1;
                    }
                    else
                    {
                        num = 0;
                    }
                    if (num != 0)
                    {
                        await PlayerSettings.SetAsync(_appSettingsStore, detected.Path, cancellationToken).ConfigureAwait(true);
                        path = detected.Path;
                        ActivePlayerIsFallback = true;
                    }
                }
                else
                {
                    ActivePlayerIsFallback = false;
                }
                ActivePlayerPath = path;
                ActivePlayerDisplayName = (string.IsNullOrEmpty(path) ? LoadString("LibraryViewModel.Player.Choose", "Choose player:") : Path.GetFileNameWithoutExtension(path));
            }
        }
        catch
        {
            ActivePlayerPath = null;
            ActivePlayerDisplayName = LoadString("LibraryViewModel.Player.Choose", "Choose player:");
            ActivePlayerIsFallback = false;
        }
        OnPropertyChanged(nameof(ActivePlayerDisplayName));
        OnPropertyChanged(nameof(ActivePlayerPath));
        OnPropertyChanged(nameof(ActivePlayerIsFallback));
        OnPropertyChanged(nameof(HasActivePlayer));
    }

    public async Task SetActivePlayerAsync(string path, CancellationToken cancellationToken = default(CancellationToken))
    {
        // V-15-rf2: Library "Choose another app" uses this path; remember the
        // picked (and any legacy current) executable so it stays listed after
        // the default moves.
        await PlayerSettings.RememberCurrentDefaultAsync(_appSettingsStore, cancellationToken).ConfigureAwait(true);
        await PlayerSettings.RememberCustomPathAsync(_appSettingsStore, path, cancellationToken).ConfigureAwait(true);
        await PlayerSettings.SetModeAsync(_appSettingsStore, PlayerSettings.ModePath, cancellationToken).ConfigureAwait(true);
        await PlayerSettings.SetAsync(_appSettingsStore, path, cancellationToken).ConfigureAwait(true);
        ActivePlayerIsFallback = false;
        ActivePlayerPath = path;
        ActivePlayerDisplayName = Path.GetFileNameWithoutExtension(path);
        OnPropertyChanged(nameof(ActivePlayerDisplayName));
        OnPropertyChanged(nameof(ActivePlayerPath));
        OnPropertyChanged(nameof(ActivePlayerIsFallback));
        OnPropertyChanged(nameof(HasActivePlayer));
    }

    public async Task ClearActivePlayerAsync(CancellationToken cancellationToken = default(CancellationToken))
    {
        try
        {
            // V-15-rf2: keep a legacy custom default in the list so Reset
            // never loses it.
            await PlayerSettings.RememberCurrentDefaultAsync(_appSettingsStore, cancellationToken).ConfigureAwait(true);
            await PlayerSettings.ClearAsync(_appSettingsStore, cancellationToken).ConfigureAwait(true);
            // W09.10: clearing drops the "System default" choice too, so the
            // next Watch returns NoHandler and the Settings hint applies again
            // instead of silently falling back to the shell handler.
            await PlayerSettings.SetModeAsync(_appSettingsStore, PlayerSettings.ModePath, cancellationToken).ConfigureAwait(true);
        }
        catch
        {
        }
        await RefreshActivePlayerAsync(cancellationToken).ConfigureAwait(true);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _statsRefreshTimer?.Stop();
            _statsRefreshTimer = null;
            _offlineRefreshTimer?.Stop();
            if (_downloader != null)
            {
                _downloader.RowsChanged -= OnDownloaderRowsChanged;
            }
            TorrServe.Windows.Settings.SpeedDisplaySettings.Changed -= OnSpeedDisplaySettingsChanged;
            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            _shutdownCts.Dispose();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

internal readonly record struct RetryAfterEntry(string Hash, TorrServe.Core.Models.MetadataProvider Provider, DateTimeOffset ExpiresAt);
