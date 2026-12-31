using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnipPin.Models;
using SnipPin.Native;

namespace SnipPin.Services;

public sealed class ScreenSnapshot
{
    public PixelRect VirtualBounds { get; }
    public int Width => VirtualBounds.Width;
    public int Height => VirtualBounds.Height;
    public int Stride { get; }
    public byte[] BgraPixels { get; }
    public BitmapSource Bitmap { get; }

    public ScreenSnapshot(PixelRect bounds, byte[] pixels, int stride, BitmapSource bitmap)
    {
        VirtualBounds = bounds;
        BgraPixels = pixels;
        Stride = stride;
        Bitmap = bitmap;
    }

    public Color GetPixelColor(int relX, int relY)
    {
        int x = Math.Clamp(relX, 0, Width - 1);
        int y = Math.Clamp(relY, 0, Height - 1);
        int offset = y * Stride + x * 4;
        byte b = BgraPixels[offset];
        byte g = BgraPixels[offset + 1];
        byte r = BgraPixels[offset + 2];
        return Color.FromRgb(r, g, b);
    }

    public BitmapSource CreateMagnifierPatch(int centerRelX, int centerRelY, int radius = 7)
    {
        int size = radius * 2 + 1;
        int stride = size * 4;
        byte[] patch = new byte[stride * size];

        for (int dy = -radius; dy <= radius; dy++)
        {
            int sy = centerRelY + dy;
            int dstY = dy + radius;
            for (int dx = -radius; dx <= radius; dx++)
            {
                int sx = centerRelX + dx;
                int dstOff = dstY * stride + (dx + radius) * 4;
                if (sx >= 0 && sx < Width && sy >= 0 && sy < Height)
                {
                    int srcOff = sy * Stride + sx * 4;
                    patch[dstOff] = BgraPixels[srcOff];
                    patch[dstOff + 1] = BgraPixels[srcOff + 1];
                    patch[dstOff + 2] = BgraPixels[srcOff + 2];
                    patch[dstOff + 3] = 255;
                }
                else
                {
                    patch[dstOff] = 24;
                    patch[dstOff + 1] = 24;
                    patch[dstOff + 2] = 28;
                    patch[dstOff + 3] = 255;
                }
            }
        }

        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgr32, null, patch, stride);
        bmp.Freeze();
        return bmp;
    }

    public BitmapSource CropRegion(PixelRect relRect)
    {
        var clamped = relRect.Intersect(new PixelRect(0, 0, Width, Height));
        if (clamped.IsEmpty)
            clamped = new PixelRect(0, 0, 1, 1);
        var cropped = new CroppedBitmap(Bitmap, new Int32Rect(clamped.X, clamped.Y, clamped.Width, clamped.Height));
        var wb = new WriteableBitmap(cropped);
        wb.Freeze();
        return wb;
    }
}

public static class ScreenCaptureService
{
    public static ScreenSnapshot CaptureVirtualScreen()
    {
        var r = Win32.GetVirtualScreenRect();
        int width = Math.Max(1, r.Width);
        int height = Math.Max(1, r.Height);
        var bounds = new PixelRect(r.Left, r.Top, width, height);

        IntPtr hScreenDC = Win32.GetDC(IntPtr.Zero);
        IntPtr hMemDC = Win32.CreateCompatibleDC(hScreenDC);

        var bmi = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB
            }
        };

        IntPtr hDib = Win32.CreateDIBSection(hMemDC, ref bmi, Win32.DIB_RGB_COLORS, out IntPtr pBits, IntPtr.Zero, 0);
        IntPtr hOld = Win32.SelectObject(hMemDC, hDib);

        try
        {
            Win32.BitBlt(hMemDC, 0, 0, width, height, hScreenDC, bounds.X, bounds.Y, Win32.SRCCOPY | Win32.CAPTUREBLT);

            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            Marshal.Copy(pBits, pixels, 0, pixels.Length);

            // Ensure opaque alpha channel (some BitBlt targets leave alpha at 0)
            for (int i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;

            var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
            bmp.Freeze();
            return new ScreenSnapshot(bounds, pixels, stride, bmp);
        }
        finally
        {
            Win32.SelectObject(hMemDC, hOld);
            Win32.DeleteObject(hDib);
            Win32.DeleteDC(hMemDC);
            Win32.ReleaseDC(IntPtr.Zero, hScreenDC);
        }
    }

    public static PixelRect GetMonitorRectAtCursor(PixelRect virtualBounds)
    {
        Win32.GetCursorPos(out var pt);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
        var b = screen.Bounds;
        return new PixelRect(b.X - virtualBounds.X, b.Y - virtualBounds.Y, b.Width, b.Height)
            .Intersect(new PixelRect(0, 0, virtualBounds.Width, virtualBounds.Height));
    }

    public static void SaveBitmapToFile(BitmapSource source, string filePath, int jpegQuality = 92)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        BitmapEncoder encoder = ext switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 30, 100) },
            ".bmp" => new BmpBitmapEncoder(),
            ".tiff" or ".tif" => new TiffBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };

        encoder.Frames.Add(BitmapFrame.Create(source));
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    public static void CopyBitmapToClipboard(BitmapSource source)
    {
        try
        {
            Clipboard.SetImage(source);
            DiagnosticLog.Info("Clipboard", $"SetImage {source.PixelWidth}x{source.PixelHeight} seq={Win32.GetClipboardSequenceNumber()}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Clipboard", $"SetImage retry after {ex.GetType().Name}: {ex.Message}");
            // Retry once if clipboard is momentarily locked by another app
            System.Threading.Thread.Sleep(50);
            try
            {
                Clipboard.SetImage(source);
                DiagnosticLog.Info("Clipboard", $"SetImage retry OK {source.PixelWidth}x{source.PixelHeight} seq={Win32.GetClipboardSequenceNumber()}");
            }
            catch (Exception ex2)
            {
                DiagnosticLog.Error("Clipboard", "SetImage retry failed", ex2);
            }
        }
    }

    public static void CopyTextToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            System.Threading.Thread.Sleep(50);
            try { Clipboard.SetText(text); } catch { }
        }
    }
}
