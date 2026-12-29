using System;
using System.Threading.Tasks;
using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

public sealed class SpeedDisplaySettingsTests
{
    [Theory]
    [InlineData(SpeedDisplayUnit.Automatic, "automatic")]
    [InlineData(SpeedDisplayUnit.Megabytes, "megabytes")]
    [InlineData(SpeedDisplayUnit.Megabits, "megabits")]
    public void SerializeAndParse_RoundTrip(SpeedDisplayUnit unit, string serialized)
    {
        Assert.Equal(serialized, SpeedDisplaySettings.Serialize(unit));
        Assert.Equal(unit, SpeedDisplaySettings.Parse(serialized));
        Assert.Equal(unit, SpeedDisplaySettings.Parse(serialized.ToUpperInvariant()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public void Parse_UnknownValue_FallsBackToAutomatic(string? raw)
    {
        Assert.Equal(SpeedDisplayUnit.Automatic, SpeedDisplaySettings.Parse(raw));
    }

    [Fact]
    public void Default_IsAutomatic_AndKeyIsStable()
    {
        Assert.Equal(SpeedDisplayUnit.Automatic, SpeedDisplaySettings.Default);
        Assert.Equal("SpeedDisplayUnit", SpeedDisplaySettings.Key);
    }

    [Fact]
    public async Task GetAsyncAndSetAsync_PersistInIsolatedStore()
    {
        using var dir = new TempDirectory();
        var path = dir.Combine("settings.json");
        var store = new JsonAppSettingsStore(path);

        Assert.Equal(SpeedDisplayUnit.Automatic, await SpeedDisplaySettings.GetAsync(store));

        await SpeedDisplaySettings.SetAsync(store, SpeedDisplayUnit.Megabits);
        Assert.Equal(SpeedDisplayUnit.Megabits, await SpeedDisplaySettings.GetAsync(store));

        var reloaded = new JsonAppSettingsStore(path);
        Assert.Equal(SpeedDisplayUnit.Megabits, await SpeedDisplaySettings.GetAsync(reloaded));

        await SpeedDisplaySettings.SetAsync(store, SpeedDisplayUnit.Megabytes);
        Assert.Equal(SpeedDisplayUnit.Megabytes, await SpeedDisplaySettings.GetAsync(reloaded));
    }

    [Fact]
    public void Apply_RaisesChangedOnlyOnActualChange()
    {
        var previous = SpeedDisplaySettings.Current;
        try
        {
            SpeedDisplaySettings.Apply(SpeedDisplayUnit.Automatic);
            var changes = 0;
            EventHandler handler = (sender, args) => changes++;
            SpeedDisplaySettings.Changed += handler;
            try
            {
                SpeedDisplaySettings.Apply(SpeedDisplayUnit.Automatic);
                SpeedDisplaySettings.Apply(SpeedDisplayUnit.Megabits);
                SpeedDisplaySettings.Apply(SpeedDisplayUnit.Megabits);

                Assert.Equal(1, changes);
                Assert.Equal(SpeedDisplayUnit.Megabits, SpeedDisplaySettings.Current);
            }
            finally
            {
                SpeedDisplaySettings.Changed -= handler;
            }
        }
        finally
        {
            SpeedDisplaySettings.Apply(previous);
        }
    }
}
