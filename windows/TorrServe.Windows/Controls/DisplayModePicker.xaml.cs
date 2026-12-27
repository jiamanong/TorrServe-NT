using System;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TorrServe.Windows.Controls;

/// <summary>
/// The three presentation modes shared by Library and Offline.
/// </summary>
public enum DisplayMode
{
    Compact,
    Posters,
    Cards,
}

/// <summary>
/// V-08 (D1): shared display-mode picker. SelectedMode drives both the
/// active paint and the ToggleButton.IsChecked state (kept out of markup
/// per the W10.10 0xC000027B crash defence). Checked / Unchecked forward
/// the segment events so pages can keep their existing handler names.
/// </summary>
public sealed partial class DisplayModePicker : UserControl
{
    public static readonly DependencyProperty SelectedModeProperty =
        DependencyProperty.Register(
            nameof(SelectedMode),
            typeof(DisplayMode),
            typeof(DisplayModePicker),
            new PropertyMetadata(DisplayMode.Compact, OnSelectedModeChanged));

    private bool _applyingSelection;

    public event RoutedEventHandler? Checked;
    public event RoutedEventHandler? Unchecked;

    public DisplayMode SelectedMode
    {
        get => (DisplayMode)GetValue(SelectedModeProperty);
        set => SetValue(SelectedModeProperty, value);
    }

    public DisplayModePicker()
    {
        InitializeComponent();
    }

    /// <summary>Sets the selected mode and repaints, even when unchanged.</summary>
    public void SetSelectedMode(DisplayMode mode)
    {
        SelectedMode = mode;
        ApplySelection();
    }

    /// <summary>Repaints from the current SelectedMode without changing it.</summary>
    public void RefreshSelection() => ApplySelection();

    private static void OnSelectedModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DisplayModePicker picker)
        {
            picker.ApplySelection();
        }
    }

    private void OnSegmentChecked(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag }
            && Enum.TryParse(tag, ignoreCase: true, out DisplayMode mode))
        {
            SelectedMode = mode;
            ApplySelection();
            Checked?.Invoke(this, e);
        }
    }

    private void OnSegmentUnchecked(object sender, RoutedEventArgs e)
    {
        ApplySelection();
        Unchecked?.Invoke(this, e);
    }

    private void ApplySelection()
    {
        if (_applyingSelection) return;
        _applyingSelection = true;
        try
        {
            ApplySegment(ListButton, DisplayMode.Compact);
            ApplySegment(PostersButton, DisplayMode.Posters);
            ApplySegment(CardsButton, DisplayMode.Cards);
        }
        finally
        {
            _applyingSelection = false;
        }
    }

    private void ApplySegment(ToggleButton? button, DisplayMode mode)
    {
        if (button is null) return;
        if (SelectedMode == mode)
        {
            // LibraryControls.swift:117-125: accentColor.opacity(0.72), white glyph.
            button.Background = (Brush)Application.Current.Resources["DisplayModeActiveFillBrush"];
            button.Foreground = (Brush)Application.Current.Resources["AccentNavActiveForegroundBrush"];
            button.IsChecked = true;
        }
        else
        {
            button.Background = new SolidColorBrush(Colors.Transparent);
            // LibraryControls.swift:125: inactive segments use the secondary foreground.
            button.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            button.IsChecked = false;
        }
    }
}
