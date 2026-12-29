using System;

namespace TorrServe.Windows.Services;

public readonly record struct TrayPopupGeometry(
    int Left,
    int Top,
    int WidthPx,
    int HeightPx,
    bool ArrowAtTop,
    double ArrowTipDip,
    double WidgetWidthDip);

/// <summary>
/// PM-069: pure placement math for the tray popover. The popover fits inside
/// the display work area on every axis: it shrinks its DIP width when the
/// work area is narrower than the 380 DIP design width and clamps the window
/// rect and arrow tip inside the margins.
/// </summary>
public static class TrayPopupPlacement
{
    public const int PreferredWidthDip = 380;
    public const double MinWidgetWidthDip = 240;
    public const int MinHeightDip = 120;
    public const int ScreenMargin = 8;
    public const int AnchorGap = 4;
    public const double ArrowEdgeDip = 20;

    public static double ComputeWidthDip(int workWidthPx, double scale)
    {
        if (scale <= 0) scale = 1;
        var availableDip = workWidthPx / scale - ScreenMargin * 2;
        if (availableDip <= 0) return PreferredWidthDip;
        var fitted = Math.Min(PreferredWidthDip, availableDip);
        return Math.Max(Math.Min(MinWidgetWidthDip, availableDip), fitted);
    }

    public static TrayPopupGeometry Compute(
        int workX,
        int workY,
        int workWidth,
        int workHeight,
        int anchorX,
        int anchorY,
        int anchorWidth,
        int anchorHeight,
        double scale,
        double widthDip,
        int measuredHeightPx)
    {
        if (scale <= 0) scale = 1;
        widthDip = Math.Min(PreferredWidthDip, Math.Max(1, widthDip));

        var maxWidthPx = Math.Max(1, workWidth - ScreenMargin * 2);
        var widthPx = Math.Min((int)Math.Round(widthDip * scale), maxWidthPx);
        var maxHeightPx = Math.Max(1, workHeight - ScreenMargin * 2);
        var minHeightPx = Math.Min((int)Math.Round(MinHeightDip * scale), maxHeightPx);
        var heightPx = Math.Clamp(measuredHeightPx, minHeightPx, maxHeightPx);

        var centerX = anchorX + anchorWidth / 2;
        var aboveTop = anchorY - heightPx - AnchorGap;
        var placeAbove = aboveTop >= workY + ScreenMargin;
        var arrowAtTop = !placeAbove;

        var minLeft = workX + ScreenMargin;
        var maxLeft = Math.Max(minLeft, workX + workWidth - widthPx - ScreenMargin);
        var left = Math.Clamp(centerX - widthPx / 2, minLeft, maxLeft);

        var top = placeAbove
            ? aboveTop
            : Math.Min(anchorY + anchorHeight + AnchorGap, workY + workHeight - heightPx - ScreenMargin);
        var minTop = workY + ScreenMargin;
        var maxTop = Math.Max(minTop, workY + workHeight - heightPx - ScreenMargin);
        top = Math.Clamp(top, minTop, maxTop);

        var arrowMax = Math.Max(ArrowEdgeDip, widthDip - ArrowEdgeDip);
        var arrowTipDip = Math.Clamp((centerX - left) / scale, ArrowEdgeDip, arrowMax);
        return new TrayPopupGeometry(
            left, top, widthPx, heightPx, arrowAtTop, arrowTipDip, widthDip);
    }
}
