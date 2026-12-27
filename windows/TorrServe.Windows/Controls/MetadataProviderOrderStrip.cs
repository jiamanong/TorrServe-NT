// W12-metadata-order: metadata lookup order chip strip.
//
// Port of macOS Sources/Features/Settings/Views/MetadataProviderOrderView.swift
// (MetadataProviderOrderNSView + MetadataProviderChipView): one centred row
// of pill chips separated by "→", pointer drag to reorder (2 px threshold),
// live nearest-centre reflow, Alt+Left/Right keyboard reorder for screen
// readers. Same intentional differences as MenuBarSectionOrderCloud: no
// shadow, no cross-fade animation, live reflow instead of a floating dragged
// chip.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Controls;

public sealed class MetadataProviderOrderStrip : Panel
{
    // Layout constants copied from the macOS reference; keep in sync with
    // MetadataProviderOrderNSView / MetadataProviderChipView.
    private const double ChipHeight = 29.0;
    private const double ControlHeight = 37.0;
    private const double ArrowWidth = 18.0;
    private const double ItemSpacing = 7.0;
    private const double DragThreshold = 2.0;
    private const double DragScale = 1.04;
    private const double DragBorderThickness = 1.5;

    private readonly Dictionary<MetadataProviderOrderItem, Button> _chips = new();
    private readonly Dictionary<Button, MetadataProviderOrderItem> _chipsByButton = new();
    private readonly List<TextBlock> _arrows = new();
    private readonly Dictionary<MetadataProviderOrderItem, Rect> _frames = new();
    private Button? _focusedChip;

    private MetadataProviderOrderItem? _dragItem;
    private Button? _dragButton;
    private Pointer? _capturedPointer;
    private Point _pressPoint;
    private bool _dragging;
    private string _orderAtDragStart = string.Empty;

