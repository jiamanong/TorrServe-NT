using System;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Persists the user-picked Library display mode (List / Posters / Cards).
/// Mirrors the macOS UserDefaults key "LibraryDisplayMode"
/// (LibraryPreferenceKeys.swift:4, read in LibraryViewModel.swift:65-67 and
/// written by setDisplayMode). Same shape as OfflinePageSettings so the two
/// mode pickers behave identically across restarts.
/// </summary>
public static class LibraryPageSettings
{
    public const string Key = "LibraryDisplayMode";

    public static async ValueTask<TorrServe.Windows.ViewModels.LibraryViewModel.LibraryDisplayMode> GetAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var raw = await store.GetAsync<string>(Key, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw)) return TorrServe.Windows.ViewModels.LibraryViewModel.LibraryDisplayMode.List;
        return Enum.TryParse(raw, ignoreCase: true, out TorrServe.Windows.ViewModels.LibraryViewModel.LibraryDisplayMode mode)
            ? mode
            : TorrServe.Windows.ViewModels.LibraryViewModel.LibraryDisplayMode.List;
    }

    public static ValueTask SetAsync(
        IAppSettingsStore store,
        TorrServe.Windows.ViewModels.LibraryViewModel.LibraryDisplayMode mode,
        CancellationToken cancellationToken = default)
        => store.SetAsync(Key, mode.ToString(), cancellationToken);
}
