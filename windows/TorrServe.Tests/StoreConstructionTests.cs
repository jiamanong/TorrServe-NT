using System.IO;
using System.Threading.Tasks;
using TorrServe.Windows.Settings;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// F-01: store constructors must not delete a leftover .tmp file (shared
/// state) before the single-instance gate. Both writers open the temp file
/// with FileMode.Create, so the orphan is overwritten by the next write.
/// </summary>
public sealed class StoreConstructionTests
{
    [Fact]
    public async Task JsonAppSettingsStore_ConstructionLeavesOrphanTempUntouched_AndNextWriteSucceeds()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("settings.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, "orphan-tmp");

        var store = new JsonAppSettingsStore(path);

        Assert.True(File.Exists(temp));
        await store.SetAsync("ProbeKey", "probe-value");
        Assert.Equal("probe-value", await store.GetAsync<string>("ProbeKey"));
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task MetadataCacheStore_ConstructionLeavesOrphanTempUntouched_AndNextWriteSucceeds()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("metadata-cache.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, "orphan-tmp");

        var store = new MetadataCacheStore(path);

        Assert.True(File.Exists(temp));
        await store.SetAsync("cache-key", null);
        var entry = await store.GetAsync("cache-key");
        Assert.NotNull(entry);
        Assert.Null(entry!.Value);
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(path));
    }
}
