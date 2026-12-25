using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Native;
using SnipPin.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace SnipPin.Windows;

public partial class PinWindow : Window
{
    private const double ShadowDipMargin = 8.0;
    private const double ThumbnailSize = 76.0;

    private readonly AppConfig _config;
    private readonly Action<PinWindow> _onClosed;
    private readonly DispatcherTimer _hudTimer;

    private BitmapSource _originalBitmap;
    private BitmapSource _currentBitmap;
    private int _rotateDeg;
    private bool _flipH;
    private bool _flipV;

    private double _zoom = 1.0;
    private double _pinOpacity = 1.0;
    private bool _isClickThrough;
    private bool _isThumbnail;
    private bool _isHiddenByGroup;
    private bool _isAnnotating;
    private bool _isDrawing;
    private bool _isDragging;
    private bool _isEditingText;
    private AnnotationTool _activeTool = AnnotationTool.Brush;
    private Point _pendingTextPos;

    private Win32.POINT _dragStartScreen;
    private double _dragStartLeft, _dragStartTop;
    private DateTime _lastClickTime = DateTime.MinValue;
    private IntPtr _hwnd;
    private double _dpiX = 1.0;
    private double _dpiY = 1.0;

    // Physical anchor size/position when first created
    private readonly PixelRect? _exactPhysicalRect;
    private readonly (int X, int Y)? _centerAtPhysical;
    private readonly string? _textContent;

    public bool IsClickThrough => _isClickThrough;
    public bool IsHiddenByGroup => _isHiddenByGroup;
    public string PinTitle { get; }
    public string? TextContent => _textContent;

