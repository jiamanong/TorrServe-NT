using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// W10.6: persists the user-picked TorrServer executable path used by
/// TorrServerStatusViewModel's lifecycle Start button and
/// TorrServerProcessManager.Start. Matches macOS AppDelegate.swift:13
/// `savedPathKey = "TorrServerExecutablePath"`.
/// </summary>
public static class TorrServerBinarySettings
{
    public const string Key = "TorrServerExecutablePath";

    public static async ValueTask<string?> GetAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => await store.GetAsync<string>(Key, cancellationToken).ConfigureAwait(false);

    public static ValueTask SetAsync(IAppSettingsStore store, string executablePath, CancellationToken cancellationToken = default)
        => store.SetAsync(Key, executablePath, cancellationToken);

    public static ValueTask ClearAsync(IAppSettingsStore store, CancellationToken cancellationToken = default)
        => store.RemoveAsync(Key, cancellationToken);
}
