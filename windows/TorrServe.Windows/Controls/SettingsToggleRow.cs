using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TorrServe.Windows.Controls;

/// <summary>
/// A settings row: header, optional description and icon, and a switch pinned to
/// the right edge of the row.
///
/// macOS reference: <c>SettingsView.swift:968-982</c> (settingRow - HStack
/// spacing 16, title .callout, minHeight 46, 2 pt vertical padding) and
/// <c>:863-892</c> (notificationPreferenceRow - 16 pt semibold accent glyph in a
/// 24 pt frame, 12 pt gap, .caption detail).
///
/// This is a templated Control rather than a UserControl on purpose: the
/// template lives in Styles/Settings.xaml, which SettingsPage merges into its own
/// resources. A UserControl is parsed against its own resource scope, where the
/// page dictionary - and therefore the accent override - is not visible.
/// </summary>
public sealed class SettingsToggleRow : Control
{
    public SettingsToggleRow()
    {
        DefaultStyleKey = typeof(SettingsToggleRow);
        // ToggleSwitch handles Space itself but not Enter; the row is the only
        // place the two can be joined without retemplating the switch again.
        KeyDown += OnRowKeyDown;
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        // Properties set before the template was applied never ran their
        // callbacks, so the hidden parts (icon, description, state label) would
        // stay collapsed without this.
        UpdateDescriptionVisibility();
        UpdateIconVisibility();
        UpdateStateLabel();
    }

    private void OnRowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        IsOn = !IsOn;
        e.Handled = true;
    }

    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header), typeof(string), typeof(SettingsToggleRow), new PropertyMetadata(string.Empty));

    /// <summary>Row title. Also the accessible name of the switch.</summary>
    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingsToggleRow),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsToggleRow)d).UpdateDescriptionVisibility()));

    /// <summary>Optional secondary line below the title.</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(string), typeof(SettingsToggleRow),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsToggleRow)d).UpdateIconVisibility()));

    /// <summary>Optional Segoe Fluent glyph shown before the text block.</summary>
    public string Icon
    {
        get => (string)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(SettingsToggleRow),
        new PropertyMetadata(false, (d, _) => ((SettingsToggleRow)d).UpdateStateLabel()));

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    public static readonly DependencyProperty OnContentProperty = DependencyProperty.Register(
        nameof(OnContent), typeof(string), typeof(SettingsToggleRow),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsToggleRow)d).UpdateStateLabel()));

    /// <summary>Label shown before the switch while it is on (macOS OnContent).</summary>
    public string OnContent
    {
        get => (string)GetValue(OnContentProperty);
        set => SetValue(OnContentProperty, value);
    }

    public static readonly DependencyProperty OffContentProperty = DependencyProperty.Register(
        nameof(OffContent), typeof(string), typeof(SettingsToggleRow),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsToggleRow)d).UpdateStateLabel()));

    /// <summary>Label shown before the switch while it is off (macOS OffContent).</summary>
    public string OffContent
    {
        get => (string)GetValue(OffContentProperty);
        set => SetValue(OffContentProperty, value);
    }

    public static readonly DependencyProperty DescriptionVisibilityProperty = DependencyProperty.Register(
        nameof(DescriptionVisibility), typeof(Visibility), typeof(SettingsToggleRow),
        new PropertyMetadata(Visibility.Collapsed));

    public Visibility DescriptionVisibility { get => (Visibility)GetValue(DescriptionVisibilityProperty); private set => SetValue(DescriptionVisibilityProperty, value); }

    public static readonly DependencyProperty IconVisibilityProperty = DependencyProperty.Register(
        nameof(IconVisibility), typeof(Visibility), typeof(SettingsToggleRow),
        new PropertyMetadata(Visibility.Collapsed));

    public Visibility IconVisibility { get => (Visibility)GetValue(IconVisibilityProperty); private set => SetValue(IconVisibilityProperty, value); }

    public static readonly DependencyProperty StateLabelProperty = DependencyProperty.Register(
        nameof(StateLabel), typeof(string), typeof(SettingsToggleRow), new PropertyMetadata(string.Empty));

    public string StateLabel { get => (string)GetValue(StateLabelProperty); private set => SetValue(StateLabelProperty, value); }

    public static readonly DependencyProperty StateLabelVisibilityProperty = DependencyProperty.Register(
        nameof(StateLabelVisibility), typeof(Visibility), typeof(SettingsToggleRow),
        new PropertyMetadata(Visibility.Collapsed));

    public Visibility StateLabelVisibility { get => (Visibility)GetValue(StateLabelVisibilityProperty); private set => SetValue(StateLabelVisibilityProperty, value); }

    private void UpdateDescriptionVisibility() =>
        SetValue(DescriptionVisibilityProperty, string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible);

    // W09.12: macOS notificationPreferenceRow uses minHeight 54 with a 16 pt
    // glyph (SettingsView.swift:890); plain settingRow stays at 46 (:979).
    public static readonly DependencyProperty MinRowHeightProperty = DependencyProperty.Register(
        nameof(MinRowHeight), typeof(double), typeof(SettingsToggleRow), new PropertyMetadata(46.0));

    public double MinRowHeight
    {
        get => (double)GetValue(MinRowHeightProperty);
        set => SetValue(MinRowHeightProperty, value);
    }

    private void UpdateIconVisibility()
    {
        var hasIcon = !string.IsNullOrWhiteSpace(Icon);
        SetValue(IconVisibilityProperty, hasIcon ? Visibility.Visible : Visibility.Collapsed);
        // S7.9-F-05: default 54 (Icon) / 46 only when the row has no explicit
        // MinRowHeight of its own. Only the default 46 is in effect until this
        // first assignment, so a row-local value set after it still wins.
        if (ReadLocalValue(MinRowHeightProperty) == DependencyProperty.UnsetValue)
            MinRowHeight = hasIcon ? 54.0 : 46.0;
    }

    private void UpdateStateLabel()
    {
        string label = IsOn ? OnContent : OffContent;
        SetValue(StateLabelProperty, label ?? string.Empty);
        SetValue(StateLabelVisibilityProperty, string.IsNullOrWhiteSpace(label) ? Visibility.Collapsed : Visibility.Visible);
    }
}
