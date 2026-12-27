using System;
using System.Globalization;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Formats a long / long-int byte count as a short display size (GB /
/// MB / KB / B). Mirrors Swift <c>TransferFormatting.swift</c> byte
/// suffixes so the row's secondary line reads in the same units.
/// Non-positive input collapses to an em-dash so the row never prints
/// "0 B" for an unresolved torrent size.
/// </summary>
// shortcut: mirrors LibraryViewModel.FormatBytes; ListView binds
// NativeTorrent directly so the row cannot reach the VM helper.
// Upgrade: extract a Core helper when a third consumer appears.
public sealed class LongToDisplaySizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        long bytes;
        try { bytes = System.Convert.ToInt64(value, CultureInfo.InvariantCulture); }
        catch (InvalidCastException) { return "—"; }
        catch (FormatException) { return "—"; }
        if (bytes <= 0) return "—";
        const double KB = 1024.0;
        const double MB = KB * 1024.0;
        const double GB = MB * 1024.0;
        if (bytes >= GB) return string.Format(CultureInfo.InvariantCulture, "{0:F2} GB", bytes / GB);
        if (bytes >= MB) return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB", bytes / MB);
        if (bytes >= KB) return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB", bytes / KB);
        return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
