using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps a <see cref="bool"/> to a WinUI 3 <see cref="Visibility"/>.
/// <c>true</c> -> <see cref="Visibility.Visible"/>; <c>false</c> ->
/// <see cref="Visibility.Collapsed"/>.
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => (value is bool b && b) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Visibility v && v == Visibility.Visible;
}

/// <summary>
/// Inverse of <see cref="BoolToVisibilityConverter"/>: <c>true</c> ->
/// <see cref="Visibility.Collapsed"/>; <c>false</c> ->
/// <see cref="Visibility.Visible"/>.
/// </summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => (value is bool b && b) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Visibility v && v != Visibility.Visible;
}
