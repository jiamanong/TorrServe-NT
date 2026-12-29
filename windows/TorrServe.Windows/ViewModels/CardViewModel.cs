using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using TorrServe.Core.Models;

namespace TorrServe.Windows.ViewModels;

// W10.19 review-fix #1: type-safe UI projection for the Cards-mode
// DataTemplate. Mirrors macOS `TorrentLargeCard`
// (Sources/Features/Library/Views/LibraryCards.swift:115-234) on the
// DataTemplate surface so x:Bind can use plain property-path bindings
// inside the template — function bindings (`x:Bind Function(...)`) trip
// MarkupCompilePass2 into a LocalAssembly NRE under WinAppSDK 2.6.5
// (WMC9999 + cascading WMC0001 on converters, see W10.19-final.md and
// reports/W10.19-review-fix-1-final.md).
//
// Each card reads from:
//   - the live NativeTorrent instance (DisplayTitle, ResolutionLabel,
//     StatString, DownloadSpeed, TorrentSize, PlayableFiles, PreloadSize /
//     PreloadedBytes)
//   - the persisted LibraryMetadata cache for summary, release date,
//     runtime, rating, poster URL
//   - the offline status cache for the "downloaded" indicator
// All values are pre-computed once per snapshot; the XAML never calls
// back into the VM, so MarkupCompilePass2 has nothing exotic to compile.
//
// The card carries the NativeTorrent reference so the page code-behind
// can resolve the Watch click without re-hashing. Selection and
// navigation stay on the existing ListView.SelectedItem two-way binding
// (FilteredTorrents is the single source of truth; the cards collection
// mirrors it).
public sealed class CardViewModel : INotifyPropertyChanged
{
    private readonly LibraryViewModel _owner;

    public CardViewModel(LibraryViewModel owner, NativeTorrent torrent)
    {
        _owner = owner;
        Torrent = torrent;
        Hash = torrent.Hash;
        Rebuild();
    }

    public NativeTorrent Torrent { get; }
    public string Hash { get; }

    // Equals / GetHashCode so the ListView SelectedItem two-way binding
    // can match a CardViewModel by reference. We compare on the underlying
    // NativeTorrent hash so a card rebuilt after a snapshot refresh still
    // resolves to "the same selection" the user had.
    public override bool Equals(object? obj)
        => obj is CardViewModel other && ReferenceEquals(Torrent, other.Torrent);

    public override int GetHashCode()
        => Hash?.GetHashCode(StringComparison.Ordinal) ?? 0;

    // Poster: prefer inline Poster, fall back to metadata.PosterUrl.
    // Same precedence as LibraryViewModel.SelectedPosterUrl.
    public string? PosterUrl { get; private set; }

    public string Title { get; private set; } = "";
    public string SecondaryLine { get; private set; } = "";

    public bool HasSummary { get; private set; }
    public string Summary { get; private set; } = "";

    // W12: translated overview replaces the source summary while it exists;
    // the label under it names the provider and the translation engine.
    public bool HasTranslatedSummary { get; private set; }
    public string TranslatedSummary { get; private set; } = "";
    public string TranslationLabel { get; private set; } = "";
    public bool ShowSourceSummary { get; private set; }

    public bool HasReleaseDate { get; private set; }
    public string ReleaseDate { get; private set; } = "";

    public bool HasRuntime { get; private set; }
    public string RuntimeText { get; private set; } = "";

    public bool HasRating { get; private set; }
    public string RatingText { get; private set; } = "";

    public string SeedsText { get; private set; } = "";
    public string PeersText { get; private set; } = "";
    public string SpeedText { get; private set; } = "";
    public string SizeText { get; private set; } = "";

    public bool BufferingVisible { get; private set; }
    public double BufferingValue { get; private set; }

    public bool DownloadedVisible { get; private set; }

    public bool ResolutionVisible { get; private set; }
    public string ResolutionLabel { get; private set; } = "";

    public bool WatchEnabled { get; private set; }

    // W10.22 integration: HasSourceURL mirrors LibraryViewModel.HasSourceURL
    // for the card surface. True when the persisted LibraryMetadata has a
    // non-empty SourceUrl, so the context-menu "Open source" item can be
    // disabled (not just hidden) on cards that have never been resolved
    // against a metadata provider.
    public bool HasSourceURL { get; private set; }

