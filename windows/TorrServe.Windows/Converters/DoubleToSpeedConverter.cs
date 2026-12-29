using System;
using System.Globalization;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Formats a download / upload rate (bytes per second) as a human
/// readable speed string ("0 KB/s", "X KB/s", "X MB/s"). Mirrors Swift
/// <c>TransferFormatting.swift:9-29</c> so the speed chip reads in the
/// same units and the same "1 MB/s" boundary.
/// </summary>
public sealed class DoubleToSpeedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        double bps;
        try { bps = System.Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch (InvalidCastException) { bps = 0; }
        catch (FormatException) { bps = 0; }
        return TorrServe.Windows.Settings.SpeedFormatter.Format(
            bps, TorrServe.Windows.Settings.SpeedDisplaySettings.Current);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
