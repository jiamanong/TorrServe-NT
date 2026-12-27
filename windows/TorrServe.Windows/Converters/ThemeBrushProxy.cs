using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Theme-aware brush proxy for Library labels whose Foreground (or chip
/// background) is set from a converter or code-behind. Those paths run once
/// per value change, so a brush read from the theme dictionary stays stale
/// after a live Light/Dark switch. The proxy keeps one mutable
/// <see cref="SolidColorBrush"/> per resource key and mutates its Colour in
/// place, so every holder repaints; LibraryPage calls <see cref="Refresh"/>
/// on ActualThemeChanged (W10.29-rf6).
/// </summary>
internal static class ThemeBrushProxy
{
    private static readonly Dictionary<string, SolidColorBrush> Brushes = new();

    public static Brush Get(string key)
    {
        if (!Brushes.TryGetValue(key, out var brush))
        {
            brush = new SolidColorBrush(Colors.Gray);
            Brushes[key] = brush;
        }
        Refresh();
        return brush;
    }

    public static void Refresh()
    {
        var resources = Application.Current.Resources;
        foreach (var pair in Brushes)
        {
            if (resources.TryGetValue(pair.Key, out var value) && value is SolidColorBrush source)
            {
                pair.Value.Color = source.Color;
            }
        }
    }
}
