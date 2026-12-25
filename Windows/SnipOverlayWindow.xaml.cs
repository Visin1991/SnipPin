using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Native;
using SnipPin.Services;
using Cursor = System.Windows.Input.Cursor;
using Cursors = System.Windows.Input.Cursors;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace SnipPin.Windows;

public sealed class SnipCompletedEventArgs : EventArgs
{
    public SnipAction Action { get; init; }
    public BitmapSource? Image { get; init; }
    public PixelRect ScreenRect { get; init; }
    public string? SavedPath { get; init; }
    public List<AnnotationItem> Annotations { get; init; } = new();
}

public enum SnipAction
{
    Cancel,
    Copy,
    Pin,
    Save,
    CopyColor,
    RecordVideo,
    RecordGif,
    SendToBoard
}

public partial class SnipOverlayWindow : Window
{
    private static readonly Color[] PresetColors =
    {
        Color.FromRgb(255, 59, 48),   // Red
        Color.FromRgb(255, 149, 0),   // Orange
        Color.FromRgb(255, 204, 0),   // Yellow
        Color.FromRgb(52, 199, 89),   // Green
        Color.FromRgb(0, 199, 190),   // Teal
        Color.FromRgb(32, 160, 255),  // Blue
        Color.FromRgb(175, 82, 222),  // Purple
        Color.FromRgb(255, 255, 255), // White
        Color.FromRgb(142, 142, 147), // Gray
        Color.FromRgb(24, 24, 28)     // Black
    };

    private static readonly double[] StrokeWidths = { 2, 4, 7, 11 };
    private static readonly double[] FontSizes = { 14, 18, 24, 32, 42 };
    private static readonly int[] MosaicSizes = { 6, 10, 16, 24 };

    private readonly ScreenSnapshot _snapshot;
    private readonly WindowDetectorService _detector;
    private readonly AppConfig _config;
    private readonly HistoryService _history;
    private readonly bool _quickSaveMode;
    private readonly RecordFormat? _recordStartMode;

    private double _dpiX = 1.0;
    private double _dpiY = 1.0;
    private IntPtr _hwnd;

    // Selection state (all in physical pixels relative to _snapshot.VirtualBounds)
    private PixelRect _selection;
    private PixelRect _hoverRect;
    private int _detectDepth;
    private bool _hasSelection;
    private bool _isDraggingSelection;
    private bool _isResizing;
    private ResizeHandle _activeHandle = ResizeHandle.None;
    private PixelRect _dragStartRect;
    private int _dragStartX, _dragStartY;
    private int _cursorRelX, _cursorRelY;
    private bool _selectAllFullVirtual;

    // Annotation state
    private AnnotationTool _currentTool = AnnotationTool.Select;
    private bool _isDrawingAnnotation;
    private Color _annotationColor;
    private double _strokeWidth;
    private double _fontSize;
    private int _mosaicSize;
    private bool _filled;
    private bool _bold;
    private Point _pendingTextPos;
    private bool _isEditingText;

    // Color picker format
    private ColorFormatMode _colorFormat;

    // History playback
    private int _historyIndex = -1;

    // Handles visuals
    private readonly Rectangle[] _handleVisuals = new Rectangle[8];
    private readonly List<Border> _colorSwatches = new();
    private readonly DispatcherTimer _toastTimer;
    private DateTime _lastClickTime = DateTime.MinValue;
    private bool _closing;

    public SnipCompletedEventArgs? Result { get; private set; }

    public SnipOverlayWindow(
        ScreenSnapshot snapshot,
        WindowDetectorService detector,
        AppConfig config,
        HistoryService history,
        bool quickSaveMode = false,
        RecordFormat? recordStartMode = null)
    {
        InitializeComponent();

        _snapshot = snapshot;
        _detector = detector;
        _config = config;
        _history = history;
        _quickSaveMode = quickSaveMode;
        _recordStartMode = recordStartMode;

        _colorFormat = config.DefaultColorFormat;
        _annotationColor = ColorHelper.ParseHexOrDefault(config.DefaultAnnotationColor, PresetColors[0]);
        _strokeWidth = config.DefaultStrokeWidth;
        _fontSize = config.DefaultFontSize;
        _mosaicSize = config.DefaultMosaicBlockSize;

        var borderColor = ColorHelper.ParseHexOrDefault(config.BorderColorHex, Color.FromRgb(32, 160, 255));
        var borderBrush = new SolidColorBrush(borderColor);
        borderBrush.Freeze();
        HoverRect.Stroke = borderBrush;
        HoverRect.Fill = new SolidColorBrush(Color.FromArgb(24, borderColor.R, borderColor.G, borderColor.B));
        SelectionBorder.Stroke = borderBrush;

        byte maskAlpha = (byte)Math.Clamp(Math.Round(config.MaskOpacity * 255), 25, 220);
        MaskPath.Fill = new SolidColorBrush(Color.FromArgb(maskAlpha, 0, 0, 0));

        BgImage.Source = _snapshot.Bitmap;
        BgImage.Width = _snapshot.Width;
        BgImage.Height = _snapshot.Height;
        PixelCanvas.Width = _snapshot.Width;
        PixelCanvas.Height = _snapshot.Height;

        InitHandles(borderBrush);
        BuildColorPalette();
        AnnotationLayer.StateChanged += () =>
        {
            BtnUndo.IsEnabled = AnnotationLayer.CanUndo;
            BtnRedo.IsEnabled = AnnotationLayer.CanRedo;
        };
        BtnUndo.IsEnabled = false;
        BtnRedo.IsEnabled = false;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        MouseMove += OnOverlayMouseMove;
        MouseLeftButtonDown += OnOverlayLeftDown;
        MouseLeftButtonUp += OnOverlayLeftUp;
        MouseRightButtonUp += OnOverlayRightUp;
        MouseWheel += OnOverlayMouseWheel;
        PreviewKeyDown += OnOverlayPreviewKeyDown;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProc);

