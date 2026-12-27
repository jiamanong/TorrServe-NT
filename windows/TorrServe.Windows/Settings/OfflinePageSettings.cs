using System;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Persists the user-picked Offline-page display mode (Compact / Posters / Cards).
/// Mirrors macOS UserDefaults key "OfflineLibraryDisplayMode" used by
/// @AppStorage in OfflineDownloadsView.swift:15. S-F.5 ships the three
/// functional modes; rf6 Stream B previously left the picker disabled with
/// a "Скоро в S-F.5" tooltip.
/// </summary>
public static class OfflinePageSettings
{
    public const string Key = "OfflineLibraryDisplayMode";

    public static async ValueTask<TorrServe.Windows.ViewModels.OfflineDisplayMode> GetAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var raw = await store.GetAsync<string>(Key, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw)) return TorrServe.Windows.ViewModels.OfflineDisplayMode.Compact;
        return Enum.TryParse(raw, ignoreCase: true, out TorrServe.Windows.ViewModels.OfflineDisplayMode mode)
            ? mode
            : TorrServe.Windows.ViewModels.OfflineDisplayMode.Compact;
    }

    public static ValueTask SetAsync(
        IAppSettingsStore store,
        TorrServe.Windows.ViewModels.OfflineDisplayMode mode,
        CancellationToken cancellationToken = default)
        => store.SetAsync(Key, mode.ToString(), cancellationToken);
}
