using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// W09.12: per-event notification switches. The six events mirror macOS
/// <c>AppNotificationEvent</c> (Sources/Core/System/AppNotificationPreferences.swift)
/// in the same order. All event switches and the sound switch default on;
/// the app-wide master switch defaults off (macOS MainWindowModel.swift:112).
/// </summary>
public enum AppNotificationEvent
{
    OfflineDownloadCompleted,
    OfflineDownloadFailed,
    ServerStarted,
    ServerStopped,
    CriticalError,
    TorrServerUpdated,
}

/// <summary>
/// Persists the General-tab notification preferences via <see cref="IAppSettingsStore"/>.
/// The master switch lives in the settings file only: Windows has no API to
/// grant or revoke per-app notification permission for an unpackaged app, so
/// disabling here suppresses delivery in the app and the OS setting stays
/// whatever the user chose in Windows Settings.
/// </summary>
public sealed record AppNotificationPreferences(
    bool Enabled,
    bool PlaysSound,
    bool OfflineDownloadCompleted,
    bool OfflineDownloadFailed,
    bool ServerStarted,
    bool ServerStopped,
    bool CriticalError,
    bool TorrServerUpdated)
{
    public const string EnabledKey = "Notification.Enabled";
    public const string PlaysSoundKey = "Notification.PlaysSound";
    public const string OfflineDownloadCompletedKey = "Notification.OfflineDownloadCompleted";
    public const string OfflineDownloadFailedKey = "Notification.OfflineDownloadFailed";
    public const string ServerStartedKey = "Notification.ServerStarted";
    public const string ServerStoppedKey = "Notification.ServerStopped";
    public const string CriticalErrorKey = "Notification.CriticalError";
    public const string TorrServerUpdatedKey = "Notification.TorrServerUpdated";

    public static AppNotificationPreferences Default { get; } = new(
        Enabled: false,
        PlaysSound: true,
        OfflineDownloadCompleted: true,
        OfflineDownloadFailed: true,
        ServerStarted: true,
        ServerStopped: true,
        CriticalError: true,
        TorrServerUpdated: true);

    public static string KeyFor(AppNotificationEvent @event) => @event switch
    {
        AppNotificationEvent.OfflineDownloadCompleted => OfflineDownloadCompletedKey,
        AppNotificationEvent.OfflineDownloadFailed => OfflineDownloadFailedKey,
        AppNotificationEvent.ServerStarted => ServerStartedKey,
        AppNotificationEvent.ServerStopped => ServerStoppedKey,
        AppNotificationEvent.CriticalError => CriticalErrorKey,
        AppNotificationEvent.TorrServerUpdated => TorrServerUpdatedKey,
        _ => OfflineDownloadCompletedKey,
    };

    public bool IsEnabled(AppNotificationEvent @event) => @event switch
    {
        AppNotificationEvent.OfflineDownloadCompleted => OfflineDownloadCompleted,
        AppNotificationEvent.OfflineDownloadFailed => OfflineDownloadFailed,
        AppNotificationEvent.ServerStarted => ServerStarted,
        AppNotificationEvent.ServerStopped => ServerStopped,
        AppNotificationEvent.CriticalError => CriticalError,
        AppNotificationEvent.TorrServerUpdated => TorrServerUpdated,
        _ => false,
    };

    public static async ValueTask<AppNotificationPreferences> LoadAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var defaults = Default;
        try
        {
            return new AppNotificationPreferences(
                Enabled: await ReadAsync(store, EnabledKey, defaults.Enabled, cancellationToken).ConfigureAwait(false),
                PlaysSound: await ReadAsync(store, PlaysSoundKey, defaults.PlaysSound, cancellationToken).ConfigureAwait(false),
                OfflineDownloadCompleted: await ReadAsync(store, OfflineDownloadCompletedKey, defaults.OfflineDownloadCompleted, cancellationToken).ConfigureAwait(false),
                OfflineDownloadFailed: await ReadAsync(store, OfflineDownloadFailedKey, defaults.OfflineDownloadFailed, cancellationToken).ConfigureAwait(false),
                ServerStarted: await ReadAsync(store, ServerStartedKey, defaults.ServerStarted, cancellationToken).ConfigureAwait(false),
                ServerStopped: await ReadAsync(store, ServerStoppedKey, defaults.ServerStopped, cancellationToken).ConfigureAwait(false),
                CriticalError: await ReadAsync(store, CriticalErrorKey, defaults.CriticalError, cancellationToken).ConfigureAwait(false),
                TorrServerUpdated: await ReadAsync(store, TorrServerUpdatedKey, defaults.TorrServerUpdated, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            return defaults;
        }
    }

    private static async ValueTask<bool> ReadAsync(
        IAppSettingsStore store,
        string key,
        bool fallback,
        CancellationToken cancellationToken)
    {
        var value = await store.GetAsync<bool?>(key, cancellationToken).ConfigureAwait(false);
        return value ?? fallback;
    }
}
