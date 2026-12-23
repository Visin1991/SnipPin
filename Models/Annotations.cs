using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SnipPin.Models;

public enum AnnotationTool
{
    Select = 0,
    Rectangle = 1,
    Ellipse = 2,
    Line = 3,
    Arrow = 4,
    Brush = 5,
    Marker = 6,
    Text = 7,
    Mosaic = 8,
    Blur = 9,
    Step = 10,
    Eraser = 11
}

public sealed class AnnotationItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public AnnotationTool Tool { get; set; }
    public Color Color { get; set; } = Color.FromRgb(255, 59, 48);
    public double StrokeWidth { get; set; } = 3.0;
    public bool Filled { get; set; }
    public Point Start { get; set; }
    public Point End { get; set; }
    public List<Point> Points { get; set; } = new();
    public string Text { get; set; } = string.Empty;
    public double FontSize { get; set; } = 20.0;
    public bool Bold { get; set; }
    public int MosaicSize { get; set; } = 12;
    public int StepNumber { get; set; } = 1;
    public string FontFamily { get; set; } = "Microsoft YaHei UI";

    public Rect GetBounds()
    {
        switch (Tool)
        {
            case AnnotationTool.Brush:
            case AnnotationTool.Marker:
            case AnnotationTool.Mosaic:
            case AnnotationTool.Blur:
                if (Points.Count == 0)
                    return new Rect(Start, End);
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                foreach (var p in Points)
                {
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
                double pad = Math.Max(8, Tool is AnnotationTool.Mosaic or AnnotationTool.Blur ? MosaicSize * 1.5 : StrokeWidth * 2);
                return new Rect(minX - pad, minY - pad, (maxX - minX) + pad * 2, (maxY - minY) + pad * 2);

            case AnnotationTool.Step:
                double r = Math.Max(14, FontSize * 0.85);
                return new Rect(Start.X - r, Start.Y - r, r * 2, r * 2);

            case AnnotationTool.Text:
                double w = Math.Max(40, EstimateTextWidth());
                double h = Math.Max(FontSize * 1.4, EstimateTextHeight());
                return new Rect(Start.X - 4, Start.Y - 2, w + 8, h + 4);

            default:
                double x1 = Math.Min(Start.X, End.X);
                double y1 = Math.Min(Start.Y, End.Y);
                double x2 = Math.Max(Start.X, End.X);
                double y2 = Math.Max(Start.Y, End.Y);
                double extra = Math.Max(6, StrokeWidth * 2);
                return new Rect(x1 - extra, y1 - extra, (x2 - x1) + extra * 2, (y2 - y1) + extra * 2);
        }
    }

    private double EstimateTextWidth()
    {
        if (string.IsNullOrEmpty(Text)) return FontSize;
        var lines = Text.Split('\n');
        double max = 0;
        foreach (var line in lines)
        {
            double len = 0;
            foreach (char c in line)
                len += c > 127 ? FontSize * 1.05 : FontSize * 0.6;
            if (len > max) max = len;
        }
        return max;
    }

    private double EstimateTextHeight()
    {
        if (string.IsNullOrEmpty(Text)) return FontSize * 1.4;
        var lines = Text.Split('\n');
        return lines.Length * FontSize * 1.45;
    }

    public bool HitTest(Point pt, double tolerance = 8.0)
    {
        switch (Tool)
        {
            case AnnotationTool.Rectangle:
                {
                    var r = NormalizeRect(Start, End);
                    if (Filled) return r.Contains(pt);
                    var outer = r; outer.Inflate(tolerance, tolerance);
                    var inner = r;
                    if (inner.Width > tolerance * 2 && inner.Height > tolerance * 2)
                    {
                        inner.Inflate(-tolerance, -tolerance);
                        return outer.Contains(pt) && !inner.Contains(pt);
                    }
                    return outer.Contains(pt);
                }

            case AnnotationTool.Ellipse:
                {
                    var r = NormalizeRect(Start, End);
                    if (r.Width < 1 || r.Height < 1) return false;
                    double rx = r.Width / 2.0, ry = r.Height / 2.0;
                    double cx = r.X + rx, cy = r.Y + ry;
                    double dx = (pt.X - cx) / rx;
                    double dy = (pt.Y - cy) / ry;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (Filled) return d <= 1.05;
                    double normTol = tolerance / Math.Max(1.0, Math.Min(rx, ry));
                    return Math.Abs(d - 1.0) <= Math.Max(0.15, normTol);
                }

            case AnnotationTool.Line:
            case AnnotationTool.Arrow:
                return DistanceToSegment(pt, Start, End) <= Math.Max(tolerance, StrokeWidth + 4);

            case AnnotationTool.Brush:
            case AnnotationTool.Marker:
            case AnnotationTool.Mosaic:
            case AnnotationTool.Blur:
                {
                    double thr = Math.Max(tolerance, Tool is AnnotationTool.Mosaic or AnnotationTool.Blur ? MosaicSize * 1.2 : StrokeWidth + 5);
                    if (Points.Count == 0)
                        return DistanceToSegment(pt, Start, End) <= thr;
                    if (Points.Count == 1)
                        return (pt - Points[0]).Length <= thr;
                    for (int i = 1; i < Points.Count; i++)
                    {
                        if (DistanceToSegment(pt, Points[i - 1], Points[i]) <= thr)
                            return true;
                    }
                    return false;
                }

            case AnnotationTool.Step:
                {
                    double r = Math.Max(14, FontSize * 0.85);
                    return (pt - Start).Length <= r + tolerance * 0.5;
                }

            case AnnotationTool.Text:
                {
                    var b = GetBounds();
                    b.Inflate(tolerance * 0.5, tolerance * 0.5);
                    return b.Contains(pt);
                }

            default:
                return GetBounds().Contains(pt);
        }
    }

    public AnnotationItem Clone()
    {
        return new AnnotationItem
        {
            Tool = Tool,
            Color = Color,
            StrokeWidth = StrokeWidth,
            Filled = Filled,
            Start = Start,
            End = End,
            Points = new List<Point>(Points),
            Text = Text,
            FontSize = FontSize,
            Bold = Bold,
            MosaicSize = MosaicSize,
            StepNumber = StepNumber,
            FontFamily = FontFamily
        };
    }

    public static Rect NormalizeRect(Point a, Point b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        double w = Math.Abs(b.X - a.X);
        double h = Math.Abs(b.Y - a.Y);
        return new Rect(x, y, w, h);
    }

    public static double DistanceToSegment(Point p, Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 0.0001)
            return (p - a).Length;
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        double projX = a.X + t * dx;
        double projY = a.Y + t * dy;
        double ddx = p.X - projX;
        double ddy = p.Y - projY;
        return Math.Sqrt(ddx * ddx + ddy * ddy);
    }
}