    // Refresh every pre-computed field. Called once per card on snapshot
    // refresh; no per-frame recompute. Cheaper than raising per-property
    // INPC because the binding system reads each DP at most once per
    // realised container.
    public void Rebuild()
    {
        var t = Torrent;
        var hashLower = (Hash ?? string.Empty).ToLowerInvariant();
        _owner.GetMetadataAndOfflineState(t, hashLower,
            out var metadata, out var isDownloaded);

        PosterUrl = !string.IsNullOrWhiteSpace(t.Poster) ? t.Poster
            : !string.IsNullOrWhiteSpace(metadata?.PosterUrl) ? metadata.PosterUrl
            : null;

        Title = metadata is { DisplayTitle: { Length: > 0 } dt } ? dt : t.DisplayTitle;
        SecondaryLine = t.SecondaryLine;

        HasSummary = !string.IsNullOrWhiteSpace(metadata?.Summary);
        Summary = HasSummary ? metadata!.Summary : "";
        HasTranslatedSummary = _owner.TryGetTranslatedSummary(
            metadata, hashLower, out var translated, out var translationLabel);
        TranslatedSummary = HasTranslatedSummary ? translated : "";
        TranslationLabel = HasTranslatedSummary ? translationLabel : "";
        ShowSourceSummary = HasSummary && !HasTranslatedSummary;

        HasReleaseDate = !string.IsNullOrWhiteSpace(metadata?.ReleaseDate);
        ReleaseDate = HasReleaseDate ? metadata!.ReleaseDate! : "";

        HasRuntime = metadata?.RuntimeMinutes is > 0;
        RuntimeText = HasRuntime
            ? string.Format(CultureInfo.CurrentCulture, "{0} {1}",
                metadata!.RuntimeMinutes!.Value, _owner.RuntimeUnit)
            : "";

        HasRating = metadata?.Rating is > 0;
        RatingText = HasRating
            ? string.Format(CultureInfo.CurrentCulture, "{0:0.0}",
                metadata!.Rating!.Value)
            : "";

        SeedsText = string.Format(CultureInfo.CurrentCulture, "{0} {1}",
            t.ConnectedSeeders, _owner.SeedsLabel);
        PeersText = string.Format(CultureInfo.CurrentCulture, "{0} {1}",
            Math.Max(t.ActivePeers, t.TotalPeers), _owner.PeersLabel);
        SpeedText = TorrServe.Windows.Settings.SpeedFormatter.Format(
            t.DownloadSpeed, TorrServe.Windows.Settings.SpeedDisplaySettings.Current);
        SizeText = LibraryViewModel.FormatBytes(t.TorrentSize);

        BufferingVisible = t.Stat == 2 && t.PreloadSize > 0;
        BufferingValue = BufferingVisible
            ? Math.Clamp((double)t.PreloadedBytes / t.PreloadSize, 0, 1) * 100
            : 0;

        DownloadedVisible = isDownloaded;

        ResolutionVisible = !string.IsNullOrEmpty(t.ResolutionLabel);
        ResolutionLabel = ResolutionVisible ? t.ResolutionLabel! : "";

        WatchEnabled = t.PlayableFiles.Count > 0;

        HasSourceURL = _owner.HasSourceURL(t);

        RaiseAll();
    }

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(PosterUrl));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SecondaryLine));
        OnPropertyChanged(nameof(HasSummary));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasTranslatedSummary));
        OnPropertyChanged(nameof(TranslatedSummary));
        OnPropertyChanged(nameof(TranslationLabel));
        OnPropertyChanged(nameof(ShowSourceSummary));
        OnPropertyChanged(nameof(HasReleaseDate));
        OnPropertyChanged(nameof(ReleaseDate));
        OnPropertyChanged(nameof(HasRuntime));
        OnPropertyChanged(nameof(RuntimeText));
        OnPropertyChanged(nameof(HasRating));
        OnPropertyChanged(nameof(RatingText));
        OnPropertyChanged(nameof(SeedsText));
        OnPropertyChanged(nameof(PeersText));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(BufferingVisible));
        OnPropertyChanged(nameof(BufferingValue));
        OnPropertyChanged(nameof(DownloadedVisible));
        OnPropertyChanged(nameof(ResolutionVisible));
        OnPropertyChanged(nameof(ResolutionLabel));
        OnPropertyChanged(nameof(WatchEnabled));
        OnPropertyChanged(nameof(HasSourceURL));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
