// W10.28-rf6: Menu Bar section-order chip cloud.
//
// Port of macOS Sources/Features/MenuBar/Views/MenuBarSectionOrderView.swift
// (MenuBarSectionOrderNSView + MenuBarSectionChipView). Renders the order
// editor as a horizontally-wrapping cloud of pill chips with pointer drag
// and Alt+Arrow keyboard reorders. Toggling a visibility flag dimms the
// matching chip via the ShownForeground/HiddenForeground brush swap; the
// drag handle and the chip background stay identical to the macOS
// MenuBarSectionChipView.updateColors behaviour.
//
// Intentional differences from the Swift implementation, recorded for
// follow-up review:
//   * No shadow on the dragged chip: WinUI shadow compositing on a
//     transformed Button is unreliable across themes, so the drag state is
//     expressed through the tinted fill + accent border + 1.04 scale only.
//   * No 180 ms NSAnimation cross-fade on reflow: layout invalidates
//     synchronously, the visible wrap reflows in one frame.
//   * Live reflow on the nearest-centre pointer position (instead of a
//     floating dragged chip that settles on drop): the chip under the
//     pointer is reordered to the dragged item's index on every move that
//     crosses a chip boundary, which keeps focus and pointer capture
//     stable and avoids the floating-chip clipping on the page chrome.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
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

public sealed class MenuBarSectionOrderCloud : Panel
{
    // Layout constants copied from the macOS reference; keep in sync with
    // MenuBarSectionChipView and MenuBarSectionOrderNSView.
    private const double ChipHeight = 29.0;
    private const double RowPitch = 37.0;
    private const double ColumnGap = 7.0;
    private const double DragThreshold = 2.0;
    private const double IconBoxWidth = 13.0;
    private const double HandleBoxWidth = 10.0;
    private const double ContentGap = 6.0;
    private const double ChipHorizontalPadding = 10.0;
    private const double DragScale = 1.04;
    private const double DragBorderThickness = 1.5;

    private readonly Dictionary<MenuBarSectionOrderItem, Button> _chips = new();
    private readonly Dictionary<Button, MenuBarSectionOrderItem> _chipsByButton = new();
    private readonly Dictionary<MenuBarSectionOrderItem, Rect> _frames = new();
    private Button? _focusedChip;

    // Drag state.
    private MenuBarSectionOrderItem? _dragItem;
    private Button? _dragButton;
    private Pointer? _capturedPointer;
    private Point _pressPoint;
    private bool _dragging;
    private string _orderAtDragStart = string.Empty;

