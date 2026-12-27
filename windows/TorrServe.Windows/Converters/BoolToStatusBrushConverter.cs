using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps a <see cref="bool"/> to the brand-green status brush used by
/// the Watch chips. <c>true</c> returns the same hard-coded green
/// (#FF28CD41) the Posters/Cards Watch chips paint so an active
/// torrent reads as a single brand colour across the library.
/// <c>false</c> returns the theme-aware <c>LibrarySecondaryTextBrush</c>
/// through <see cref="ThemeBrushProxy"/> so Light/Dark/HC switches
/// propagate without a stale brush (W10.29-rf6: readable secondary on
/// the dark content layer).
/// </summary>
public sealed class BoolToStatusBrushConverter : IValueConverter
{
    private static readonly Brush ActiveBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x28, 0xCD, 0x41));

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var active = value is bool b && b;
        if (active) return ActiveBrush;
        return ThemeBrushProxy.Get("LibrarySecondaryTextBrush");
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
