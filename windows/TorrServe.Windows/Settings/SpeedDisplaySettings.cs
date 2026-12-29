using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// PM-011: speed display preference. Mirrors macOS SpeedDisplayUnit
/// (TransferFormatting.swift:3-7). Internal values stay bytes per second;
/// this type only formats them for presentation.
/// </summary>
public enum SpeedDisplayUnit
{
    Automatic,
    Megabytes,
    Megabits,
}

/// <summary>
/// Single speed formatter shared by the sidebar, library rows/cards, detail
/// pane and tray widget. Mirrors SpeedFormatter (TransferFormatting.swift:9-29).
/// </summary>
public static class SpeedFormatter
{
    private const double Kilobyte = 1024.0;
    private const double Megabyte = 1024.0 * 1024.0;
    private const double Megabit = 1_000_000.0;

    public static string Format(double bytesPerSecond, SpeedDisplayUnit unit)
    {
        var safe = double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond)
            ? 0
            : Math.Max(bytesPerSecond, 0);
        return unit switch
        {
            SpeedDisplayUnit.Megabytes =>
                string.Format(CultureInfo.InvariantCulture, "{0:F2} MB/s", safe / Megabyte),
            SpeedDisplayUnit.Megabits =>
                string.Format(CultureInfo.InvariantCulture, "{0:F1} Mbit/s", safe * 8 / Megabit),
            _ => safe >= Megabyte
                ? string.Format(CultureInfo.InvariantCulture, "{0:F1} MB/s", safe / Megabyte)
                : string.Format(CultureInfo.InvariantCulture, "{0:F0} KB/s", safe / Kilobyte),
        };
    }
}

/// <summary>
/// PM-011: persists the Settings -> System tray speed display unit and
/// broadcasts changes so every speed readout repaints immediately.
/// </summary>
public static class SpeedDisplaySettings
{
    public const string Key = "SpeedDisplayUnit";

    public static SpeedDisplayUnit Default => SpeedDisplayUnit.Automatic;

    public static SpeedDisplayUnit Current { get; private set; } = Default;

    public static event EventHandler? Changed;

    public static string Serialize(SpeedDisplayUnit unit) => unit switch
    {
        SpeedDisplayUnit.Megabytes => "megabytes",
        SpeedDisplayUnit.Megabits => "megabits",
        _ => "automatic",
    };

    public static SpeedDisplayUnit Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "megabytes" => SpeedDisplayUnit.Megabytes,
        "megabits" => SpeedDisplayUnit.Megabits,
        _ => SpeedDisplayUnit.Automatic,
    };

    public static async ValueTask<SpeedDisplayUnit> GetAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var raw = await store.GetAsync<string>(Key, cancellationToken).ConfigureAwait(false);
        return Parse(raw);
    }

    public static ValueTask SetAsync(
        IAppSettingsStore store,
        SpeedDisplayUnit unit,
        CancellationToken cancellationToken = default)
        => store.SetAsync(Key, Serialize(unit), cancellationToken);

    public static void Apply(SpeedDisplayUnit unit)
    {
        if (Current == unit) return;
        Current = unit;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