        var vb = _snapshot.VirtualBounds;
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, vb.X, vb.Y, vb.Width, vb.Height, Win32.SWP_SHOWWINDOW);

        var (sx, sy) = Win32.GetWindowDpiScale(_hwnd);
        _dpiX = sx;
        _dpiY = sy;

        PixelCanvas.LayoutTransform = new ScaleTransform(1.0 / _dpiX, 1.0 / _dpiY);
        UpdateMask();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        Focus();
        Win32.SetForegroundWindow(_hwnd);

        UpdateCursorCoords();
        UpdateHoverDetection();
        UpdateMagnifier();

        if (_recordStartMode.HasValue)
            ShowToast(_recordStartMode.Value == RecordFormat.Gif
                ? "GIF 录制模式：点击窗口或框选区域后立即开始录制"
                : "视频录制模式：点击窗口或框选区域后立即开始录制");
        else if (_quickSaveMode)
            ShowToast("快速保存模式：框选区域后松开或按 Enter 立即保存");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_DPICHANGED)
        {
            // Keep 1:1 physical pixel spanning across the virtual screen
            handled = true;
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    private void InitHandles(Brush accent)
    {
        HandlesCanvas.Children.Clear();
        for (int i = 0; i < 8; i++)
        {
            var r = new Rectangle
            {
                Width = 9,
                Height = 9,
                Fill = Brushes.White,
                Stroke = accent,
                StrokeThickness = 1.5,
                RadiusX = 1.5,
                RadiusY = 1.5
            };
            _handleVisuals[i] = r;
            HandlesCanvas.Children.Add(r);
        }
    }

    private void BuildColorPalette()
    {
        ColorPanel.Children.Clear();
        _colorSwatches.Clear();
        foreach (var c in PresetColors)
        {
            var border = new Border
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(2.5, 0, 2.5, 0),
                CornerRadius = new CornerRadius(3.5),
                Background = new SolidColorBrush(c),
                BorderThickness = new Thickness(1.5),
                BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                Cursor = Cursors.Hand,
                Tag = c
            };
            border.MouseLeftButtonDown += (s, ev) =>
            {
                ev.Handled = true;
                if (s is Border b && b.Tag is Color col)
                {
                    _annotationColor = col;
                    if (_isEditingText)
                        InlineTextEditor.Foreground = new SolidColorBrush(col);
                    UpdateColorSwatchSelection();
                }
            };
            _colorSwatches.Add(border);
            ColorPanel.Children.Add(border);
        }
        UpdateColorSwatchSelection();
    }

    private void UpdateColorSwatchSelection()
    {
        foreach (var b in _colorSwatches)
        {
            if (b.Tag is Color c)
            {
                bool active = c == _annotationColor;
                b.BorderBrush = active ? Brushes.White : new SolidColorBrush(Color.FromArgb(95, 255, 255, 255));
                b.BorderThickness = new Thickness(active ? 2.4 : 1.0);
                b.RenderTransformOrigin = new Point(0.5, 0.5);
                b.RenderTransform = active ? new ScaleTransform(1.16, 1.16) : Transform.Identity;
            }
        }
    }

    private void RebuildSizeDots()
    {
        SizePanel.Children.Clear();
        if (_currentTool == AnnotationTool.Text)
        {
            foreach (double fs in FontSizes)
            {
                bool active = Math.Abs(fs - _fontSize) < 1;
                var btn = new Border
                {
                    Padding = new Thickness(5, 2, 5, 2),
                    Margin = new Thickness(1.5, 0, 1.5, 0),
                    CornerRadius = new CornerRadius(4),
                    Background = active ? new SolidColorBrush(Color.FromRgb(42, 140, 255)) : Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    Child = new TextBlock
                    {
                        Text = ((int)fs).ToString(),
                        FontSize = 11.5,
                        Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(210, 220, 232))
                    },
                    Tag = fs
                };
                btn.MouseLeftButtonDown += (s, e) =>
                {
                    e.Handled = true;
                    if (s is Border b && b.Tag is double val)
                    {
                        _fontSize = val;
                        if (_isEditingText) InlineTextEditor.FontSize = val;
                        RebuildSizeDots();
                    }
                };
                SizePanel.Children.Add(btn);
            }
        }
        else if (_currentTool is AnnotationTool.Mosaic or AnnotationTool.Blur)
        {
            foreach (int ms in MosaicSizes)
            {
                bool active = ms == _mosaicSize;
                double d = Math.Clamp(6 + ms * 0.45, 8, 18);
                var host = new Border
                {
                    Width = 24,
                    Height = 24,
                    Margin = new Thickness(1, 0, 1, 0),
                    CornerRadius = new CornerRadius(4),
                    Background = active ? new SolidColorBrush(Color.FromArgb(80, 42, 140, 255)) : Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    Tag = ms,
                    Child = new Rectangle
                    {
                        Width = d,
                        Height = d,
                        RadiusX = 2,
                        RadiusY = 2,
                        Fill = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(190, 200, 215)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                host.MouseLeftButtonDown += (s, e) =>
                {
                    e.Handled = true;
                    if (s is Border b && b.Tag is int val)
                    {
                        _mosaicSize = val;
                        RebuildSizeDots();
                    }
                };
                SizePanel.Children.Add(host);
            }
        }
        else
        {
            foreach (double sw in StrokeWidths)
            {
                bool active = Math.Abs(sw - _strokeWidth) < 0.8;
                double d = Math.Clamp(sw + 4, 6, 16);
                var host = new Border
                {
                    Width = 24,
                    Height = 24,
                    Margin = new Thickness(1, 0, 1, 0),
                    CornerRadius = new CornerRadius(4),
                    Background = active ? new SolidColorBrush(Color.FromArgb(80, 42, 140, 255)) : Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    Tag = sw,
                    Child = new Ellipse
                    {
                        Width = d,
                        Height = d,
                        Fill = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(190, 200, 215)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                host.MouseLeftButtonDown += (s, e) =>
                {
                    e.Handled = true;
                    if (s is Border b && b.Tag is double val)
                    {
                        _strokeWidth = val;
                        RebuildSizeDots();
                    }
                };
                SizePanel.Children.Add(host);
            }
        }
    }

    private void UpdateCursorCoords()
    {
        if (Win32.GetCursorPos(out var pt))
        {
            _cursorRelX = Math.Clamp(pt.X - _snapshot.VirtualBounds.X, 0, _snapshot.Width - 1);
            _cursorRelY = Math.Clamp(pt.Y - _snapshot.VirtualBounds.Y, 0, _snapshot.Height - 1);
        }
    }

    private bool IsOverToolbar(DependencyObject? source)
    {
        var cur = source;
        while (cur != null)
        {
            if (cur == FloatingToolbar || cur == SubToolbar)
                return true;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        if (_closing) return;
        UpdateCursorCoords();

        if (_isDrawingAnnotation)
        {
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var local = new Point(
                Math.Clamp(_cursorRelX - _selection.X, 0, _selection.Width),
                Math.Clamp(_cursorRelY - _selection.Y, 0, _selection.Height));
            AnnotationLayer.UpdateActiveItem(local, shift);
            return;
        }

        if (_isDraggingSelection)
        {
            int dx = _cursorRelX - _dragStartX;
            int dy = _cursorRelY - _dragStartY;
            _selection = PixelRect.FromTwoPoints(_dragStartX, _dragStartY, _cursorRelX, _cursorRelY);
            _hasSelection = _selection.Width > 0 && _selection.Height > 0;
            ApplySelectionVisuals();
            UpdateMagnifier();
            return;
        }

        if (_isResizing && _activeHandle != ResizeHandle.None)
        {
            int dx = _cursorRelX - _dragStartX;
            int dy = _cursorRelY - _dragStartY;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            _selection = SelectionHelper.ApplyDrag(_dragStartRect, _activeHandle, dx, dy, _snapshot.Width, _snapshot.Height, shift);
            ApplySelectionVisuals();
            UpdateMagnifier();
            return;
        }

        if (!_hasSelection)
        {
            Cursor = Cursors.Cross;
            UpdateHoverDetection();
            UpdateMagnifier();
        }
        else if (IsOverToolbar(e.OriginalSource as DependencyObject))
        {
            Cursor = Cursors.Arrow;
            MagnifierPanel.Visibility = Visibility.Collapsed;
        }
        else if (_currentTool == AnnotationTool.Select)
        {
            var handle = AnnotationLayer.Items.Count == 0
                ? SelectionHelper.HitTestHandle(_selection, _cursorRelX, _cursorRelY, 9.0)
                : ResizeHandle.None;
            Cursor = CursorForHandle(handle);
            MagnifierPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            Cursor = _currentTool == AnnotationTool.Text ? Cursors.IBeam : Cursors.Cross;
            MagnifierPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void OnOverlayLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing) return;
        if (IsOverToolbar(e.OriginalSource as DependencyObject))
            return;

        UpdateCursorCoords();

        if (_isEditingText)
        {
            CommitInlineText();
            return;
        }

        if (_hasSelection && _currentTool != AnnotationTool.Select)
        {
            if (!_selection.Contains(_cursorRelX, _cursorRelY))
                return;

            var local = new Point(_cursorRelX - _selection.X, _cursorRelY - _selection.Y);

            if (_currentTool == AnnotationTool.Eraser)
            {
                AnnotationLayer.EraseAt(local);
                return;
            }

            if (_currentTool == AnnotationTool.Text)
            {
                StartInlineText(local);
                return;
            }

            if (_currentTool == AnnotationTool.Step)
            {
                var step = new AnnotationItem
                {
                    Tool = AnnotationTool.Step,
                    Color = _annotationColor,
                    FontSize = _fontSize,
                    Start = local,
                    End = local
                };
                AnnotationLayer.AddCommittedItem(step);
                return;
            }

            var item = new AnnotationItem
            {
                Tool = _currentTool,
                Color = _annotationColor,
                StrokeWidth = _strokeWidth,
                Filled = _filled,
                FontSize = _fontSize,
                Bold = _bold,
                MosaicSize = _mosaicSize,
                Start = local,
                End = local
            };
            if (_currentTool is AnnotationTool.Brush or AnnotationTool.Marker or AnnotationTool.Mosaic or AnnotationTool.Blur)
                item.Points.Add(local);

            _isDrawingAnnotation = true;
            AnnotationLayer.BeginItem(item);
            CaptureMouse();
            return;
        }

        if (_hasSelection)
        {
            // Check double-click inside selection to copy immediately
            var now = DateTime.UtcNow;
            if ((now - _lastClickTime).TotalMilliseconds <= 320 && _selection.Contains(_cursorRelX, _cursorRelY))
            {
                _lastClickTime = DateTime.MinValue;
                if (_quickSaveMode) CompleteSave();
                else CompleteCopy();
                return;
            }
            _lastClickTime = now;

            if (AnnotationLayer.Items.Count == 0)
            {
                var handle = SelectionHelper.HitTestHandle(_selection, _cursorRelX, _cursorRelY, 9.0);
                if (handle != ResizeHandle.None)
                {
                    _activeHandle = handle;
                    _isResizing = true;
                    _dragStartRect = _selection;
                    _dragStartX = _cursorRelX;
                    _dragStartY = _cursorRelY;
                    AnnotationLayer.Visibility = Visibility.Collapsed;
                    HideToolbars();
                    CaptureMouse();
                    return;
                }
            }
            else
            {
                ShowToast("已添加标注，撤销标注 (Ctrl+Z) 后可调整选区");
                return;
            }
        }

        // Start a new drag selection
        _dragStartX = _cursorRelX;
        _dragStartY = _cursorRelY;
        _isDraggingSelection = true;
        HoverRect.Visibility = Visibility.Collapsed;
        AnnotationLayer.Visibility = Visibility.Collapsed;
        HideToolbars();
        CaptureMouse();
    }

    private void OnOverlayLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_closing) return;
        UpdateCursorCoords();

        if (_isDrawingAnnotation)
        {
            _isDrawingAnnotation = false;
            ReleaseMouseCapture();
            AnnotationLayer.CommitActiveItem();
            return;
        }

        if (_isResizing)
        {
            _isResizing = false;
            _activeHandle = ResizeHandle.None;
            ReleaseMouseCapture();
            SyncAnnotationBaseImage();
            ApplySelectionVisuals();
            ShowToolbars();
            UpdateMagnifier();
            return;
        }

        if (_isDraggingSelection)
        {
            _isDraggingSelection = false;
            ReleaseMouseCapture();

            int dx = Math.Abs(_cursorRelX - _dragStartX);
            int dy = Math.Abs(_cursorRelY - _dragStartY);
            bool selectionChanged = false;
            if (dx < 4 && dy < 4 && !_hoverRect.IsEmpty)
            {
                // Single-click auto-detected window
                _selection = _hoverRect;
                _hasSelection = true;
                selectionChanged = true;
            }
            else if (dx >= 4 && dy >= 4)
            {
                _selection = PixelRect.FromTwoPoints(_dragStartX, _dragStartY, _cursorRelX, _cursorRelY);
                _hasSelection = true;
                selectionChanged = true;
            }

            if (_hasSelection)
            {
                HoverRect.Visibility = Visibility.Collapsed;
                if (selectionChanged)
                {
                    AnnotationLayer.Clear();
                    SyncAnnotationBaseImage();
                }
                ApplySelectionVisuals();
                MagnifierPanel.Visibility = Visibility.Collapsed;

                if (_recordStartMode.HasValue)
                {
                    CompleteRecord(_recordStartMode.Value);
                    return;
                }
                if (_quickSaveMode && dx >= 4 && dy >= 4)
                {
                    CompleteQuickSave();
                    return;
                }
                ShowToolbars();
            }
        }
    }

    private void OnOverlayRightUp(object sender, MouseButtonEventArgs e)
    {
        if (_closing) return;
        if (_isEditingText)
        {
            CommitInlineText();
            return;
        }
        if (_currentTool != AnnotationTool.Select)
        {
            SetActiveTool(AnnotationTool.Select);
            return;
        }
        if (_hasSelection)
        {
            // Snipaste classic: first right-click clears selection back to hover mode
            ResetSelection();
            return;
        }
        CompleteCancel();
    }

    private void OnOverlayMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_closing) return;
        int delta = e.Delta > 0 ? 1 : -1;

        if (!_hasSelection)
        {
            if (_config.AutoDetectWindows)
            {
                var list = _detector.GetCandidatesAt(_cursorRelX, _cursorRelY);
                if (list.Count > 0)
                {
                    _detectDepth = Math.Clamp(_detectDepth + delta, 0, list.Count - 1);
                    UpdateHoverDetection();
                    ShowToast($"窗口层级 {_detectDepth + 1}/{list.Count}");
                }
            }
            return;
        }

        if (_currentTool == AnnotationTool.Text)
        {
            _fontSize = Math.Clamp(_fontSize + delta * 2, 10, 72);
            if (_isEditingText) InlineTextEditor.FontSize = _fontSize;
            RebuildSizeDots();
            ShowToast($"字号 {(int)_fontSize}");
        }
        else if (_currentTool is AnnotationTool.Mosaic or AnnotationTool.Blur)
        {
            _mosaicSize = Math.Clamp(_mosaicSize + delta * 2, 4, 36);
            RebuildSizeDots();
            ShowToast($"强度 {_mosaicSize}");
        }
        else if (_currentTool != AnnotationTool.Select)
        {
            _strokeWidth = Math.Clamp(_strokeWidth + delta, 1, 24);
            RebuildSizeDots();
            ShowToast($"粗细 {(int)_strokeWidth}px");
        }
    }

    private void OnOverlayPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_closing) return;
        if (_isEditingText) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (_currentTool != AnnotationTool.Select)
                SetActiveTool(AnnotationTool.Select);
            else
                CompleteCancel();
            return;
        }

        if (key is Key.LeftShift or Key.RightShift && !_hasSelection)
        {
            _colorFormat = _colorFormat switch
            {
                ColorFormatMode.Hex => ColorFormatMode.Rgb,
                ColorFormatMode.Rgb => ColorFormatMode.Hsl,
                _ => ColorFormatMode.Hex
            };
            UpdateMagnifier();
            return;
        }

        if (key == Key.Tab && !_hasSelection && _config.AutoDetectWindows)
        {
            e.Handled = true;
            var list = _detector.GetCandidatesAt(_cursorRelX, _cursorRelY);
            if (list.Count > 0)
            {
                _detectDepth = (_detectDepth + (shift ? -1 : 1) + list.Count) % list.Count;
                UpdateHoverDetection();
                ShowToast($"层级 {_detectDepth + 1}/{list.Count}");
            }
            return;
        }

        if (key == Key.C && !ctrl)
        {
            e.Handled = true;
            CopyCurrentPixelColor();
            return;
        }

        if (key == Key.Z && ctrl)
        {
            e.Handled = true;
            AnnotationLayer.Undo();
            return;
        }

        if (key == Key.Y && ctrl)
        {
            e.Handled = true;
            AnnotationLayer.Redo();
            return;
        }

        if (key == Key.A && (ctrl || !_hasSelection))
        {
            e.Handled = true;
            if (_selectAllFullVirtual && _hasSelection)
            {
                _selection = new PixelRect(0, 0, _snapshot.Width, _snapshot.Height);
                _selectAllFullVirtual = false;
                ShowToast("已全选所有显示器");
            }
            else
            {
                _selection = ScreenCaptureService.GetMonitorRectAtCursor(_snapshot.VirtualBounds);
                _selectAllFullVirtual = true;
                ShowToast("已全选当前显示器 (再按 A 选全部)");
            }
            _hasSelection = true;
            HoverRect.Visibility = Visibility.Collapsed;
            MagnifierPanel.Visibility = Visibility.Collapsed;
            SyncAnnotationBaseImage();
            ApplySelectionVisuals();
            ShowToolbars();
            return;
        }

        if (key == Key.OemComma || key == Key.OemPeriod)
        {
            e.Handled = true;
            NavigateHistory(key == Key.OemComma ? 1 : -1);
            return;
        }

        // Arrow key nudging
        int step = shift ? 10 : 1;
        int adx = key == Key.Left ? -step : key == Key.Right ? step : 0;
        int ady = key == Key.Up ? -step : key == Key.Down ? step : 0;
        if (adx != 0 || ady != 0)
        {
            e.Handled = true;
            if (_hasSelection && AnnotationLayer.Items.Count == 0)
            {
                _selection = SelectionHelper.Nudge(_selection, adx, ady, ctrl, _snapshot.Width, _snapshot.Height);
                SyncAnnotationBaseImage();
                ApplySelectionVisuals();
                PositionToolbars();
            }
            else if (!_hasSelection)
            {
                Win32.GetCursorPos(out var pt);
                Win32.SetCursorPos(pt.X + adx, pt.Y + ady);
                UpdateCursorCoords();
                UpdateHoverDetection();
                UpdateMagnifier();
            }
            return;
        }

        if (ctrl && key == Key.C)
        {
            if (!_hasSelection && !_hoverRect.IsEmpty)
            {
                _selection = _hoverRect;
                _hasSelection = true;
                SyncAnnotationBaseImage();
            }
            if (_hasSelection)
            {
                e.Handled = true;
                CompleteCopy();
                return;
            }
        }

        if (ctrl && key == Key.B)
        {
            e.Handled = true;
            if (!_hasSelection && !_hoverRect.IsEmpty)
            {
                _selection = _hoverRect;
                _hasSelection = true;
                SyncAnnotationBaseImage();
            }
            if (_hasSelection) CompleteSendToBoard();
            return;
        }

        if ((ctrl && key == Key.T) || key == Key.F3)
        {
            e.Handled = true;
            if (!_hasSelection && !_hoverRect.IsEmpty)
            {
                _selection = _hoverRect;
                _hasSelection = true;
                SyncAnnotationBaseImage();
            }
            if (_hasSelection) CompletePin();
            return;
        }

        if (ctrl && key == Key.S)
        {
            e.Handled = true;
            if (!_hasSelection && !_hoverRect.IsEmpty)
            {
                _selection = _hoverRect;
                _hasSelection = true;
                SyncAnnotationBaseImage();
            }
            if (_hasSelection) CompleteSave();
            return;
        }

        if (key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            if (!_hasSelection && !_hoverRect.IsEmpty)
            {
                _selection = _hoverRect;
                _hasSelection = true;
                SyncAnnotationBaseImage();
            }
            if (_hasSelection)
            {
                if (_recordStartMode.HasValue) CompleteRecord(_recordStartMode.Value);
                else if (_quickSaveMode) CompleteQuickSave();
                else CompleteCopy();
            }
            return;
        }

        if (_hasSelection && !ctrl && key == Key.V)
        {
            e.Handled = true;
            CompleteRecord(RecordFormat.Mp4);
            return;
        }
        if (_hasSelection && !ctrl && key == Key.G)
        {
            e.Handled = true;
            CompleteRecord(RecordFormat.Gif);
            return;
        }

        // Quick tool hotkeys when selection is active
        if (_hasSelection && !ctrl)
        {
            AnnotationTool? mapped = key switch
            {
                Key.D1 or Key.R => AnnotationTool.Rectangle,
                Key.D2 or Key.O => AnnotationTool.Ellipse,
                Key.D3 or Key.L => AnnotationTool.Line,
                Key.D4 or Key.Q => AnnotationTool.Arrow,
                Key.D5 or Key.P => AnnotationTool.Brush,
                Key.D6 or Key.H => AnnotationTool.Marker,
                Key.D7 or Key.T => AnnotationTool.Text,
                Key.D8 or Key.M => AnnotationTool.Mosaic,
                Key.D9 or Key.B => AnnotationTool.Blur,
                Key.N => AnnotationTool.Step,
                Key.E => AnnotationTool.Eraser,
                _ => null
            };
            if (mapped.HasValue)
            {
                e.Handled = true;
                SetActiveTool(_currentTool == mapped.Value ? AnnotationTool.Select : mapped.Value);
            }
        }
    }

    private void NavigateHistory(int dir)
    {
        if (_history.Items.Count == 0)
        {
            ShowToast("暂无截图历史记录");
            return;
        }

        int next = _historyIndex < 0 ? 0 : Math.Clamp(_historyIndex + dir, 0, _history.Items.Count - 1);
        _historyIndex = next;
        var item = _history.Items[next];

        BgImage.Source = item.FullScreenshot;
        _selection = item.Selection.Intersect(new PixelRect(0, 0, _snapshot.Width, _snapshot.Height));
        if (_selection.IsEmpty) _selection = item.Selection;
        _hasSelection = true;

        var crop = new CroppedBitmap(
            item.FullScreenshot,
            new Int32Rect(
                Math.Clamp(_selection.X, 0, Math.Max(0, item.FullScreenshot.PixelWidth - 1)),
                Math.Clamp(_selection.Y, 0, Math.Max(0, item.FullScreenshot.PixelHeight - 1)),
                Math.Clamp(_selection.Width, 1, Math.Max(1, item.FullScreenshot.PixelWidth - _selection.X)),
                Math.Clamp(_selection.Height, 1, Math.Max(1, item.FullScreenshot.PixelHeight - _selection.Y))));
        var wb = new WriteableBitmap(crop);
        wb.Freeze();

        AnnotationLayer.SetBaseImage(wb);
        AnnotationLayer.LoadItems(item.Annotations);

        HoverRect.Visibility = Visibility.Collapsed;
        MagnifierPanel.Visibility = Visibility.Collapsed;
        ApplySelectionVisuals();
        ShowToolbars();

        HistoryBadgeText.Text = $"历史记录 {next + 1}/{_history.Items.Count}  ·  {item.Timestamp:HH:mm:ss}  (, / . 切换)";
        Canvas.SetLeft(HistoryBadge, 16);
        Canvas.SetTop(HistoryBadge, 16);
        HistoryBadge.Visibility = Visibility.Visible;
    }

    private void UpdateHoverDetection()
    {
        if (!_config.AutoDetectWindows)
        {
            HoverRect.Visibility = Visibility.Collapsed;
            _hoverRect = default;
            return;
        }

        _hoverRect = _detector.GetTopCandidateAt(_cursorRelX, _cursorRelY, _detectDepth);
        if (_hoverRect.IsEmpty)
        {
            HoverRect.Visibility = Visibility.Collapsed;
            return;
        }

        Canvas.SetLeft(HoverRect, _hoverRect.X);
        Canvas.SetTop(HoverRect, _hoverRect.Y);
        HoverRect.Width = _hoverRect.Width;
        HoverRect.Height = _hoverRect.Height;
        HoverRect.Visibility = Visibility.Visible;

        UpdateMaskForRect(_hoverRect);
        UpdateSizeBadge(_hoverRect);
    }

    private void ApplySelectionVisuals()
    {
        if (!_hasSelection || _selection.IsEmpty)
        {
            SelectionBorder.Visibility = Visibility.Collapsed;
            HandlesCanvas.Visibility = Visibility.Collapsed;
            AnnotationLayer.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            UpdateMask();
            return;
        }

        Canvas.SetLeft(SelectionBorder, _selection.X);
        Canvas.SetTop(SelectionBorder, _selection.Y);
        SelectionBorder.Width = _selection.Width;
        SelectionBorder.Height = _selection.Height;
        SelectionBorder.Visibility = Visibility.Visible;

        Canvas.SetLeft(AnnotationLayer, _selection.X);
        Canvas.SetTop(AnnotationLayer, _selection.Y);
        AnnotationLayer.Width = _selection.Width;
        AnnotationLayer.Height = _selection.Height;
        AnnotationLayer.Clip = new RectangleGeometry(new Rect(0, 0, _selection.Width, _selection.Height));
        AnnotationLayer.Visibility = (_isDraggingSelection || _isResizing) ? Visibility.Collapsed : Visibility.Visible;

        PositionHandles();
        HandlesCanvas.Visibility = Visibility.Visible;
        UpdateMaskForRect(_selection);
        UpdateSizeBadge(_selection);
    }

    private void PositionHandles()
    {
        double l = _selection.Left, r = _selection.Right, t = _selection.Top, b = _selection.Bottom;
        double mx = l + _selection.Width / 2.0;
        double my = t + _selection.Height / 2.0;
        double half = 4.5;

        (double x, double y)[] pts =
        {
            (l, t), (mx, t), (r, t), (r, my),
            (r, b), (mx, b), (l, b), (l, my)
        };

        for (int i = 0; i < 8; i++)
        {
            Canvas.SetLeft(_handleVisuals[i], pts[i].x - half);
            Canvas.SetTop(_handleVisuals[i], pts[i].y - half);
        }
    }

    private void UpdateMask()
    {
        var full = new RectangleGeometry(new Rect(0, 0, _snapshot.Width, _snapshot.Height));
        MaskPath.Data = full;
    }

    private void UpdateMaskForRect(PixelRect hole)
    {
        var full = new RectangleGeometry(new Rect(0, 0, _snapshot.Width, _snapshot.Height));
        var cut = new RectangleGeometry(new Rect(hole.X, hole.Y, hole.Width, hole.Height));
        MaskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, cut);
    }

    private void UpdateSizeBadge(PixelRect rect)
    {
        SizeBadgeText.Text = $"{rect.Width} × {rect.Height}";
        SizeBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double bw = SizeBadge.DesiredSize.Width;
        double bh = SizeBadge.DesiredSize.Height;

        double dipX = rect.X / _dpiX;
        double dipY = (rect.Y / _dpiY) - bh - 6;
        if (dipY < 4)
            dipY = (rect.Y / _dpiY) + 6;
        double maxX = (_snapshot.Width / _dpiX) - bw - 4;
        dipX = Math.Clamp(dipX, 4, Math.Max(4, maxX));

        Canvas.SetLeft(SizeBadge, dipX);
        Canvas.SetTop(SizeBadge, dipY);
        SizeBadge.Visibility = Visibility.Visible;
    }

    private void UpdateMagnifier()
    {
        if (!_config.ShowMagnifier)
        {
            MagnifierPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var patch = _snapshot.CreateMagnifierPatch(_cursorRelX, _cursorRelY, radius: 8);
        MagImage.Source = patch;

        var c = _snapshot.GetPixelColor(_cursorRelX, _cursorRelY);
        MagColorSwatch.Background = new SolidColorBrush(c);
        MagColorText.Text = ColorHelper.Format(c, _colorFormat);
        MagCoordText.Text = _hasSelection
            ? $"{_selection.Width} × {_selection.Height}  ({_cursorRelX}, {_cursorRelY})"
            : $"POS: {_cursorRelX}, {_cursorRelY}";

        double panelW = 172;
        double panelH = 180;
        double viewW = _snapshot.Width / _dpiX;
        double viewH = _snapshot.Height / _dpiY;
        double cx = _cursorRelX / _dpiX;
        double cy = _cursorRelY / _dpiY;

        double px = cx + 22;
        double py = cy + 22;
        if (px + panelW > viewW - 6) px = cx - panelW - 18;
        if (py + panelH > viewH - 6) py = cy - panelH - 18;

        Canvas.SetLeft(MagnifierPanel, Math.Clamp(px, 6, Math.Max(6, viewW - panelW - 6)));
        Canvas.SetTop(MagnifierPanel, Math.Clamp(py, 6, Math.Max(6, viewH - panelH - 6)));
        MagnifierPanel.Visibility = Visibility.Visible;
    }

    private void ShowToolbars()
    {
        FloatingToolbar.Visibility = Visibility.Visible;
        PositionToolbars();
    }

    private void HideToolbars()
    {
        FloatingToolbar.Visibility = Visibility.Collapsed;
        SubToolbar.Visibility = Visibility.Collapsed;
    }

    private void PositionToolbars()
    {
        double viewW = _snapshot.Width / _dpiX;
        double viewH = _snapshot.Height / _dpiY;

        FloatingToolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tw = FloatingToolbar.DesiredSize.Width;
        double th = FloatingToolbar.DesiredSize.Height;

        var anchorDip = new Rect(_selection.X / _dpiX, _selection.Y / _dpiY, _selection.Width / _dpiX, _selection.Height / _dpiY);
        var (tx, ty) = SelectionHelper.PlaceFloatingPanel(anchorDip, tw, th, viewW, viewH, 8);
        Canvas.SetLeft(FloatingToolbar, tx);
        Canvas.SetTop(FloatingToolbar, ty);

        if (SubToolbar.Visibility == Visibility.Visible)
        {
            SubToolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double sw = SubToolbar.DesiredSize.Width;
            double sh = SubToolbar.DesiredSize.Height;
            double sx = Math.Clamp(tx, 8, Math.Max(8, viewW - sw - 8));
            bool toolbarAbove = ty < anchorDip.Top;
            double sy = toolbarAbove ? ty - sh - 6 : ty + th + 6;
            if (!toolbarAbove && sy + sh > viewH - 8)
                sy = ty - sh - 6;
            else if (toolbarAbove && sy < 8)
                sy = ty + th + 6;
            Canvas.SetLeft(SubToolbar, sx);
            Canvas.SetTop(SubToolbar, Math.Clamp(sy, 8, Math.Max(8, viewH - sh - 8)));
        }
    }

    private void SyncAnnotationBaseImage()
    {
        if (!_hasSelection || _selection.IsEmpty) return;
        var crop = _snapshot.CropRegion(_selection);
        AnnotationLayer.SetBaseImage(crop);
    }

    private void ResetSelection()
    {
        _hasSelection = false;
        _selection = default;
        _historyIndex = -1;
        BgImage.Source = _snapshot.Bitmap;
        HistoryBadge.Visibility = Visibility.Collapsed;
        SetActiveTool(AnnotationTool.Select);
        AnnotationLayer.Clear();
        HideToolbars();
        ApplySelectionVisuals();
        UpdateHoverDetection();
        UpdateMagnifier();
    }

    private void SetActiveTool(AnnotationTool tool)
    {
        if (_isEditingText) CommitInlineText();
        _currentTool = tool;

        ToggleButton[] toggles = { BtnRect, BtnEllipse, BtnLine, BtnArrow, BtnBrush, BtnMarker, BtnText, BtnMosaic, BtnBlur, BtnStep, BtnEraser };
        foreach (var tb in toggles)
        {
            bool match = tb.Tag is string name && Enum.TryParse<AnnotationTool>(name, out var t) && t == tool;
            tb.IsChecked = match;
        }

        if (tool is AnnotationTool.Select or AnnotationTool.Eraser)
        {
            SubToolbar.Visibility = Visibility.Collapsed;
        }
        else
        {
            BtnFill.Visibility = tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse ? Visibility.Visible : Visibility.Collapsed;
            BtnFill.IsChecked = _filled;
            BtnBold.Visibility = tool == AnnotationTool.Text ? Visibility.Visible : Visibility.Collapsed;
            BtnBold.IsChecked = _bold;
            bool showColor = tool is not (AnnotationTool.Mosaic or AnnotationTool.Blur);
            ColorPanel.Visibility = showColor ? Visibility.Visible : Visibility.Collapsed;
            SubDivider.Visibility = showColor ? Visibility.Visible : Visibility.Collapsed;
            RebuildSizeDots();
            SubToolbar.Visibility = Visibility.Visible;
        }

        PositionToolbars();
    }

    private void StartInlineText(Point local)
    {
        _pendingTextPos = local;
        _isEditingText = true;
        InlineTextEditor.Text = string.Empty;
        InlineTextEditor.FontSize = _fontSize;
        InlineTextEditor.FontWeight = _bold ? FontWeights.Bold : FontWeights.Normal;
        InlineTextEditor.Foreground = new SolidColorBrush(_annotationColor);
        Canvas.SetLeft(InlineTextEditor, _selection.X + local.X);
        Canvas.SetTop(InlineTextEditor, _selection.Y + local.Y);
        InlineTextEditor.MaxWidth = Math.Max(80, _selection.Width - local.X);
        InlineTextEditor.Visibility = Visibility.Visible;
        InlineTextEditor.Focus();
    }

    private void CommitInlineText()
    {
        if (!_isEditingText) return;
        _isEditingText = false;
        string text = InlineTextEditor.Text;
        InlineTextEditor.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(text))
        {
            AnnotationLayer.AddCommittedItem(new AnnotationItem
            {
                Tool = AnnotationTool.Text,
                Color = _annotationColor,
                FontSize = _fontSize,
                Bold = _bold,
                Start = _pendingTextPos,
                Text = text
            });
        }
        Focus();
    }

    private void InlineTextEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CommitInlineText();
        }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            CommitInlineText();
        }
    }

    private void InlineTextEditor_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitInlineText();
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string name && Enum.TryParse<AnnotationTool>(name, out var tool))
        {
            SetActiveTool(_currentTool == tool ? AnnotationTool.Select : tool);
        }
    }

    private void BtnFill_Click(object sender, RoutedEventArgs e) => _filled = BtnFill.IsChecked == true;
    private void BtnBold_Click(object sender, RoutedEventArgs e)
    {
        _bold = BtnBold.IsChecked == true;
        if (_isEditingText) InlineTextEditor.FontWeight = _bold ? FontWeights.Bold : FontWeights.Normal;
    }
    private void BtnUndo_Click(object sender, RoutedEventArgs e) => AnnotationLayer.Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => AnnotationLayer.Redo();
    private void BtnCopy_Click(object sender, RoutedEventArgs e) => CompleteCopy();
    private void BtnPin_Click(object sender, RoutedEventArgs e) => CompletePin();
    private void BtnSave_Click(object sender, RoutedEventArgs e) => CompleteSave();
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => CompleteCancel();
    private void BtnRecVideo_Click(object sender, RoutedEventArgs e) => CompleteRecord(RecordFormat.Mp4);
    private void BtnRecGif_Click(object sender, RoutedEventArgs e) => CompleteRecord(RecordFormat.Gif);
    private void BtnToBoard_Click(object sender, RoutedEventArgs e) => CompleteSendToBoard();

    private void CompleteSendToBoard()
    {
        if (!_hasSelection) return;
        var bmp = BuildResultBitmap();
        RecordHistory(bmp);
        Finish(new SnipCompletedEventArgs
        {
            Action = SnipAction.SendToBoard,
            Image = bmp,
            ScreenRect = new PixelRect(
                _snapshot.VirtualBounds.X + _selection.X,
                _snapshot.VirtualBounds.Y + _selection.Y,
                _selection.Width,
                _selection.Height)
        });
    }

    private void CompleteRecord(RecordFormat format)
    {
        if (!_hasSelection) return;
        Finish(new SnipCompletedEventArgs
        {
            Action = format == RecordFormat.Gif ? SnipAction.RecordGif : SnipAction.RecordVideo,
            ScreenRect = new PixelRect(
                _snapshot.VirtualBounds.X + _selection.X,
                _snapshot.VirtualBounds.Y + _selection.Y,
                _selection.Width,
                _selection.Height)
        });
    }

    private void CopyCurrentPixelColor()
    {
        var c = _snapshot.GetPixelColor(_cursorRelX, _cursorRelY);
        string text = ColorHelper.Format(c, _colorFormat);
        ScreenCaptureService.CopyTextToClipboard(text);
        if (_config.CopyColorAndExit && !_hasSelection)
        {
            Finish(new SnipCompletedEventArgs
            {
                Action = SnipAction.CopyColor,
                SavedPath = text
            });
        }
        else
        {
            ShowToast($"已复制色值：{text}");
        }
    }

    private BitmapSource BuildResultBitmap()
    {
        if (_isEditingText) CommitInlineText();
        return AnnotationLayer.RenderFlattened() ?? _snapshot.CropRegion(_selection);
    }

    private void RecordHistory(BitmapSource resultBitmap)
    {
        if (_historyIndex >= 0) return; // Don't duplicate when re-copying historical snip
        _history.Push(new SnipHistoryItem
        {
            Timestamp = DateTime.Now,
            Selection = _selection,
            ScreenOrigin = _snapshot.VirtualBounds,
            FullScreenshot = _snapshot.Bitmap,
            CroppedResult = resultBitmap,
            Annotations = AnnotationLayer.CloneItems()
        });
    }

    private void CompleteCopy()
    {
        if (!_hasSelection) return;
        var bmp = BuildResultBitmap();
        ScreenCaptureService.CopyBitmapToClipboard(bmp);
        RecordHistory(bmp);

        string? autoSaved = null;
        if (_config.AutoSaveOnCopy)
        {
            try
            {
                var configSvc = App.CurrentApp.ConfigService;
                autoSaved = configSvc.BuildSaveFilePath(".png");
                ScreenCaptureService.SaveBitmapToFile(bmp, autoSaved, _config.JpegQuality);
            }
            catch { autoSaved = null; }
        }

        Finish(new SnipCompletedEventArgs
        {
            Action = SnipAction.Copy,
            Image = bmp,
            ScreenRect = new PixelRect(_snapshot.VirtualBounds.X + _selection.X, _snapshot.VirtualBounds.Y + _selection.Y, _selection.Width, _selection.Height),
            SavedPath = autoSaved,
            Annotations = AnnotationLayer.CloneItems()
        });
    }

    private void CompletePin()
    {
        if (!_hasSelection) return;
        var bmp = BuildResultBitmap();
        RecordHistory(bmp);
        Finish(new SnipCompletedEventArgs
        {
            Action = SnipAction.Pin,
            Image = bmp,
            ScreenRect = new PixelRect(_snapshot.VirtualBounds.X + _selection.X, _snapshot.VirtualBounds.Y + _selection.Y, _selection.Width, _selection.Height),
            Annotations = AnnotationLayer.CloneItems()
        });
    }

    private void CompleteQuickSave()
    {
        if (!_hasSelection) return;
        var bmp = BuildResultBitmap();
        RecordHistory(bmp);
        string path = App.CurrentApp.ConfigService.BuildSaveFilePath(".png");
        try
        {
            ScreenCaptureService.SaveBitmapToFile(bmp, path, _config.JpegQuality);
        }
        catch (Exception ex)
        {
            ShowToast($"保存失败：{ex.Message}");
            return;
        }
        ScreenCaptureService.CopyBitmapToClipboard(bmp);
        Finish(new SnipCompletedEventArgs
        {
            Action = SnipAction.Save,
            Image = bmp,
            SavedPath = path,
            ScreenRect = new PixelRect(_snapshot.VirtualBounds.X + _selection.X, _snapshot.VirtualBounds.Y + _selection.Y, _selection.Width, _selection.Height)
        });
    }

    private void CompleteSave()
    {
        if (!_hasSelection) return;
        var bmp = BuildResultBitmap();
        RecordHistory(bmp);

        // Temporarily drop Topmost so SaveFileDialog stays above overlay
        Topmost = false;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存截图",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg|BMP 位图 (*.bmp)|*.bmp|TIFF 图片 (*.tif)|*.tif",
            DefaultExt = ".png",
            InitialDirectory = System.IO.Directory.Exists(_config.SaveDirectory)
                ? _config.SaveDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            FileName = System.IO.Path.GetFileNameWithoutExtension(App.CurrentApp.ConfigService.BuildSaveFilePath(".png"))
        };

        bool? ok = dlg.ShowDialog(this);
        if (ok == true)
        {
            ScreenCaptureService.SaveBitmapToFile(bmp, dlg.FileName, _config.JpegQuality);
            Finish(new SnipCompletedEventArgs
            {
                Action = SnipAction.Save,
                Image = bmp,
                SavedPath = dlg.FileName,
                ScreenRect = new PixelRect(_snapshot.VirtualBounds.X + _selection.X, _snapshot.VirtualBounds.Y + _selection.Y, _selection.Width, _selection.Height)
            });
        }
        else
        {
            Topmost = true;
            Activate();
        }
    }

    private void CompleteCancel()
    {
        Finish(new SnipCompletedEventArgs { Action = SnipAction.Cancel });
    }

    private void Finish(SnipCompletedEventArgs args)
    {
        if (_closing) return;
        _closing = true;
        _toastTimer.Stop();
        Result = args;
        Close();
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double viewW = _snapshot.Width / _dpiX;
        double tw = ToastBorder.DesiredSize.Width;
        Canvas.SetLeft(ToastBorder, Math.Max(8, (viewW - tw) / 2.0));
        Canvas.SetTop(ToastBorder, 28);
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static Cursor CursorForHandle(ResizeHandle handle) => handle switch
    {
        ResizeHandle.TopLeft or ResizeHandle.BottomRight => Cursors.SizeNWSE,
        ResizeHandle.TopRight or ResizeHandle.BottomLeft => Cursors.SizeNESW,
        ResizeHandle.Top or ResizeHandle.Bottom => Cursors.SizeNS,
        ResizeHandle.Left or ResizeHandle.Right => Cursors.SizeWE,
        ResizeHandle.Move => Cursors.SizeAll,
        _ => Cursors.Cross
    };
}
