using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Utilities;
using TorrServe.Windows.Composition;
using TorrServe.Windows.Settings;
using TorrServe.Windows.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace TorrServe.Windows.Views;

/// <summary>
/// W10.28-rf1: tray popover. Reads the shared <see cref="TorrServerStatusViewModel"/>,
/// <see cref="SettingsViewModel"/> and <see cref="ITorrServerClient"/>; all actions
/// call the same lifecycle / update / navigation entry points as the main window.
/// No new poller: material and cache refresh on open and on the existing 2 s
/// speed tick while the popover is visible (macOS menuBarMaterialTimer).
/// </summary>
public sealed partial class SystemTrayWidget : UserControl
{
    private readonly TorrServerStatusViewModel _status;
    private readonly SettingsViewModel _settings;
    private readonly ITorrServerClient _client;
    private readonly Action _quit;
    private readonly Brush _dividerBrush;
    private readonly FontFamily _monospaceFont = new("Consolas");
    private readonly FontFamily _uiFont = new("Segoe UI");

    // W10.28-rf5: glyph codes live in Styles/Icons.xaml (single icon vocabulary).
    private static string IconGlyph(string key) => (string)Application.Current.Resources[key];

    // W11-rf1: W10.28-rf5's ResourceLoader retry lived here; Loc centralizes
    // the path-form lookup and the active language.
    private static string Loc(string key) => TorrServe.Windows.Localization.Loc.Get(key);

    // W10.28-rf3: popover shell geometry in DIPs. The arrow canvas is 8 DIP
    // tall and the body corner radius matches the XAML Border.
    private const double ArrowRowHeight = 8;
    private const double PopoverRadius = 12;
    private bool _arrowAtTop = true;
    private double _arrowCenterX = 190;

    private bool _isVisible;
    private int _materialGeneration;
    private bool _fetchingMaterial;
    private bool _isLoadingMaterial;

    private int? _activeTorrentCount;
    private bool _materialIsActive;
    private string? _activeTitle;
    private string _activeSizeText = string.Empty;
    private double? _bufferProgress;
    private int _seeders;
    private int _peers;
    private bool _hasCacheSnapshot;
    private long _cacheUsed;
    private long _cacheCapacity;

    private bool _showsQRCode;
    private string _webUIAddress = string.Empty;
    private string? _qrImageAddress;
    private bool[,]? _qrMatrix;

    private bool _copiedAddress;
    private int _copyGeneration;
    private string _sectionsSignature = string.Empty;
    // S2-DEF-01: last rendered sparkline inputs; skip rebuilding the WinRT
    // PointCollections when neither the samples nor the canvas changed.
    private double[]? _sparklineValues;
    private double _sparklineWidth;
    private double _sparklineHeight;

    // W10.28-rf7: footer status under the Download button.
    private bool _downloadDone;
    private string? _downloadError;

    public SystemTrayWidget(IServiceProvider services, Action onQuit)
    {
        _status = services.GetRequiredService<TorrServerStatusViewModel>();
        _settings = services.GetRequiredService<SettingsViewModel>();
        _client = services.GetRequiredService<ITorrServerClient>();
        _quit = onQuit;
        InitializeComponent();
        _dividerBrush = SectionsFooterDivider.Fill;
        SpeedGridLine1.StrokeDashArray = new DoubleCollection { 3, 4 };
        SpeedGridLine2.StrokeDashArray = new DoubleCollection { 3, 4 };
        ApplyLanguageTexts();
        _status.PropertyChanged += OnStatusPropertyChanged;
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        _settings.MenuBarPreferencesChanged += OnMenuBarPreferencesChanged;
        _settings.TorrServerExecutableChanged += OnTorrServerExecutableChanged;
        TorrServe.Windows.Settings.AppLanguageSettings.Changed += OnAppLanguageChanged;
        RefreshWebUIAddress();
        Refresh();
    }

    // W11-rf1: live language switch. The code-built tooltips and section
    // labels are re-applied here; the loc:Loc.Uid elements on the widget are
    // refreshed by Loc.Refresh().
    private void OnAppLanguageChanged(object? sender, EventArgs e)
    {
        if (!_isVisible) return;
        if (DispatcherQueue is not null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(ApplyLanguageTexts);
            return;
        }
        ApplyLanguageTexts();
    }

