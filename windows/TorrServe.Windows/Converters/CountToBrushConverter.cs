using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Maps an <see cref="int"/> count to a per-state Brush so per-row
/// seeders / peers numbers can mirror the macOS colour cue
/// (SearchResultViews.swift:22-26: green for non-zero seeders, blue
/// for non-zero peers, secondary grey when the count is zero so an
/// "unhealthy" torrent reads as muted).
///
/// Use <see cref="CountToSeedColorConverter"/> for the seeders number
/// and <see cref="CountToPeersColorConverter"/> for the peers number.
/// Each instance resolves the matching theme brush
/// (SystemFillColorSuccessBrush / SystemFillColorAttentionBrush /
/// TextFillColorSecondaryBrush) at Convert time so the colours track
/// Light/Dark/HC theme switches. The converter does NOT cache the
/// brush — the FrameworkElement that hosts the binding re-asks on
/// theme change, which is cheap.
/// </summary>
public abstract class CountToBrushConverter : IValueConverter
{
    /// <summary>True for non-zero count → positive brush; false → secondary.</summary>
    protected abstract string PositiveBrushKey { get; }

    public object Convert(object value, System.Type targetType, object parameter, string language)
    {
        var count = value is int i ? i : 0;
        var key = count > 0 ? PositiveBrushKey : "TextFillColorSecondaryBrush";
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(key, out var brush) && brush is Brush b)
        {
            return b;
        }
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    public object ConvertBack(object value, System.Type targetType, object parameter, string language)
        => throw new System.NotImplementedException();
}

/// <summary>
/// Maps non-zero to SystemFillColorSuccessBrush (green), zero to
/// TextFillColorSecondaryBrush. Used by the per-row seeders number
/// to mirror macOS SearchResultViews.swift:22-26.
/// </summary>
public sealed class CountToSeedColorConverter : CountToBrushConverter
{
    protected override string PositiveBrushKey => "SystemFillColorSuccessBrush";
}

/// <summary>
/// Maps non-zero to SystemFillColorAttentionBrush (blue), zero to
/// TextFillColorSecondaryBrush. Used by the per-row peers number to
/// mirror macOS SearchResultViews.swift:25.
/// </summary>
public sealed class CountToPeersColorConverter : CountToBrushConverter
{
    protected override string PositiveBrushKey => "SystemFillColorAttentionBrush";
}
