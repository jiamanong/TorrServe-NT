using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Windows.Services.AppUpdates;
using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

public sealed class AppWhatsNewTests
{
    private sealed class FakeSettings : IAppSettingsStore
    {
        public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);

        public ValueTask<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Values.TryGetValue(key, out var value) && value is T typed) return new ValueTask<T?>(typed);
            return new ValueTask<T?>(default(T));
        }

        public ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Values[key] = value;
            return ValueTask.CompletedTask;
        }

        public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Values.Remove(key);
            return ValueTask.CompletedTask;
        }
    }

    private static AppWhatsNewRecord Record(string version) => new(
        Version: version,
        Title: "TorrServe NT " + version,
        ReleaseNotes: "Notes for " + version,
        ReleaseUrl: "https://github.com/jiamanong/TorrServe-NT/releases/tag/v" + version,
        AppliedAtUtc: DateTimeOffset.UtcNow);

    [Fact]
    public async Task Pending_IsShownOnceUntilAcknowledged()
    {
        using var dir = new TempDirectory();
        var updates = dir.Combine("updates");
        var store = new FakeSettings();
        AppUpdateStateStore.WriteWhatsNew(updates, Record("1.0.0-beta.5"));
        var service = new AppWhatsNewService(store, updates);

        var pending = await service.GetPendingAsync();
        Assert.NotNull(pending);
        Assert.Equal("1.0.0-beta.5", pending!.Version);
        Assert.Equal("Notes for 1.0.0-beta.5", pending.ReleaseNotes);

        await service.AcknowledgeAsync("1.0.0-beta.5");

        Assert.Null(await service.GetPendingAsync());
        Assert.Equal("1.0.0-beta.5", await AppUpdateSettings.GetAcknowledgedVersionAsync(store));
        Assert.Equal("1.0.0-beta.5", store.Values[AppUpdateSettings.WhatsNewAcknowledgedVersionKey]);
    }

    [Fact]
    public async Task AcknowledgementOfOlderVersion_DoesNotHideNewerWhatNew()
    {
        using var dir = new TempDirectory();
        var updates = dir.Combine("updates");
        var store = new FakeSettings();
        await AppUpdateSettings.SetWhatsNewAcknowledgedVersionAsync(store, "1.0.0-beta.4");
        AppUpdateStateStore.WriteWhatsNew(updates, Record("1.0.0-beta.5"));
        var service = new AppWhatsNewService(store, updates);

        Assert.NotNull(await service.GetPendingAsync());
    }

    [Fact]
    public async Task NewerAcknowledgement_HidesOlderRecord()
    {
        using var dir = new TempDirectory();
        var updates = dir.Combine("updates");
        var store = new FakeSettings();
        await AppUpdateSettings.SetWhatsNewAcknowledgedVersionAsync(store, "1.1.0");
        AppUpdateStateStore.WriteWhatsNew(updates, Record("1.0.0-beta.5"));
        var service = new AppWhatsNewService(store, updates);

        Assert.Null(await service.GetPendingAsync());
    }

    [Fact]
    public async Task MalformedRecordVersion_IsIgnored()
    {
        using var dir = new TempDirectory();
        var updates = dir.Combine("updates");
        AppUpdateStateStore.WriteWhatsNew(updates, Record("not-a-version"));
        var service = new AppWhatsNewService(new FakeSettings(), updates);

        Assert.Null(await service.GetPendingAsync());
    }

    [Fact]
    public async Task LastApplyResult_IsExposedAndEmptyAckIsNoOp()
    {
        using var dir = new TempDirectory();
        var updates = dir.Combine("updates");
        var store = new FakeSettings();
        var expected = new AppUpdateLastResult("Success", "1.0.0-beta.5", "The update was installed.", DateTimeOffset.UtcNow);
        AppUpdateStateStore.WriteLastResult(updates, expected);
        var service = new AppWhatsNewService(store, updates);

        Assert.Equal(expected, service.GetLastApplyResult());
        await service.AcknowledgeAsync("   ");
        Assert.Empty(store.Values);
    }
}
