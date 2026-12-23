using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnipPin.Models;

namespace SnipPin.Services;

public static class ImageProcessor
{
    public static BitmapSource ApplyMosaic(BitmapSource baseBitmap, IReadOnlyList<Point> points, int blockSize, int brushRadius)
    {
        int w = baseBitmap.PixelWidth;
        int h = baseBitmap.PixelHeight;
        if (w <= 0 || h <= 0 || points.Count == 0) return baseBitmap;

        blockSize = Math.Clamp(blockSize, 4, 48);
        brushRadius = Math.Max(blockSize, brushRadius);

        var formatted = baseBitmap.Format == PixelFormats.Bgra32
            ? baseBitmap
            : new FormatConvertedBitmap(baseBitmap, PixelFormats.Bgra32, null, 0);

        int stride = w * 4;
        byte[] src = new byte[stride * h];
        formatted.CopyPixels(src, stride, 0);
        byte[] dst = (byte[])src.Clone();

        var processedBlocks = new HashSet<(int bx, int by)>();
        double radSq = brushRadius * brushRadius;

        for (int i = 0; i < points.Count; i++)
        {
            var p0 = i == 0 ? points[0] : points[i - 1];
            var p1 = points[i];

            int minBx = Math.Max(0, (int)Math.Floor((Math.Min(p0.X, p1.X) - brushRadius) / blockSize));
            int maxBx = Math.Min((w - 1) / blockSize, (int)Math.Floor((Math.Max(p0.X, p1.X) + brushRadius) / blockSize));
            int minBy = Math.Max(0, (int)Math.Floor((Math.Min(p0.Y, p1.Y) - brushRadius) / blockSize));
            int maxBy = Math.Min((h - 1) / blockSize, (int)Math.Floor((Math.Max(p0.Y, p1.Y) + brushRadius) / blockSize));

            for (int by = minBy; by <= maxBy; by++)
            {
                for (int bx = minBx; bx <= maxBx; bx++)
                {
                    if (processedBlocks.Contains((bx, by)))
                        continue;

                    double cx = bx * blockSize + blockSize * 0.5;
                    double cy = by * blockSize + blockSize * 0.5;
                    bool hit = i == 0
                        ? ((cx - p1.X) * (cx - p1.X) + (cy - p1.Y) * (cy - p1.Y)) <= radSq * 1.15
                        : AnnotationItem.DistanceToSegment(new Point(cx, cy), p0, p1) <= brushRadius * 1.07;
                    if (!hit)
                        continue;

                    processedBlocks.Add((bx, by));

                    int x0 = bx * blockSize;
                    int y0 = by * blockSize;
                    int x1 = Math.Min(w, x0 + blockSize);
                    int y1 = Math.Min(h, y0 + blockSize);

                    long sumB = 0, sumG = 0, sumR = 0, count = 0;
                    for (int y = y0; y < y1; y++)
                    {
                        int row = y * stride;
                        for (int x = x0; x < x1; x++)
                        {
                            int idx = row + x * 4;
                            sumB += src[idx];
                            sumG += src[idx + 1];
                            sumR += src[idx + 2];
                            count++;
                        }
                    }

                    if (count == 0) continue;
                    byte avgB = (byte)(sumB / count);
                    byte avgG = (byte)(sumG / count);
                    byte avgR = (byte)(sumR / count);

                    for (int y = y0; y < y1; y++)
                    {
                        int row = y * stride;
                        for (int x = x0; x < x1; x++)
                        {
                            int idx = row + x * 4;
                            dst[idx] = avgB;
                            dst[idx + 1] = avgG;
                            dst[idx + 2] = avgR;
                            dst[idx + 3] = 255;
                        }
                    }
                }
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, dst, stride);
        result.Freeze();
        return result;
    }

    public static BitmapSource ApplyBlur(BitmapSource baseBitmap, IReadOnlyList<Point> points, int radius, int brushRadius)
    {
        int w = baseBitmap.PixelWidth;
        int h = baseBitmap.PixelHeight;
        if (w <= 0 || h <= 0 || points.Count == 0) return baseBitmap;

        radius = Math.Clamp(radius, 3, 20);
        brushRadius = Math.Max(radius * 2, brushRadius);

        // Compute affected bounding box first for speed
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in points)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        int rx0 = Math.Max(0, (int)Math.Floor(minX - brushRadius));
        int ry0 = Math.Max(0, (int)Math.Floor(minY - brushRadius));
        int rx1 = Math.Min(w, (int)Math.Ceiling(maxX + brushRadius));
        int ry1 = Math.Min(h, (int)Math.Ceiling(maxY + brushRadius));
        if (rx1 <= rx0 || ry1 <= ry0) return baseBitmap;

        var formatted = baseBitmap.Format == PixelFormats.Bgra32
            ? baseBitmap
            : new FormatConvertedBitmap(baseBitmap, PixelFormats.Bgra32, null, 0);

        int stride = w * 4;
        byte[] src = new byte[stride * h];
        formatted.CopyPixels(src, stride, 0);
        byte[] dst = (byte[])src.Clone();

        // Build blurred region using separable box blur (2 passes approximates Gaussian cleanly)
        int bw = rx1 - rx0;
        int bh = ry1 - ry0;
        int padX0 = Math.Max(0, rx0 - radius * 2);
        int padY0 = Math.Max(0, ry0 - radius * 2);
        int padX1 = Math.Min(w, rx1 + radius * 2);
        int padY1 = Math.Min(h, ry1 + radius * 2);
        int pw = padX1 - padX0;
        int ph = padY1 - padY0;

        byte[] region = new byte[pw * ph * 4];
        byte[] temp = new byte[pw * ph * 4];
        for (int y = 0; y < ph; y++)
            Array.Copy(src, (padY0 + y) * stride + padX0 * 4, region, y * pw * 4, pw * 4);

        for (int pass = 0; pass < 2; pass++)
        {
            BoxBlurHorizontal(region, temp, pw, ph, radius);
            BoxBlurVertical(temp, region, pw, ph, radius);
        }

        // Mask brush strokes into dst
        double radSq = brushRadius * brushRadius;
        for (int y = ry0; y < ry1; y++)
        {
            int dstRow = y * stride;
            int regRow = (y - padY0) * pw * 4;
            for (int x = rx0; x < rx1; x++)
            {
                bool hit = false;
                for (int i = 0; i < points.Count; i++)
                {
                    double dx = x - points[i].X;
                    double dy = y - points[i].Y;
                    if (dx * dx + dy * dy <= radSq) { hit = true; break; }
                    if (i > 0 && AnnotationItem.DistanceToSegment(new Point(x, y), points[i - 1], points[i]) <= brushRadius)
                    { hit = true; break; }
                }
                if (!hit) continue;

                int di = dstRow + x * 4;
                int ri = regRow + (x - padX0) * 4;
                dst[di] = region[ri];
                dst[di + 1] = region[ri + 1];
                dst[di + 2] = region[ri + 2];
                dst[di + 3] = 255;
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, dst, stride);
        result.Freeze();
        return result;
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int rStride = w * 4;
        for (int y = 0; y < h; y++)
        {
            int row = y * rStride;
            int sumB = 0, sumG = 0, sumR = 0, count = 0;
            for (int x = 0; x <= Math.Min(w - 1, radius); x++)
            {
                int i = row + x * 4;
                sumB += src[i]; sumG += src[i + 1]; sumR += src[i + 2]; count++;
            }
            for (int x = 0; x < w; x++)
            {
                int di = row + x * 4;
                dst[di] = (byte)(sumB / count);
                dst[di + 1] = (byte)(sumG / count);
                dst[di + 2] = (byte)(sumR / count);
                dst[di + 3] = 255;

                int removeX = x - radius;
                if (removeX >= 0)
                {
                    int ri = row + removeX * 4;
                    sumB -= src[ri]; sumG -= src[ri + 1]; sumR -= src[ri + 2]; count--;
                }
                int addX = x + radius + 1;
                if (addX < w)
                {
                    int ai = row + addX * 4;
                    sumB += src[ai]; sumG += src[ai + 1]; sumR += src[ai + 2]; count++;
                }
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int rStride = w * 4;
        for (int x = 0; x < w; x++)
        {
            int sumB = 0, sumG = 0, sumR = 0, count = 0;
            for (int y = 0; y <= Math.Min(h - 1, radius); y++)
            {
                int i = y * rStride + x * 4;
                sumB += src[i]; sumG += src[i + 1]; sumR += src[i + 2]; count++;
            }
            for (int y = 0; y < h; y++)
            {
                int di = y * rStride + x * 4;
                dst[di] = (byte)(sumB / count);
                dst[di + 1] = (byte)(sumG / count);
                dst[di + 2] = (byte)(sumR / count);
                dst[di + 3] = 255;

                int removeY = y - radius;
                if (removeY >= 0)
                {
                    int ri = removeY * rStride + x * 4;
                    sumB -= src[ri]; sumG -= src[ri + 1]; sumR -= src[ri + 2]; count--;
                }
                int addY = y + radius + 1;
                if (addY < h)
                {
                    int ai = addY * rStride + x * 4;
                    sumB += src[ai]; sumG += src[ai + 1]; sumR += src[ai + 2]; count++;
                }
            }
        }
    }

    public static BitmapSource BuildAnnotatedBitmap(BitmapSource baseCropped, IReadOnlyList<AnnotationItem> annotations)
    {
        if (annotations.Count == 0)
            return baseCropped;

        int w = baseCropped.PixelWidth;
        int h = baseCropped.PixelHeight;

        // First apply raster effects (Mosaic / Blur) onto working copy in order
        BitmapSource current = baseCropped;
        var hasRaster = false;
        foreach (var item in annotations)
        {
            if (item.Tool is AnnotationTool.Mosaic or AnnotationTool.Blur)
            {
                hasRaster = true;
                break;
            }
        }

        if (hasRaster)
        {
            foreach (var item in annotations)
            {
                if (item.Tool == AnnotationTool.Mosaic)
                    current = ApplyMosaic(current, item.Points, item.MosaicSize, item.MosaicSize * 2);
                else if (item.Tool == AnnotationTool.Blur)
                    current = ApplyBlur(current, item.Points, Math.Max(4, item.MosaicSize / 2 + 2), Math.Max(14, item.MosaicSize * 2));
            }
        }

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(current, new Rect(0, 0, w, h));
            foreach (var item in annotations)
            {
                if (item.Tool is AnnotationTool.Mosaic or AnnotationTool.Blur)
                    continue;
                DrawAnnotation(dc, item);
            }
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public static void DrawAnnotation(DrawingContext dc, AnnotationItem item)
    {
        var brush = new SolidColorBrush(item.Color);
        brush.Freeze();

        var pen = new Pen(brush, item.StrokeWidth)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        switch (item.Tool)
        {
            case AnnotationTool.Rectangle:
                {
                    var r = AnnotationItem.NormalizeRect(item.Start, item.End);
                    if (r.Width < 1 && r.Height < 1) return;
                    if (item.Filled)
                        dc.DrawRoundedRectangle(brush, null, r, 2, 2);
                    else
                        dc.DrawRoundedRectangle(null, pen, r, 2, 2);
                    break;
                }

            case AnnotationTool.Ellipse:
                {
                    var r = AnnotationItem.NormalizeRect(item.Start, item.End);
                    if (r.Width < 1 && r.Height < 1) return;
                    var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
                    if (item.Filled)
                        dc.DrawEllipse(brush, null, center, r.Width / 2, r.Height / 2);
                    else
                        dc.DrawEllipse(null, pen, center, r.Width / 2, r.Height / 2);
                    break;
                }

            case AnnotationTool.Line:
                dc.DrawLine(pen, item.Start, item.End);
                break;

            case AnnotationTool.Arrow:
                DrawArrow(dc, item.Start, item.End, brush, pen, item.StrokeWidth);
                break;

            case AnnotationTool.Brush:
                DrawPolyline(dc, item.Points, pen, brush, item.StrokeWidth);
                break;

            case AnnotationTool.Marker:
                {
                    var mc = Color.FromArgb(110, item.Color.R, item.Color.G, item.Color.B);
                    var mb = new SolidColorBrush(mc);
                    mb.Freeze();
                    double mw = Math.Max(12, item.StrokeWidth * 4.5);
                    var mp = new Pen(mb, mw)
                    {
                        StartLineCap = PenLineCap.Square,
                        EndLineCap = PenLineCap.Square,
                        LineJoin = PenLineJoin.Round
                    };
                    mp.Freeze();
                    DrawPolyline(dc, item.Points, mp, mb, mw);
                    break;
                }

            case AnnotationTool.Step:
                {
                    double r = Math.Max(13, item.FontSize * 0.78);
                    var whitePen = new Pen(Brushes.White, 2);
                    whitePen.Freeze();
                    dc.DrawEllipse(brush, whitePen, item.Start, r, r);

                    var ft = new FormattedText(
                        item.StepNumber.ToString(CultureInfo.InvariantCulture),
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                        r * 1.15,
                        ColorHelper.IsLightColor(item.Color) ? Brushes.Black : Brushes.White,
                        1.0);
                    dc.DrawText(ft, new Point(item.Start.X - ft.Width / 2, item.Start.Y - ft.Height / 2));
                    break;
                }

            case AnnotationTool.Text:
                {
                    if (string.IsNullOrEmpty(item.Text)) return;
                    var weight = item.Bold ? FontWeights.Bold : FontWeights.Normal;
                    var ft = new FormattedText(
                        item.Text,
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        new Typeface(new FontFamily(item.FontFamily), FontStyles.Normal, weight, FontStretches.Normal),
                        item.FontSize,
                        brush,
                        1.0);
                    dc.DrawText(ft, item.Start);
                    break;
                }
        }
    }

    private static void DrawPolyline(DrawingContext dc, IReadOnlyList<Point> points, Pen pen, Brush dotBrush, double width)
    {
        if (points.Count == 0) return;
        if (points.Count == 1)
        {
            dc.DrawEllipse(dotBrush, null, points[0], width / 2, width / 2);
            return;
        }
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(points[0], false, false);
            var tail = new List<Point>(points.Count - 1);
            for (int i = 1; i < points.Count; i++)
                tail.Add(points[i]);
            ctx.PolyLineTo(tail, true, true);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private static void DrawArrow(DrawingContext dc, Point start, Point end, Brush brush, Pen pen, double strokeWidth)
    {
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 2)
        {
            dc.DrawEllipse(brush, null, start, strokeWidth, strokeWidth);
            return;
        }

        double ux = dx / len;
        double uy = dy / len;
        double headLen = Math.Max(14, strokeWidth * 4.5);
        headLen = Math.Min(headLen, len * 0.65);
        double headWidth = headLen * 0.62;

        var shaftEnd = new Point(end.X - ux * headLen * 0.72, end.Y - uy * headLen * 0.72);
        dc.DrawLine(pen, start, shaftEnd);

        var p1 = end;
        var p2 = new Point(end.X - ux * headLen - uy * headWidth * 0.5, end.Y - uy * headLen + ux * headWidth * 0.5);
        var p3 = new Point(end.X - ux * headLen * 0.76, end.Y - uy * headLen * 0.76);
        var p4 = new Point(end.X - ux * headLen + uy * headWidth * 0.5, end.Y - uy * headLen - ux * headWidth * 0.5);

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p1, true, true);
            ctx.LineTo(p2, true, false);
            ctx.LineTo(p3, true, false);
            ctx.LineTo(p4, true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(brush, null, geo);
    }

    public static BitmapSource RotateFlip(BitmapSource source, int rotateDegrees, bool flipH, bool flipV)
    {
        int deg = ((rotateDegrees % 360) + 360) % 360;
        if (deg == 0 && !flipH && !flipV)
            return source;

        var tg = new TransformGroup();
        if (flipH || flipV)
            tg.Children.Add(new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1));
        if (deg != 0)
            tg.Children.Add(new RotateTransform(deg));

        var tb = new TransformedBitmap(source, tg);
        var wb = new WriteableBitmap(tb);
        wb.Freeze();
        return wb;
    }

    public static BitmapSource RenderTextCard(string text, string fontFamily, double fontSize, bool darkTheme)
    {
        double padX = 18;
        double padY = 14;
        double maxWidth = 520;

        var bg = darkTheme ? Color.FromRgb(32, 34, 42) : Color.FromRgb(255, 253, 240);
        var fg = darkTheme ? Color.FromRgb(236, 239, 244) : Color.FromRgb(34, 37, 45);
        var border = darkTheme ? Color.FromRgb(64, 70, 86) : Color.FromRgb(226, 214, 168);

        var ft = new FormattedText(
            text.TrimEnd('\r', '\n'),
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(fontFamily),
            fontSize,
            new SolidColorBrush(fg),
            1.0)
        {
            MaxTextWidth = maxWidth,
            Trimming = TextTrimming.None
        };

        int w = Math.Clamp((int)Math.Ceiling(Math.Max(120, ft.WidthIncludingTrailingWhitespace) + padX * 2), 120, 640);
        int h = Math.Clamp((int)Math.Ceiling(Math.Max(32, ft.Height) + padY * 2), 54, 1200);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bgBrush = new SolidColorBrush(bg);
            var borderPen = new Pen(new SolidColorBrush(border), 1.5);
            dc.DrawRoundedRectangle(bgBrush, borderPen, new Rect(0.75, 0.75, w - 1.5, h - 1.5), 6, 6);
            dc.DrawText(ft, new Point(padX, padY));
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public static BitmapSource RenderColorCard(Color color)
    {
        const int w = 230;
        const int h = 112;
        const int swatchH = 62;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var cardBg = new SolidColorBrush(Color.FromRgb(28, 30, 36));
            var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(64, 68, 80)), 1.0);
            dc.DrawRoundedRectangle(cardBg, borderPen, new Rect(0.5, 0.5, w - 1, h - 1), 6, 6);

            // Swatch top area
            dc.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(8, 8, w - 16, swatchH - 8), 4, 4);

            string hex = ColorHelper.Format(color, ColorFormatMode.Hex);
            string rgb = ColorHelper.FormatRgbFunc(color);

            var ftHex = new FormattedText(
                hex,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                16,
                Brushes.White,
                1.0);
            dc.DrawText(ftHex, new Point(14, swatchH + 8));

            var ftRgb = new FormattedText(
                rgb,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Consolas"),
                12,
                new SolidColorBrush(Color.FromRgb(180, 188, 202)),
                1.0);
            dc.DrawText(ftRgb, new Point(14, swatchH + 29));
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
