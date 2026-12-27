using System;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps a Jackett connection-health bool to the status brush used by the
/// Search Sources flyout: true -> success green, false -> caution orange.
/// Mirrors macOS <c>SearchSourcesSettingsView.swift:95-98</c>.
/// </summary>
public sealed class BoolToHealthBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => ThemeBrushProxy.Get(value is bool healthy && healthy
            ? "SystemFillColorSuccessBrush"
            : "SystemFillColorCautionBrush");

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
