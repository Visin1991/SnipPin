using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnipPin.Services;

public sealed class GifFrameData
{
    public BitmapSource Image { get; init; } = null!;
    public int DelayMs { get; init; } = 100;
}

/// <summary>
/// Properly composites animated GIF frames (respecting delta sub-rect Left/Top offsets,
/// transparency, Disposal 1/2/3, and per-frame delay) into frozen full-frame BitmapSources.
/// </summary>
public static class GifCompositor
{
    public static List<GifFrameData> DecodeAllFrames(string filePath, int maxFrames = 180, int maxDecodeWidth = 960)
    {
        var result = new List<GifFrameData>();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = new GifBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) return result;

        // Determine logical screen size from GIF metadata (fallback to frame 0)
        int canvasW = decoder.Frames[0].PixelWidth;
        int canvasH = decoder.Frames[0].PixelHeight;
        if (decoder.Metadata is BitmapMetadata globalMeta)
        {
            if (TryGetMetaInt(globalMeta, "/logscrdesc/Width", out int lw) && lw > 0) canvasW = lw;
            if (TryGetMetaInt(globalMeta, "/logscrdesc/Height", out int lh) && lh > 0) canvasH = lh;
        }

        double scale = (maxDecodeWidth > 0 && canvasW > maxDecodeWidth) ? (double)maxDecodeWidth / canvasW : 1.0;
        int stride = canvasW * 4;
        byte[] canvas = new byte[stride * canvasH];
        byte[]? prevSnapshot = null;

        int take = Math.Min(decoder.Frames.Count, maxFrames);
        for (int i = 0; i < take; i++)
        {
            var rawFrame = decoder.Frames[i];
            int fx = 0, fy = 0, fw = rawFrame.PixelWidth, fh = rawFrame.PixelHeight;
            int delayMs = 100;
            int disposal = 1;

            if (rawFrame.Metadata is BitmapMetadata meta)
            {
                TryGetMetaInt(meta, "/imgdesc/Left", out fx);
                TryGetMetaInt(meta, "/imgdesc/Top", out fy);
                if (TryGetMetaInt(meta, "/imgdesc/Width", out int mw) && mw > 0) fw = mw;
                if (TryGetMetaInt(meta, "/imgdesc/Height", out int mh) && mh > 0) fh = mh;

                if (TryGetMetaInt(meta, "/grctlext/Delay", out int cs))
                    delayMs = cs <= 1 ? 100 : cs * 10;
                TryGetMetaInt(meta, "/grctlext/Disposal", out disposal);
            }

            if (disposal == 3)
                prevSnapshot = (byte[])canvas.Clone();

            // Convert frame to Bgra32 and alpha-blend over canvas at (fx, fy)
            BitmapSource conv = rawFrame.Format == PixelFormats.Bgra32
                ? rawFrame
                : new FormatConvertedBitmap(rawFrame, PixelFormats.Bgra32, null, 0);

            int fStride = rawFrame.PixelWidth * 4;
            byte[] fPixels = new byte[fStride * rawFrame.PixelHeight];
            conv.CopyPixels(fPixels, fStride, 0);

            int drawW = Math.Min(fw, Math.Min(rawFrame.PixelWidth, Math.Max(0, canvasW - fx)));
            int drawH = Math.Min(fh, Math.Min(rawFrame.PixelHeight, Math.Max(0, canvasH - fy)));

            for (int y = 0; y < drawH; y++)
            {
                int cy = fy + y;
                if (cy < 0 || cy >= canvasH) continue;
                int dstRow = cy * stride;
                int srcRow = y * fStride;
                for (int x = 0; x < drawW; x++)
                {
                    int cx = fx + x;
                    if (cx < 0 || cx >= canvasW) continue;
                    int sp = srcRow + x * 4;
                    byte sa = fPixels[sp + 3];
                    if (sa == 0) continue;

                    int dp = dstRow + cx * 4;
                    if (sa == 255)
                    {
                        canvas[dp] = fPixels[sp];
                        canvas[dp + 1] = fPixels[sp + 1];
                        canvas[dp + 2] = fPixels[sp + 2];
                        canvas[dp + 3] = 255;
                    }
                    else
                    {
                        int inv = 255 - sa;
                        canvas[dp] = (byte)((fPixels[sp] * sa + canvas[dp] * inv) / 255);
                        canvas[dp + 1] = (byte)((fPixels[sp + 1] * sa + canvas[dp + 1] * inv) / 255);
                        canvas[dp + 2] = (byte)((fPixels[sp + 2] * sa + canvas[dp + 2] * inv) / 255);
                        canvas[dp + 3] = 255;
                    }
                }
            }

            // Snapshot composited frame
            BitmapSource composed = BitmapSource.Create(canvasW, canvasH, 96, 96, PixelFormats.Bgr32, null, (byte[])canvas.Clone(), stride);
            if (scale < 0.999)
            {
                var tb = new TransformedBitmap(composed, new ScaleTransform(scale, scale));
                var wb = new WriteableBitmap(tb);
                wb.Freeze();
                composed = wb;
            }
            else
            {
                composed.Freeze();
            }

            result.Add(new GifFrameData { Image = composed, DelayMs = Math.Max(20, delayMs) });

            // Apply post-frame disposal
            if (disposal == 2)
            {
                for (int y = 0; y < drawH; y++)
                {
                    int cy = fy + y;
                    if (cy < 0 || cy >= canvasH) continue;
                    Array.Clear(canvas, cy * stride + Math.Max(0, fx) * 4, Math.Max(0, drawW) * 4);
                }
            }
            else if (disposal == 3 && prevSnapshot != null)
            {
                Buffer.BlockCopy(prevSnapshot, 0, canvas, 0, canvas.Length);
                prevSnapshot = null;
            }
        }

        return result;
    }

    public static (BitmapSource? Poster, int Width, int Height, int FrameCount) ExtractPoster(string filePath, int maxWidth = 512)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = new GifBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) return (null, 0, 0, 0);

        int w = decoder.Frames[0].PixelWidth;
        int h = decoder.Frames[0].PixelHeight;
        if (decoder.Metadata is BitmapMetadata globalMeta)
        {
            if (TryGetMetaInt(globalMeta, "/logscrdesc/Width", out int lw) && lw > 0) w = lw;
            if (TryGetMetaInt(globalMeta, "/logscrdesc/Height", out int lh) && lh > 0) h = lh;
        }

        BitmapSource f0 = decoder.Frames[0];
        if (maxWidth > 0 && f0.PixelWidth > maxWidth)
        {
            double s = (double)maxWidth / f0.PixelWidth;
            f0 = new TransformedBitmap(f0, new ScaleTransform(s, s));
        }
        var wb = new WriteableBitmap(f0);
        wb.Freeze();
        return (wb, w, h, decoder.Frames.Count);
    }

    private static bool TryGetMetaInt(BitmapMetadata meta, string query, out int value)
    {
        value = 0;
        try
        {
            if (meta.ContainsQuery(query))
            {
                object? obj = meta.GetQuery(query);
                if (obj != null)
                {
                    value = Convert.ToInt32(obj);
                    return true;
                }
            }
        }
        catch { }
        return false;
    }
}
