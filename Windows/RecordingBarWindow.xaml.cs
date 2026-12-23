using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Native;
using SnipPin.Services;

namespace SnipPin.Windows;

public partial class RecordingBarWindow : Window
{
    private readonly PixelRect _region;
    private readonly DispatcherTimer _uiTimer;
    private readonly Action _onPauseToggle;
    private readonly Action _onStop;
    private readonly Action _onCancel;

    private ScreenRecorderService? _recorder;
    private bool _blinkOn = true;
    private bool _isSaving;
    private IntPtr _hwnd;

    public RecordingBarWindow(
        PixelRect region,
        RecordFormat format,
        Action onPauseToggle,
        Action onStop,
        Action onCancel)
    {
        InitializeComponent();
        _region = region;
        _onPauseToggle = onPauseToggle;
        _onStop = onStop;
        _onCancel = onCancel;

        if (format == RecordFormat.Gif)
        {
            FormatText.Text = "GIF";
            FormatBadge.Background = new SolidColorBrush(Color.FromRgb(142, 68, 224));
        }
        else
        {
            FormatText.Text = "MP4";
            FormatBadge.Background = new SolidColorBrush(Color.FromRgb(32, 138, 255));
        }

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += OnTick;

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => _uiTimer.Stop();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32.HideFromAltTab(_hwnd);
        Win32.TryExcludeFromCapture(_hwnd);

        var (sx, sy) = Win32.GetMonitorDpiScaleAt(_region.X + _region.Width / 2, _region.Y + _region.Height / 2);
        var screen = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point(_region.X + _region.Width / 2, _region.Y + _region.Height / 2)).WorkingArea;

        int barW = (int)Math.Round(Width * sx);
        int barH = (int)Math.Round(Height * sy);
        int x = Math.Clamp(_region.X + (_region.Width - barW) / 2, screen.Left + 4, Math.Max(screen.Left + 4, screen.Right - barW - 4));
        int y = _region.Bottom + 8;
        if (y + barH > screen.Bottom - 4)
            y = _region.Top - barH - 8;
        if (y < screen.Top + 4)
            y = Math.Max(screen.Top + 4, screen.Bottom - barH - 16);

        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, x, y, barW, barH, Win32.SWP_SHOWWINDOW);
    }

    public void AttachRecorder(ScreenRecorderService recorder)
    {
        _recorder = recorder;
        BtnPause.IsEnabled = true;
        BtnStop.IsEnabled = true;
        _uiTimer.Start();
    }

    public void ShowCountdown(int secondsLeft)
    {
        BtnPause.IsEnabled = false;
        BtnStop.IsEnabled = false;
        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(32, 160, 255));
        TimerText.Text = $"{secondsLeft}s";
        SubInfoText.Text = "即将开始录制...";
    }

    public void ShowSaving()
    {
        _isSaving = true;
        _uiTimer.Stop();
        BtnPause.IsEnabled = false;
        BtnStop.IsEnabled = false;
        BtnCancel.IsEnabled = false;
        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(255, 184, 0));
        TimerText.Text = "保存中";
        SubInfoText.Text = FormatText.Text == "GIF" ? "正在压缩 GIF..." : "正在封装 MP4...";
    }

    public void SetPaused(bool paused)
    {
        PauseIcon.Text = paused ? "▶" : "❚❚";
        StatusDot.Fill = paused
            ? new SolidColorBrush(Color.FromRgb(255, 184, 0))
            : new SolidColorBrush(Color.FromRgb(255, 59, 48));
        StatusDot.Opacity = 1.0;
        if (paused) SubInfoText.Text = "已暂停";
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_recorder == null || _isSaving) return;
        var el = _recorder.Elapsed;
        TimerText.Text = el.TotalHours >= 1
            ? el.ToString(@"hh\:mm\:ss")
            : el.ToString(@"mm\:ss");

        if (_recorder.IsPaused)
        {
            SubInfoText.Text = "已暂停";
            StatusDot.Opacity = 1.0;
        }
        else
        {
            SubInfoText.Text = $"{_recorder.EncodedFrames} 帧";
            _blinkOn = !_blinkOn;
            StatusDot.Opacity = _blinkOn ? 1.0 : 0.35;
        }
    }

    private void Bar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void BtnPause_Click(object sender, RoutedEventArgs e) => _onPauseToggle();
    private void BtnStop_Click(object sender, RoutedEventArgs e) => _onStop();
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => _onCancel();
}
