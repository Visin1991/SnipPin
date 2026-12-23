using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SnipPin.Models;
using SnipPin.Native;

namespace SnipPin.Windows;

public partial class RecordingBorderWindow : Window
{
    private readonly PixelRect _region;
    private IntPtr _hwnd;

    public RecordingBorderWindow(PixelRect screenRegion)
    {
        InitializeComponent();
        _region = screenRegion;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32.HideFromAltTab(_hwnd);
        Win32.SetClickThrough(_hwnd, true);
        Win32.TryExcludeFromCapture(_hwnd);

        const int pad = 3;
        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            _region.X - pad,
            _region.Y - pad,
            _region.Width + pad * 2,
            _region.Height + pad * 2,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }

    public void SetPaused(bool paused)
    {
        BorderRect.Stroke = paused
            ? new SolidColorBrush(Color.FromRgb(255, 184, 0))
            : new SolidColorBrush(Color.FromRgb(255, 59, 48));
    }

    public void SetCountdown(bool active)
    {
        BorderRect.Stroke = active
            ? new SolidColorBrush(Color.FromRgb(32, 160, 255))
            : new SolidColorBrush(Color.FromRgb(255, 59, 48));
    }
}
