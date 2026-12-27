using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Persists the General-tab startup preference "Start server when the app
/// opens". Mirrors the macOS UserDefaults key <c>AutoStartServerOnLaunch</c>
/// (AppDelegate.swift:14, consumed in applicationDidFinishLaunching at
/// AppDelegate.swift:198-202). Default is off on both platforms.
/// <para>
/// Launch-at-sign-in deliberately has no key here: on macOS the LaunchAgent
/// plist presence is the state (LaunchAtLoginController.swift), and its
/// Windows counterpart is the HKCU Run entry, so
/// <see cref="TorrServe.Windows.Services.StartupRegistration"/> reads the OS
/// instead of a settings file. Two sources of truth for one toggle would
/// drift after a manual registry edit.
/// </para>
/// </summary>
public static class AppBehaviorSettings
{
    public const string AutoStartServerKey = "AutoStartServerOnLaunch";

    public const bool DefaultAutoStartServer = false;

    public static async ValueTask<bool> GetAutoStartServerAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<bool?>(AutoStartServerKey, cancellationToken).ConfigureAwait(false);
        return value ?? DefaultAutoStartServer;
    }

    public static ValueTask SetAutoStartServerAsync(
        IAppSettingsStore store,
        bool enabled,
        CancellationToken cancellationToken = default)
        => store.SetAsync(AutoStartServerKey, enabled, cancellationToken);
}
