using System.ComponentModel;
using System.Runtime.CompilerServices;
using TorrServe.Core.Models;
using TorrServe.Core.Services;

namespace TorrServe.Windows.Models;

/// <summary>
/// UI-side row wrapping the Core <see cref="TorrentSearchResult"/> with
/// display-formatted fields. W08 keeps this in the view-model layer so
/// the Core model stays transport-only; new W09 columns (category,
/// release date, info hash) extend this row without touching Core.
///
/// The Core record's <see cref="TorrentSearchResult.MagnetUrl"/> is a
/// nullable <see cref="Uri"/>; the UI exposes it as a string so the
/// DataTemplate's x:Bind path is straightforward. Seeders / Peers are
/// passed through; W09 may swap Peers for an explicit Leecher count
/// once the providers that surface leechers (Rutor, Nyaa) are split
/// out from those that do not.
///
/// Originally an immutable record; promoted to a mutable INPC class
/// for the W08 H8 "Added" affordance — the row template needs to react
/// when the matching torrent is added to TorrServer by flipping its
/// Add button into a checkmark + "Added" label. Records cannot do this
/// without a wrapper.
/// </summary>
public sealed class SearchResultRow : INotifyPropertyChanged
{
    public SearchResultRow(
        string title,
        string magnetUrl,
        long size,
        int seeders,
        int peers,
        TorrentSearchProvider? provider,
        string tracker,
        string summary,
        string posterUrl,
        string detailsUrl,
        string year,
        IReadOnlyList<string> categories,
        string infoHash,
        TorrentSearchResult? source = null,
        string sourceName = "")
    {
        Title = title;
        MagnetUrl = magnetUrl;
        Size = size;
        Seeders = seeders;
        Peers = peers;
        Provider = provider;
        Tracker = tracker;
        Summary = summary;
        PosterUrl = posterUrl;
        DetailsUrl = detailsUrl;
        Year = year;
        Categories = categories;
        InfoHash = infoHash;
        Source = source;
        SourceName = sourceName;
    }

    // W12 streaming merge: merge-updated fields are mutable so an
    // existing row can be refreshed in place while later sources land
    // (macOS merges into the results array on every source outcome).
    private string _title = string.Empty;
    public string Title
    {
        get => _title;
        private set
        {
            if (_title == value) return;
            _title = value;
            OnPropertyChanged();
        }
    }

