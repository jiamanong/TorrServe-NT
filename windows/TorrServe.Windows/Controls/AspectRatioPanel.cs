using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TorrServe.Windows.Controls;

/// <summary>
/// V-08 iter4: sizes its child to a fixed height/width ratio of the width it
/// is given. Used by the Posters-mode artwork to mirror macOS posterCard
/// (OfflineMediaCard.swift:66) where the 2:3 poster height follows the
/// adaptive column width.
/// </summary>
public sealed class AspectRatioPanel : Panel
{
    public static readonly DependencyProperty HeightRatioProperty =
        DependencyProperty.Register(
            nameof(HeightRatio),
            typeof(double),
            typeof(AspectRatioPanel),
            new PropertyMetadata(1.5, OnHeightRatioChanged));

    public double HeightRatio
    {
        get => (double)GetValue(HeightRatioProperty);
        set => SetValue(HeightRatioProperty, value);
    }

    private static void OnHeightRatioChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((AspectRatioPanel)d).InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 150 : availableSize.Width;
        double height = Math.Round(width * HeightRatio);
        foreach (UIElement child in Children)
            child.Measure(new Size(width, height));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = finalSize.Width;
        double height = Math.Round(width * HeightRatio);
        foreach (UIElement child in Children)
            child.Arrange(new Rect(0, 0, width, height));
        return new Size(width, height);
    }
}
