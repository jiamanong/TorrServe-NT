using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps a <see cref="bool"/> (true = ascending) to a Segoe Fluent
/// glyph string for the Search results header sort menu:
///   true  -> "&#xE74A;" (up arrow / chevron-up)
///   false -> "&#xE74B;" (down arrow / chevron-down)
/// Mirrors the macOS <c>SearchView.swift:308-310</c>
/// (`systemImage: model.sortAscending ? "arrow.up" : "arrow.down"`)
/// for the W10.21 sort menu button. Use as
/// <c>Converter={StaticResource SortArrowGlyph}</c>.
/// </summary>
public sealed class BoolToGlyphConverter : IValueConverter
{
    public object Convert(object value, System.Type targetType, object parameter, string language)
    {
        var ascending = value is bool b && b;
        return ascending ? "\uE74A" : "\uE74B";
    }

    public object ConvertBack(object value, System.Type targetType, object parameter, string language)
        => throw new System.NotImplementedException();
}