    public MetadataProviderOrderStrip()
    {
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnPointerCaptureLost), true);
        KeyDown += OnStripKeyDown;
    }

    public event EventHandler? OrderChanged;

    public event EventHandler<string>? AnnounceRequested;

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items),
        typeof(ObservableCollection<MetadataProviderOrderItem>),
        typeof(MetadataProviderOrderStrip),
        new PropertyMetadata(null, (d, _) => ((MetadataProviderOrderStrip)d).OnItemsChanged()));

    public ObservableCollection<MetadataProviderOrderItem>? Items
    {
        get => (ObservableCollection<MetadataProviderOrderItem>?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public static readonly DependencyProperty ChipStyleProperty = DependencyProperty.Register(
        nameof(ChipStyle),
        typeof(Style),
        typeof(MetadataProviderOrderStrip),
        new PropertyMetadata(null, (d, _) => ((MetadataProviderOrderStrip)d).OnChipStyleChanged()));

    public Style? ChipStyle
    {
        get => (Style?)GetValue(ChipStyleProperty);
        set => SetValue(ChipStyleProperty, value);
    }

    public static readonly DependencyProperty ArrowForegroundProperty = DependencyProperty.Register(
        nameof(ArrowForeground),
        typeof(Brush),
        typeof(MetadataProviderOrderStrip),
        new PropertyMetadata(null, (d, _) => ((MetadataProviderOrderStrip)d).OnArrowForegroundChanged()));

    public Brush? ArrowForeground
    {
        get => (Brush?)GetValue(ArrowForegroundProperty);
        set => SetValue(ArrowForegroundProperty, value);
    }

    public static readonly DependencyProperty DragBackgroundProperty = DependencyProperty.Register(
        nameof(DragBackground),
        typeof(Brush),
        typeof(MetadataProviderOrderStrip),
        new PropertyMetadata(null));

    public Brush? DragBackground
    {
        get => (Brush?)GetValue(DragBackgroundProperty);
        set => SetValue(DragBackgroundProperty, value);
    }

    public static readonly DependencyProperty DragBorderProperty = DependencyProperty.Register(
        nameof(DragBorder),
        typeof(Brush),
        typeof(MetadataProviderOrderStrip),
        new PropertyMetadata(null));

    public Brush? DragBorder
    {
        get => (Brush?)GetValue(DragBorderProperty);
        set => SetValue(DragBorderProperty, value);
    }

    private ObservableCollection<MetadataProviderOrderItem>? _itemsSubscription;

    private void OnItemsChanged()
    {
        if (_itemsSubscription is not null)
            _itemsSubscription.CollectionChanged -= OnItemsCollectionChanged;

        _itemsSubscription = Items;
        if (_itemsSubscription is not null)
            _itemsSubscription.CollectionChanged += OnItemsCollectionChanged;

        RebuildChips();
        InvalidateMeasure();
    }

    private void OnChipStyleChanged()
    {
        var style = ChipStyle;
        foreach (var chip in _chips.Values)
            chip.Style = style;
    }

    private void OnArrowForegroundChanged()
    {
        var brush = ArrowForeground;
        foreach (var arrow in _arrows)
            arrow.Foreground = brush;
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move)
        {
            // Reordering during a drag: keep the chip instances and drag state,
            // only refresh metadata and layout (mirrors MenuBarSectionOrderCloud).
            UpdateChipMetadata();
            InvalidateMeasure();
            return;
        }
        RebuildChips();
        InvalidateMeasure();
    }

    private void UpdateChipMetadata()
    {
        if (Items is null) return;
        for (var i = 0; i < Items.Count; i++)
        {
            if (!_chips.TryGetValue(Items[i], out var chip)) continue;
            chip.TabIndex = i;
            AutomationProperties.SetPositionInSet(chip, i + 1);
            AutomationProperties.SetSizeOfSet(chip, Items.Count);
        }
    }

    private void RebuildChips()
    {
        _dragItem = null;
        _dragButton = null;
        _dragging = false;
        _capturedPointer = null;
        _focusedChip = null;

        _chips.Clear();
        _chipsByButton.Clear();
        _arrows.Clear();
        Children.Clear();

        if (Items is null) return;

        var style = ChipStyle;
        var arrowBrush = ArrowForeground;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            var chip = new Button { Style = style };
            chip.Content = new TextBlock
            {
                Text = item.DisplayName,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
            };
            chip.TabIndex = i;
            AutomationProperties.SetName(chip, item.DisplayName);
            AutomationProperties.SetPositionInSet(chip, i + 1);
            AutomationProperties.SetSizeOfSet(chip, Items.Count);
            chip.GotFocus += OnChipGotFocus;
            chip.LostFocus += OnChipLostFocus;

            _chips[item] = chip;
            _chipsByButton[chip] = item;
            Children.Add(chip);

            if (i < Items.Count - 1)
            {
                var arrow = new TextBlock
                {
                    Text = "→",
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = arrowBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                };
                _arrows.Add(arrow);
                Children.Add(arrow);
            }
        }
    }

    private void OnChipGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button chip) _focusedChip = chip;
    }

    private void OnChipLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button chip && ReferenceEquals(_focusedChip, chip))
            _focusedChip = null;
    }

    private double SeparatorWidth => ItemSpacing + ArrowWidth + ItemSpacing;

    private double TotalWidth()
    {
        if (Items is null || Items.Count == 0) return 0;
        var chips = 0.0;
        foreach (var item in Items)
            if (_chips.TryGetValue(item, out var chip)) chips += chip.DesiredSize.Width;
        return chips + Math.Max(Items.Count - 1, 0) * SeparatorWidth;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Items is null) return new Size(0, ControlHeight);
        foreach (var item in Items)
        {
            if (_chips.TryGetValue(item, out var chip))
                chip.Measure(new Size(double.PositiveInfinity, ChipHeight));
        }
        foreach (var arrow in _arrows)
            arrow.Measure(new Size(ArrowWidth, ChipHeight));

        var total = TotalWidth();
        var width = double.IsInfinity(availableSize.Width)
            ? total
            : Math.Min(total, Math.Max(availableSize.Width, 0));
        return new Size(width, ControlHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _frames.Clear();
        if (Items is null) return finalSize;

        var total = TotalWidth();
        var x = Math.Max((finalSize.Width - total) / 2.0, 0);
        var y = (ControlHeight - ChipHeight) / 2.0;
        var arrowIndex = 0;

        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_chips.TryGetValue(item, out var chip)) continue;
            if (chip.DesiredSize.Width <= 0)
                chip.Measure(new Size(double.PositiveInfinity, ChipHeight));
            var w = chip.DesiredSize.Width;
            var rect = new Rect(x, y, w, ChipHeight);
            chip.Arrange(rect);
            _frames[item] = rect;
            x += w;

            if (i < Items.Count - 1 && arrowIndex < _arrows.Count)
            {
                var arrow = _arrows[arrowIndex++];
                arrow.Arrange(new Rect(x + ItemSpacing, y, ArrowWidth, ChipHeight));
                x += SeparatorWidth;
            }
        }

        return finalSize;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragItem is not null) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        var chip = FindChip(e.OriginalSource as DependencyObject);
        if (chip is null) return;
        if (!_chipsByButton.TryGetValue(chip, out var item)) return;

        _dragItem = item;
        _dragButton = chip;
        _capturedPointer = e.Pointer;
        _pressPoint = point.Position;
        _dragging = false;
        _orderAtDragStart = CurrentOrderString();
        CapturePointer(e.Pointer);
    }

    private Button? FindChip(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is Button b && _chipsByButton.ContainsKey(b)) return b;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragItem is null || _dragButton is null || Items is null) return;
        var p = e.GetCurrentPoint(this).Position;
        if (!_dragging)
        {
            var dx = p.X - _pressPoint.X;
            var dy = p.Y - _pressPoint.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < DragThreshold) return;
            _dragging = true;
            SetDragVisuals(_dragButton, true);
        }

        if (_frames.Count == 0)
        {
            var generic = new Rect(0, 0, _dragButton.ActualWidth, _dragButton.ActualHeight);
            _frames[_dragItem] = generic;
        }

        var from = Items.IndexOf(_dragItem);
        if (from < 0) return;
        var target = FindNearestIndex(p);
        if (target < 0 || target >= Items.Count) return;
        if (target != from) Items.Move(from, target);
    }

    private int FindNearestIndex(Point p)
    {
        var bestIndex = -1;
        var bestDistance = double.MaxValue;
        if (Items is null) return -1;
        for (var i = 0; i < Items.Count; i++)
        {
            if (!_frames.TryGetValue(Items[i], out var rect)) continue;
            var d = Math.Abs(p.X - (rect.X + rect.Width / 2.0));
            if (d < bestDistance)
            {
                bestDistance = d;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        => FinishDrag(release: true, allowAnnounce: true);

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
        => FinishDrag(release: false, allowAnnounce: false);

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => FinishDrag(release: false, allowAnnounce: false);

    private void FinishDrag(bool release, bool allowAnnounce)
    {
        if (_dragItem is null || _dragButton is null) return;
        var chip = _dragButton;
        var item = _dragItem;
        var changed = _dragging && _orderAtDragStart != CurrentOrderString();
        if (_dragging) SetDragVisuals(chip, false);
        _dragItem = null;
        _dragButton = null;
        _dragging = false;
        if (release && _capturedPointer is { } captured)
        {
            try { ReleasePointerCapture(captured); }
            catch { }
        }
        _capturedPointer = null;
        if (changed)
        {
            OrderChanged?.Invoke(this, EventArgs.Empty);
            if (allowAnnounce)
            {
                Announce(item);
                chip.Focus(FocusState.Programmatic);
            }
        }
    }

    private string CurrentOrderString()
    {
        if (Items is null) return string.Empty;
        var parts = new List<string>(Items.Count);
        foreach (var item in Items) parts.Add(item.Provider.ToString());
        return string.Join(",", parts);
    }

    private void SetDragVisuals(Button chip, bool on)
    {
        if (on)
        {
            if (DragBackground is { } bg) chip.Background = bg;
            if (DragBorder is { } br) chip.BorderBrush = br;
            chip.BorderThickness = new Thickness(DragBorderThickness);
            chip.RenderTransformOrigin = new Point(0.5, 0.5);
            chip.RenderTransform = new ScaleTransform { ScaleX = DragScale, ScaleY = DragScale };
            Canvas.SetZIndex(chip, 10);
        }
        else
        {
            chip.ClearValue(Control.BackgroundProperty);
            chip.ClearValue(Control.BorderBrushProperty);
            chip.ClearValue(Control.BorderThicknessProperty);
            chip.RenderTransform = null;
            chip.RenderTransformOrigin = new Point(0, 0);
            Canvas.SetZIndex(chip, 0);
        }
    }

    private void OnStripKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Items is null) return;
        var isAlt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (!isAlt) return;
        if (e.Key != VirtualKey.Left && e.Key != VirtualKey.Right) return;

        var chip = _focusedChip ?? (FocusManager.GetFocusedElement(XamlRoot) as Button);
        if (chip is null) return;
        if (!_chipsByButton.TryGetValue(chip, out var item)) return;
        var offset = e.Key == VirtualKey.Right ? 1 : -1;
        var index = Items.IndexOf(item);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= Items.Count) return;

        Items.Move(index, target);
        chip.Focus(FocusState.Programmatic);
        OrderChanged?.Invoke(this, EventArgs.Empty);
        Announce(item);
        e.Handled = true;
    }

    private void Announce(MetadataProviderOrderItem item)
    {
        if (Items is null) return;
        var index = Items.IndexOf(item);
        if (index < 0) return;
        AnnounceRequested?.Invoke(this, string.Format(
            CultureInfo.CurrentCulture, "{0} — {1}/{2}", item.DisplayName, index + 1, Items.Count));
    }
}
