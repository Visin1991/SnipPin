using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SnipPin.Models;
using SnipPin.Native;
using SnipPin.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace SnipPin.Windows;

public sealed class PreRecordChoice
{
    public bool Start { get; init; }
    public RecordFormat Format { get; init; }
    public int Fps { get; init; }
    public int VideoBitrateMbps { get; init; }
    public int GifQuality { get; init; }
    public int GifMaxWidth { get; init; }
    public int CountdownSeconds { get; init; }
    public bool RecordCursor { get; init; }
}

public partial class PreRecordBarWindow : Window
{
    private readonly PixelRect _region;
    private readonly AppConfig _config;
    private RecordFormat _format;
    private IntPtr _hwnd;

    public PreRecordChoice? Result { get; private set; }

    public PreRecordBarWindow(PixelRect region, RecordFormat initialFormat, AppConfig config)
    {
        InitializeComponent();
        _region = region;
        _config = config;
        _format = initialFormat;

        TxtSize.Text = $"{region.Width} × {region.Height}";
        ChkCursor.IsChecked = config.RecordCursor;

        CmbCountdown.Items.Add(new ComboBoxItem { Content = "无", Tag = 0 });
        CmbCountdown.Items.Add(new ComboBoxItem { Content = "3 秒", Tag = 3 });
        CmbCountdown.Items.Add(new ComboBoxItem { Content = "5 秒", Tag = 5 });
        SelectTag(CmbCountdown, config.RecordCountdownSeconds);

        CmbGifWidth.Items.Add(new ComboBoxItem { Content = "480", Tag = 480 });
        CmbGifWidth.Items.Add(new ComboBoxItem { Content = "640", Tag = 640 });
        CmbGifWidth.Items.Add(new ComboBoxItem { Content = "800", Tag = 800 });
        CmbGifWidth.Items.Add(new ComboBoxItem { Content = "960", Tag = 960 });
        CmbGifWidth.Items.Add(new ComboBoxItem { Content = "1280", Tag = 1280 });
        CmbGifWidth.Items.Add(new ComboBoxItem { Content = "原尺寸", Tag = 0 });
        SelectTag(CmbGifWidth, config.GifMaxWidth);

        ApplyFormatOptions();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.HideFromAltTab(_hwnd);
            Win32.TryExcludeFromCapture(_hwnd);
        };
        Loaded += (_, _) => PositionNearRegion();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void PositionNearRegion()
    {
        UpdateLayout();
        var (sx, sy) = Win32.GetMonitorDpiScaleAt(_region.X + _region.Width / 2, _region.Y + _region.Height / 2);
        var screen = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point(_region.X + _region.Width / 2, _region.Y + _region.Height / 2)).WorkingArea;

        int barW = (int)Math.Round(ActualWidth * sx);
        int barH = (int)Math.Round(ActualHeight * sy);
        int x = Math.Clamp(_region.X + (_region.Width - barW) / 2, screen.Left + 6, Math.Max(screen.Left + 6, screen.Right - barW - 6));
        int y = _region.Bottom + 10;
        if (y + barH > screen.Bottom - 6)
            y = _region.Top - barH - 10;
        if (y < screen.Top + 6)
            y = Math.Max(screen.Top + 6, screen.Bottom - barH - 16);

        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, x, y, barW, barH, Win32.SWP_SHOWWINDOW);
        Activate();
        Focus();
    }

    private void ApplyFormatOptions()
    {
        CmbQuality.Items.Clear();
        CmbFps.Items.Clear();

        if (_format == RecordFormat.Gif)
        {
            BtnFormat.Content = "GIF";
            BtnFormat.Background = new SolidColorBrush(Color.FromRgb(142, 68, 224));
            LblQuality.Text = "色数";
            CmbQuality.Items.Add(new ComboBoxItem { Content = "64色 省体积", Tag = 0 });
            CmbQuality.Items.Add(new ComboBoxItem { Content = "128色 均衡", Tag = 1 });
            CmbQuality.Items.Add(new ComboBoxItem { Content = "256色 高画质", Tag = 2 });
            SelectTag(CmbQuality, _config.GifQuality);

            foreach (int fps in new[] { 5, 8, 10, 12, 15, 20 })
                CmbFps.Items.Add(new ComboBoxItem { Content = $"{fps} FPS", Tag = fps });
            SelectTag(CmbFps, _config.GifFps);
            GifWidthPanel.Visibility = Visibility.Visible;
        }
        else
        {
            BtnFormat.Content = "MP4";
            BtnFormat.Background = new SolidColorBrush(Color.FromRgb(32, 138, 255));
            LblQuality.Text = "码率";
            CmbQuality.Items.Add(new ComboBoxItem { Content = "2 Mbps 省", Tag = 2 });
            CmbQuality.Items.Add(new ComboBoxItem { Content = "5 Mbps 标准", Tag = 5 });
            CmbQuality.Items.Add(new ComboBoxItem { Content = "8 Mbps 高清", Tag = 8 });
            CmbQuality.Items.Add(new ComboBoxItem { Content = "12 Mbps 超清", Tag = 12 });
            SelectTag(CmbQuality, _config.VideoBitrateMbps);

            foreach (int fps in new[] { 15, 24, 30, 60 })
                CmbFps.Items.Add(new ComboBoxItem { Content = $"{fps} FPS", Tag = fps });
            SelectTag(CmbFps, _config.VideoFps);
            GifWidthPanel.Visibility = Visibility.Collapsed;
        }

        if (_hwnd != IntPtr.Zero)
            Dispatcher.BeginInvoke(PositionNearRegion);
    }

    private void ToggleFormat_Click(object sender, RoutedEventArgs e)
    {
        _format = _format == RecordFormat.Mp4 ? RecordFormat.Gif : RecordFormat.Mp4;
        ApplyFormatOptions();
    }

    private void Start_Click(object sender, RoutedEventArgs e) => ConfirmStart();
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Result = new PreRecordChoice { Start = false };
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Cancel_Click(sender, e); }
        else if (e.Key is Key.Enter or Key.Space) { e.Handled = true; ConfirmStart(); }
    }

    private void ConfirmStart()
    {
        int q = GetSelectedTag(CmbQuality, _format == RecordFormat.Gif ? 1 : 5);
        int fps = GetSelectedTag(CmbFps, _format == RecordFormat.Gif ? 10 : 30);
        int gw = GetSelectedTag(CmbGifWidth, 800);
        int cd = GetSelectedTag(CmbCountdown, 3);

        Result = new PreRecordChoice
        {
            Start = true,
            Format = _format,
            Fps = fps,
            VideoBitrateMbps = _format == RecordFormat.Mp4 ? q : _config.VideoBitrateMbps,
            GifQuality = _format == RecordFormat.Gif ? q : _config.GifQuality,
            GifMaxWidth = gw,
            CountdownSeconds = cd,
            RecordCursor = ChkCursor.IsChecked == true
        };
        Close();
    }

    private void Bar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not ComboBox && e.OriginalSource is not Button)
        {
            try { DragMove(); } catch { }
        }
    }

    private static void SelectTag(System.Windows.Controls.ComboBox cmb, int target)
    {
        int bestIdx = 0;
        for (int i = 0; i < cmb.Items.Count; i++)
        {
            if (cmb.Items[i] is ComboBoxItem cbi && cbi.Tag is int val && val == target)
            {
                bestIdx = i;
                break;
            }
        }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = bestIdx;
    }

    private static int GetSelectedTag(System.Windows.Controls.ComboBox cmb, int fallback)
        => (cmb.SelectedItem as ComboBoxItem)?.Tag is int val ? val : fallback;
}