    private void ApplyLanguageTexts()
    {
        ToolTipService.SetToolTip(CacheSection, Loc("Tray.Cache.Tooltip"));
        ToolTipService.SetToolTip(RestartButton, Loc("Tray.Restart.Tooltip"));
        ToolTipService.SetToolTip(WindowButton, Loc("Tray.OpenWindow"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(WindowButton, Loc("Tray.OpenWindow"));
        Refresh();
    }

    /// <summary>Raised when the content height or arrow side should be re-measured.</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>Raised when an action should close the popover before acting.</summary>
    public event EventHandler? DismissRequested;

    private bool IsServerRunning => _status.Status == TorrServerHealthState.Healthy;

    /// <summary>Called when the popup opens.</summary>
    public void OnShown()
    {
        _isVisible = true;
        _showsQRCode = _settings.MenuBarShowQRCode && _settings.MenuBarExpandQRCodeOnOpen;
        RefreshWebUIAddress();
        ApplyLanguageTexts();
        _ = RefreshMaterialAsync();
    }

    /// <summary>Called when the popup hides.</summary>
    public void OnHidden()
    {
        _isVisible = false;
        _materialGeneration++;
        _fetchingMaterial = false;
        _isLoadingMaterial = false;
        _downloadDone = false;
        _downloadError = null;
    }

    /// <summary>Positions the arrow: top points at an icon above, bottom at an icon below.</summary>
    public void SetArrow(bool top, double offsetX)
    {
        _arrowAtTop = top;
        ArrowTopCanvas.Visibility = top ? Visibility.Visible : Visibility.Collapsed;
        ArrowBottomCanvas.Visibility = top ? Visibility.Collapsed : Visibility.Visible;
        var polygon = top ? ArrowTopPolygon : ArrowBottomPolygon;
        var width = !double.IsNaN(Width) && Width > 0 ? Width : (ActualWidth > 0 ? ActualWidth : 380);
        var clamped = Math.Clamp(offsetX - 8, 12, Math.Max(12, width - 28));
        Canvas.SetLeft(polygon, clamped);
        // Arrow polygon is 16 DIP wide; CenterX = left + 8.
        _arrowCenterX = clamped + 8;
        UpdatePopoverRim();
    }

    /// <summary>
    /// W10.28-rf7: installs the pre-composited AA silhouette and blurred desktop
    /// image behind the popover content.
    /// </summary>
    public void SetBackdropImage(ImageSource? image)
    {
        RootGrid.Background = image is null
            ? null
            : new ImageBrush { ImageSource = image, Stretch = Stretch.Fill };
    }

    public void Refresh()
    {
        // S2-DEF-01: hidden popover performs no visual refresh; OnShown
        // rebuilds from current state when it opens.
        if (!_isVisible) return;
        if (DispatcherQueue is not null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(Refresh);
            return;
        }

        var running = IsServerRunning;
        if (!running) ClearMaterialState();

        StatusDot.Fill = _status.ActiveBrush;
        StatusText.Text = _status.SidebarStatusText;
        HeaderSpeedText.Text = _status.SpeedText;
        HeaderSpeedText.Visibility = Visible(running && _settings.MenuBarShowSpeed);

        RefreshVersionSection();
        RefreshAddressSection();
        RefreshMaterialSection();
        ActiveTorrentsText.Text = _activeTorrentCount?.ToString(CultureInfo.InvariantCulture) ?? "—";
        RefreshCacheSection(running);
        RefreshSpeedSection();
        RefreshQuickActions(running);
        RefreshQrSection();
        RebuildSections();
    }

    private void RefreshVersionSection()
    {
        ServerVersionSection.Visibility = Visible(_settings.MenuBarShowServerVersion || _settings.MenuBarShowUpdateStatus);
        VersionRow.Visibility = Visible(_settings.MenuBarShowServerVersion);
        UpdateStatusButton.Visibility = Visible(_settings.MenuBarShowUpdateStatus);
        var installed = _settings.UpdatesInstalledVersion;
        InstalledVersionText.Text = string.IsNullOrWhiteSpace(installed) || installed == "-" ? "—" : installed;
        UpdateStatusText.Text = UpdateStatusLabel();
        var hasUpdate = _settings.AvailableTorrServerUpdate is not null;
        UpdateStatusIcon.Glyph = hasUpdate ? IconGlyph("IconUpdatesAvailable") : IconGlyph("IconUpdatesCurrent");
        // macOS keeps the update row secondary until an update is actually offered.
        // XAML already paints it secondary; only the accent state needs a code swap.
        var rowFg = ThemeBrush(hasUpdate ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        if (rowFg is not null)
        {
            UpdateStatusIcon.Foreground = rowFg;
            UpdateStatusText.Foreground = rowFg;
            UpdateStatusChevron.Foreground = rowFg;
        }
    }

    private static Brush? ThemeBrush(string key)
    {
        try { return Application.Current.Resources[key] as Brush; }
        catch { return null; }
    }

    private string UpdateStatusLabel()
    {
        if (_settings.IsInstallingTorrServerUpdate) return Loc("Tray.Updates.Installing");
        if (_settings.IsCheckingForTorrServerUpdates) return Loc("Tray.Updates.Checking");
        if (_settings.AvailableTorrServerUpdate is { } update)
            return string.Format(CultureInfo.CurrentCulture, Loc("Tray.Updates.Available"), update.LatestVersion);
        return Loc("Tray.Updates.Check");
    }

    private void RefreshAddressSection()
    {
        var showAddress = _settings.MenuBarShowServerAddress;
        var showCopy = _settings.MenuBarShowCopyAddress;
        ServerAddressSection.Visibility = Visible(showAddress || showCopy);
        AddressText.Visibility = Visible(showAddress);
        if (showAddress)
        {
            AddressText.Text = string.IsNullOrEmpty(_webUIAddress) ? "—" : _webUIAddress;
            AddressText.FontFamily = _monospaceFont;
            AddressText.FontSize = 11.5;
            ToolTipService.SetToolTip(AddressText, _webUIAddress);
        }
        else
        {
            AddressText.Text = Loc("Tray.CopyAddress");
            AddressText.FontFamily = _uiFont;
            AddressText.FontSize = 12;
            ToolTipService.SetToolTip(AddressText, null);
        }
        CopyAddressButton.Visibility = Visible(showCopy);
        CopyAddressButton.IsEnabled = !string.IsNullOrEmpty(_webUIAddress);
        UpdateCopyState();
    }

    private void UpdateCopyState()
    {
        CopyAddressIcon.Glyph = _copiedAddress ? IconGlyph("IconCopied") : IconGlyph("IconCopy");
        var label = Loc(_copiedAddress ? "Tray.AddressCopied" : "Tray.CopyAddress");
        ToolTipService.SetToolTip(CopyAddressButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CopyAddressButton, label);
    }

    private void RefreshMaterialSection()
    {
        RecentMaterialSection.Visibility = Visible(_settings.MenuBarShowRecentMaterial);
        MaterialHeaderText.Text = Loc(_materialIsActive ? "Tray.Material.NowStreaming" : "Tray.Material.Latest");
        MaterialLoadingRing.IsActive = _isLoadingMaterial;
        MaterialLoadingRing.Visibility = Visible(_isLoadingMaterial);

        var hasTitle = !string.IsNullOrEmpty(_activeTitle);
        MaterialActivePanel.Visibility = Visible(hasTitle);
        NoMaterialPanel.Visibility = Visible(!hasTitle);
        if (!hasTitle) return;

        ApplyMaterialTitle();
        MaterialSizeText.Text = _activeSizeText;
        MaterialSizeText.Visibility = Visible(!string.IsNullOrEmpty(_activeSizeText));
        BufferPanel.Visibility = Visible(_bufferProgress.HasValue);
        if (_bufferProgress is double progress)
        {
            // macOS .percent.precision(.fractionLength(0)) renders "42 %" with a
            // non-breaking space before the sign.
            BufferPercentText.Text = (progress * 100).ToString("0", CultureInfo.InvariantCulture) + "\u00A0%";
        }
        UpdateBufferBar();
        SeedsText.Text = string.Format(CultureInfo.CurrentCulture, Loc("Tray.Seeds"), _seeders);
        PeersText.Text = string.Format(CultureInfo.CurrentCulture, Loc("Tray.Peers"), _peers);
    }

    // macOS Text.truncationMode(.middle): keep head and tail, elide the center
    // with U+2026 once the measured single line exceeds the available width.
    private void OnMaterialTitleSizeChanged(object sender, SizeChangedEventArgs e) => ApplyMaterialTitle();

    private void ApplyMaterialTitle()
    {
        var title = _activeTitle ?? string.Empty;
        var width = MaterialTitleText.ActualWidth;
        var text = width > 0 ? TruncateMiddle(title, width, MaterialTitleText) : title;
        if (MaterialTitleText.Text != text) MaterialTitleText.Text = text;
    }

    private static string TruncateMiddle(string text, double maxWidth, TextBlock style)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0 || text.Length < 2) return text;
        var probe = new TextBlock
        {
            FontFamily = style.FontFamily,
            FontSize = style.FontSize,
            FontWeight = style.FontWeight,
            FontStyle = style.FontStyle,
            TextWrapping = TextWrapping.NoWrap,
        };
        if (MeasureTextWidth(probe, text) <= maxWidth) return text;
        var lo = 1;
        var hi = text.Length - 1;
        var best = "…";
        while (lo <= hi)
        {
            var keep = (lo + hi) / 2;
            var head = (keep + 1) / 2;
            var tail = keep / 2;
            var candidate = text.Substring(0, head) + "…" + text.Substring(text.Length - tail);
            if (MeasureTextWidth(probe, candidate) <= maxWidth)
            {
                best = candidate;
                lo = keep + 1;
            }
            else
            {
                hi = keep - 1;
            }
        }
        return best;
    }

    private static double MeasureTextWidth(TextBlock probe, string text)
    {
        probe.Text = text;
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private void OnBufferTrackSizeChanged(object sender, SizeChangedEventArgs e) => UpdateBufferBar();

    private void UpdateBufferBar()
    {
        var track = BufferTrack.ActualWidth;
        var fraction = Math.Clamp(_bufferProgress ?? 0, 0, 1);
        BufferProgressFill.Width = Math.Max(0, track * fraction);
    }

    private void RefreshCacheSection(bool running)
    {
        CacheSection.Visibility = Visible(_settings.MenuBarShowCache);
        if (!running)
        {
            CacheValueText.Text = Loc("Tray.Cache.Stopped");
            CacheTrack.Visibility = Visibility.Collapsed;
            return;
        }
        if (!_hasCacheSnapshot)
        {
            CacheValueText.Text = Loc("Tray.Cache.Unavailable");
            CacheTrack.Visibility = Visibility.Collapsed;
            return;
        }
        if (_cacheCapacity <= 0)
        {
            CacheValueText.Text = Loc("Tray.Cache.Empty");
            CacheTrack.Visibility = Visibility.Collapsed;
            return;
        }
        CacheValueText.Text = $"{FormatUsageBytes(_cacheUsed)} / {FormatUsageBytes(_cacheCapacity)}";
        CacheTrack.Visibility = Visibility.Visible;
        UpdateCacheBar();
    }

    private void OnCacheTrackSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCacheBar();

    private void UpdateCacheBar()
    {
        var track = CacheTrack.ActualWidth;
        var fraction = _cacheCapacity > 0 ? Math.Clamp((double)_cacheUsed / _cacheCapacity, 0, 1) : 0;
        CacheProgressFill.Width = Math.Max(0, track * fraction);
    }

    private void RefreshSpeedSection()
    {
        SpeedSection.Visibility = Visible(_settings.MenuBarShowSpeed);
        SpeedSectionText.Text = _status.SpeedText;
        UpdateSparkline(_status.SpeedSamples);
    }

    private void RefreshQuickActions(bool running)
    {
        QuickActionsSection.Visibility = Visible(_settings.MenuBarShowQuickActions);
        StartStopText.Text = Loc(_status.CanStop ? "Tray.Stop" : "Tray.Start");
        StartStopIcon.Glyph = _status.CanStop ? IconGlyph("IconStop") : IconGlyph("IconPlay");
        StartStopButton.IsEnabled = (_status.CanStop || _status.CanStart) && !_status.IsLifecycleBusy;
        ToolTipService.SetToolTip(StartStopButton, _status.LifecycleTooltip);
        WebUIButton.IsEnabled = !_status.HasUpdateActivity && !_status.IsLifecycleBusy;
        WindowButton.IsEnabled = true;

        RestartSection.Visibility = Visible(_settings.MenuBarShowRestart);
        RestartButton.IsEnabled = running && _status.CanStop;

        // W10.28-rf7: macOS blocks download while the app-owned server runs
        // (AppDelegate+Monitoring.swift canDownload=false for .running). An
        // externally-started TorrServer is not owned by the process manager and the
        // download only stages a new binary, so allow it (CanStop is true only
        // for the manager-owned "Running" lifecycle kind).
        var managerOwnedRunning = _status.CanStop;
        var canDownload = !managerOwnedRunning
            && !_status.IsLifecycleBusy
            && !_status.HasUpdateActivity
            && _settings.CanDownloadLatest
            && !_settings.IsDownloadingLatest;
        DownloadButton.IsEnabled = canDownload;
        DownloadButton.Opacity = canDownload ? 1.0 : 0.5;
        ToolTipService.SetToolTip(DownloadButton,
            managerOwnedRunning ? Loc("Tray.Download.StopServer")
            : canDownload ? Loc("Tray.Download.Tooltip")
            : string.Empty);
        RefreshDownloadFooter();
    }

    private void RefreshQrSection()
    {
        QrCodeSection.Visibility = Visible(_settings.MenuBarShowQRCode);
        if (!_settings.MenuBarShowQRCode) _showsQRCode = false;
        QrToggleText.Text = Loc(_showsQRCode ? "Tray.HideQr" : "Tray.ShowQr");
        QrToggleChevron.Glyph = _showsQRCode ? IconGlyph("IconChevronUp") : IconGlyph("IconChevronDown");
        QrExpandPanel.Visibility = Visible(_showsQRCode);
        QrAddressText.Text = _webUIAddress;
        if (_showsQRCode) UpdateQrImage();
        SettingsSection.Visibility = Visible(_settings.MenuBarShowSettings);
    }

    private void UpdateQrImage()
    {
        if (_qrImageAddress == _webUIAddress && QrImage.Source is not null) return;
        _qrImageAddress = _webUIAddress;
        _qrMatrix = QrCodeGenerator.Encode(_webUIAddress);
        if (_qrMatrix is null)
        {
            QrImage.Source = null;
            return;
        }

        const int target = 154;
        var n = _qrMatrix.GetLength(0);
        var scale = Math.Max(1, target / (n + 8));
        var total = scale * (n + 8);
        var offset = (target - total) / 2;
        var pixels = new byte[target * target * 4];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = 255;
        for (var row = 0; row < n; row++)
        for (var col = 0; col < n; col++)
        {
            if (!_qrMatrix[row, col]) continue;
            var x0 = offset + (col + 4) * scale;
            var y0 = offset + (row + 4) * scale;
            for (var yy = y0; yy < y0 + scale; yy++)
            for (var xx = x0; xx < x0 + scale; xx++)
            {
                var index = (yy * target + xx) * 4;
                pixels[index] = 0;
                pixels[index + 1] = 0;
                pixels[index + 2] = 0;
                pixels[index + 3] = 255;
            }
        }
        var bitmap = new WriteableBitmap(target, target);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(pixels, 0, pixels.Length);
        }
        QrImage.Source = bitmap;
    }

    private void UpdateSparkline(IReadOnlyList<double> samples)
    {
        var width = SpeedCanvas.ActualWidth;
        var height = SpeedCanvas.ActualHeight;
        if (width <= 1 || height <= 1) return;

        SpeedGridLine1.X1 = 0;
        SpeedGridLine1.X2 = width;
        SpeedGridLine1.Y1 = height / 3.0;
        SpeedGridLine1.Y2 = height / 3.0;
        SpeedGridLine2.X1 = 0;
        SpeedGridLine2.X2 = width;
        SpeedGridLine2.Y1 = height * 2.0 / 3.0;
        SpeedGridLine2.Y2 = height * 2.0 / 3.0;

        var values = samples.Count == 0 ? new[] { 0.0, 0.0 } : samples.ToArray();
        if (values.Length <= 1)
        {
            _sparklineValues = null;
            SpeedPolyline.Points.Clear();
            SpeedAreaPolygon.Points.Clear();
            return;
        }
        if (_sparklineWidth == width && _sparklineHeight == height
            && _sparklineValues is not null && _sparklineValues.AsSpan().SequenceEqual(values))
            return;
        _sparklineWidth = width;
        _sparklineHeight = height;
        _sparklineValues = values;
        var maximum = Math.Max(values.Max(), 1.0);
        var denominator = Math.Max(values.Length - 1, 1);
        var points = new PointCollection();
        for (var i = 0; i < values.Length; i++)
        {
            var x = i / (double)denominator * width;
            var y = height - values[i] / maximum * (height - 6) - 3;
            points.Add(new global::Windows.Foundation.Point(x, y));
        }

        SpeedPolyline.Points = points;
        var area = new PointCollection
        {
            new global::Windows.Foundation.Point(points[0].X, height),
        };
        foreach (var point in points) area.Add(point);
        area.Add(new global::Windows.Foundation.Point(points[points.Count - 1].X, height));
        SpeedAreaPolygon.Points = area;
    }

    private bool IsSectionVisible(string key) => key switch
    {
        "serverVersion" => _settings.MenuBarShowServerVersion || _settings.MenuBarShowUpdateStatus,
        "serverAddress" => _settings.MenuBarShowServerAddress || _settings.MenuBarShowCopyAddress,
        "activeTorrents" => _settings.MenuBarShowActiveTorrents,
        "cache" => _settings.MenuBarShowCache,
        "restart" => _settings.MenuBarShowRestart,
        "settings" => _settings.MenuBarShowSettings,
        "recentMaterial" => _settings.MenuBarShowRecentMaterial,
        "speed" => _settings.MenuBarShowSpeed,
        "quickActions" => _settings.MenuBarShowQuickActions,
        "qrCode" => _settings.MenuBarShowQRCode,
        _ => false,
    };

    private FrameworkElement? SectionForKey(string key) => key switch
    {
        "serverVersion" => ServerVersionSection,
        "serverAddress" => ServerAddressSection,
        "activeTorrents" => ActiveTorrentsSection,
        "cache" => CacheSection,
        "restart" => RestartSection,
        "settings" => SettingsSection,
        "recentMaterial" => RecentMaterialSection,
        "speed" => SpeedSection,
        "quickActions" => QuickActionsSection,
        "qrCode" => QrCodeSection,
        _ => null,
    };

    private void RebuildSections()
    {
        var order = _settings.MenuBarSectionOrder.Count > 0
            ? _settings.GetMenuBarSectionOrderKeys()
            : MenuBarSettings.DefaultSectionOrder;
        var visible = order.Where(IsSectionVisible).ToArray();
        var signature = string.Join(",", visible) + "|" + (_showsQRCode ? "1" : "0");
        if (signature == _sectionsSignature) return;
        _sectionsSignature = signature;

        SectionsHost.Children.Clear();
        for (var i = 0; i < visible.Length; i++)
        {
            if (i > 0)
            {
                SectionsHost.Children.Add(new Rectangle
                {
                    Height = 1,
                    Fill = _dividerBrush,
                });
            }
            if (SectionForKey(visible[i]) is { } section)
            {
                SectionsHost.Children.Add(section);
            }
        }
        SectionsFooterDivider.Visibility = Visible(visible.Length > 0);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ClearMaterialState()
    {
        _activeTorrentCount = 0;
        _materialIsActive = false;
        _activeTitle = null;
        _activeSizeText = string.Empty;
        _bufferProgress = null;
        _seeders = 0;
        _peers = 0;
        _hasCacheSnapshot = false;
        _cacheUsed = 0;
        _cacheCapacity = 0;
        _isLoadingMaterial = false;
    }

    private async Task RefreshMaterialAsync()
    {
        if (!IsServerRunning)
        {
            ClearMaterialState();
            Refresh();
            return;
        }
        if (_fetchingMaterial) return;

        _fetchingMaterial = true;
        var generation = ++_materialGeneration;
        _isLoadingMaterial = true;
        Refresh();
        try
        {
            var torrents = await _client.ListTorrentsAsync().ConfigureAwait(true);
            if (generation != _materialGeneration || !_isVisible || !IsServerRunning) return;
            ApplyTorrents(torrents);
            await RefreshCacheAsync(torrents).ConfigureAwait(true);
            if (generation != _materialGeneration || !_isVisible || !IsServerRunning) return;
        }
        catch
        {
            if (generation == _materialGeneration && _isVisible)
            {
                if (DispatcherQueue.HasThreadAccess)
                {
                    ClearSelectedMaterial();
                    _activeTorrentCount = null;
                    _hasCacheSnapshot = false;
                }
                else
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (generation != _materialGeneration) return;
                        ClearSelectedMaterial();
                        _activeTorrentCount = null;
                        _hasCacheSnapshot = false;
                        Refresh();
                    });
                }
                return;
            }
            return;
        }
        finally
        {
            if (generation == _materialGeneration)
            {
                _isLoadingMaterial = false;
                _fetchingMaterial = false;
                Refresh();
                LayoutChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void ApplyTorrents(IReadOnlyList<NativeTorrent> torrents)
    {
        _activeTorrentCount = torrents.Count(t => t.IsActive);
        var active = torrents.FirstOrDefault(t => t.IsActive);
        var selected = active ?? torrents.FirstOrDefault();
        _materialIsActive = active is not null;
        _activeTitle = selected?.DisplayTitle;
        _activeSizeText = selected is null ? string.Empty : FormatFileSize(selected.TorrentSize);
        _bufferProgress = selected?.MenuBufferProgress;
        _seeders = selected?.ConnectedSeeders ?? 0;
        _peers = selected is null ? 0 : Math.Max(selected.ActivePeers, selected.TotalPeers);
    }

    private void ClearSelectedMaterial()
    {
        _materialIsActive = false;
        _activeTitle = null;
        _activeSizeText = string.Empty;
        _bufferProgress = null;
        _seeders = 0;
        _peers = 0;
    }

    private async Task RefreshCacheAsync(IReadOnlyList<NativeTorrent> torrents)
    {
        if (!_settings.MenuBarShowCache)
        {
            _hasCacheSnapshot = false;
            return;
        }
        var hashes = torrents
            .Where(t => t.IsActive && !string.IsNullOrEmpty(t.Hash))
            .Select(t => t.Hash)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (hashes.Length == 0)
        {
            _cacheUsed = 0;
            _cacheCapacity = 0;
            _hasCacheSnapshot = true;
            return;
        }
        try
        {
            var states = await Task.WhenAll(hashes.Select(hash => _client.GetCacheStateAsync(hash)))
                .ConfigureAwait(true);
            long used = 0;
            long capacity = 0;
            foreach (var state in states)
            {
                if (state.Filled < 0 || state.Capacity < state.Filled)
                {
                    _hasCacheSnapshot = false;
                    return;
                }
                checked
                {
                    used += state.Filled;
                    capacity += state.Capacity;
                }
            }
            _cacheUsed = used;
            _cacheCapacity = capacity;
            _hasCacheSnapshot = true;
        }
        catch
        {
            _hasCacheSnapshot = false;
        }
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        var value = (double)bytes;
        const double gb = 1024.0 * 1024.0 * 1024.0;
        if (value >= gb)
            return (value / gb).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        return (value / (1024.0 * 1024.0)).ToString("0", CultureInfo.InvariantCulture) + " MB";
    }

    private static string FormatUsageBytes(long bytes)
    {
        const double mb = 1024.0 * 1024.0;
        const double gb = mb * 1024.0;
        if (bytes >= (long)gb)
            return (bytes / gb).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
        return (bytes / mb).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
    }

    private void RefreshWebUIAddress()
    {
        _webUIAddress = ResolveWebUIAddress();
        _qrMatrix = null;
        _qrImageAddress = null;
    }

    private static string ResolveWebUIAddress()
    {
        var baseUri = AppServices.GetDefaultTorrServerBaseUri(App.Services);
        var port = baseUri.IsDefaultPort
            ? (string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80)
            : baseUri.Port;
        var host = baseUri.Host;
        if (string.IsNullOrWhiteSpace(host)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "127.0.0.1"
            || host == "::1")
        {
            host = TryGetPreferredIPv4() ?? "localhost";
        }
        return $"http://{host}:{port}";
    }

    private static string? TryGetPreferredIPv4()
    {
        try
        {
            var candidates = new List<(int Priority, string Address)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var priority = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                    ? 0
                    : 1;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var address = unicast.Address.ToString();
                    if (address.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    if (address.StartsWith("127.", StringComparison.Ordinal)) continue;
                    candidates.Add((priority, address));
                }
            }
            return candidates.OrderBy(c => c.Priority).Select(c => c.Address).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    // S2-DEF-01: visual refresh for status/update changes is owned by
    // SystemTrayRefreshDispatcher; this handler only kicks the material fetch
    // while the popover is actually visible.
    private void OnStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isVisible
            && IsServerRunning
            && (e.PropertyName is nameof(TorrServerStatusViewModel.SpeedText)
                or nameof(TorrServerStatusViewModel.Status)))
        {
            _ = RefreshMaterialAsync();
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isVisible) return;
        if (e.PropertyName == nameof(SettingsViewModel.DownloadProgress)) { RefreshDownloadFooter(); return; }
        if (e.PropertyName is nameof(SettingsViewModel.IsDownloadingLatest)
            or nameof(SettingsViewModel.CanDownloadLatest)
            or nameof(SettingsViewModel.DownloadError)
            or nameof(SettingsViewModel.LastDownloadedPath)
            or null
            or ""
            || (e.PropertyName?.StartsWith("MenuBar", StringComparison.Ordinal) ?? false)
            || e.PropertyName == nameof(SettingsViewModel.IsMenuBarSectionOrderCustomized))
        {
            Refresh();
        }
    }

    private void OnTorrServerExecutableChanged(object? sender, string path)
    {
        _status.SetExecutablePath(path);
        Refresh();
    }

    // W10.28-rf7: footer status line under the Download button. Mirrors
    // macOS popover messaging for the download result without touching
    // the process manager (the download only stages a binary).
    private void RefreshDownloadFooter()
    {
        var wasVisible = DownloadStatusText.Visibility == Visibility.Visible;
        string? text = null;
        string? brushKey = null;
        string? tooltip = null;
        if (_settings.IsDownloadingLatest)
        {
            var percent = (int)System.Math.Round(_settings.DownloadProgress * 100);
            text = percent > 0
                ? string.Format(CultureInfo.CurrentCulture, Loc("Tray.Download.Progress"), percent)
                : Loc("Tray.Download.Downloading");
            brushKey = "TextFillColorSecondaryBrush";
        }
        else if (!string.IsNullOrEmpty(_downloadError))
        {
            text = Loc("Tray.Download.Failed");
            brushKey = "SystemFillColorCriticalBrush";
            tooltip = _downloadError;
        }
        else if (_downloadDone)
        {
            text = Loc("Tray.Download.Done");
            brushKey = "AccentTextFillColorPrimaryBrush";
        }

        if (text is not null)
        {
            DownloadStatusText.Text = text;
            var brush = ThemeBrush(brushKey!);
            if (brush is not null) DownloadStatusText.Foreground = brush;
            ToolTipService.SetToolTip(DownloadStatusText, tooltip);
            DownloadStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            DownloadStatusText.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(DownloadStatusText, null);
        }

        // Footer visibility changes the popup's measured height; the window
        // resizes only when LayoutChanged fires.
        if (wasVisible != (DownloadStatusText.Visibility == Visibility.Visible))
            LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnMenuBarPreferencesChanged(object? sender, EventArgs e)
    {
        if (!_settings.MenuBarShowQRCode) _showsQRCode = false;
        if (_isVisible) Refresh();
    }

    private void OnSpeedCanvasSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateSparkline(_status.SpeedSamples);

    // W10.28-rf3: rebuilds the overlay rim Path in DIPs whenever the popover
    // resizes or the arrow side/position changes. The HWND region (built in
    // physical pixels by SystemTrayWidgetWindow) mirrors this outline.
    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdatePopoverRim();

    private void UpdatePopoverRim()
    {
        var w = RootGrid.ActualWidth;
        var h = RootGrid.ActualHeight;
        const double r = PopoverRadius;
        if (w <= 2 * r || h <= ArrowRowHeight + 2 * r) return;

        const double inset = 0.5;
        const double tipInset = 1.0;
        var left = inset;
        var right = w - inset;
        var bodyTop = _arrowAtTop ? ArrowRowHeight : 0;
        var bodyBottom = _arrowAtTop ? h : h - ArrowRowHeight;
        var top = bodyTop + inset;
        var bottom = bodyBottom - inset;

        // Tip centre must clear the rounded corners (r + half arrow width).
        var cxMin = left + r + 8;
        var cxMax = right - r - 8;
        if (cxMin > cxMax) return;
        var cx = Math.Clamp(_arrowCenterX, cxMin, cxMax);
        var tipY = _arrowAtTop ? tipInset : h - tipInset;

        var figure = new PathFigure { IsClosed = true, IsFilled = false };
        if (_arrowAtTop)
        {
            figure.StartPoint = new Point(left + r, top);
            figure.Segments.Add(new LineSegment { Point = new Point(cx - 8, top) });
            figure.Segments.Add(new LineSegment { Point = new Point(cx, tipY) });
            figure.Segments.Add(new LineSegment { Point = new Point(cx + 8, top) });
            figure.Segments.Add(new LineSegment { Point = new Point(right - r, top) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(right, top + r),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(right, bottom - r) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(right - r, bottom),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(left + r, bottom) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(left, bottom - r),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(left, top + r) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(left + r, top),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
        }
        else
        {
            figure.StartPoint = new Point(left + r, top);
            figure.Segments.Add(new LineSegment { Point = new Point(right - r, top) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(right, top + r),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(right, bottom - r) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(right - r, bottom),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(cx + 8, bottom) });
            figure.Segments.Add(new LineSegment { Point = new Point(cx, tipY) });
            figure.Segments.Add(new LineSegment { Point = new Point(cx - 8, bottom) });
            figure.Segments.Add(new LineSegment { Point = new Point(left + r, bottom) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(left, bottom - r),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
            figure.Segments.Add(new LineSegment { Point = new Point(left, top + r) });
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(left + r, top),
                Size = new Size(r, r),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = false,
            });
        }

        PopoverRimPath.Data = new PathGeometry { Figures = { figure } };
    }

    private async void OnStartStopClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // CanStop is true only for the manager-owned process; an external
            // TorrServer (ExternalRunning) leaves both CanStart and CanStop false.
            if (_status.CanStop) await _status.StopLifecycleAsync();
            else if (_status.CanStart) await _status.StartLifecycleAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTrayWidget] Start/Stop failed: {ex.Message}");
        }
    }

    private async void OnRestartClick(object sender, RoutedEventArgs e)
    {
        if (!_status.CanStop) return;
        try
        {
            await _status.StopLifecycleAsync();
            if (_status.CanStart) await _status.StartLifecycleAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTrayWidget] Restart failed: {ex.Message}");
        }
    }

