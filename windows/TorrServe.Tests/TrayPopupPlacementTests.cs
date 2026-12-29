using System;
using TorrServe.Windows.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class TrayPopupPlacementTests
{
    [Fact]
    public void ComputeWidthDip_UsesDesignWidthOnNormalDisplay()
    {
        Assert.Equal(380, TrayPopupPlacement.ComputeWidthDip(1920, 1.0));
        Assert.Equal(380, TrayPopupPlacement.ComputeWidthDip(3840, 2.0));
    }

    [Fact]
    public void ComputeWidthDip_ShrinksToAvailableWorkArea()
    {
        var width = TrayPopupPlacement.ComputeWidthDip(300, 1.0);
        Assert.Equal(284, width, 3);

        var narrowHighDpi = TrayPopupPlacement.ComputeWidthDip(200, 1.5);
        Assert.True(narrowHighDpi < TrayPopupPlacement.MinWidgetWidthDip);
        Assert.True(narrowHighDpi > 0);
    }

    [Fact]
    public void ComputeWidthDip_ZeroWorkArea_FallsBackToDesignWidth()
    {
        Assert.Equal(380, TrayPopupPlacement.ComputeWidthDip(0, 1.0));
    }

    [Fact]
    public void NormalDisplay_PlacesAboveAnchorAndClampsRightEdge()
    {
        var geometry = TrayPopupPlacement.Compute(
            0, 0, 1920, 1040,
            1880, 1000, 24, 24,
            1.0, 380, 400);

        Assert.Equal(380, geometry.WidthPx);
        Assert.Equal(400, geometry.HeightPx);
        Assert.False(geometry.ArrowAtTop);
        Assert.Equal(1532, geometry.Left);
        Assert.Equal(596, geometry.Top);
        Assert.Equal(360, geometry.ArrowTipDip, 3);
    }

    [Fact]
    public void SmallWorkArea_FitsInsideMargins()
    {
        var geometry = TrayPopupPlacement.Compute(
            0, 0, 300, 200,
            150, 170, 24, 24,
            1.0, TrayPopupPlacement.ComputeWidthDip(300, 1.0), 160);

        Assert.Equal(284, geometry.WidthPx);
        Assert.Equal(160, geometry.HeightPx);
        Assert.True(geometry.ArrowAtTop);
        Assert.Equal(8, geometry.Left);
        Assert.Equal(32, geometry.Top);
        Assert.True(geometry.Left + geometry.WidthPx <= 300 - 8);
    }

    [Fact]
    public void NarrowHighDpiDisplay_NeverOverflowsWorkArea()
    {
        var widthDip = TrayPopupPlacement.ComputeWidthDip(200, 1.5);
        var geometry = TrayPopupPlacement.Compute(
            0, 0, 200, 150,
            180, 120, 24, 24,
            1.5, widthDip, 120);

        Assert.True(geometry.WidthPx <= 200 - 16);
        Assert.True(geometry.Left >= 8);
        Assert.True(geometry.Left + geometry.WidthPx <= 192);
        Assert.True(geometry.Top >= 8);
        Assert.True(geometry.Top + geometry.HeightPx <= 142);
    }

    [Fact]
    public void HighDpiDisplay_ScalesWidthInPhysicalPixels()
    {
        var geometry = TrayPopupPlacement.Compute(
            0, 0, 3840, 2080,
            3700, 2000, 48, 48,
            2.0, 380, 800);

        Assert.Equal(760, geometry.WidthPx);
        Assert.Equal(800, geometry.HeightPx);
        Assert.True(geometry.Left + geometry.WidthPx <= 3840 - 8);
    }

    [Fact]
    public void ExcessiveHeight_ClampsToWorkArea_AndMinHeightIsEnforced()
    {
        var tall = TrayPopupPlacement.Compute(0, 0, 800, 300, 400, 150, 24, 24, 1.0, 380, 2000);
        Assert.Equal(284, tall.HeightPx);
        Assert.Equal(8, tall.Top);
        Assert.True(tall.Top + tall.HeightPx <= 300 - 8);

        var tiny = TrayPopupPlacement.Compute(0, 0, 800, 600, 400, 500, 24, 24, 1.0, 380, 10);
        Assert.Equal(TrayPopupPlacement.MinHeightDip, tiny.HeightPx);
    }

    [Fact]
    public void NegativeMultiMonitorOrigins_AreRespected()
    {
        var geometry = TrayPopupPlacement.Compute(
            -1920, 0, 1920, 1040,
            -100, 1000, 24, 24,
            1.0, 380, 400);

        Assert.True(geometry.Left >= -1920 + 8);
        Assert.True(geometry.Left + geometry.WidthPx <= -8);
        Assert.True(geometry.Top >= 8);
        Assert.True(geometry.Top + geometry.HeightPx <= 1040 - 8);
    }

    [Theory]
    [InlineData(0, 0, 1920, 1040, 1880, 1000, 24, 24, 1.0, 400)]
    [InlineData(0, 0, 300, 200, 150, 170, 24, 24, 1.0, 160)]
    [InlineData(0, 0, 200, 150, 180, 120, 24, 24, 1.5, 120)]
    [InlineData(-1920, 0, 1920, 1040, -100, 1000, 24, 24, 1.0, 400)]
    [InlineData(0, 0, 1366, 728, 1340, 700, 24, 24, 1.25, 500)]
    public void Placement_AlwaysFitsInsideWorkArea(
        int workX, int workY, int workWidth, int workHeight,
        int anchorX, int anchorY, int anchorWidth, int anchorHeight,
        double scale, int measuredHeightPx)
    {
        var widthDip = TrayPopupPlacement.ComputeWidthDip(workWidth, scale);
        var geometry = TrayPopupPlacement.Compute(
            workX, workY, workWidth, workHeight,
            anchorX, anchorY, anchorWidth, anchorHeight,
            scale, widthDip, measuredHeightPx);

        Assert.True(geometry.WidthPx > 0);
        Assert.True(geometry.HeightPx > 0);
        Assert.True(geometry.Left >= workX + TrayPopupPlacement.ScreenMargin);
        Assert.True(geometry.Left + geometry.WidthPx <= workX + workWidth - TrayPopupPlacement.ScreenMargin);
        Assert.True(geometry.Top >= workY + TrayPopupPlacement.ScreenMargin);
        Assert.True(geometry.Top + geometry.HeightPx <= workY + workHeight - TrayPopupPlacement.ScreenMargin);
        Assert.InRange(geometry.ArrowTipDip, 20, Math.Max(20, geometry.WidgetWidthDip - 20));
    }
}
