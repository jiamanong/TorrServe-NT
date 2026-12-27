using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Converts a nullable string URL into a <see cref="BitmapImage"/> safely.
/// Returns <c>null</c> (NOT <see cref="Windows.UI.Xaml.DependencyProperty.UnsetValue"/>)
/// for null / empty / whitespace input or non-http(s) URIs so the
/// <c>Image.Source</c> binding never constructs a <c>BitmapImage(null)</c>
/// on first layout pass — that path crashes with 0xC000027B inside
/// Microsoft.UI.Xaml.dll on WinAppSDK 2.6.5 (see
/// <c>LibraryPage.xaml:312-333</c> history). Returning null leaves
/// <c>Image.Source</c> empty; the placeholder <c>Border</c> shows through.
/// </summary>
public sealed class StringToSafeBitmapImageConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not string s || string.IsNullOrWhiteSpace(s)) return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        try { return new BitmapImage(uri); }
        catch { return null; }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}
