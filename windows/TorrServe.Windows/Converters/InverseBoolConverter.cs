using System;
using System.Globalization;
using Microsoft.UI.Xaml.Data;

namespace TorrServe.Windows.Converters;

/// <summary>
/// Type-safe <see cref="bool"/>-to-<see cref="bool"/> inverse. <c>true</c>
/// -&gt; <c>false</c>; <c>false</c> -&gt; <c>true</c>. Used to bind
/// <c>IsEnabled</c> (a <see cref="bool"/> dependency property) to a
/// "negated" VM flag such as <c>IsRefreshing</c> or
/// <c>IsServerUnreachable</c>, where the toolbar / control should be
/// DISABLED while the flag is true.
///
/// Do NOT reuse <see cref="InverseBoolToVisibilityConverter"/> for this:
/// that converter returns <see cref="Microsoft.UI.Xaml.Visibility"/>,
/// and feeding a <see cref="Microsoft.UI.Xaml.Visibility"/> into a
/// <see cref="bool"/> DP was the root cause of W08 review-fix #1-#7
/// (process crash inside <c>Microsoft.UI.Xaml.dll</c> with
/// <c>0xC000027B</c>). Returning <see cref="bool"/> for a
/// <see cref="bool"/> target preserves the matching-type invariant that
/// x:Bind and the binding engine rely on at first evaluation.
///
/// Non-bool inputs are treated as <c>true</c> so that the converter
/// fails open (disables the control) rather than silently enabling it.
/// </summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is bool b ? !b : true;
}
