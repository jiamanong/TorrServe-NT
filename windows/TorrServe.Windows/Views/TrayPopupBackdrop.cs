using System;
using System.Runtime.InteropServices;

namespace TorrServe.Windows.Views;

/// <summary>
/// W10.28-rf7: anti-aliased popup silhouette over an acrylic-like backdrop.
///
/// A WinUI 3 window has an opaque base (transparent pixels render white) and
/// SetWindowRgn is 1-bit, so neither lets the rounded body + 8 DIP arrow edge
/// blend into the desktop. Instead this class captures the desktop behind the
/// popup (while the popup is still hidden), blurs and tints it like the system
/// acrylic material, and pre-composites the anti-aliased silhouette in software:
/// inside the silhouette the pixel is the blurred/tinted backdrop, outside it is
/// the captured desktop, and the edge pixels are a coverage blend of both. The
/// HWND region is grown 1 px around the silhouette, so the captured-desktop
/// fringe is what the region exposes and the AA edge is never clipped.
///
/// Trade-off: the backdrop is a snapshot taken when the popup opens, not a live
/// blur. The popup is short-lived and the material is mostly opaque tint, so the
/// result reads as acrylic while the edge is smooth.
/// </summary>
internal sealed class TrayPopupBackdrop
{
    private const double CornerRadiusDip = 12.0;
    private const double ArrowHeightDip = 8.0;
    private const double ArrowHalfWidthDip = 8.0;
    private const int Downsample = 4;
    private const int BlurRadius = 7;
    private const int SmXVirtualScreen = 0x0000004C;
    private const int SmYVirtualScreen = 0x0000004D;
    private const int SmCxVirtualScreen = 0x0000004E;
    private const int SmCyVirtualScreen = 0x0000004F;
    private const uint Srccopy = 0x00CC0020;

    private byte[]? _screen;
    private int _screenLeft;
    private int _screenTop;
    private int _screenWidth;
    private int _screenHeight;

