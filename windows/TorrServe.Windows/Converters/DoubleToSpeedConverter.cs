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
        catch (InvalidCastException) { return "0 KB/s"; }
        catch (FormatException) { return "0 KB/s"; }
        if (bps <= 0) return "0 KB/s";
        const double KB = 1024.0;
        const double MB = KB * 1024.0;
        if (bps >= MB) return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB/s", bps / MB);
        return string.Format(CultureInfo.InvariantCulture, "{0:F0} KB/s", bps / KB);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