    public PinWindow(
        BitmapSource image,
        AppConfig config,
        Action<PinWindow> onClosed,
        PixelRect? exactPhysicalRect = null,
        (int X, int Y)? centerAtPhysical = null,
        string title = "贴图",
        string? textContent = null)
    {
        InitializeComponent();

        _config = config;
        _onClosed = onClosed;
        _originalBitmap = image;
        _currentBitmap = image;
        _exactPhysicalRect = exactPhysicalRect;
        _centerAtPhysical = centerAtPhysical;
        _textContent = textContent;
        PinTitle = title;

        _pinOpacity = Math.Clamp(config.DefaultPinOpacity, 0.2, 1.0);
        ImageHost.Opacity = _pinOpacity;

        if (!config.PinShadowEnabled)
        {
            ShadowFrame.Effect = null;
            ShadowFrame.Margin = new Thickness(0);
        }

        PinImage.Source = _currentBitmap;

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _hudTimer.Tick += (_, _) =>
        {
            _hudTimer.Stop();
            HudBadge.Visibility = Visibility.Collapsed;
        };

        BuildContextMenu();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        MouseEnter += (_, _) =>
        {
            if (_config.PinShowHoverBorder && !_isClickThrough)
                HoverBorder.Visibility = Visibility.Visible;
        };
        MouseLeave += (_, _) => HoverBorder.Visibility = Visibility.Collapsed;
        MouseLeftButtonDown += OnPinLeftDown;
        MouseMove += OnPinMouseMove;
        MouseLeftButtonUp += OnPinLeftUp;
        MouseWheel += OnPinMouseWheel;
        PreviewKeyDown += OnPinKeyDown;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32.HideFromAltTab(_hwnd);

        var (sx, sy) = Win32.GetWindowDpiScale(_hwnd);
        _dpiX = sx;
        _dpiY = sy;

        ApplyInitialPlacement();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateVisualSize();
        if (_exactPhysicalRect.HasValue)
        {
            var r = _exactPhysicalRect.Value;
            int padPxX = _config.PinShadowEnabled ? (int)Math.Round(ShadowDipMargin * _dpiX) : 0;
            int padPxY = _config.PinShadowEnabled ? (int)Math.Round(ShadowDipMargin * _dpiY) : 0;
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, r.X - padPxX, r.Y - padPxY, r.Width + padPxX * 2, r.Height + padPxY * 2, Win32.SWP_SHOWWINDOW);
        }
    }

    private void ApplyInitialPlacement()
    {
        double padDip = _config.PinShadowEnabled ? ShadowDipMargin : 0;
        if (_exactPhysicalRect.HasValue)
        {
            var r = _exactPhysicalRect.Value;
            var (sx, sy) = Win32.GetMonitorDpiScaleAt(r.X + r.Width / 2, r.Y + r.Height / 2);
            _dpiX = sx;
            _dpiY = sy;
            _zoom = 1.0;

            double wDip = r.Width / _dpiX;
            double hDip = r.Height / _dpiY;
            ImageHost.Width = wDip;
            ImageHost.Height = hDip;
            Width = wDip + padDip * 2;
            Height = hDip + padDip * 2;

            int padPxX = (int)Math.Round(padDip * _dpiX);
            int padPxY = (int)Math.Round(padDip * _dpiY);
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, r.X - padPxX, r.Y - padPxY, r.Width + padPxX * 2, r.Height + padPxY * 2, Win32.SWP_SHOWWINDOW);
            return;
        }

        // Clipboard / generated card pin centered near cursor
        int cx = _centerAtPhysical?.X ?? 400;
        int cy = _centerAtPhysical?.Y ?? 300;
        var (msx, msy) = Win32.GetMonitorDpiScaleAt(cx, cy);
        _dpiX = msx;
        _dpiY = msy;

        int maxInit = _config.PinMaxInitialSize;
        int pw = _currentBitmap.PixelWidth;
        int ph = _currentBitmap.PixelHeight;
        if (pw > maxInit || ph > maxInit)
            _zoom = Math.Min((double)maxInit / pw, (double)maxInit / ph);
        else
            _zoom = 1.0;

        double targetW = Math.Max(48, pw * _zoom / _dpiX);
        double targetH = Math.Max(32, ph * _zoom / _dpiY);
        ImageHost.Width = targetW;
        ImageHost.Height = targetH;
        Width = targetW + padDip * 2;
        Height = targetH + padDip * 2;

        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cx, cy)).WorkingArea;
        int winPxW = (int)Math.Round(Width * _dpiX);
        int winPxH = (int)Math.Round(Height * _dpiY);
        int px = Math.Clamp(cx - winPxW / 2, screen.Left, Math.Max(screen.Left, screen.Right - winPxW));
        int py = Math.Clamp(cy - winPxH / 2, screen.Top, Math.Max(screen.Top, screen.Bottom - winPxH));

        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, px, py, winPxW, winPxH, Win32.SWP_SHOWWINDOW);
    }

    private void UpdateVisualSize()
    {
        double padDip = _config.PinShadowEnabled ? ShadowDipMargin : 0;
        double oldW = ImageHost.Width;
        double oldH = ImageHost.Height;

        double newW, newH;
        if (_isThumbnail)
        {
            double ratio = (double)_currentBitmap.PixelWidth / Math.Max(1, _currentBitmap.PixelHeight);
            if (ratio >= 1)
            {
                newW = ThumbnailSize;
                newH = Math.Max(36, ThumbnailSize / ratio);
            }
            else
            {
                newH = ThumbnailSize;
                newW = Math.Max(36, ThumbnailSize * ratio);
            }
            ThumbBadge.Visibility = Visibility.Visible;
            PinImage.Stretch = Stretch.UniformToFill;
        }
        else
        {
            newW = Math.Max(24, _currentBitmap.PixelWidth * _zoom / _dpiX);
            newH = Math.Max(24, _currentBitmap.PixelHeight * _zoom / _dpiY);
            ThumbBadge.Visibility = Visibility.Collapsed;
            PinImage.Stretch = Stretch.Fill;
        }

        // Keep center stable while zooming
        if (!double.IsNaN(oldW) && !double.IsNaN(oldH) && oldW > 0 && oldH > 0)
        {
            Left -= (newW - oldW) / 2.0;
            Top -= (newH - oldH) / 2.0;
        }

        ImageHost.Width = newW;
        ImageHost.Height = newH;
        Width = newW + padDip * 2;
        Height = newH + padDip * 2;

        if (_isAnnotating)
        {
            AnnotationLayer.Width = _currentBitmap.PixelWidth;
            AnnotationLayer.Height = _currentBitmap.PixelHeight;
            AnnotationLayer.LayoutTransform = new ScaleTransform(newW / _currentBitmap.PixelWidth, newH / _currentBitmap.PixelHeight);
        }
    }

    private void OnPinLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (IsOverMiniToolbar(e.OriginalSource as DependencyObject))
            return;

        if (_isEditingText)
        {
            CommitPinText();
            return;
        }

        if (_isAnnotating)
        {
            var ptImg = MouseToImagePixel(e);
            if (_activeTool == AnnotationTool.Text)
            {
                _pendingTextPos = ptImg;
                _isEditingText = true;
                PinTextEditor.Text = string.Empty;
                PinTextEditor.Margin = new Thickness(
                    ptImg.X * (ImageHost.Width / _currentBitmap.PixelWidth),
                    ptImg.Y * (ImageHost.Height / _currentBitmap.PixelHeight), 0, 0);
                PinTextEditor.Visibility = Visibility.Visible;
                PinTextEditor.Focus();
                return;
            }

            var item = new AnnotationItem
            {
                Tool = _activeTool,
                Color = ColorHelper.ParseHexOrDefault(_config.DefaultAnnotationColor, Color.FromRgb(255, 59, 48)),
                StrokeWidth = _config.DefaultStrokeWidth,
                MosaicSize = _config.DefaultMosaicBlockSize,
                Start = ptImg,
                End = ptImg
            };
            if (_activeTool is AnnotationTool.Brush or AnnotationTool.Mosaic)
                item.Points.Add(ptImg);
            _isDrawing = true;
            AnnotationLayer.BeginItem(item);
            CaptureMouse();
            e.Handled = true;
            return;
        }

        // Double-click detection
        var now = DateTime.UtcNow;
        if ((now - _lastClickTime).TotalMilliseconds <= 300)
        {
            _lastClickTime = DateTime.MinValue;
            HandleDoubleClick();
            e.Handled = true;
            return;
        }
        _lastClickTime = now;

        if (Win32.GetCursorPos(out _dragStartScreen))
        {
            _dragStartLeft = Left;
            _dragStartTop = Top;
            _isDragging = true;
            CaptureMouse();
            Activate();
            Focus();
        }
    }

    private void OnPinMouseMove(object sender, MouseEventArgs e)
    {
        if (_isDrawing)
        {
            var ptImg = MouseToImagePixel(e);
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            AnnotationLayer.UpdateActiveItem(ptImg, shift);
            return;
        }

        if (_isDragging && Win32.GetCursorPos(out var cur))
        {
            double dx = (cur.X - _dragStartScreen.X) / _dpiX;
            double dy = (cur.Y - _dragStartScreen.Y) / _dpiY;
            Left = _dragStartLeft + dx;
            Top = _dragStartTop + dy;
        }
    }

    private void OnPinLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDrawing)
        {
            _isDrawing = false;
            ReleaseMouseCapture();
            AnnotationLayer.CommitActiveItem();
            return;
        }

        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();
        }
    }

    private void OnPinMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isAnnotating || _isThumbnail) return;
        int dir = e.Delta > 0 ? 1 : -1;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            _pinOpacity = Math.Clamp(Math.Round(_pinOpacity + dir * 0.08, 2), 0.15, 1.0);
            ImageHost.Opacity = _pinOpacity;
            ShowHud($"不透明度 {(int)Math.Round(_pinOpacity * 100)}%");
            return;
        }

        double step = _config.PinZoomStep;
        _zoom = Math.Clamp(_zoom * (1.0 + dir * step), 0.1, 8.0);
        UpdateVisualSize();
        ShowHud($"{(int)Math.Round(_zoom * 100)}%");
    }

    private void OnPinKeyDown(object sender, KeyEventArgs e)
    {
        if (_isEditingText) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (_isAnnotating) ExitAnnotationMode(commit: true);
            else Destroy();
            return;
        }

        if (key == Key.Space)
        {
            e.Handled = true;
            if (_isAnnotating) ExitAnnotationMode(commit: true);
            else EnterAnnotationMode();
            return;
        }

        if (key == Key.Z && ctrl && _isAnnotating)
        {
            e.Handled = true;
            AnnotationLayer.Undo();
            return;
        }

        if (key == Key.C && ctrl && shift && !string.IsNullOrEmpty(_textContent))
        {
            e.Handled = true;
            CopyText();
            return;
        }

        if (key == Key.C && ctrl)
        {
            e.Handled = true;
            CopyImage();
            return;
        }

        if (key == Key.C && !ctrl)
        {
            e.Handled = true;
            CopyColorAtCursor();
            return;
        }

        if (key == Key.S && ctrl)
        {
            e.Handled = true;
            SaveImage();
            return;
        }

        if (key == Key.W && ctrl)
        {
            e.Handled = true;
            Destroy();
            return;
        }

        if (key == Key.H && !ctrl)
        {
            e.Handled = true;
            HideByGroup();
            return;
        }

        if (key == Key.X && alt)
        {
            e.Handled = true;
            SetClickThrough(!_isClickThrough);
            return;
        }

        if (key == Key.D1) { e.Handled = true; Rotate(-90); }
        else if (key == Key.D2) { e.Handled = true; Rotate(90); }
        else if (key == Key.D3) { e.Handled = true; Flip(horizontal: true); }
        else if (key == Key.D4) { e.Handled = true; Flip(horizontal: false); }
        else if (key == Key.D0) { e.Handled = true; ResetView(); }
    }

    private void HandleDoubleClick()
    {
        switch (_config.PinDoubleClickAction)
        {
            case PinDoubleClickAction.Hide:
                HideByGroup();
                break;
            case PinDoubleClickAction.Thumbnail:
                ToggleThumbnail();
                break;
            case PinDoubleClickAction.CopyAndClose:
                CopyImage();
                Destroy();
                break;
            default:
                Destroy();
                break;
        }
    }

    private Point MouseToImagePixel(MouseEventArgs e)
    {
        var p = e.GetPosition(ImageHost);
        double x = Math.Clamp(p.X * (_currentBitmap.PixelWidth / Math.Max(1, ImageHost.Width)), 0, _currentBitmap.PixelWidth - 1);
        double y = Math.Clamp(p.Y * (_currentBitmap.PixelHeight / Math.Max(1, ImageHost.Height)), 0, _currentBitmap.PixelHeight - 1);
        return new Point(x, y);
    }

    private bool IsOverMiniToolbar(DependencyObject? source)
    {
        var cur = source;
        while (cur != null)
        {
            if (cur == MiniToolbar) return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void EnterAnnotationMode()
    {
        if (_isThumbnail) ToggleThumbnail();
        _isAnnotating = true;
        AnnotationLayer.SetBaseImage(_currentBitmap);
        AnnotationLayer.Width = _currentBitmap.PixelWidth;
        AnnotationLayer.Height = _currentBitmap.PixelHeight;
        AnnotationLayer.LayoutTransform = new ScaleTransform(
            ImageHost.Width / _currentBitmap.PixelWidth,
            ImageHost.Height / _currentBitmap.PixelHeight);
        AnnotationLayer.Visibility = Visibility.Visible;
        MiniToolbar.Visibility = Visibility.Visible;
        SetMiniTool(AnnotationTool.Brush);
        Cursor = Cursors.Cross;
        ShowHud("标注模式 (Space 完成)");
    }

    private void ExitAnnotationMode(bool commit)
    {
        if (_isEditingText) CommitPinText();
        if (commit && AnnotationLayer.Items.Count > 0)
        {
            var flattened = AnnotationLayer.RenderFlattened();
            if (flattened != null)
            {
                _currentBitmap = flattened;
                _originalBitmap = flattened;
                _rotateDeg = 0;
                _flipH = false;
                _flipV = false;
                PinImage.Source = _currentBitmap;
            }
        }
        AnnotationLayer.Clear();
        AnnotationLayer.Visibility = Visibility.Collapsed;
        MiniToolbar.Visibility = Visibility.Collapsed;
        _isAnnotating = false;
        Cursor = Cursors.Arrow;
    }

    private void SetMiniTool(AnnotationTool tool)
    {
        _activeTool = tool;
        ToggleButton[] btns = { MBtnRect, MBtnArrow, MBtnBrush, MBtnText, MBtnMosaic };
        foreach (var b in btns)
            b.IsChecked = b.Tag is string name && Enum.TryParse<AnnotationTool>(name, out var t) && t == tool;
    }

    private void MiniTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string name && Enum.TryParse<AnnotationTool>(name, out var t))
            SetMiniTool(t);
    }

    private void MiniUndo_Click(object sender, RoutedEventArgs e) => AnnotationLayer.Undo();
    private void MiniDone_Click(object sender, RoutedEventArgs e) => ExitAnnotationMode(commit: true);

    private void CommitPinText()
    {
        if (!_isEditingText) return;
        _isEditingText = false;
        string txt = PinTextEditor.Text;
        PinTextEditor.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(txt))
        {
            AnnotationLayer.AddCommittedItem(new AnnotationItem
            {
                Tool = AnnotationTool.Text,
                Color = ColorHelper.ParseHexOrDefault(_config.DefaultAnnotationColor, Color.FromRgb(255, 59, 48)),
                FontSize = 18,
                Start = _pendingTextPos,
                Text = txt
            });
        }
        Focus();
    }

    private void PinTextEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape || (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0))
        {
            e.Handled = true;
            CommitPinText();
        }
    }

    private void PinTextEditor_LostFocus(object sender, RoutedEventArgs e) => CommitPinText();

    public void CopyText()
    {
        if (string.IsNullOrEmpty(_textContent)) return;
        ScreenCaptureService.CopyTextToClipboard(_textContent);
        ShowHud("已复制文字");
    }

    public void CopyImage()
    {
        if (_isAnnotating) ExitAnnotationMode(commit: true);
        ScreenCaptureService.CopyBitmapToClipboard(_currentBitmap);
        ShowHud("已复制到剪贴板");
    }

    public void SaveImage()
    {
        if (_isAnnotating) ExitAnnotationMode(commit: true);
        Topmost = false;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存贴图",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg|BMP 位图 (*.bmp)|*.bmp",
            DefaultExt = ".png",
            FileName = System.IO.Path.GetFileNameWithoutExtension(App.CurrentApp.ConfigService.BuildSaveFilePath(".png"))
        };
        if (dlg.ShowDialog(this) == true)
        {
            ScreenCaptureService.SaveBitmapToFile(_currentBitmap, dlg.FileName, _config.JpegQuality);
            ShowHud("已保存");
        }
        Topmost = true;
    }

    private void CopyColorAtCursor()
    {
        var p = Mouse.GetPosition(ImageHost);
        int x = Math.Clamp((int)Math.Floor(p.X * _currentBitmap.PixelWidth / Math.Max(1, ImageHost.Width)), 0, _currentBitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Floor(p.Y * _currentBitmap.PixelHeight / Math.Max(1, ImageHost.Height)), 0, _currentBitmap.PixelHeight - 1);

        var cb = new CroppedBitmap(_currentBitmap, new Int32Rect(x, y, 1, 1));
        var fmt = new FormatConvertedBitmap(cb, PixelFormats.Bgra32, null, 0);
        byte[] buf = new byte[4];
        fmt.CopyPixels(buf, 4, 0);
        var c = Color.FromRgb(buf[2], buf[1], buf[0]);
        string hex = ColorHelper.Format(c, _config.DefaultColorFormat);
        ScreenCaptureService.CopyTextToClipboard(hex);
        ShowHud($"色值 {hex}");
    }

    private void Rotate(int deltaDeg)
    {
        _rotateDeg = ((_rotateDeg + deltaDeg) % 360 + 360) % 360;
        ApplyTransform();
        ShowHud($"旋转 {_rotateDeg}°");
    }

    private void Flip(bool horizontal)
    {
        if (horizontal) _flipH = !_flipH;
        else _flipV = !_flipV;
        ApplyTransform();
        ShowHud(horizontal ? "已水平翻转" : "已垂直翻转");
    }

    private void ApplyTransform()
    {
        _currentBitmap = ImageProcessor.RotateFlip(_originalBitmap, _rotateDeg, _flipH, _flipV);
        PinImage.Source = _currentBitmap;
        UpdateVisualSize();
    }

    private void ResetView()
    {
        _zoom = 1.0;
        _pinOpacity = 1.0;
        _rotateDeg = 0;
        _flipH = false;
        _flipV = false;
        _isThumbnail = false;
        ImageHost.Opacity = 1.0;
        ApplyTransform();
        ShowHud("已重置 100%");
    }

    private void ToggleThumbnail()
    {
        _isThumbnail = !_isThumbnail;
        UpdateVisualSize();
    }

    public void SetClickThrough(bool enable)
    {
        _isClickThrough = enable;
        if (_hwnd != IntPtr.Zero)
            Win32.SetClickThrough(_hwnd, enable);
        HoverBorder.Visibility = Visibility.Collapsed;
        if (enable)
            App.CurrentApp.TrayService.ShowTip("鼠标穿透已开启", $"按 {_config.HotkeyToggleClickThrough.ToDisplayString()} 或右键托盘图标可恢复操作");
    }

    public void HideByGroup()
    {
        _isHiddenByGroup = true;
        Hide();
    }

    public void RestoreFromGroup()
    {
        _isHiddenByGroup = false;
        Show();
    }

    public void Destroy()
    {
        _hudTimer.Stop();
        Close();
        _onClosed(this);
    }

    private void ShowHud(string text)
    {
        HudText.Text = text;
        HudBadge.Visibility = Visibility.Visible;
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        MenuItem Item(string header, string? shortcut, Action onClick)
        {
            var mi = new MenuItem { Header = header, InputGestureText = shortcut ?? string.Empty };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        if (!string.IsNullOrEmpty(_textContent))
            menu.Items.Add(Item("复制文字", "Ctrl+Shift+C", CopyText));
        menu.Items.Add(Item("复制图像", "Ctrl+C", CopyImage));
        menu.Items.Add(Item("收入参考画布", null, () =>
        {
            if (_isAnnotating) ExitAnnotationMode(commit: true);
            App.CurrentApp.SendBitmapToBoard(_currentBitmap, "Pin");
        }));
        menu.Items.Add(Item("另存为...", "Ctrl+S", SaveImage));
        menu.Items.Add(Item("标注贴图", "Space", () => { if (_isAnnotating) ExitAnnotationMode(true); else EnterAnnotationMode(); }));
        menu.Items.Add(new Separator());

        var zoomMenu = new MenuItem { Header = "缩放" };
        foreach (double z in new[] { 0.5, 0.75, 1.0, 1.5, 2.0, 3.0 })
        {
            double zv = z;
            zoomMenu.Items.Add(Item($"{(int)(zv * 100)}%", null, () => { _isThumbnail = false; _zoom = zv; UpdateVisualSize(); }));
        }
        menu.Items.Add(zoomMenu);

        var opMenu = new MenuItem { Header = "不透明度" };
        foreach (double o in new[] { 1.0, 0.85, 0.7, 0.5, 0.3 })
        {
            double ov = o;
            opMenu.Items.Add(Item($"{(int)(ov * 100)}%", null, () => { _pinOpacity = ov; ImageHost.Opacity = ov; }));
        }
        menu.Items.Add(opMenu);

        var tfMenu = new MenuItem { Header = "旋转 / 翻转" };
        tfMenu.Items.Add(Item("向左旋转 90°", "1", () => Rotate(-90)));
        tfMenu.Items.Add(Item("向右旋转 90°", "2", () => Rotate(90)));
        tfMenu.Items.Add(Item("水平翻转", "3", () => Flip(true)));
        tfMenu.Items.Add(Item("垂直翻转", "4", () => Flip(false)));
        tfMenu.Items.Add(new Separator());
        tfMenu.Items.Add(Item("重置视图", "0", ResetView));
        menu.Items.Add(tfMenu);

        menu.Items.Add(Item("切换缩略图", null, ToggleThumbnail));
        menu.Items.Add(Item("鼠标穿透", "Alt+X", () => SetClickThrough(!_isClickThrough)));

        var topmostItem = new MenuItem { Header = "始终置顶", IsCheckable = true, IsChecked = true };
        topmostItem.Click += (_, _) => Topmost = topmostItem.IsChecked;
        menu.Items.Add(topmostItem);

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("隐藏贴图", "H", HideByGroup));
        menu.Items.Add(Item("关闭贴图", "Esc", Destroy));

        ImageHost.ContextMenu = menu;
    }
}
