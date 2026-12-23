using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SnipPin.Models;
using SnipPin.Native;

namespace SnipPin.Services;

public sealed class WindowDetectorService
{
    private readonly List<WindowRectInfo> _windows = new();
    private PixelRect _virtualBounds;

    public void Snapshot(PixelRect virtualBounds, bool includeChildControls)
    {
        _virtualBounds = virtualBounds;
        _windows.Clear();

        uint myPid = (uint)Process.GetCurrentProcess().Id;
        var seenRects = new HashSet<PixelRect>();

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd) || Win32.IsIconic(hwnd))
                return true;

            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == myPid)
                return true;

            // Skip cloaked UWP/virtual-desktop windows
            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            string className = GetClassName(hwnd);
            if (className is "Progman" or "WorkerW")
                return true;

            var bounds = GetWindowBounds(hwnd);
            var rel = ToRelativeAndClamp(bounds);
            if (rel.Width < 24 || rel.Height < 24)
                return true;

            string title = GetTitle(hwnd);
            if (seenRects.Add(rel))
                _windows.Add(new WindowRectInfo(hwnd, rel, title, className, 0));

            if (includeChildControls && className != "Shell_TrayWnd" && rel.Width < virtualBounds.Width * 2)
            {
                int childCount = 0;
                Win32.EnumChildWindows(hwnd, (child, __) =>
                {
                    if (childCount++ > 220) return false;
                    if (!Win32.IsWindowVisible(child)) return true;
                    var cb = GetWindowBounds(child);
                    var crel = ToRelativeAndClamp(cb).Intersect(rel);
                    if (crel.Width >= 20 && crel.Height >= 16 && crel != rel && seenRects.Add(crel))
                    {
                        _windows.Add(new WindowRectInfo(child, crel, string.Empty, GetClassName(child), 1));
                    }
                    return true;
                }, IntPtr.Zero);
            }

            return true;
        }, IntPtr.Zero);

        // Fallback: full monitors at deepest level
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var mb = new PixelRect(
                screen.Bounds.X - virtualBounds.X,
                screen.Bounds.Y - virtualBounds.Y,
                screen.Bounds.Width,
                screen.Bounds.Height).Intersect(new PixelRect(0, 0, virtualBounds.Width, virtualBounds.Height));
            if (!mb.IsEmpty && seenRects.Add(mb))
                _windows.Add(new WindowRectInfo(IntPtr.Zero, mb, screen.DeviceName, "Monitor", 2));
        }
    }

    public List<PixelRect> GetCandidatesAt(int relX, int relY)
    {
        var topLevel = new List<PixelRect>();
        var children = new List<PixelRect>();
        var monitors = new List<PixelRect>();

        // EnumWindows gives Z-order front-to-back.
        // We pick the topmost visible top-level window first, plus any children belonging within it.
        PixelRect? frontWindow = null;

        foreach (var info in _windows)
        {
            if (!info.Bounds.Contains(relX, relY))
                continue;

            if (info.Depth == 0)
            {
                if (frontWindow == null)
                    frontWindow = info.Bounds;
                topLevel.Add(info.Bounds);
            }
            else if (info.Depth == 1)
            {
                if (frontWindow == null || info.Bounds.Intersect(frontWindow.Value) == info.Bounds)
                    children.Add(info.Bounds);
            }
            else
            {
                monitors.Add(info.Bounds);
            }
        }

        // Order: smallest child -> larger child -> front top-level window -> other windows -> monitor
        children.Sort((a, b) => a.Area.CompareTo(b.Area));

        var result = new List<PixelRect>(children.Count + topLevel.Count + monitors.Count);
        var added = new HashSet<PixelRect>();
        foreach (var r in children)
            if (added.Add(r)) result.Add(r);
        foreach (var r in topLevel)
            if (added.Add(r)) result.Add(r);
        foreach (var r in monitors)
            if (added.Add(r)) result.Add(r);

        return result;
    }

    public PixelRect GetTopCandidateAt(int relX, int relY, int depthOffset = 0)
    {
        var list = GetCandidatesAt(relX, relY);
        if (list.Count == 0)
            return new PixelRect(0, 0, _virtualBounds.Width, _virtualBounds.Height);

        int idx = Math.Clamp(depthOffset, 0, list.Count - 1);
        return list[idx];
    }

    private static PixelRect GetWindowBounds(IntPtr hwnd)
    {
        if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT dwmRect, Marshal.SizeOf<Win32.RECT>()) == 0)
        {
            if (dwmRect.Width > 0 && dwmRect.Height > 0)
                return new PixelRect(dwmRect.Left, dwmRect.Top, dwmRect.Width, dwmRect.Height);
        }
        if (Win32.GetWindowRect(hwnd, out Win32.RECT r))
            return new PixelRect(r.Left, r.Top, r.Width, r.Height);
        return default;
    }

    private PixelRect ToRelativeAndClamp(PixelRect screenRect)
    {
        var rel = new PixelRect(
            screenRect.X - _virtualBounds.X,
            screenRect.Y - _virtualBounds.Y,
            screenRect.Width,
            screenRect.Height);
        return rel.Intersect(new PixelRect(0, 0, _virtualBounds.Width, _virtualBounds.Height));
    }

    private static string GetTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int len = Win32.GetWindowText(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private static string GetClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int len = Win32.GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }
}