    /// <summary>Copies the composited virtual screen into a BGRA buffer. Call while the popup is hidden.</summary>
    public void CaptureScreen()
    {
        try
        {
            var left = GetSystemMetrics(SmXVirtualScreen);
            var top = GetSystemMetrics(SmYVirtualScreen);
            var width = GetSystemMetrics(SmCxVirtualScreen);
            var height = GetSystemMetrics(SmCyVirtualScreen);
            var buffer = CaptureRegion(left, top, width, height);
            if (buffer is null) return;
            _screen = buffer;
            _screenLeft = left;
            _screenTop = top;
            _screenWidth = width;
            _screenHeight = height;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TrayPopupBackdrop] capture failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds one BGRA frame for the popup rect (screenX/screenY in physical
    /// pixels) with the AA silhouette composited over the captured desktop.
    /// </summary>
    public byte[] Render(int width, int height, int screenX, int screenY, double scale,
        bool arrowAtTop, double arrowTipDip, bool dark)
    {
        var desktop = new byte[width * height * 4];
        var screen = _screen;
        if (screen is not null && _screenWidth > 0 && _screenHeight > 0)
        {
            for (var y = 0; y < height; y++)
            {
                var sy = Math.Clamp(screenY + y - _screenTop, 0, _screenHeight - 1);
                var sourceRow = sy * _screenWidth * 4;
                var destRow = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    var sx = Math.Clamp(screenX + x - _screenLeft, 0, _screenWidth - 1);
                    var si = sourceRow + sx * 4;
                    var di = destRow + x * 4;
                    desktop[di] = screen[si];
                    desktop[di + 1] = screen[si + 1];
                    desktop[di + 2] = screen[si + 2];
                    desktop[di + 3] = 255;
                }
            }
        }
        else
        {
            // No capture available (e.g. BitBlt denied): flat material fallback.
            var fill = dark ? (byte)0x20 : (byte)0xF4;
            for (var i = 0; i < desktop.Length; i += 4)
            {
                desktop[i] = fill;
                desktop[i + 1] = fill;
                desktop[i + 2] = fill;
                desktop[i + 3] = 255;
            }
        }

        // Blur: downsample, two box-blur passes per channel, then bilinear upsample.
        var sw = (width + Downsample - 1) / Downsample;
        var sh = (height + Downsample - 1) / Downsample;
        var smallCount = sw * sh;
        var red = new float[smallCount];
        var green = new float[smallCount];
        var blue = new float[smallCount];
        var temp = new float[smallCount];
        for (var sy = 0; sy < sh; sy++)
        {
            var y0 = sy * Downsample;
            var y1 = Math.Min(y0 + Downsample, height);
            for (var sx = 0; sx < sw; sx++)
            {
                var x0 = sx * Downsample;
                var x1 = Math.Min(x0 + Downsample, width);
                float r = 0, g = 0, b = 0;
                var n = 0;
                for (var y = y0; y < y1; y++)
                {
                    var row = y * width * 4;
                    for (var x = x0; x < x1; x++)
                    {
                        var i = row + x * 4;
                        b += desktop[i];
                        g += desktop[i + 1];
                        r += desktop[i + 2];
                        n++;
                    }
                }
                var si = sy * sw + sx;
                red[si] = r / n;
                green[si] = g / n;
                blue[si] = b / n;
            }
        }
        for (var pass = 0; pass < 2; pass++)
        {
            BoxBlur(red, temp, sw, sh, BlurRadius);
            BoxBlur(green, temp, sw, sh, BlurRadius);
            BoxBlur(blue, temp, sw, sh, BlurRadius);
        }

        var output = new byte[desktop.Length];
        var radius = CornerRadiusDip * scale;
        var arrowHeight = ArrowHeightDip * scale;
        var arrowHalf = ArrowHalfWidthDip * scale;
        var tipX = Math.Clamp(arrowTipDip, 20.0, 380.0 - 20.0) * scale;
        var bodyTop = arrowAtTop ? arrowHeight : 0.0;
        var bodyBottom = arrowAtTop ? height : height - arrowHeight;
        var bodyCenterX = width / 2.0;
        var bodyCenterY = (bodyTop + bodyBottom) / 2.0;
        var bodyHalfW = width / 2.0;
        var bodyHalfH = (bodyBottom - bodyTop) / 2.0;
        var triBaseY = arrowAtTop ? arrowHeight : height - arrowHeight;
        var triApexY = arrowAtTop ? 0.0 : height;
        var triLeftX = tipX - arrowHalf;
        var triRightX = tipX + arrowHalf;
        var triMinY = Math.Min(triApexY, triBaseY) - 1.0;
        var triMaxY = Math.Max(triApexY, triBaseY) + 1.0;

        for (var y = 0; y < height; y++)
        {
            var py = y + 0.5;
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var px = x + 0.5;
                // Rounded body SDF: negative inside, edge at 0.
                var qx = Math.Abs(px - bodyCenterX) - (bodyHalfW - radius);
                var qy = Math.Abs(py - bodyCenterY) - (bodyHalfH - radius);
                var outsideX = Math.Max(qx, 0.0);
                var outsideY = Math.Max(qy, 0.0);
                var bodySdf = Math.Sqrt(outsideX * outsideX + outsideY * outsideY)
                    + Math.Min(Math.Max(qx, qy), 0.0) - radius;
                var coverage = Math.Clamp(0.5 - bodySdf, 0.0, 1.0);
                // Arrow triangle SDF, union with the body.
                if (px >= triLeftX - 1.0 && px <= triRightX + 1.0 && py >= triMinY && py <= triMaxY)
                {
                    var arrowSdf = TriangleSdf(px, py, triLeftX, triBaseY, tipX, triApexY, triRightX, triBaseY);
                    coverage = Math.Max(coverage, Math.Clamp(0.5 - arrowSdf, 0.0, 1.0));
                }

                var di = row + x * 4;
                if (coverage <= 0.0)
                {
                    output[di] = desktop[di];
                    output[di + 1] = desktop[di + 1];
                    output[di + 2] = desktop[di + 2];
                    output[di + 3] = 255;
                    continue;
                }

                // Bilinear sample of the blurred desktop.
                var fx = Math.Clamp((x + 0.5) / Downsample - 0.5, 0.0, sw - 1);
                var fy = Math.Clamp((y + 0.5) / Downsample - 0.5, 0.0, sh - 1);
                var ix = (int)fx;
                var iy = (int)fy;
                var ix1 = Math.Min(ix + 1, sw - 1);
                var iy1 = Math.Min(iy + 1, sh - 1);
                var tx = fx - ix;
                var ty = fy - iy;
                var i00 = iy * sw + ix;
                var i10 = iy * sw + ix1;
                var i01 = iy1 * sw + ix;
                var i11 = iy1 * sw + ix1;
                var br = Tint(Lerp(Lerp(red[i00], red[i10], tx), Lerp(red[i01], red[i11], tx), ty), dark);
                var bg = Tint(Lerp(Lerp(green[i00], green[i10], tx), Lerp(green[i01], green[i11], tx), ty), dark);
                var bb = Tint(Lerp(Lerp(blue[i00], blue[i10], tx), Lerp(blue[i01], blue[i11], tx), ty), dark);

                if (coverage >= 1.0)
                {
                    output[di] = ToByte(bb);
                    output[di + 1] = ToByte(bg);
                    output[di + 2] = ToByte(br);
                }
                else
                {
                    var keep = 1.0 - coverage;
                    output[di] = ToByte(desktop[di] * keep + bb * coverage);
                    output[di + 1] = ToByte(desktop[di + 1] * keep + bg * coverage);
                    output[di + 2] = ToByte(desktop[di + 2] * keep + br * coverage);
                }
                output[di + 3] = 255;
            }
        }
        return output;
    }

