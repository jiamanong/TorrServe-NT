using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps a <see cref="bool"/> (has metadata provider) to a Brush for the
/// metadata chip in the detail header. The converter switches between
/// the background variant (default, no parameter) and the foreground
/// variant (<c>parameter == "Foreground"</c>) so the chip can paint
/// itself with the same colour family regardless of which slot (fill or
/// glyph / text) needs the colour.
/// <list type="bullet">
///   <item>Background, true  → tinted brand-green chip fill (#3328CD41)</item>
///   <item>Background, false → theme-aware SubtleFillColorSecondaryBrush (proxy, refreshes live)</item>
///   <item>Foreground, true  → solid brand-green (#FF1A8F2E)</item>
///   <item>Foreground, false → theme-aware LibrarySecondaryTextBrush (W10.29-rf6)</item>
/// </list>
/// Theme brushes go through <see cref="ThemeBrushProxy"/> (mutable, refreshed
/// on a live theme switch); the hard-coded coloured brushes are kept as static
/// instances because they never depend on theme resources.
/// </summary>
public sealed class HasProviderToChipBrushConverter : IValueConverter
{
    private static readonly Brush BackgroundPositive = new SolidColorBrush(Color.FromArgb(0x33, 0x28, 0xCD, 0x41));
    private static readonly Brush ForegroundPositive = new SolidColorBrush(Color.FromArgb(0xFF, 0x1A, 0x8F, 0x2E));

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var hasProvider = value is bool b && b;
        var wantForeground = parameter is string s
            && string.Equals(s, "Foreground", StringComparison.Ordinal);
        if (wantForeground)
        {
            if (hasProvider) return ForegroundPositive;
            return ThemeBrushProxy.Get("LibrarySecondaryTextBrush");
        }
        if (hasProvider) return BackgroundPositive;
        return ThemeBrushProxy.Get("SubtleFillColorSecondaryBrush");
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