    private async void OnOpenWebClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var uri = AppServices.GetDefaultTorrServerBaseUri(App.Services);
            await Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTrayWidget] Open Web UI failed: {ex.Message}");
        }
    }

    private void OnOpenWindowClick(object sender, RoutedEventArgs e)
    {
        DismissRequested?.Invoke(this, EventArgs.Empty);
        if (App.MainWindowInstance is MainWindow mainWindow)
        {
            mainWindow.ShowMainWindow();
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        // Category index 3 is Menu Bar (SettingsPage.xaml.cs category switch).
        DismissRequested?.Invoke(this, EventArgs.Empty);
        if (App.MainWindowInstance is MainWindow mainWindow)
        {
            mainWindow.OpenSettingsCategory(TorrServe.Windows.Settings.SettingsDeepLinks.TraySettings);
        }
    }

    private void OnUpdatesClick(object sender, RoutedEventArgs e)
    {
        // Category index 4 is Updates (TSD-2 uses the same index).
        DismissRequested?.Invoke(this, EventArgs.Empty);
        if (App.MainWindowInstance is MainWindow mainWindow)
        {
            mainWindow.OpenSettingsCategory(TorrServe.Windows.Settings.SettingsDeepLinks.TrayUpdates);
        }
        if (_settings.AvailableTorrServerUpdate is null)
        {
            _ = _settings.CheckForTorrServerUpdatesAsync();
        }
    }

    private void OnActiveTorrentsClick(object sender, RoutedEventArgs e)
    {
        DismissRequested?.Invoke(this, EventArgs.Empty);
        if (App.MainWindowInstance is MainWindow mainWindow)
        {
            mainWindow.ShowMainWindow();
            mainWindow.NavigateToLibrary();
        }
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        // W10.28-rf7: block only parallel download / lifecycle / update activity
        // and a manager-owned running server (mirrors AppDelegate+Actions.swift:27).
        if (_settings.IsDownloadingLatest || _status.IsLifecycleBusy || _status.HasUpdateActivity
            || _status.CanStop || !_settings.CanDownloadLatest)
            return;
        _downloadDone = false;
        _downloadError = null;
        var previousPath = _settings.LastDownloadedPath;
        try
        {
            await _settings.DownloadLatestTorrServerAsync();
        }
        catch (Exception ex)
        {
            _downloadError = ex.Message;
        }
        if (!string.IsNullOrEmpty(_settings.DownloadError)) _downloadError = _settings.DownloadError;
        else if (!string.IsNullOrEmpty(_settings.LastDownloadedPath)
                 && !string.Equals(_settings.LastDownloadedPath, previousPath, StringComparison.OrdinalIgnoreCase))
            _downloadDone = true;
        RefreshDownloadFooter();
    }

    private void OnQrToggleClick(object sender, RoutedEventArgs e)
    {
        _showsQRCode = !_showsQRCode;
        Refresh();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCopyAddressClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_webUIAddress)) return;
        try
        {
            var package = new DataPackage();
            package.SetText(_webUIAddress);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            _copiedAddress = true;
            UpdateCopyState();
            var generation = ++_copyGeneration;
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (generation != _copyGeneration) return;
                    _copiedAddress = false;
                    UpdateCopyState();
                });
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTrayWidget] Copy address failed: {ex.Message}");
        }
    }

    private void OnQuitClick(object sender, RoutedEventArgs e)
    {
        DismissRequested?.Invoke(this, EventArgs.Empty);
        _quit?.Invoke();
    }
}
