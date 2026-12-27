using TorrServe.Core.Models;
using TorrServe.Windows.Localization;

namespace TorrServe.Windows.Models;

/// <summary>
/// Display text and mode predicates for the Search Sources surface.
/// Mirrors macOS <c>Sources/Features/Search/Models/TorrentSearchModels.swift:3-58</c>
/// (<c>TorrentSearchMode.title/detail</c>, <c>TorrentSearchProvider.title/detail</c>).
/// </summary>
public static class SearchSourceDisplay
{
    public static bool UsesTorrentSearch(TorrentSearchMode mode) => mode != TorrentSearchMode.Jackett;

    public static bool UsesJackett(TorrentSearchMode mode) => mode != TorrentSearchMode.TorrentSearch;

    public static string ModeTitle(TorrentSearchMode mode) => mode switch
    {
        TorrentSearchMode.Jackett => Loc.Get("SearchPage.SourcesDialog.Mode.Jackett.Title.Text", "Jackett"),
        TorrentSearchMode.Combined => Loc.Get("SearchPage.SourcesDialog.Mode.Combined.Title.Text", "All Sources"),
        _ => Loc.Get("SearchPage.SourcesDialog.Mode.TorrentSearch.Title.Text", "TorrentSearch"),
    };

    public static string ModeDetail(TorrentSearchMode mode) => mode switch
    {
        TorrentSearchMode.Jackett => Loc.Get("SearchPage.SourcesDialog.Mode.Jackett.Detail.Text",
            "Search the indexers on your Jackett server."),
        TorrentSearchMode.Combined => Loc.Get("SearchPage.SourcesDialog.Mode.Combined.Detail.Text",
            "TorrentSearch and Jackett in one list. Duplicate torrents are merged."),
        _ => Loc.Get("SearchPage.SourcesDialog.Mode.TorrentSearch.Detail.Text",
            "Built-in search across public sources. No server address or API key required."),
    };

    // Brand names stay untranslated (macOS TorrentSearchModels.swift:32-38).
    public static string ProviderTitle(TorrentSearchProvider provider) => provider switch
    {
        TorrentSearchProvider.Knaben => "Knaben",
        TorrentSearchProvider.TorrentsCsv => "TorrentsCSV",
        TorrentSearchProvider.Rutor => "Rutor",
        TorrentSearchProvider.Nyaa => "Nyaa",
        TorrentSearchProvider.Yts => "YTS",
        _ => provider.ToString(),
    };

    public static string ProviderDetail(TorrentSearchProvider provider) => provider switch
    {
        TorrentSearchProvider.Knaben => Loc.Get("SearchPage.SourcesDialog.Provider.Knaben.Detail.Text", "General search across multiple indexes"),
        TorrentSearchProvider.TorrentsCsv => Loc.Get("SearchPage.SourcesDialog.Provider.TorrentsCsv.Detail.Text", "Open torrent catalogue"),
        TorrentSearchProvider.Rutor => Loc.Get("SearchPage.SourcesDialog.Provider.Rutor.Detail.Text", "Russian-language releases"),
        TorrentSearchProvider.Nyaa => Loc.Get("SearchPage.SourcesDialog.Provider.Nyaa.Detail.Text", "Anime and Asian series"),
        TorrentSearchProvider.Yts => Loc.Get("SearchPage.SourcesDialog.Provider.Yts.Detail.Text", "Movies in multiple qualities"),
        _ => string.Empty,
    };
}
