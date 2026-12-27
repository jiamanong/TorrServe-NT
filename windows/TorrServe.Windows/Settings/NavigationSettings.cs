using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Persists the sidebar section visibility toggles from Settings → Interface
/// &amp; Search. Key strings are the macOS UserDefaults keys
/// (AppDelegate.swift:20-21) so a settings file carried over keeps its meaning.
/// <para>
/// Defaults mirror macOS (<c>AppDelegate+Actions.swift:788-789</c>):
/// Search visible, Offline downloads hidden until the user asks for it.
/// </para>
/// </summary>
public static class NavigationSettings
{
    public const string ShowSearchKey = "JackettSearchEnabled";

    public const string ShowOfflineKey = "ShowsOfflineSection";

    public const bool DefaultShowSearch = true;

    public const bool DefaultShowOffline = false;

    public static async ValueTask<bool> GetShowSearchAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<bool?>(ShowSearchKey, cancellationToken).ConfigureAwait(false);
        return value ?? DefaultShowSearch;
    }

    public static ValueTask SetShowSearchAsync(
        IAppSettingsStore store,
        bool visible,
        CancellationToken cancellationToken = default)
        => store.SetAsync(ShowSearchKey, visible, cancellationToken);

    public static async ValueTask<bool> GetShowOfflineAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<bool?>(ShowOfflineKey, cancellationToken).ConfigureAwait(false);
        return value ?? DefaultShowOffline;
    }

    public static ValueTask SetShowOfflineAsync(
        IAppSettingsStore store,
        bool visible,
        CancellationToken cancellationToken = default)
        => store.SetAsync(ShowOfflineKey, visible, cancellationToken);
}
