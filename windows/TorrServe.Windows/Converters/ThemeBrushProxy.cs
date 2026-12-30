using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Theme-aware brush proxy for labels whose Foreground (or chip background) is
/// set from a converter or code-behind. Those paths capture a Brush instance at
/// binding time and do not re-run on a live Light/Dark switch, so the proxy keeps
/// one mutable <see cref="SolidColorBrush"/> per resource key and mutates its
/// Colour in place, so every holder repaints.
/// <para>
/// The colour is read from the theme dictionary for the current theme; during
/// ActualThemeChanged the active-theme lookup in Application.Current.Resources
/// can still resolve the previous theme's dictionary. MainWindow refreshes the
/// proxy from its root theme and colour hooks (<see cref="Refresh(ElementTheme, bool)"/>)
/// so elements hosted on cached or background pages update too.
/// </para>
/// </summary>
internal static class ThemeBrushProxy
{
    private static readonly Dictionary<string, SolidColorBrush> Brushes = new();
    private static ElementTheme _theme = ElementTheme.Default;
    private static bool _highContrast;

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

    public static void Refresh() => Refresh(_theme, _highContrast);

    public static void Refresh(ElementTheme theme, bool highContrast)
    {
        if (theme == ElementTheme.Default)
        {
            theme = Application.Current.RequestedTheme == ApplicationTheme.Dark
                ? ElementTheme.Dark
                : ElementTheme.Light;
        }
        _theme = theme;
        _highContrast = highContrast;
        var themeKey = highContrast
            ? "HighContrast"
            : theme == ElementTheme.Dark ? "Dark" : "Light";
        foreach (var pair in Brushes)
        {
            if (TryResolveBrush(themeKey, pair.Key, out var source))
            {
                pair.Value.Color = source.Color;
                pair.Value.Opacity = source.Opacity;
            }
        }
    }

    private static bool TryResolveBrush(string themeKey, string key, out SolidColorBrush brush)
    {
        if (FindThemeBrush(Application.Current.Resources, themeKey, key) is { } source)
        {
            brush = source;
            return true;
        }
        // Stock Fluent brushes live in XamlControlsResources; fall back to the
        // active resource lookup when they are not reachable through the walk.
        if (Application.Current.Resources.TryGetValue(key, out var value)
            && value is SolidColorBrush active)
        {
            brush = active;
            return true;
        }
        brush = null!;
        return false;
    }

    private static SolidColorBrush? FindThemeBrush(ResourceDictionary root, string themeKey, string key)
    {
        // App.xaml hosts its ThemeDictionaries inside a merged dictionary, so
        // Application.Resources.ThemeDictionaries is empty; walk the merges.
        var themes = root.ThemeDictionaries;
        if (themes is not null
            && themes.ContainsKey(themeKey)
            && themes[themeKey] is ResourceDictionary theme
            && theme.ContainsKey(key)
            && theme[key] is SolidColorBrush brush)
        {
            return brush;
        }
        foreach (var merged in root.MergedDictionaries)
        {
            if (FindThemeBrush(merged, themeKey, key) is { } found)
            {
                return found;
            }
        }
        return null;
    }
}
