using System;
using System.Globalization;
using System.IO;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Extracts the file name component from a full path. Null / empty
/// input -> empty string (matches Path.GetFileName behaviour on null
/// but kept defensive to avoid XAML binding crashes).
/// </summary>
public sealed class PathToFileNameConverter : IValueConverter
{
    /// <summary>
    /// Display name for a download row: the file name without its extension
    /// and without the leading "{file.Id}_" prefix the downloader embeds in
    /// the destination name. Only an exact numeric prefix followed by '_' is
    /// stripped; on-disk names are never touched.
    /// </summary>
    public static string DisplayName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        string fileName;
        try { fileName = Path.GetFileName(path); }
        catch (ArgumentException) { return path; }
        if (string.IsNullOrEmpty(fileName)) return string.Empty;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrEmpty(stem)) return fileName;
        int separator = stem.IndexOf('_');
        if (separator > 0
            && int.TryParse(stem.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            string stripped = stem.Substring(separator + 1);
            if (stripped.Length > 0) return stripped;
        }
        return stem;
    }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is null) return string.Empty;
        var path = value.ToString();
        if (string.IsNullOrEmpty(path)) return string.Empty;
        try
        {
            return Path.GetFileName(path);
        }
        catch (ArgumentException)
        {
            // Invalid path characters; fall back to the raw string.
            return path;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
