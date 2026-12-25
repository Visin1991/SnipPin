using System;
using System.Windows;
using System.Windows.Interop;
using SnipPin.Models;
using SnipPin.Native;

namespace SnipPin.Windows;

public partial class CountdownOverlayWindow : Window
{
    private readonly PixelRect _region;

    public CountdownOverlayWindow(PixelRect region, int initialNumber)
    {
        InitializeComponent();
        _region = region;
        TxtNumber.Text = initialNumber.ToString();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32.HideFromAltTab(hwnd);
        Win32.SetClickThrough(hwnd, true);
        Win32.TryExcludeFromCapture(hwnd);

        var (sx, sy) = Win32.GetMonitorDpiScaleAt(_region.X + _region.Width / 2, _region.Y + _region.Height / 2);
        int w = (int)Math.Round(Width * sx);
        int h = (int)Math.Round(Height * sy);
        int cx = _region.X + (_region.Width - w) / 2;
        int cy = _region.Y + (_region.Height - h) / 2;
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, cx, cy, w, h, Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }

    public void SetNumber(int n)
    {
        TxtNumber.Text = n.ToString();
    }
}
