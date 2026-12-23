using System;
using System.Windows;

namespace SnipPin.Models;

public enum ResizeHandle
{
    None = 0,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left,
    Move
}

public static class SelectionHelper
{
    public static ResizeHandle HitTestHandle(PixelRect rect, double x, double y, double handleRadius = 8.0)
    {
        if (rect.IsEmpty) return ResizeHandle.None;

        double l = rect.Left, r = rect.Right, t = rect.Top, b = rect.Bottom;
        double mx = l + rect.Width / 2.0;
        double my = t + rect.Height / 2.0;

        bool Near(double a, double c) => Math.Abs(a - c) <= handleRadius;

        if (Near(x, l) && Near(y, t)) return ResizeHandle.TopLeft;
        if (Near(x, r) && Near(y, t)) return ResizeHandle.TopRight;
        if (Near(x, l) && Near(y, b)) return ResizeHandle.BottomLeft;
        if (Near(x, r) && Near(y, b)) return ResizeHandle.BottomRight;

        if (Near(x, mx) && Near(y, t)) return ResizeHandle.Top;
        if (Near(x, mx) && Near(y, b)) return ResizeHandle.Bottom;
        if (Near(x, l) && Near(y, my)) return ResizeHandle.Left;
        if (Near(x, r) && Near(y, my)) return ResizeHandle.Right;

        // Also allow grabbing thin edges along the border
        bool inY = y >= t - handleRadius && y <= b + handleRadius;
        bool inX = x >= l - handleRadius && x <= r + handleRadius;
        if (inY && Near(x, l)) return ResizeHandle.Left;
        if (inY && Near(x, r)) return ResizeHandle.Right;
        if (inX && Near(y, t)) return ResizeHandle.Top;
        if (inX && Near(y, b)) return ResizeHandle.Bottom;

        if (x >= l && x <= r && y >= t && y <= b) return ResizeHandle.Move;

        return ResizeHandle.None;
    }

    public static PixelRect ApplyDrag(
        PixelRect origin,
        ResizeHandle handle,
        int dx,
        int dy,
        int maxW,
        int maxH,
        bool keepAspect = false)
    {
        if (handle == ResizeHandle.Move)
        {
            int nx = Math.Clamp(origin.X + dx, 0, Math.Max(0, maxW - origin.Width));
            int ny = Math.Clamp(origin.Y + dy, 0, Math.Max(0, maxH - origin.Height));
            return new PixelRect(nx, ny, origin.Width, origin.Height);
        }

        int l = origin.Left, t = origin.Top, r = origin.Right, b = origin.Bottom;
        switch (handle)
        {
            case ResizeHandle.TopLeft: l += dx; t += dy; break;
            case ResizeHandle.Top: t += dy; break;
            case ResizeHandle.TopRight: r += dx; t += dy; break;
            case ResizeHandle.Right: r += dx; break;
            case ResizeHandle.BottomRight: r += dx; b += dy; break;
            case ResizeHandle.Bottom: b += dy; break;
            case ResizeHandle.BottomLeft: l += dx; b += dy; break;
            case ResizeHandle.Left: l += dx; break;
        }

        l = Math.Clamp(l, 0, maxW);
        r = Math.Clamp(r, 0, maxW);
        t = Math.Clamp(t, 0, maxH);
        b = Math.Clamp(b, 0, maxH);

        var rect = PixelRect.FromTwoPoints(l, t, r, b);

        if (keepAspect && origin.Width > 0 && origin.Height > 0 &&
            handle is ResizeHandle.TopLeft or ResizeHandle.TopRight or ResizeHandle.BottomLeft or ResizeHandle.BottomRight)
        {
            double ratio = (double)origin.Width / origin.Height;
            int w = rect.Width;
            int h = Math.Max(1, (int)Math.Round(w / ratio));
            if (rect.Top + h > maxH)
            {
                h = rect.Height;
                w = Math.Max(1, (int)Math.Round(h * ratio));
            }
            int nx = handle is ResizeHandle.TopLeft or ResizeHandle.BottomLeft ? rect.Right - w : rect.Left;
            int ny = handle is ResizeHandle.TopLeft or ResizeHandle.TopRight ? rect.Bottom - h : rect.Top;
            nx = Math.Clamp(nx, 0, Math.Max(0, maxW - w));
            ny = Math.Clamp(ny, 0, Math.Max(0, maxH - h));
            rect = new PixelRect(nx, ny, Math.Clamp(w, 1, maxW), Math.Clamp(h, 1, maxH));
        }

        return rect;
    }

    public static PixelRect Nudge(PixelRect rect, int dx, int dy, bool resize, int maxW, int maxH)
    {
        if (!resize)
        {
            int nx = Math.Clamp(rect.X + dx, 0, Math.Max(0, maxW - rect.Width));
            int ny = Math.Clamp(rect.Y + dy, 0, Math.Max(0, maxH - rect.Height));
            return new PixelRect(nx, ny, rect.Width, rect.Height);
        }

        int nw = Math.Clamp(rect.Width + dx, 1, maxW - rect.X);
        int nh = Math.Clamp(rect.Height + dy, 1, maxH - rect.Y);
        return new PixelRect(rect.X, rect.Y, nw, nh);
    }

    public static (double X, double Y) PlaceFloatingPanel(
        Rect anchorRect,
        double panelW,
        double panelH,
        double boundsW,
        double boundsH,
        double gap = 8.0)
    {
        // Preferred: below anchor, right-aligned
        double x = anchorRect.Right - panelW;
        double y = anchorRect.Bottom + gap;

        if (y + panelH > boundsH - gap)
        {
            // Flip above anchor
            y = anchorRect.Top - panelH - gap;
            if (y < gap)
            {
                // Place inside bottom edge
                y = Math.Max(gap, anchorRect.Bottom - panelH - gap);
            }
        }

        x = Math.Clamp(x, gap, Math.Max(gap, boundsW - panelW - gap));
        y = Math.Clamp(y, gap, Math.Max(gap, boundsH - panelH - gap));
        return (x, y);
    }
}