    public MenuBarSectionOrderCloud()
    {
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnPointerCaptureLost), true);
        KeyDown += OnCloudKeyDown;
    }

    public event EventHandler? OrderChanged;

    public event EventHandler<string>? AnnounceRequested;

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items),
        typeof(System.Collections.ObjectModel.ObservableCollection<MenuBarSectionOrderItem>),
        typeof(MenuBarSectionOrderCloud),
        new PropertyMetadata(null, (d, _) => ((MenuBarSectionOrderCloud)d).OnItemsChanged()));

    public System.Collections.ObjectModel.ObservableCollection<MenuBarSectionOrderItem>? Items
    {
        get => (System.Collections.ObjectModel.ObservableCollection<MenuBarSectionOrderItem>?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public static readonly DependencyProperty ChipStyleProperty = DependencyProperty.Register(
        nameof(ChipStyle), typeof(Style), typeof(MenuBarSectionOrderCloud),
        new PropertyMetadata(null, (d, _) => ((MenuBarSectionOrderCloud)d).OnChipStyleChanged()));

    public Style? ChipStyle
    {
        get => (Style?)GetValue(ChipStyleProperty);
        set => SetValue(ChipStyleProperty, value);
    }

    public static readonly DependencyProperty ShownForegroundProperty = DependencyProperty.Register(
        nameof(ShownForeground), typeof(Brush), typeof(MenuBarSectionOrderCloud),
        new PropertyMetadata(null, (d, _) => ((MenuBarSectionOrderCloud)d).ApplyAllChipStates()));

    public Brush? ShownForeground
    {
        get => (Brush?)GetValue(ShownForegroundProperty);
        set => SetValue(ShownForegroundProperty, value);
    }

    public static readonly DependencyProperty HiddenForegroundProperty = DependencyProperty.Register(
        nameof(HiddenForeground), typeof(Brush), typeof(MenuBarSectionOrderCloud),
        new PropertyMetadata(null, (d, _) => ((MenuBarSectionOrderCloud)d).ApplyAllChipStates()));

    public Brush? HiddenForeground
    {
        get => (Brush?)GetValue(HiddenForegroundProperty);
        set => SetValue(HiddenForegroundProperty, value);
    }

    public static readonly DependencyProperty HandleForegroundProperty = DependencyProperty.Register(
        nameof(HandleForeground), typeof(Brush), typeof(MenuBarSectionOrderCloud),
        new PropertyMetadata(null, (d, _) => ((MenuBarSectionOrderCloud)d).ApplyAllChipStates()));

    public Brush? HandleForeground
    {
        get => (Brush?)GetValue(HandleForegroundProperty);
        set => SetValue(HandleForegroundProperty, value);
    }

    public static readonly DependencyProperty DragBackgroundProperty = DependencyProperty.Register(
        nameof(DragBackground), typeof(Brush), typeof(MenuBarSectionOrderCloud),
        new PropertyMetadata(null));

    public Brush? DragBackground
    {
        get => (Brush?)GetValue(DragBackgroundProperty);
        set => SetValue(DragBackgroundProperty, value);
    }

    public static readonly DependencyProperty DragBorderProperty = DependencyProperty.Register(
        nameof(DragBorder), typeof(Brush), typeof(MenuBarSectionOrderCloud),
        new PropertyMetadata(null));

    public Brush? DragBorder
    {
        get => (Brush?)GetValue(DragBorderProperty);
        set => SetValue(DragBorderProperty, value);
    }

    private void OnItemsChanged()
    {
        if (_itemsSubscription is not null)
        {
            _itemsSubscription.CollectionChanged -= OnItemsCollectionChanged;
            foreach (var item in _itemsSubscription)
                item.PropertyChanged -= OnItemPropertyChanged;
            _itemsSubscription = null;
        }

        if (Items is { } items)
        {
            _itemsSubscription = items;
            items.CollectionChanged += OnItemsCollectionChanged;
            foreach (var item in items)
                item.PropertyChanged += OnItemPropertyChanged;
        }

        RebuildChips();
        InvalidateMeasure();
    }

    private void OnChipStyleChanged()
    {
        var style = ChipStyle;
        foreach (var chip in _chips.Values)
            chip.Style = style;
    }

    private System.Collections.ObjectModel.ObservableCollection<MenuBarSectionOrderItem>? _itemsSubscription;

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move)
        {
            // Layout, TabIndex, PositionInSet and _frames all follow Items
            // order; Children only holds the chip instances.
            UpdateChipMetadata();
            InvalidateMeasure();
            return;
        }

        if (e.OldItems is not null)
        {
            foreach (var obj in e.OldItems)
                if (obj is MenuBarSectionOrderItem item)
                    item.PropertyChanged -= OnItemPropertyChanged;
        }
        if (e.NewItems is not null)
        {
            foreach (var obj in e.NewItems)
                if (obj is MenuBarSectionOrderItem item)
                    item.PropertyChanged += OnItemPropertyChanged;
        }
        RebuildChips();
        InvalidateMeasure();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.MenuBarSectionOrderItem.IsShown) &&
            sender is MenuBarSectionOrderItem item &&
            _chips.TryGetValue(item, out var chip))
        {
            ApplyChipState(chip, item);
        }
    }

    private void RebuildChips()
    {
        _dragItem = null;
        _dragButton = null;
        _dragging = false;
        _capturedPointer = null;
        _focusedChip = null;

        foreach (var (existing, _) in _chips)
            existing.PropertyChanged -= OnItemPropertyChanged;
        _chips.Clear();
        _chipsByButton.Clear();
        Children.Clear();

        if (Items is null) return;

        var style = ChipStyle;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            item.PropertyChanged -= OnItemPropertyChanged;
            item.PropertyChanged += OnItemPropertyChanged;

            var chip = new Button { Style = style };
            chip.Content = BuildChipContent(item);
            chip.TabIndex = i;
            AutomationProperties.SetName(chip, item.DisplayName);
            AutomationProperties.SetPositionInSet(chip, i + 1);
            AutomationProperties.SetSizeOfSet(chip, Items.Count);
            chip.GotFocus += OnChipGotFocus;
            chip.LostFocus += OnChipLostFocus;

            _chips[item] = chip;
            _chipsByButton[chip] = item;
            ApplyChipState(chip, item);
            Children.Add(chip);
        }
    }

    private void UpdateChipMetadata()
    {
        if (Items is null) return;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_chips.TryGetValue(item, out var chip)) continue;
            chip.TabIndex = i;
            AutomationProperties.SetPositionInSet(chip, i + 1);
            AutomationProperties.SetSizeOfSet(chip, Items.Count);
        }
    }

    private FrameworkElement BuildChipContent(MenuBarSectionOrderItem item)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = ContentGap,
        };

        var icon = new FontIcon
        {
            Glyph = SectionGlyph(item.Key),
            FontSize = 12,
            Width = IconBoxWidth,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(icon);

        var title = new TextBlock
        {
            Text = item.DisplayName,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        panel.Children.Add(title);

        var handle = new FontIcon
        {
            Glyph = HandleGlyph(),
            FontSize = 8,
            Width = HandleBoxWidth,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (HandleForeground is { } hf) handle.Foreground = hf;
        panel.Children.Add(handle);

        return panel;
    }

    private void OnChipGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button chip)
            _focusedChip = chip;
    }

    private void OnChipLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button chip && ReferenceEquals(_focusedChip, chip))
            _focusedChip = null;
    }

    private void ApplyAllChipStates()
    {
        foreach (var (item, chip) in _chips)
            ApplyChipState(chip, item);
    }

    private void ApplyChipState(Button chip, MenuBarSectionOrderItem item)
    {
        chip.Foreground = item.IsShown ? ShownForeground : HiddenForeground;
        if (chip.Content is StackPanel panel && panel.Children.Count >= 3 && panel.Children[2] is FontIcon handle && HandleForeground is { } hf)
            handle.Foreground = hf;
    }

    private static string SectionGlyph(string key)
    {
        if (Application.Current?.Resources is { } resources && resources.TryGetValue(GlyphResourceKey(key), out var value) && value is string s)
            return s;
        return string.Empty;
    }

    private static string HandleGlyph()
    {
        if (Application.Current?.Resources is { } resources && resources.TryGetValue("IconDragHandle", out var value) && value is string s)
            return s;
        return string.Empty;
    }

    private static string GlyphResourceKey(string key) => key switch
    {
        "serverVersion" => "IconVersion",
        "serverAddress" => "IconAddress",
        "recentMaterial" => "IconMaterial",
        "activeTorrents" => "IconActiveTorrents",
        "cache" => "IconCache",
        "speed" => "IconSpeed",
        "quickActions" => "IconQuickActions",
        "restart" => "IconRestart",
        "qrCode" => "IconQr",
        "settings" => "IconSettings",
        _ => string.Empty,
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        var rowWidth = double.IsInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : Math.Max(availableSize.Width, 1);
        var maxRowWidth = 0.0;
        var x = 0.0;
        var y = 0.0;
        var rowMaxWidth = 0.0;

        if (Items is not null)
        {
            foreach (var item in Items)
            {
                if (!_chips.TryGetValue(item, out var chip)) continue;
                chip.Measure(new Size(double.PositiveInfinity, ChipHeight));
                var w = chip.DesiredSize.Width;
                if (x > 0 && x + w > rowWidth)
                {
                    if (rowMaxWidth > maxRowWidth) maxRowWidth = rowMaxWidth;
                    x = 0;
                    y += RowPitch;
                    rowMaxWidth = 0;
                }
                x += w + ColumnGap;
                if (w > rowMaxWidth) rowMaxWidth = w;
            }
        }

        if (rowMaxWidth > maxRowWidth) maxRowWidth = rowMaxWidth;
        var usedWidth = double.IsInfinity(rowWidth) ? maxRowWidth : rowWidth;
        return new Size(usedWidth, y + ChipHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _frames.Clear();
        var rowWidth = Math.Max(finalSize.Width, 1);
        var x = 0.0;
        var y = 0.0;

        if (Items is not null)
        {
            foreach (var item in Items)
            {
                if (!_chips.TryGetValue(item, out var chip)) continue;
                var w = chip.DesiredSize.Width;
                if (x > 0 && x + w > rowWidth)
                {
                    x = 0;
                    y += RowPitch;
                }
                var rect = new Rect(x, y, Math.Min(w, rowWidth), ChipHeight);
                chip.Arrange(rect);
                _frames[item] = rect;
                x += rect.Width + ColumnGap;
            }
        }

        return finalSize;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragItem is not null) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        var source = e.OriginalSource as DependencyObject;
        var chip = FindChip(source);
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
            // Fallback when arrange has not run yet (first move before any
            // layout pass completed). Use the chip's current arranged rect.
            var generic = new Rect(0, 0, _dragButton.ActualWidth, _dragButton.ActualHeight);
            _frames[_dragItem] = generic;
        }

        var from = Items.IndexOf(_dragItem);
        if (from < 0) return;
        var target = FindNearestIndex(p);
        if (target < 0 || target >= Items.Count) return;
        if (target != from)
        {
            Items.Move(from, target);
        }
    }

    private int FindNearestIndex(Point p)
    {
        var bestIndex = -1;
        var bestDistance = double.MaxValue;
        if (Items is null) return -1;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_frames.TryGetValue(item, out var rect)) continue;
            var cx = rect.X + rect.Width / 2.0;
            var cy = rect.Y + rect.Height / 2.0;
            var dx = p.X - cx;
            var dy = p.Y - cy;
            var d = dx * dx + dy * dy;
            if (d < bestDistance)
            {
                bestDistance = d;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        FinishDrag(release: true, allowAnnounce: true);
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        FinishDrag(release: false, allowAnnounce: false);
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        // Capture loss fires after the platform takes the pointer back
        // (e.g. system gesture). Treat it as a release without announcement.
        FinishDrag(release: false, allowAnnounce: false);
    }

    private void FinishDrag(bool release, bool allowAnnounce)
    {
        if (_dragItem is null || _dragButton is null) return;
        var chip = _dragButton;
        var item = _dragItem;
        var changed = _dragging && _orderAtDragStart != CurrentOrderString();
        if (_dragging)
            SetDragVisuals(chip, false);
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
        return string.Join(",", Items.Select(item => item.Key));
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

    private void OnCloudKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Items is null) return;
        var isAlt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down));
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

    private void Announce(ViewModels.MenuBarSectionOrderItem item)
    {
        if (Items is null) return;
        var index = Items.IndexOf(item);
        if (index < 0) return;
        AnnounceRequested?.Invoke(this, string.Format(
            CultureInfo.CurrentCulture, "{0} — {1}/{2}", item.DisplayName, index + 1, Items.Count));
    }
}