    // W12-acrylic-tune: same recipe as the main window's DesktopAcrylicController
    // (TintOpacity 0.85, LuminosityOpacity 0.85): 15% blurred desktop + 85% tint.
    // Light tint #EAEAEA (234), dark tint ~#1F1F22 (32 per channel).
    private static float Tint(float value, bool dark)
        => dark ? value * 0.15f + 32f * 0.85f : value * 0.15f + 234f * 0.85f;

    private static float Lerp(float a, float b, double t)
        => (float)(a + (b - a) * t);

    private static byte ToByte(double value)
        => (byte)Math.Clamp((int)Math.Round(value), 0, 255);

    private static void BoxBlur(float[] data, float[] temp, int width, int height, int radius)
    {
        var window = radius * 2 + 1;
        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            float sum = 0;
            for (var i = -radius; i <= radius; i++) sum += data[row + Math.Clamp(i, 0, width - 1)];
            for (var x = 0; x < width; x++)
            {
                temp[row + x] = sum / window;
                sum += data[row + Math.Min(x + radius + 1, width - 1)] - data[row + Math.Max(x - radius, 0)];
            }
        }
        for (var x = 0; x < width; x++)
        {
            float sum = 0;
            for (var i = -radius; i <= radius; i++) sum += temp[Math.Clamp(i, 0, height - 1) * width + x];
            for (var y = 0; y < height; y++)
            {
                data[y * width + x] = sum / window;
                sum += temp[Math.Min(y + radius + 1, height - 1) * width + x]
                    - temp[Math.Max(y - radius, 0) * width + x];
            }
        }
    }

    // Exact signed distance to a triangle (negative inside).
    private static double TriangleSdf(double px, double py,
        double ax, double ay, double bx, double by, double cx, double cy)
    {
        var e0x = bx - ax; var e0y = by - ay;
        var e1x = cx - bx; var e1y = cy - by;
        var e2x = ax - cx; var e2y = ay - cy;
        var v0x = px - ax; var v0y = py - ay;
        var v1x = px - bx; var v1y = py - by;
        var v2x = px - cx; var v2y = py - cy;
        var t0 = Math.Clamp((v0x * e0x + v0y * e0y) / (e0x * e0x + e0y * e0y), 0.0, 1.0);
        var t1 = Math.Clamp((v1x * e1x + v1y * e1y) / (e1x * e1x + e1y * e1y), 0.0, 1.0);
        var t2 = Math.Clamp((v2x * e2x + v2y * e2y) / (e2x * e2x + e2y * e2y), 0.0, 1.0);
        var pq0x = v0x - e0x * t0; var pq0y = v0y - e0y * t0;
        var pq1x = v1x - e1x * t1; var pq1y = v1y - e1y * t1;
        var pq2x = v2x - e2x * t2; var pq2y = v2y - e2y * t2;
        var s = Math.Sign(e0x * e2y - e0y * e2x);
        var d0 = pq0x * pq0x + pq0y * pq0y;
        var s0 = s * (v0x * e0y - v0y * e0x);
        var d1 = pq1x * pq1x + pq1y * pq1y;
        var s1 = s * (v1x * e1y - v1y * e1x);
        var d2 = pq2x * pq2x + pq2y * pq2y;
        var s2 = s * (v2x * e2y - v2y * e2x);
        var d = Math.Min(d0, Math.Min(d1, d2));
        var sign = Math.Min(s0, Math.Min(s1, s2));
        return -Math.Sqrt(d) * Math.Sign(sign);
    }

    private static byte[]? CaptureRegion(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        var memoryDc = CreateCompatibleDC(screenDc);
        if (memoryDc == IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }
        var dib = IntPtr.Zero;
        var old = IntPtr.Zero;
        try
        {
            var header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            };
            dib = CreateDIBSection(memoryDc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;
            old = SelectObject(memoryDc, dib);
            if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, x, y, Srccopy)) return null;
            var buffer = new byte[width * height * 4];
            Marshal.Copy(bits, buffer, 0, buffer.Length);
            return buffer;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(memoryDc, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader pbmi,
        uint usage, out IntPtr bits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
        IntPtr hdcSrc, int xSrc, int ySrc, uint rop);
}
