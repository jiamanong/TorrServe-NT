using System;
using TorrServe.Core.Models;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps a <see cref="TorrentStatusKind"/> to its localized word via the
/// WinAppSDK <c>Microsoft.Windows.ApplicationModel.Resources.ResourceLoader</c>
/// (same call shape the rest of the codebase uses for the en-US .resw).
/// Resource keys live under <c>LibraryPage.Status.{Kind}</c>; W11 will
/// add ru and zh-CN variants without touching XAML. Falls back to the
/// enum name when the resource is missing or empty so a regression
/// never produces a blank label. ConvertBack is intentionally not
/// supported (display-only mapping).
/// </summary>
public sealed class TorrentStatusKindToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var kind = value is TorrentStatusKind k ? k : TorrentStatusKind.Unknown;
        var localized = TorrServe.Windows.Localization.Loc.Get($"LibraryPage.Status.{kind}");
        return string.IsNullOrEmpty(localized) ? kind.ToString() : localized;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