    private string _magnetUrl = string.Empty;
    public string MagnetUrl
    {
        get => _magnetUrl;
        private set
        {
            if (_magnetUrl == value) return;
            _magnetUrl = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HashKey));
        }
    }

    private long _size;
    public long Size
    {
        get => _size;
        private set
        {
            if (_size == value) return;
            _size = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SizeString));
        }
    }

    private int _seeders;
    public int Seeders
    {
        get => _seeders;
        private set
        {
            if (_seeders == value) return;
            _seeders = value;
            OnPropertyChanged();
        }
    }

    private int _peers;
    public int Peers
    {
        get => _peers;
        private set
        {
            if (_peers == value) return;
            _peers = value;
            OnPropertyChanged();
        }
    }

    // B-NEW-02: originating provider of the outcome that produced the row;
    // null for Jackett rows, which carry SourceName instead.
    public TorrentSearchProvider? Provider { get; }
    public string SourceName { get; }
    // SP-11: originating Core result so the add flow can resolve an HTTP-only
    // enclosure through IJackettClient.DownloadAsync.
    public TorrentSearchResult? Source { get; private set; }
    // W08 H11: Tracker (provider-set source name) is carried by the row
    // so the detail pane can render it without re-fetching the Core
    // record. Swift parity: SearchView.swift exposes the same field on
    // its row struct. HasTracker drives a Visibility binding.
    private string _tracker = string.Empty;
    public string Tracker
    {
        get => _tracker;
        private set
        {
            if (_tracker == value) return;
            _tracker = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasTracker));
        }
    }
    public bool HasTracker => !string.IsNullOrEmpty(Tracker);
    // W10.20: extended result fields carried by the row so the row
    // template and the detail pane bind to plain properties. None of
    // these trigger a fetch - the Core record already populated them
    // upstream (TorrentSearchResult.Summary / PosterUrl / DetailsUrl /
    // Year / Categories).
    private string _summary = string.Empty;
    public string Summary
    {
        get => _summary;
        private set
        {
            if (_summary == value) return;
            _summary = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSummary));
        }
    }

    private string _posterUrl = string.Empty;
    public string PosterUrl
    {
        get => _posterUrl;
        private set
        {
            if (_posterUrl == value) return;
            _posterUrl = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasPoster));
        }
    }

    private string _detailsUrl = string.Empty;
    public string DetailsUrl
    {
        get => _detailsUrl;
        private set
        {
            if (_detailsUrl == value) return;
            _detailsUrl = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDetails));
        }
    }

    private string _year = string.Empty;
    public string Year
    {
        get => _year;
        private set
        {
            if (_year == value) return;
            _year = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasYear));
        }
    }

    private IReadOnlyList<string> _categories = Array.Empty<string>();
    public IReadOnlyList<string> Categories
    {
        get => _categories;
        private set
        {
            if (_categories == value) return;
            _categories = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CategoryLine));
        }
    }

    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);
    public bool HasPoster => !string.IsNullOrWhiteSpace(PosterUrl);
    public bool HasDetails => !string.IsNullOrWhiteSpace(DetailsUrl);
    public bool HasYear => !string.IsNullOrWhiteSpace(Year);
    // W10.20-rf1: the row's info hash as TorrServer echoed it back on
    // add. Populated from the ITorrentSearchResult.InfoHash (always
    // 40-char hex for trackers that surface BTIH) or, for Jackett
    // rows whose BTIH is not yet extracted, left empty so the Remove
    // path can fall back to the magnet URL. Drives the detail-pane
    // "Remove from Library" button and the Library-side cross-page
    // state synchronisation.
    private string _infoHash = string.Empty;
    public string InfoHash
    {
        get => _infoHash;
        private set
        {
            if (_infoHash == value) return;
            _infoHash = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HashKey));
        }
    }
    public string CategoryLine
        => Categories is null || Categories.Count == 0
            ? string.Empty
            : string.Join(" / ", Categories);

    public string SizeString => FormatBytes(Size);

    // W08 H11: HashKey is the canonical row identity used for both the
    // AddedRowIDs membership set and the SelectedIsAdding / MarkRowAdded
    // lookups. N-2: HTTP-only rows have no magnet, so fall back to the
    // normalized InfoHash and then to the originating result Id.
    public string HashKey
    {
        get
        {
            if (!string.IsNullOrEmpty(MagnetUrl))
                return TorrentSearchIdentity.RowKey(null, MagnetUrl);
            if (!string.IsNullOrWhiteSpace(InfoHash))
                return TorrentSearchIdentity.NormalizeHash(InfoHash) ?? InfoHash;
            if (!string.IsNullOrWhiteSpace(Source?.Id))
                return Source!.Id;
            return Source?.BestDownloadUrl?.AbsoluteUri ?? Title;
        }
    }

    // SP-12: category forwarded to TorrServer; reuses the Core rule from the
    // originating result (2* -> movie, 5* -> tv, else other).
    public string TorrServerCategory => Source?.TorrServerCategory
        ?? (Categories.Any(category => category.StartsWith('2')) ? "movie"
            : Categories.Any(category => category.StartsWith('5')) ? "tv" : "other");

    private bool _isAdded;
    /// <summary>
    /// True once the matching torrent has been successfully added to
    /// TorrServer in this session. Set by
    /// <see cref="ViewModels.SearchViewModel.AddResultAsync"/>; the row
    /// DataTemplate binds the Add button's content and IsEnabled to this
    /// property.
    /// </summary>
    public bool IsAdded
    {
        get => _isAdded;
        set
        {
            if (_isAdded == value) return;
            _isAdded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCanAdd));
        }
    }

    private bool _isAdding;
    /// <summary>
    /// True while a TorrServer Add is in flight for THIS row's
    /// HashKey. Mirrors SearchViewModel.SelectedIsAdding projection at
    /// the row level so the per-row DataTemplate can show "Adding…"
    /// and disable re-click. Set by AddResultAsync before the await,
    /// cleared in finally. Mutually exclusive with IsAdded in
    /// practice (the global guard prevents the next add until
    /// IsAdding clears, and IsAdded only flips after the await).
    /// </summary>
    public bool IsAdding
    {
        get => _isAdding;
        set
        {
            if (_isAdding == value) return;
            _isAdding = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCanAdd));
        }
    }

    /// <summary>
    /// Composite enable signal: row is addable when neither already
    /// added nor currently adding. Mirrors the detail-pane
    /// SelectedCanAdd at SearchViewModel.cs:252 — single composition
    /// site per row instead of per-binding converter chains.
    /// </summary>
    public bool IsCanAdd => !_isAdded && !_isAdding;

    public static SearchResultRow From(TorrentSearchResult r, TorrentSearchProvider? provider, string sourceName = "")
    {
        var magnet = r.MagnetUrl?.ToString() ?? string.Empty;
        return new SearchResultRow(
            title: r.Title,
            magnetUrl: magnet,
            size: r.Size,
            seeders: r.Seeders,
            peers: r.Peers,
            provider: provider,
            tracker: r.Tracker ?? string.Empty,
            summary: r.Summary ?? string.Empty,
            posterUrl: r.PosterUrl?.ToString() ?? string.Empty,
            detailsUrl: r.DetailsUrl?.ToString() ?? string.Empty,
            year: r.Year ?? string.Empty,
            categories: r.Categories ?? Array.Empty<string>(),
            infoHash: r.InfoHash ?? string.Empty,
            source: r,
            sourceName: sourceName);
    }

    /// <summary>
    /// Refreshes this row from a merged result (same key) without
    /// replacing the row instance, so selection, scroll position and
    /// the per-row IsAdded/IsAdding state survive a later source
    /// landing. Mirrors the per-outcome re-merge in macOS
    /// <c>SearchViewModel.swift:264</c>.
    /// </summary>
    public void Apply(TorrentSearchResult r)
    {
        var previousKey = HashKey;
        Title = r.Title;
        MagnetUrl = r.MagnetUrl?.ToString() ?? string.Empty;
        Size = r.Size;
        Seeders = r.Seeders;
        Peers = r.Peers;
        Tracker = r.Tracker ?? string.Empty;
        Summary = r.Summary ?? string.Empty;
        PosterUrl = r.PosterUrl?.ToString() ?? string.Empty;
        DetailsUrl = r.DetailsUrl?.ToString() ?? string.Empty;
        Year = r.Year ?? string.Empty;
        Categories = r.Categories ?? Array.Empty<string>();
        InfoHash = r.InfoHash ?? string.Empty;
        Source = r;
        if (!string.Equals(previousKey, HashKey, StringComparison.OrdinalIgnoreCase))
            OnPropertyChanged(nameof(HashKey));
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        const long KB = 1024;
        const long MB = KB * 1024;
        const long GB = MB * 1024;
        if (bytes >= GB) return $"{bytes / (double)GB:F1} GB";
        if (bytes >= MB) return $"{bytes / (double)MB:F1} MB";
        if (bytes >= KB) return $"{bytes / (double)KB:F1} KB";
        return $"{bytes} B";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
