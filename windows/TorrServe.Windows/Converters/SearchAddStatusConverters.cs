using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps a <see cref="SearchViewModel.SearchAddStatus"/> value to a
/// <see cref="Visibility"/> controlled by the ConverterParameter string
/// (case-insensitive name of the desired status: "Idle", "Adding",
/// "Added", "Failed"). Returns <see cref="Visibility.Collapsed"/> when
/// the parameter does not name a known status.
///
/// Used by the detail-pane Add button to switch between four inner
/// StackPanels without per-state converter sprawl.
/// </summary>
public sealed class SearchAddStatusToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not SearchViewModel.SearchAddStatus status) return Visibility.Collapsed;
        if (parameter is not string needle) return Visibility.Collapsed;
        if (!Enum.TryParse<SearchViewModel.SearchAddStatus>(needle, ignoreCase: true, out var expected))
            return Visibility.Collapsed;
        return status == expected ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>
/// Maps a reference-type value (typically <c>string?</c>) to a
/// <see cref="bool"/>: <c>true</c> when the value is not null and not
/// the empty string. Drives the InfoBar.IsOpen binding on the
/// detail-pane Add-failed InfoBar so the bar only surfaces when the
/// last add attempt actually produced an error message.
/// </summary>
public sealed class NotNullToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is string s && !string.IsNullOrEmpty(s);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
