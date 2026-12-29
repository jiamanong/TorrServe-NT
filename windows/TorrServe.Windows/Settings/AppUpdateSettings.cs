using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Windows.Storage;
using TorrServe.Windows.Services.AppUpdates;

namespace TorrServe.Windows.Settings;

/// <summary>
/// New settings for PM-006. Only the What's New acknowledgement is persisted;
/// update check is explicit and never nags at startup.
/// </summary>
public static class AppUpdateSettings
{
    public const string WhatsNewAcknowledgedVersionKey = "AppUpdate.WhatsNewAcknowledgedVersion";

    public static ValueTask<string?> GetAcknowledgedVersionAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
        => store.GetAsync<string>(WhatsNewAcknowledgedVersionKey, cancellationToken);

    public static ValueTask SetWhatsNewAcknowledgedVersionAsync(
        IAppSettingsStore store, string version, CancellationToken cancellationToken = default)
        => store.SetAsync(WhatsNewAcknowledgedVersionKey, version, cancellationToken);
}

/// <summary>
/// What's New gating: a record written after a confirmed update is offered
/// once until its version is acknowledged. Release notes are plain text data
/// and are never interpreted as markup or instructions.
/// </summary>
public sealed class AppWhatsNewService
{
    private readonly IAppSettingsStore _store;
    private readonly string _updatesDirectory;

    public AppWhatsNewService(IAppSettingsStore store, string? updatesDirectory = null)
    {
        _store = store;
        _updatesDirectory = updatesDirectory ?? StoragePaths.UpdatesDirectory;
    }

    public AppWhatsNewRecord? GetLatest()
        => AppUpdateStateStore.ReadWhatsNew(_updatesDirectory);

    public AppUpdateLastResult? GetLastApplyResult()
        => AppUpdateStateStore.ReadLastResult(_updatesDirectory);

    public async Task<AppWhatsNewRecord?> GetPendingAsync(CancellationToken cancellationToken = default)
    {
        var record = GetLatest();
        if (record is null || string.IsNullOrWhiteSpace(record.Version)) return null;
        var current = AppSemanticVersion.TryParse(record.Version, out var parsedRecord) ? parsedRecord : null;
        if (current is null) return null;
        var acknowledged = await AppUpdateSettings.GetAcknowledgedVersionAsync(_store, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(acknowledged)
            && AppSemanticVersion.TryParse(acknowledged, out var parsedAck)
            && parsedAck is not null
            && parsedAck.CompareTo(current) >= 0)
            return null;
        return record;
    }

    public Task AcknowledgeAsync(string version, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(version)) return Task.CompletedTask;
        return AppUpdateSettings.SetWhatsNewAcknowledgedVersionAsync(_store, version, cancellationToken).AsTask();
    }
}
