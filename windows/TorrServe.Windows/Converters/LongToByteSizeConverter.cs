using System;
using System.Globalization;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Formats a <see cref="long"/> byte count as a culture-aware size string:
/// Russian ("1,2 ГБ") or English ("1.2 GB"). Base 1024, matching macOS
/// ByteCountFormatter(.file). The em dash clamp keeps a corrupted length
/// non-empty but honest. Negative or null input returns empty string so
/// XAML bindings degrade gracefully.
/// </summary>
public sealed class LongToByteSizeConverter : IValueConverter
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is null) return string.Empty;
        long bytes;
        try { bytes = System.Convert.ToInt64(value, CultureInfo.InvariantCulture); }
        catch (InvalidCastException) { return string.Empty; }
        catch (FormatException) { return string.Empty; }
        // S-F.5: clamp the long.MaxValue / 2 case so a corrupted ExpectedLength
        // (e.g. 0x7FFFFFFFFFFFFFFF) does not print a stable-looking but wrong
        // "8589934592 ГБ" via the (double) cast past 2^53. Em dash keeps the
        // footer cell non-empty but visually honest.
        if (bytes >= long.MaxValue / 2) return "—";
        if (bytes < 0) return string.Empty;

        bool ru = CultureInfo.CurrentCulture.TwoLetterISOLanguageName == "ru";
        CultureInfo culture = ru ? Russian : CultureInfo.InvariantCulture;
        string unitB = ru ? "Б" : "B";
        string unitKb = ru ? "КБ" : "KB";
        string unitMb = ru ? "МБ" : "MB";
        string unitGb = ru ? "ГБ" : "GB";

        // S-F.5: render zero bytes as "0 Б" / "0 B" instead of an empty string
        // so a just-completed group with no ExpectedLength still shows a value.
        if (bytes == 0) return string.Format(culture, "{0:0} {1}", 0d, unitB);
        const long kb = 1024L;
        const long mb = kb * 1024L;
        const long gb = mb * 1024L;
        var n = (double)bytes;
        if (bytes < kb) return string.Format(culture, "{0:0} {1}", n, unitB);
        if (bytes < mb) return string.Format(culture, "{0:0.#} {1}", n / kb, unitKb);
        if (bytes < gb) return string.Format(culture, "{0:0.#} {1}", n / mb, unitMb);
        return string.Format(culture, "{0:0.##} {1}", n / gb, unitGb);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}
