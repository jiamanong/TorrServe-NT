using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using TorrServe.Windows.Services.SystemTray;
using Windows.Graphics;

namespace TorrServe.Windows.Views;

/// <summary>
/// W10.28-rf1: borderless, topmost, acrylic popup hosting the tray widget next
/// to the tray icon (or cursor). Hidden instead of closed so the widget and its
/// cached QR/state survive across opens; clicking outside deactivates and hides.
/// </summary>
public sealed class SystemTrayWidgetWindow : Window
{
    private const int WidgetWidth = 380;
    private const int MinHeight = 120;
    private const int ScreenMargin = 8;
    private readonly SystemTrayWidget _widget;
    private readonly IntPtr _hwnd;
    private readonly TrayPopupBackdrop _backdrop = new();
    private RectInt32 _anchor;
    private bool _isShown;
    private long _lastDeactivatedHideTicks;
    private bool _inReposition;
    private double _regionScale;

    public SystemTrayWidgetWindow(IServiceProvider services, Action onQuit)
    {
        _widget = new SystemTrayWidget(services, onQuit);
        Content = _widget;
        Title = "TorrServe NT";

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        AppWindow.IsShownInSwitchers = false;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        EnsureBorderlessStyle();
        AppWindow.Resize(new SizeInt32(WidgetWidth, 480));
        AppWindow.Closing += (sender, args) =>
        {
            args.Cancel = true;
            HideWidget();
        };
        AppWindow.Changed += OnAppWindowChanged;
        Activated += (sender, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated && _isShown)
            {
                _lastDeactivatedHideTicks = Stopwatch.GetTimestamp();
                HideWidget();
            }
        };
        _widget.LayoutChanged += (sender, args) =>
        {
            if (!_isShown) return;
            if (DispatcherQueue.HasThreadAccess) Reposition();
            else DispatcherQueue.TryEnqueue(Reposition);
        };
        _widget.DismissRequested += (sender, args) => HideWidget();
        _widget.ActualThemeChanged += (sender, args) =>
        {
            if (_isShown && DispatcherQueue.HasThreadAccess) Reposition();
        };
        AppWindow.Hide();
    }

    public bool IsShownNow => _isShown;

    /// <summary>
    /// True right after a click outside closed the popup. The tray click that
    /// deactivates the popup arrives as Clicked too; toggling must not reopen it.
    /// </summary>
    public bool WasHiddenByDeactivationRecently =>
        _lastDeactivatedHideTicks != 0
        && Stopwatch.GetTimestamp() - _lastDeactivatedHideTicks < Stopwatch.Frequency / 5;

    public void ShowNearCursor()
    {
        if (!SystemTrayService.TryGetIconRectStatic(out var left, out var top, out var right, out var bottom))
        {
            var x = 0;
            var y = 0;
            SystemTrayService.TryGetCursorPosition(out x, out y);
            left = x - 12;
            right = x + 12;
            top = y - 24;
            bottom = y;
        }
        _anchor = new RectInt32(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));

        _widget.OnShown();
        _isShown = true;
        // W10.28-rf7: capture the desktop behind the popup while the window is
        // still hidden, then Reposition composites the AA backdrop from it.
        _backdrop.CaptureScreen();
        Reposition();
        AppWindow.Show();
        EnsureBorderlessStyle();
        Activate();
    }

    public void RefreshWidget() => _widget.Refresh();

    public void HideWidget()
    {
        if (!_isShown) return;
        _isShown = false;
        _widget.OnHidden();
        AppWindow.Hide();
    }

    // W10.28-rf4: WinUI leaves WS_DLGFRAME/WS_EX_WINDOWEDGE on the borderless
    // presenter, which draws a 3px Classic 3D frame inside the HWND and shrinks
    // the client area. That frame contradicts the rounded region and shifts the
    // XAML rim 3px away from it. Strip it so client == window rect.
    private void EnsureBorderlessStyle()
    {
        if (_hwnd == IntPtr.Zero) return;
        var style = GetWindowLongPtrW(_hwnd, GWL_STYLE).ToInt64();
        var exStyle = GetWindowLongPtrW(_hwnd, GWL_EXSTYLE).ToInt64();
        var newStyle = (style & ~(WS_DLGFRAME | WS_THICKFRAME | WS_CAPTION | WS_BORDER | WS_SYSMENU)) | WS_POPUP;
        var newExStyle = (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_WINDOWEDGE;
        if (newStyle == style && newExStyle == exStyle) return;

        SetWindowLongPtrW(_hwnd, GWL_STYLE, new IntPtr(newStyle));
        SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, new IntPtr(newExStyle));
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private void Reposition()
    {
        if (_anchor.Width <= 0 && _anchor.Height <= 0) return;
        var centerX = _anchor.X + _anchor.Width / 2;
        var centerY = _anchor.Y + _anchor.Height / 2;
        var display = DisplayArea.GetFromPoint(
            new PointInt32(centerX, centerY), DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        // Layout runs in physical pixels (DisplayArea.WorkArea and the tray
        // icon rect are physical); the width is fitted in DIPs inside the work
        // area so narrow displays shrink the popover instead of clipping it.
        var scale = GetScaleForPoint(centerX, centerY);
        var widthDip = TorrServe.Windows.Services.TrayPopupPlacement.ComputeWidthDip(work.Width, scale);
        _widget.Width = widthDip;
        var maxHeightPx = Math.Max(
            (int)Math.Round(TorrServe.Windows.Services.TrayPopupPlacement.MinHeightDip * scale),
            work.Height - TorrServe.Windows.Services.TrayPopupPlacement.ScreenMargin * 2);
        // Compute() shrinks the final height below MinHeightDip if the work
        // area itself is shorter than the minimum; Measure stays in a valid
        // clamp range here.

        // Measure assuming a top arrow, decide placement, then measure the real arrow.
        _widget.SetArrow(true, widthDip / 2.0);
        var heightPx = MeasureWidgetHeightPx(maxHeightPx, scale, widthDip);
        var geometry = TorrServe.Windows.Services.TrayPopupPlacement.Compute(
            work.X, work.Y, work.Width, work.Height,
            _anchor.X, _anchor.Y, _anchor.Width, _anchor.Height,
            scale, widthDip, heightPx);
        _widget.SetArrow(geometry.ArrowAtTop, geometry.ArrowTipDip);
        heightPx = MeasureWidgetHeightPx(maxHeightPx, scale, widthDip);
        if (heightPx != geometry.HeightPx)
        {
            geometry = TorrServe.Windows.Services.TrayPopupPlacement.Compute(
                work.X, work.Y, work.Width, work.Height,
                _anchor.X, _anchor.Y, _anchor.Width, _anchor.Height,
                scale, widthDip, heightPx);
            _widget.SetArrow(geometry.ArrowAtTop, geometry.ArrowTipDip);
        }

        _inReposition = true;
        try
        {
            AppWindow.Resize(new SizeInt32(geometry.WidthPx, geometry.HeightPx));
            AppWindow.Move(new PointInt32(geometry.Left, geometry.Top));
            ApplyWindowRegion(geometry.WidthPx, geometry.HeightPx, geometry.ArrowTipDip,
                geometry.ArrowAtTop, scale, geometry.WidgetWidthDip);
            _regionScale = scale;
            RenderBackdrop(geometry.Left, geometry.Top, geometry.WidthPx, geometry.HeightPx,
                scale, geometry.ArrowAtTop, geometry.ArrowTipDip);
        }
        finally
        {
            _inReposition = false;
        }
    }
    // W10.28-rf7: pre-renders the AA silhouette over the captured and blurred
    // desktop and installs it as the widget's background image. The window's
    // own base stays opaque white, so every pixel inside the HWND region is
    // painted by this image; outside the silhouette it holds the captured
    // desktop colour, making the 1 px region growth invisible.
    private void RenderBackdrop(int left, int top, int widthPx, int heightPx, double scale,
        bool arrowAtTop, double arrowTipDip)
    {
        if (widthPx <= 0 || heightPx <= 0 || scale <= 0) return;
        try
        {
            var dark = _widget.ActualTheme == ElementTheme.Dark;
            var pixels = _backdrop.Render(widthPx, heightPx, left, top, scale, arrowAtTop, arrowTipDip, dark);
            var bitmap = new WriteableBitmap(widthPx, heightPx);
            using (var stream = bitmap.PixelBuffer.AsStream())
            {
                stream.Write(pixels, 0, pixels.Length);
            }
            bitmap.Invalidate();
            _widget.SetBackdropImage(bitmap);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SystemTrayWidgetWindow] RenderBackdrop failed: {ex.Message}");
        }
    }

    private int MeasureWidgetHeightPx(int maxHeightPx, double scale, double widthDip)
    {
        _widget.Measure(new global::Windows.Foundation.Size(widthDip, double.PositiveInfinity));
        var measuredDip = _widget.DesiredSize.Height;
        if (double.IsNaN(measuredDip) || double.IsInfinity(measuredDip) || measuredDip < MinHeight)
        {
            measuredDip = 320;
        }
        var heightPx = (int)Math.Ceiling(measuredDip * scale);
        return Math.Clamp(heightPx, (int)Math.Round(MinHeight * scale), maxHeightPx);
    }

    private static double GetScaleForPoint(int x, int y)
    {
        var monitor = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero
            && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0
            && dpiX > 0)
        {
            return dpiX / 96.0;
        }
        return 1.0;
    }

    // W10.28-rf3: react to size/position changes that we did not initiate, so
    // DPI scale changes (which DWM applies silently) rebuild the region while
    // the popup is visible.
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_isShown || _inReposition || !(args.DidSizeChange || args.DidPositionChange)) return;
        var dpi = GetDpiForWindow(_hwnd);
        if (dpi == 0) return;
        var currentScale = dpi / 96.0;
        if (Math.Abs(currentScale - _regionScale) < 0.001) return;
        if (DispatcherQueue.HasThreadAccess) Reposition();
        else DispatcherQueue.TryEnqueue(Reposition);
    }

    // W10.28-rf3: the HWND stays rectangular, so DWM round-corner preference
    // cannot include the 8 DIP arrow. Build a SetWindowRgn region that mirrors
    // the XAML body + arrow silhouette in physical pixels so clicks outside the
    // silhouette pass through to the underlying window.
    //
    // W10.28-rf3: the HWND stays rectangular, so DWM round-corner preference
    // cannot include the 8 DIP arrow. Build a SetWindowRgn region that mirrors
    // the XAML body + arrow silhouette in physical pixels so clicks outside the
    // silhouette pass through to the underlying window.
    //
    // W10.28-rf7: the AA silhouette is pre-composited by TrayPopupBackdrop into
    // the window background image. SetWindowRgn is 1-bit, so it is grown 1 px
    // around the silhouette: the AA edge pixels (and the 1 px captured-desktop
    // fringe beyond them, which renders the desktop colour anyway) stay inside
    // the region, while clicks outside the silhouette still fall through and
    // dismiss the popup.
    //
    // GDI quirk: CreateRoundRectRgn treats (nRight, nBottom) as exclusive. We
    // widen by 1 px on both axes to cover the last column/row, and overlap the
    // triangle 2 px into the body + include the apex row so the union has no
    // 1 px transparent gaps at the body edge or the arrow tip.
    private void ApplyWindowRegion(int widthPx, int heightPx, double arrowTipDip, bool arrowAtTop, double scale, double widgetWidthDip)
    {
        if (_hwnd == IntPtr.Zero || widthPx <= 0 || heightPx <= 0) return;
        var radius = Math.Max(1, (int)Math.Round(12 * scale));
        var arrowHeight = Math.Max(1, (int)Math.Round(8 * scale));
        var arrowHalf = Math.Max(1, (int)Math.Round(8 * scale));
        if (heightPx <= arrowHeight + 1 || widthPx <= 2 * radius) return;

        var tipX = (int)Math.Round(Math.Clamp(arrowTipDip, 20, Math.Max(20, widgetWidthDip - 20)) * scale);

        int bodyTop = arrowAtTop ? arrowHeight : 0;
        int bodyBottom = arrowAtTop ? heightPx : heightPx - arrowHeight;
        // Grown 1 px left/up and 1+1 px right/down so the AA rounded corners
        // never sit under the region edge; ellipse axes grow by 1 each so the
        // larger corner radius matches.
        var body = CreateRoundRectRgn(-1, bodyTop - 1, widthPx + 2, bodyBottom + 2,
            (radius + 1) * 2, (radius + 1) * 2);
        if (body == IntPtr.Zero)
        {
            Debug.WriteLine($"[SystemTrayWidgetWindow] CreateRoundRectRgn failed: {Marshal.GetLastWin32Error()}");
            return;
        }

        int half = arrowHalf + 1;
        int baseY = arrowAtTop ? arrowHeight + 1 : heightPx - arrowHeight - 1;
        int tipY = arrowAtTop ? -1 : heightPx + 1;
        var points = new POINT[]
        {
            new POINT { X = tipX - half, Y = baseY },
            new POINT { X = tipX, Y = tipY },
            new POINT { X = tipX + half, Y = baseY },
        };
        var tri = CreatePolygonRgn(points, 3, 2 /*WINDING*/);
        if (tri == IntPtr.Zero)
        {
            Debug.WriteLine($"[SystemTrayWidgetWindow] CreatePolygonRgn failed: {Marshal.GetLastWin32Error()}");
            DeleteObject(body);
            return;
        }

        var combined = CreateRectRgn(0, 0, 0, 0);
        if (combined == IntPtr.Zero)
        {
            Debug.WriteLine($"[SystemTrayWidgetWindow] CreateRectRgn failed: {Marshal.GetLastWin32Error()}");
            DeleteObject(body);
            DeleteObject(tri);
            return;
        }

        try
        {
            var mergeResult = CombineRgn(combined, body, tri, 2 /*RGN_OR*/);
            if (mergeResult == 0)
            {
                Debug.WriteLine($"[SystemTrayWidgetWindow] CombineRgn failed: {Marshal.GetLastWin32Error()}");
                DeleteObject(combined);
                DeleteObject(body);
                DeleteObject(tri);
                return;
            }
            var setResult = SetWindowRgn(_hwnd, combined, true);
            if (setResult == 0)
            {
                Debug.WriteLine($"[SystemTrayWidgetWindow] SetWindowRgn failed: {Marshal.GetLastWin32Error()}");
                DeleteObject(combined);
            }
            // On success Windows owns the region; do not delete combined.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SystemTrayWidgetWindow] ApplyWindowRegion threw: {ex.Message}");
            try { DeleteObject(combined); } catch { /* swallow */ }
        }
        finally
        {
            DeleteObject(body);
            DeleteObject(tri);
        }
    }

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_POPUP = 0x80000000L;
    private const long WS_DLGFRAME = 0x00400000L;
    private const long WS_BORDER = 0x00800000L;
    private const long WS_CAPTION = 0x00C00000L;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_SYSMENU = 0x00080000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_WINDOWEDGE = 0x00000100L;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect,
        int nWidthEllipse, int nHeightEllipse);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreatePolygonRgn([In] POINT[] lppt, int cPoints, int fnPolyFillMode);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
