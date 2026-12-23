using System;

namespace SnipPin.Models;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Left => X;
    public int Top => Y;
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public long Area => (long)Math.Max(0, Width) * Math.Max(0, Height);

    public bool Contains(int px, int py) => px >= Left && px < Right && py >= Top && py < Bottom;

    public PixelRect Intersect(PixelRect other)
    {
        int x1 = Math.Max(Left, other.Left);
        int y1 = Math.Max(Top, other.Top);
        int x2 = Math.Min(Right, other.Right);
        int y2 = Math.Min(Bottom, other.Bottom);
        return x2 > x1 && y2 > y1 ? new PixelRect(x1, y1, x2 - x1, y2 - y1) : default;
    }

    public static PixelRect FromTwoPoints(int x1, int y1, int x2, int y2)
    {
        int lx = Math.Min(x1, x2);
        int ty = Math.Min(y1, y2);
        int rx = Math.Max(x1, x2);
        int by = Math.Max(y1, y2);
        return new PixelRect(lx, ty, rx - lx, by - ty);
    }

    public override string ToString() => $"{Width} × {Height}";
}

public sealed record WindowRectInfo(IntPtr Handle, PixelRect Bounds, string Title, string ClassName, int Depth);
