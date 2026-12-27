using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps an <see cref="int"/> count to a WinUI 3 <see cref="Visibility"/>:
/// <c>count &gt; 0</c> -> <see cref="Visibility.Visible"/>;
/// otherwise -> <see cref="Visibility.Collapsed"/>.
/// </summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => (value is int n && n > 0) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>
/// Inverse of <see cref="CountToVisibilityConverter"/>: <c>count == 0</c>
/// -> <see cref="Visibility.Visible"/>; otherwise ->
/// <see cref="Visibility.Collapsed"/>. Used to toggle the empty-state
/// panel against the list in the Offline page.
/// </summary>
public sealed class InverseCountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => (value is int n && n == 0) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
