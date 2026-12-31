using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Native;
using SnipPin.Services;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using DragEventArgs = System.Windows.DragEventArgs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace SnipPin.Windows;

public partial class BoardWindow : Window
{
    private readonly ConfigService _configService;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _watcherDebounceTimer;
    private readonly DispatcherTimer _videoUiTimer;
    private readonly DispatcherTimer _toastTimer;

    private string _projectDir = string.Empty;
    private BoardDocument _doc = new();
    private BoardThumbnailService? _thumbs;
    private BoardMediaHost? _media;
    private FileSystemWatcher? _watcher;
    private readonly object _watcherLock = new();
    private readonly Dictionary<string, long> _selfWrittenFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingWatcherPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sessionIgnoredFiles = new(StringComparer.OrdinalIgnoreCase);
    private int _selfWritingDepth;
    private const long SelfWriteSuppressMs = 10_000;

    private readonly Stack<BoardDocument> _undoStack = new();
    private readonly Stack<BoardDocument> _redoStack = new();

    // Interaction state
    private bool _isPanning;
    private bool _isDraggingItems;
    private bool _isResizing;
    private bool _isMarquee;
    private bool _rightDownMoved;
    private Point _pointerDownScreen;
    private Point _lastPanScreen;
    private Point _marqueeStartWorld;
    private Dictionary<string, Point> _dragOrigins = new();
    private BoardItem? _resizeItem;
    private int _resizeCorner;
    private Rect _resizeStartRect;
    private Point _resizeStartWorld;
    private bool _draggingVideoSlider;
    private bool _updatingNoteBar;
    private bool _isPasting;
    private uint _lastPasteSeq;
    private long _lastPasteDoneTick;
    private const long PasteDuplicateCooldownMs = 300;
    private enum EditorMode { Note, Caption, GroupTitle, NoteDirectoryTitle }

    private BoardItem? _editingNote;
    private EditorMode _editorMode;
    private bool _isClickThrough;
    private IntPtr _hwnd;
    private bool _dirty;

    public string CurrentProjectDir => _projectDir;
    public bool IsClickThrough => _isClickThrough;

    public BoardWindow(ConfigService configService, string initialProjectDir)
    {
        InitializeComponent();
        _configService = configService;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _saveTimer.Tick += (_, _) => SaveNow();

        _watcherDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _watcherDebounceTimer.Tick += (_, _) =>
        {
            _watcherDebounceTimer.Stop();
            SyncFolderChanges(isManualRefresh: false);
        };

        _videoUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _videoUiTimer.Tick += (_, _) => UpdateVideoScrubber();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2100) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
            try
            {
                int cornerPref = Win32.DWMWCP_ROUND;
                Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            }
            catch { }
        };
        StateChanged += (_, _) => UpdateWindowChromeState();
        Loaded += (_, _) =>
        {
            UpdateWindowChromeState();
            LoadProject(initialProjectDir);
            Surface.Focus();
            _videoUiTimer.Start();
        };
        Closed += (_, _) => { StopDirectoryTravel(save: true); CleanupProject(saveFirst: true); };
        SizeChanged += (_, _) =>
        {
            Surface.SyncMediaVisibility();
            Surface.InvalidateVisual();
        };

        Drop += OnCanvasDrop;
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
            e.Handled = true;
        };

        Surface.PreviewMouseDown += (_, _) => StopDirectoryTravel(save: true);
        Surface.PreviewMouseWheel += (_, _) => StopDirectoryTravel(save: true);
        Surface.MouseWheel += OnSurfaceMouseWheel;
        Surface.MouseDown += OnSurfaceMouseDown;
        Surface.MouseMove += OnSurfaceMouseMove;
        Surface.MouseUp += OnSurfaceMouseUp;
        PreviewKeyDown += OnBoardPreviewKeyDown;
    }

    public void LoadProject(string projectDir)
    {
        if (string.IsNullOrWhiteSpace(projectDir)) return;
        StopDirectoryTravel(save: true);
        NoteDirectoryBubble.IsChecked = false;
        projectDir = Path.GetFullPath(projectDir);
        if (!string.Equals(projectDir, _projectDir, StringComparison.OrdinalIgnoreCase))
            _collapsedDirectoryGroups.Clear();
        CleanupProject(saveFirst: !string.IsNullOrEmpty(_projectDir));

        _projectDir = projectDir;
        _doc = BoardStorageService.LoadOrCreate(_projectDir);

        _thumbs = new BoardThumbnailService(_projectDir);
        _thumbs.ThumbnailReady += _ => Dispatcher.BeginInvoke(() => Surface.InvalidateVisual());

        _media = new BoardMediaHost(_projectDir);
        _media.FrameUpdated += () => Dispatcher.BeginInvoke(() => Surface.InvalidateVisual());

        _undoStack.Clear();
        _redoStack.Clear();
        _sessionIgnoredFiles.Clear();
        lock (_watcherLock)
        {
            _selfWrittenFiles.Clear();
            _pendingWatcherPaths.Clear();
        }
        Surface.SetSelection(new HashSet<string>());
        Surface.Bind(_doc, _thumbs, _media);

        DiagnosticLog.Info("Board", $"LoadProject dir='{_projectDir}' items={_doc.Items.Count} ignored={_doc.IgnoredFiles.Count}");

        // Scan for any unregistered media dropped externally into folder
        int added = AutoImportUnregistered(showToast: false, trigger: "LoadProject", onlyPaths: null);
        if (added > 0)
            MarkDirty();

        StartFolderWatcher(_projectDir);
        RecordRecentProject(_projectDir);

        TxtProjectName.Text = _doc.Name;
        Title = $"SnipPin 参考画布 — {_doc.Name}";
        UpdateStatusText();
        Surface.SyncMediaVisibility();
        Surface.InvalidateVisual();

        if (_doc.Items.Count > 0 && Math.Abs(_doc.Camera.Zoom - 1.0) < 0.001 && _doc.Camera.PanX == 0 && _doc.Camera.PanY == 0)
            Dispatcher.BeginInvoke(FitAll);
    }

    public void AddBitmapFromSnip(BitmapSource bitmap, string prefix = "Snip")
    {
        if (string.IsNullOrEmpty(_projectDir)) return;
        int before = _doc.Items.Count;
        PushUndo();
        string rel;
        Interlocked.Increment(ref _selfWritingDepth);
        try
        {
            rel = BoardStorageService.SaveBitmapIntoProject(_projectDir, bitmap, prefix);
            MarkSelfWritten(rel);
        }
        finally
        {
            Interlocked.Decrement(ref _selfWritingDepth);
        }
        RemoveIgnoredFile(rel);
        var origin = BoardStorageService.FindNextPlacementOrigin(_doc, Math.Min(560, bitmap.PixelWidth), Math.Min(420, bitmap.PixelHeight));
        double w = bitmap.PixelWidth;
        double h = bitmap.PixelHeight;
        if (w > 640) { h *= 640.0 / w; w = 640; }

        var item = new BoardItem
        {
            Type = BoardItemType.Image,
            File = rel,
            X = origin.X,
            Y = origin.Y,
            Width = Math.Max(48, w),
            Height = Math.Max(36, h),
            NaturalWidth = bitmap.PixelWidth,
            NaturalHeight = bitmap.PixelHeight,
            ZIndex = BoardStorageService.NextZIndex(_doc)
        };
        _doc.Items.Add(item);
        _thumbs?.QueueThumbnailLoad(item);
        Surface.SetSelection(new HashSet<string> { item.Id });
        CenterCameraOn(item.GetWorldBounds());
        MarkDirty();
        UpdateStatusText();
        DiagnosticLog.Info("Board", $"AddBitmapFromSnip prefix={prefix} file='{rel}' size={bitmap.PixelWidth}x{bitmap.PixelHeight} items={before}->{_doc.Items.Count}");
        ShowToast($"已收入画布：{Path.GetFileName(rel)}");
    }

    public void AddMediaFile(string sourcePath, Point? worldPos = null)
    {
        if (string.IsNullOrEmpty(_projectDir) || !File.Exists(sourcePath)) return;
        var type = BoardStorageService.ClassifyFile(sourcePath);
        if (!type.HasValue) return;

        int before = _doc.Items.Count;
        PushUndo();
        string rel;
        Interlocked.Increment(ref _selfWritingDepth);
        try
        {
            rel = BoardStorageService.ImportFileIntoProject(_projectDir, sourcePath);
            MarkSelfWritten(rel);
        }
        finally
        {
            Interlocked.Decrement(ref _selfWritingDepth);
        }
        RemoveIgnoredFile(rel);
        string full = BoardStorageService.ResolveItemPath(_projectDir, new BoardItem { File = rel });

        var item = new BoardItem
        {
            Type = type.Value,
            File = rel,
            ZIndex = BoardStorageService.NextZIndex(_doc),
            AutoPlay = true,
            Loop = true,
            Muted = true
        };
        BoardThumbnailService.ProbeDimensions(item, full);

        double w = item.NaturalWidth > 0 ? item.NaturalWidth : 400;
        double h = item.NaturalHeight > 0 ? item.NaturalHeight : 280;
        if (w > 640) { h *= 640.0 / w; w = 640; }
        item.Width = Math.Max(64, w);
        item.Height = Math.Max(48, h);

        var pos = worldPos ?? BoardStorageService.FindNextPlacementOrigin(_doc, item.Width, item.Height);
        item.X = pos.X;
        item.Y = pos.Y;

        _doc.Items.Add(item);
        _thumbs?.QueueThumbnailLoad(item);
        Surface.SetSelection(new HashSet<string> { item.Id });
        if (!worldPos.HasValue)
            CenterCameraOn(item.GetWorldBounds());
        Surface.SyncMediaVisibility();
        MarkDirty();
        UpdateStatusText();
        DiagnosticLog.Info("Board", $"AddMediaFile src='{Path.GetFileName(sourcePath)}' rel='{rel}' type={type.Value} items={before}->{_doc.Items.Count}");
        ShowToast($"已添加 {Path.GetFileName(rel)}");
    }

    public void SetClickThrough(bool enable)
    {
        _isClickThrough = enable;
        MiClickThrough.IsChecked = enable;
        if (_hwnd != IntPtr.Zero)
            Win32.SetClickThrough(_hwnd, enable);
        UpdateStatusText();
        if (enable)
            App.CurrentApp.TrayService.ShowTip("画布鼠标穿透已开启", "按全局 Ctrl+Shift+X 或右键托盘图标恢复");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_GETMINMAXINFO)
        {
            var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<Win32.MINMAXINFO>(lParam);
            var monitor = Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var info = new Win32.MONITORINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFO>()
                };
                if (Win32.GetMonitorInfo(monitor, ref info))
                {
                    var rcWork = info.rcWork;
                    var rcMonitor = info.rcMonitor;
                    mmi.ptMaxPosition.X = Math.Abs(rcWork.Left - rcMonitor.Left);
                    mmi.ptMaxPosition.Y = Math.Abs(rcWork.Top - rcMonitor.Top);
                    mmi.ptMaxSize.X = Math.Abs(rcWork.Right - rcWork.Left);
                    mmi.ptMaxSize.Y = Math.Abs(rcWork.Bottom - rcWork.Top);
                    System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
                    handled = true;
                }
            }
        }
        return IntPtr.Zero;
    }

    private void UpdateWindowChromeState()
    {
        bool maximized = WindowState == WindowState.Maximized;
        RootBorder.BorderThickness = new Thickness(maximized ? 0 : 1);
        MaxGlyph.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        RestoreGlyph.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
        BtnMax.ToolTip = maximized ? "向下还原" : "最大化";
    }

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMax_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private string? ToProjectRelative(string fullPath)
    {
        if (string.IsNullOrEmpty(_projectDir)) return null;
        try
        {
            string rel = Path.GetRelativePath(_projectDir, fullPath);
            if (rel.StartsWith("..", StringComparison.Ordinal)) return null;
            return BoardStorageService.NormalizeRelative(rel);
        }
        catch { return null; }
    }

    private void MarkSelfWritten(string rel)
    {
        string norm = BoardStorageService.NormalizeRelative(rel);
        long now = Environment.TickCount64;
        lock (_watcherLock)
        {
            if (_selfWrittenFiles.Count > 64)
            {
                foreach (var k in _selfWrittenFiles.Where(kv => kv.Value < now).Select(kv => kv.Key).ToList())
                    _selfWrittenFiles.Remove(k);
            }
            _selfWrittenFiles[norm] = now + SelfWriteSuppressMs;
        }
    }

    private bool IsSelfWritten(string rel)
    {
        string norm = BoardStorageService.NormalizeRelative(rel);
        long now = Environment.TickCount64;
        lock (_watcherLock)
        {
            if (_selfWrittenFiles.TryGetValue(norm, out long expiry))
            {
                if (now <= expiry) return true;
                _selfWrittenFiles.Remove(norm);
            }
            return false;
        }
    }

    private void AddIgnoredFile(string rel)
    {
        string norm = BoardStorageService.NormalizeRelative(rel);
        if (string.IsNullOrWhiteSpace(norm)) return;
        if (!_doc.IgnoredFiles.Any(f => string.Equals(BoardStorageService.NormalizeRelative(f), norm, StringComparison.OrdinalIgnoreCase)))
            _doc.IgnoredFiles.Add(norm);
    }

    private void RemoveIgnoredFile(string rel)
    {
        string norm = BoardStorageService.NormalizeRelative(rel);
        if (string.IsNullOrWhiteSpace(norm)) return;
        _doc.IgnoredFiles.RemoveAll(f => string.Equals(BoardStorageService.NormalizeRelative(f), norm, StringComparison.OrdinalIgnoreCase));
        _sessionIgnoredFiles.Remove(norm);
    }

    private void StartFolderWatcher(string dir)
    {
        try
        {
            _watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            FileSystemEventHandler handler = (_, e) =>
            {
                if (e.FullPath.Contains($"{Path.DirectorySeparatorChar}.snippin", StringComparison.OrdinalIgnoreCase))
                    return;
                if (e.Name?.Equals(BoardStorageService.ManifestFileName, StringComparison.OrdinalIgnoreCase) == true)
                    return;
                if (e.Name?.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) == true)
                    return;

                string? rel = ToProjectRelative(e.FullPath);
                if (string.IsNullOrEmpty(rel)) return;

                if (Volatile.Read(ref _selfWritingDepth) > 0 || IsSelfWritten(rel))
                {
                    DiagnosticLog.Info("Watcher", $"suppressed self-write: {e.ChangeType} '{rel}'");
                    return;
                }

                DiagnosticLog.Info("Watcher", $"queued: {e.ChangeType} '{rel}'");
                lock (_watcherLock)
                {
                    if (e.ChangeType != WatcherChangeTypes.Deleted)
                        _pendingWatcherPaths.Add(rel);
                }
                Dispatcher.BeginInvoke(() =>
                {
                    _watcherDebounceTimer.Stop();
                    _watcherDebounceTimer.Start();
                });
            };
            _watcher.Created += handler;
            _watcher.Deleted += handler;
            _watcher.Renamed += (s, e) => handler(s, e);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("Watcher", $"StartFolderWatcher failed for '{dir}'", ex);
        }
    }

    private void SyncFolderChanges(bool isManualRefresh = true)
    {
        if (string.IsNullOrEmpty(_projectDir)) return;
        HashSet<string>? drained = null;
        lock (_watcherLock)
        {
            if (_pendingWatcherPaths.Count > 0)
            {
                drained = new HashSet<string>(_pendingWatcherPaths, StringComparer.OrdinalIgnoreCase);
                _pendingWatcherPaths.Clear();
            }
        }

        BoardStorageService.RefreshMissingFlags(_projectDir, _doc);
        int added = 0;
        if (isManualRefresh)
            added = AutoImportUnregistered(showToast: true, trigger: "ManualRefresh", onlyPaths: null);
        else if (drained != null && drained.Count > 0)
            added = AutoImportUnregistered(showToast: true, trigger: "Watcher", onlyPaths: drained);
        else
            DiagnosticLog.Info("Watcher", "SyncFolderChanges skipped scan (no external additions)");

        if (added > 0) MarkDirty();
        UpdateStatusText();
        Surface.SyncMediaVisibility();
        Surface.InvalidateVisual();
    }

    private int AutoImportUnregistered(bool showToast, string trigger, ISet<string>? onlyPaths)
    {
        var unregistered = BoardStorageService.ScanUnregisteredMedia(_projectDir, _doc, _sessionIgnoredFiles, onlyPaths);
        if (unregistered.Count == 0)
        {
            DiagnosticLog.Info("Board", $"AutoImportUnregistered trigger={trigger} scope={(onlyPaths == null ? "full" : onlyPaths.Count.ToString())} found=0 ignored={_doc.IgnoredFiles.Count}+{_sessionIgnoredFiles.Count}");
            return 0;
        }

        foreach (var (rel, type) in unregistered)
        {
            string full = Path.GetFullPath(Path.Combine(_projectDir, rel));
            var item = new BoardItem
            {
                Type = type,
                File = rel,
                ZIndex = BoardStorageService.NextZIndex(_doc),
                AutoPlay = true,
                Loop = true
            };
            BoardThumbnailService.ProbeDimensions(item, full);
            double w = item.NaturalWidth > 0 ? item.NaturalWidth : 360;
            double h = item.NaturalHeight > 0 ? item.NaturalHeight : 240;
            if (w > 560) { h *= 560.0 / w; w = 560; }
            item.Width = Math.Max(64, w);
            item.Height = Math.Max(48, h);

            var pos = BoardStorageService.FindNextPlacementOrigin(_doc, item.Width, item.Height);
            item.X = pos.X;
            item.Y = pos.Y;
            _doc.Items.Add(item);
            _thumbs?.QueueThumbnailLoad(item);
        }

        string sample = string.Join(", ", unregistered.Take(10).Select(u => u.RelativePath));
        DiagnosticLog.Info("Board", $"AutoImportUnregistered trigger={trigger} scope={(onlyPaths == null ? "full" : onlyPaths.Count.ToString())} added={unregistered.Count} files=[{sample}]");

        if (showToast)
            ShowToast($"检测到目录新增 {unregistered.Count} 个素材，已追加至右侧");
        return unregistered.Count;
    }

    private void RecordRecentProject(string dir)
    {
        var cfg = _configService.Config;
        cfg.ActiveBoardFolder = dir;
        cfg.RecentBoardFolders.RemoveAll(p => string.Equals(p, dir, StringComparison.OrdinalIgnoreCase));
        cfg.RecentBoardFolders.Insert(0, dir);
        if (cfg.RecentBoardFolders.Count > 10)
            cfg.RecentBoardFolders.RemoveRange(10, cfg.RecentBoardFolders.Count - 10);
        _configService.Save(cfg, applyStartup: false);
    }

    private void CleanupProject(bool saveFirst)
    {
        _saveTimer.Stop();
        _watcherDebounceTimer.Stop();
        if (saveFirst && _dirty && !string.IsNullOrEmpty(_projectDir))
            SaveNow();

        _watcher?.Dispose();
        _watcher = null;
        _media?.Dispose();
        _media = null;
        _thumbs?.Dispose();
        _thumbs = null;
    }

    private void MarkDirty()
    {
        _dirty = true;
        QueueDirectoryRefresh();
        _saveTimer.Stop();
        _saveTimer.Start();
        TxtStatus.Text = $"{_doc.Items.Count} 项素材 · 待保存";
    }

    public void SaveNow()
    {
        _saveTimer.Stop();
        if (string.IsNullOrEmpty(_projectDir)) return;
        try
        {
            BoardStorageService.SaveAtomic(_projectDir, _doc);
            _dirty = false;
            UpdateStatusText();
        }
        catch (Exception ex)
        {
            ShowToast($"保存失败：{ex.Message}");
        }
    }

    private void UpdateStatusText()
    {
        int missing = _doc.Items.Count(i => i.Missing);
        string missStr = missing > 0 ? $" · {missing} 缺失" : "";
        string thruStr = _isClickThrough ? " · 穿透" : "";
        TxtStatus.Text = $"{_doc.Items.Count} 项素材{missStr} · {(int)Math.Round(_doc.Camera.Zoom * 100)}%{thruStr}";
        BadgeTopmost.Visibility = Topmost ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Visibility = _doc.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ─── Mouse & Keyboard Interactions ────────────────────────────────────────
    private void OnSurfaceMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var screenPt = e.GetPosition(Surface);
        var worldBefore = Surface.ScreenToWorld(screenPt);

        double factor = e.Delta > 0 ? 1.14 : (1.0 / 1.14);
        double nextZoom = Math.Clamp(_doc.Camera.Zoom * factor, 0.05, 16.0);
        _doc.Camera.Zoom = nextZoom;
        _doc.Camera.PanX = screenPt.X - worldBefore.X * nextZoom;
        _doc.Camera.PanY = screenPt.Y - worldBefore.Y * nextZoom;

        Surface.SyncMediaVisibility();
        Surface.InvalidateVisual();
        MarkDirty();
        e.Handled = true;
    }

    private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        Surface.Focus();
        var screenPt = e.GetPosition(Surface);
        var worldPt = Surface.ScreenToWorld(screenPt);
        _pointerDownScreen = screenPt;
        _lastPanScreen = screenPt;
        _rightDownMoved = false;

        bool spacePan = Keyboard.IsKeyDown(Key.Space);

        // Middle button or Space+Left or Right-drag pans the canvas
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && spacePan))
        {
            _isPanning = true;
            Surface.CaptureMouse();
            Cursor = System.Windows.Input.Cursors.SizeAll;
            return;
        }

        if (e.ChangedButton == MouseButton.Right)
        {
            _isPanning = true;
            Surface.CaptureMouse();
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            // Double-click group header/note/caption to edit, or media to toggle play/pause
            if (e.ClickCount == 2)
            {
                var dblItem = Surface.HitTestItemOrCaption(screenPt);
                if (dblItem?.Type == BoardItemType.Group && Surface.IsOnGroupHeader(dblItem, screenPt))
                {
                    OpenGroupTitleEditor(dblItem);
                    return;
                }
                if (dblItem != null && dblItem.Type is not (BoardItemType.Note or BoardItemType.Group) && Surface.IsOnCaption(dblItem, screenPt))
                {
                    OpenCaptionEditor(dblItem);
                    return;
                }
                if (dblItem?.Type == BoardItemType.Note)
                {
                    OpenNoteEditor(dblItem);
                    return;
                }
                if (dblItem != null && (dblItem.Type is BoardItemType.Gif or BoardItemType.Video))
                {
                    _media?.TogglePlayPause(dblItem);
                    Surface.InvalidateVisual();
                    return;
                }
            }

            // Corner handle resize check when single card selected
            if (Surface.SelectedIds.Count == 1)
            {
                var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id));
                if (sel != null)
                {
                    int corner = Surface.HitTestCornerHandle(sel, screenPt);
                    if (corner > 0)
                    {
                        PushUndo();
                        _isResizing = true;
                        _resizeItem = sel;
                        _resizeCorner = corner;
                        _resizeStartRect = sel.GetWorldBounds();
                        _resizeStartWorld = worldPt;
                        Surface.CaptureMouse();
                        return;
                    }
                }
            }

            var hit = Surface.HitTestItemOrCaption(screenPt);
            bool multiKey = (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0;

            if (hit != null)
            {
                if (multiKey)
                {
                    var next = new HashSet<string>(Surface.SelectedIds);
                    if (!next.Add(hit.Id)) next.Remove(hit.Id);
                    Surface.SetSelection(next);
                }
                else if (!Surface.SelectedIds.Contains(hit.Id))
                {
                    Surface.SetSelection(new HashSet<string> { hit.Id });
                }

                // Prepare dragging selected unlocked items:
                // - Groups carry enclosed unlocked items
                // - Parent cards carry their bound head-notes
                // - Bound head-notes carry their parent card (hold Alt to reposition note independently)
                var selectedUnlocked = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id) && !i.Locked).ToList();
                if (selectedUnlocked.Count > 0)
                {
                    _isDraggingItems = true;
                    _dragOrigins = new Dictionary<string, Point>();
                    bool altFree = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

                    void AddWithBindings(BoardItem target)
                    {
                        if (target.Locked) return;
                        _dragOrigins[target.Id] = new Point(target.X, target.Y);

                        // Carry bound head-notes whenever moving their parent
                        foreach (var bn in _doc.Items.Where(n => n.Type == BoardItemType.Note && n.BoundParentId == target.Id && !n.Locked))
                            _dragOrigins[bn.Id] = new Point(bn.X, bn.Y);

                        // Carry parent card (and sibling bound notes) when moving a bound head-note (unless Alt held)
                        if (!altFree && target.Type == BoardItemType.Note && !string.IsNullOrEmpty(target.BoundParentId))
                        {
                            var parent = _doc.Items.FirstOrDefault(p => p.Id == target.BoundParentId && !p.Locked);
                            if (parent != null && !_dragOrigins.ContainsKey(parent.Id))
                                AddWithBindings(parent);
                        }
                    }

                    foreach (var it in selectedUnlocked)
                    {
                        AddWithBindings(it);
                        if (it.Type == BoardItemType.Group)
                        {
                            var gb = it.GetWorldBounds();
                            foreach (var child in _doc.Items)
                            {
                                if (child.Type != BoardItemType.Group && !child.Locked && gb.Contains(child.GetCenter()))
                                    AddWithBindings(child);
                            }
                        }
                    }
                    Surface.CaptureMouse();
                }
            }
            else
            {
                if (!multiKey) Surface.SetSelection(new HashSet<string>());
                _isMarquee = true;
                _marqueeStartWorld = worldPt;
                Surface.SetMarquee(new Rect(worldPt, worldPt), true);
                Surface.CaptureMouse();
            }

            UpdateVideoScrubber();
        }
    }

    private void OnSurfaceMouseMove(object sender, MouseEventArgs e)
    {
        var screenPt = e.GetPosition(Surface);
        var worldPt = Surface.ScreenToWorld(screenPt);

        if (_isPanning)
        {
            double dx = screenPt.X - _lastPanScreen.X;
            double dy = screenPt.Y - _lastPanScreen.Y;
            if ((screenPt - _pointerDownScreen).Length > 4)
                _rightDownMoved = true;
            _lastPanScreen = screenPt;
            _doc.Camera.PanX += dx;
            _doc.Camera.PanY += dy;
            Surface.SyncMediaVisibility();
            Surface.InvalidateVisual();
            return;
        }

        if (_isResizing && _resizeItem != null)
        {
            double dx = worldPt.X - _resizeStartWorld.X;
            double dy = worldPt.Y - _resizeStartWorld.Y;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            // Notes & Groups resize freely on all 8 handles by default (Shift locks aspect ratio).
            // Media cards keep aspect ratio by default (Shift stretches freely).
            bool freeByDefault = _resizeItem.Type is BoardItemType.Note or BoardItemType.Group;
            bool keepAspect = freeByDefault ? shift : !shift;
            if (_resizeItem.Type == BoardItemType.Note && _resizeItem.AutoFitSize)
            {
                _resizeItem.AutoFitSize = false;
                UpdateNoteBar();
            }
            ApplyCornerResize(_resizeItem, _resizeCorner, _resizeStartRect, dx, dy, keepAspect);
            Surface.InvalidateVisual();
            return;
        }

        if (_isDraggingItems)
        {
            var startW = Surface.ScreenToWorld(_pointerDownScreen);
            double dx = worldPt.X - startW.X;
            double dy = worldPt.Y - startW.Y;
            if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
            {
                if (!_dirtyPushDone) { PushUndo(); _dirtyPushDone = true; }
                foreach (var it in _doc.Items)
                {
                    if (_dragOrigins.TryGetValue(it.Id, out var orig))
                    {
                        it.X = orig.X + dx;
                        it.Y = orig.Y + dy;
                    }
                }
                Surface.InvalidateVisual();
            }
            return;
        }

        if (_isMarquee)
        {
            var r = new Rect(_marqueeStartWorld, worldPt);
            Surface.SetMarquee(r, true);
            var hits = new HashSet<string>();
            foreach (var it in _doc.Items)
            {
                if (r.IntersectsWith(it.GetWorldBounds()))
                    hits.Add(it.Id);
            }
            Surface.SetSelection(hits);
            return;
        }

        // Update cursor when hovering resize handles of a single selected unlocked card
        if (Surface.SelectedIds.Count == 1)
        {
            var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id));
            if (sel != null && !sel.Locked)
            {
                int h = Surface.HitTestCornerHandle(sel, screenPt);
                Cursor = h switch
                {
                    1 or 3 => System.Windows.Input.Cursors.SizeNWSE,
                    2 or 4 => System.Windows.Input.Cursors.SizeNESW,
                    5 or 7 => System.Windows.Input.Cursors.SizeNS,
                    6 or 8 => System.Windows.Input.Cursors.SizeWE,
                    _ => System.Windows.Input.Cursors.Arrow
                };
            }
            else Cursor = System.Windows.Input.Cursors.Arrow;
        }
        else Cursor = System.Windows.Input.Cursors.Arrow;

        var hovered = Surface.HitTestItemOrCaption(screenPt);
        Surface.SetHovered(hovered?.Id);
    }

    private bool _dirtyPushDone;

    private void OnSurfaceMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            Surface.ReleaseMouseCapture();
            Cursor = System.Windows.Input.Cursors.Arrow;
            if (e.ChangedButton == MouseButton.Right && !_rightDownMoved)
            {
                OpenContextMenu(e.GetPosition(Surface));
            }
            else
            {
                MarkDirty();
            }
            return;
        }

        if (_isResizing)
        {
            _isResizing = false;
            _resizeItem = null;
            Surface.ReleaseMouseCapture();
            Surface.SyncMediaVisibility();
            MarkDirty();
            return;
        }

        if (_isDraggingItems)
        {
            _isDraggingItems = false;
            _dirtyPushDone = false;
            Surface.ReleaseMouseCapture();
            Surface.SyncMediaVisibility();
            MarkDirty();
            return;
        }

        if (_isMarquee)
        {
            _isMarquee = false;
            Surface.SetMarquee(Rect.Empty, false);
            Surface.ReleaseMouseCapture();
            UpdateVideoScrubber();
        }
    }

    private static void ApplyCornerResize(BoardItem item, int handle, Rect start, double dx, double dy, bool keepAspect)
    {
        double l = start.Left, t = start.Top, r = start.Right, b = start.Bottom;
        switch (handle)
        {
            case 1: l += dx; t += dy; break; // TopLeft
            case 2: r += dx; t += dy; break; // TopRight
            case 3: r += dx; b += dy; break; // BottomRight
            case 4: l += dx; b += dy; break; // BottomLeft
            case 5: t += dy; break;          // Top
            case 6: r += dx; break;          // Right
            case 7: b += dy; break;          // Bottom
            case 8: l += dx; break;          // Left
        }

        double minW = item.Type == BoardItemType.Note ? 80 : 32;
        double minH = item.Type == BoardItemType.Note ? 36 : 24;
        double nw = Math.Max(minW, r - l);
        double nh = Math.Max(minH, b - t);

        if (keepAspect && handle <= 4 && start.Width > 0 && start.Height > 0)
        {
            double aspect = start.Width / start.Height;
            if (Math.Abs(nw - start.Width) >= Math.Abs(nh - start.Height))
                nh = Math.Max(minH, nw / aspect);
            else
                nw = Math.Max(minW, nh * aspect);
        }

        item.X = handle is 1 or 4 or 8 ? start.Right - nw : start.Left;
        item.Y = handle is 1 or 2 or 5 ? start.Bottom - nh : start.Top;
        item.Width = nw;
        item.Height = nh;
    }

    private void OnBoardPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (NoteEditorOverlay.Visibility == Visibility.Visible) return;
        if (NoteDirectoryBubble.IsChecked == true)
        {
            if (e.Key == Key.Escape)
            {
                NoteDirectoryBubble.IsChecked = false;
                NoteDirectoryBubble.Focus();
                e.Handled = true;
                return;
            }
            if (DirectoryPanel.IsKeyboardFocusWithin) return;
        }
        StopDirectoryTravel(save: true);

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (ctrl && key == Key.Z) { e.Handled = true; DiagnosticLog.Info("Key", $"Ctrl+Z repeat={e.IsRepeat}"); Undo(); return; }
        if (ctrl && key == Key.Y) { e.Handled = true; DiagnosticLog.Info("Key", $"Ctrl+Y repeat={e.IsRepeat}"); Redo(); return; }

        // Ignore key auto-repeat for one-shot commands (prevents burst Ctrl+V creating multiple copies)
        if (e.IsRepeat)
        {
            if (ctrl && key == Key.V)
                DiagnosticLog.Info("Key", "Ctrl+V repeat suppressed");
            e.Handled = true;
            return;
        }

        if (ctrl && key == Key.O) { e.Handled = true; OpenProjectInteractive(); return; }
        if (ctrl && shift && key == Key.S) { e.Handled = true; SaveAsNewFolderInteractive(); return; }
        if (ctrl && key == Key.I) { e.Handled = true; ImportFiles_Click(this, new RoutedEventArgs()); return; }
        if (key == Key.F5) { e.Handled = true; DiagnosticLog.Info("Key", "F5 manual refresh"); SyncFolderChanges(isManualRefresh: true); return; }
        if (ctrl && key == Key.V) { e.Handled = true; PasteFromClipboard("Ctrl+V"); return; }
        if (ctrl && key == Key.C) { e.Handled = true; DiagnosticLog.Info("Key", $"Ctrl+C sel={Surface.SelectedIds.Count}"); CopySelectedToClipboard(); return; }
        if (ctrl && key == Key.S) { e.Handled = true; SaveNow(); ShowToast("已保存工程"); return; }
        if (ctrl && key == Key.A) { e.Handled = true; Surface.SetSelection(new HashSet<string>(_doc.Items.Select(i => i.Id))); return; }

        if (key == Key.F2) { e.Handled = true; EditCaptionSelected(); return; }
        if (key == Key.T && !ctrl) { e.Handled = true; PinSelectedToDesktop(); return; }
        if (key is Key.F or Key.Home) { e.Handled = true; FitSelectedOrAll(); return; }
        if (ctrl && shift && key == Key.G) { e.Handled = true; UngroupSelected(); return; }
        if (ctrl && key == Key.G) { e.Handled = true; GroupSelectedItems(); return; }
        if (key == Key.G && !ctrl) { e.Handled = true; ToggleGrayscaleSelected(); return; }
        if (key == Key.L) { e.Handled = true; ToggleLockSelected(); return; }
        if (key == Key.H) { e.Handled = true; FlipSelected(horizontal: true); return; }
        if (key == Key.V && !ctrl) { e.Handled = true; FlipSelected(horizontal: false); return; }
        if (key == Key.OemOpenBrackets) { e.Handled = true; RotateSelected(-90); return; }
        if (key == Key.OemCloseBrackets) { e.Handled = true; RotateSelected(90); return; }
        if (key == Key.Delete) { e.Handled = true; RemoveSelected(deleteFiles: false); return; }
        if (key == Key.Space && Surface.SelectedIds.Count == 1)
        {
            var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id));
            if (sel?.Type is BoardItemType.Gif or BoardItemType.Video)
            {
                e.Handled = true;
                _media?.TogglePlayPause(sel);
                UpdateVideoScrubber();
                Surface.InvalidateVisual();
            }
        }
    }

    // ─── Context Menu ─────────────────────────────────────────────────────────
    private void OpenContextMenu(Point screenPt)
    {
        var worldPt = Surface.ScreenToWorld(screenPt);
        var hit = Surface.HitTestItemOrCaption(screenPt);
        var menu = new ContextMenu();

        MenuItem Item(string header, Action action, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? string.Empty };
            mi.Click += (_, _) => action();
            return mi;
        }

        if (hit != null)
        {
            if (!Surface.SelectedIds.Contains(hit.Id))
                Surface.SetSelection(new HashSet<string> { hit.Id });

            // Multi-select convenience: 1+ Note(s) + exactly 1 media/color card -> link or unlink directly
            var selItems = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).ToList();
            var selNotes = selItems.Where(i => i.Type == BoardItemType.Note).ToList();
            var selTargets = selItems.Where(i => i.Type is not (BoardItemType.Note or BoardItemType.Group)).ToList();
            if (selNotes.Count >= 1 && selTargets.Count == 1)
            {
                var target = selTargets[0];
                bool allBoundHere = selNotes.All(n => n.BoundParentId == target.Id);
                if (allBoundHere)
                {
                    menu.Items.Add(Item(selNotes.Count == 1 ? "解除便签绑定" : $"解除 {selNotes.Count} 个便签绑定", () =>
                    {
                        PushUndo();
                        foreach (var bn in selNotes)
                        {
                            bn.BoundParentId = string.Empty;
                            if (bn.AutoFitSize) ApplyNoteAutoFit(bn);
                        }
                        MarkDirty();
                        UpdateNoteBar();
                        Surface.InvalidateVisual();
                        ShowToast("已解除便签绑定");
                    }));
                }
                else
                {
                    menu.Items.Add(Item(selNotes.Count == 1 ? "将便签绑定到此素材" : $"将 {selNotes.Count} 个便签绑定到此素材",
                        () => BindNotesToTarget(selNotes, target)));
                }
                menu.Items.Add(new Separator());
            }

            if (hit.Missing)
            {
                menu.Items.Add(Item("重新定位缺失素材...", () => RelinkItem(hit)));
                menu.Items.Add(new Separator());
            }

            if (hit.Type is BoardItemType.Gif or BoardItemType.Video)
            {
                menu.Items.Add(Item(hit.AutoPlay ? "暂停" : "播放", () => { _media?.TogglePlayPause(hit); Surface.InvalidateVisual(); }, "Space"));
                if (hit.Type == BoardItemType.Video)
                {
                    var speedMenu = new MenuItem { Header = "播放倍速" };
                    foreach (double sp in new[] { 0.5, 1.0, 1.5, 2.0 })
                    {
                        double sv = sp;
                        speedMenu.Items.Add(Item($"{sv:0.0}×", () => { hit.PlaybackRate = sv; _media?.UpdateVideoOptions(hit); MarkDirty(); }));
                    }
                    menu.Items.Add(speedMenu);
                    menu.Items.Add(Item(hit.Loop ? "关闭循环" : "开启循环", () => { hit.Loop = !hit.Loop; _media?.UpdateVideoOptions(hit); MarkDirty(); }));
                }
                menu.Items.Add(new Separator());
            }

            if (hit.Type == BoardItemType.Group)
            {
                menu.Items.Add(Item("重命名分组...", () => OpenGroupTitleEditor(hit), "F2"));
                var colorMenu = new MenuItem { Header = "分组颜色" };
                foreach (var (cname, chex) in new[]
                {
                    ("科技蓝", "#3A8DFF"), ("紫罗兰", "#9D6CFF"), ("翡翠绿", "#34C759"),
                    ("琥珀橙", "#FF9F0A"), ("珊瑚红", "#FF5E5E"), ("中性灰", "#8E99B0")
                })
                {
                    string hx = chex;
                    colorMenu.Items.Add(Item(cname, () => { PushUndo(); hit.ColorHex = hx; MarkDirty(); Surface.InvalidateVisual(); }));
                }
                menu.Items.Add(colorMenu);
                menu.Items.Add(Item("贴合内部素材", () => FitGroupToEnclosed(hit)));
                menu.Items.Add(Item(hit.Locked ? "解锁分组" : "锁定分组", ToggleLockSelected, "L"));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("解散分组（保留内部素材）", UngroupSelected, "Ctrl+Shift+G"));
                menu.Items.Add(Item("删除分组及内部素材...", () => RemoveGroupWithContents(hit)));
            }
            else
            {
                if (hit.Type == BoardItemType.Note)
                {
                    menu.Items.Add(Item("编辑便签内容", () => OpenNoteEditor(hit)));
                    menu.Items.Add(Item("设置目录标题…", () => OpenNoteDirectoryTitleEditor(hit)));
                    menu.Items.Add(Item("复制便签文字", () => CopyNoteText(hit), "Ctrl+C"));
                    menu.Items.Add(Item("贴到桌面", () => PinItemToDesktop(hit, 0), "T"));
                    menu.Items.Add(new Separator());

                    var sizeMenu = new MenuItem { Header = "字号大小" };
                    foreach (double fs in new[] { 12.0, 14.0, 16.0, 20.0, 24.0, 32.0, 42.0, 56.0 })
                    {
                        double sz = fs;
                        var mi = new MenuItem { Header = $"{(int)sz} px", IsCheckable = true, IsChecked = Math.Abs(hit.FontSize - sz) < 0.5 };
                        mi.Click += (_, _) => SetNoteFontSize(hit, sz);
                        sizeMenu.Items.Add(mi);
                    }
                    menu.Items.Add(sizeMenu);

                    var tcMenu = new MenuItem { Header = "文字颜色" };
                    foreach (var (cname, chex) in new[]
                    {
                        ("默认", ""), ("纯白", "#FFFFFF"), ("深灰", "#242830"),
                        ("科技蓝", "#58A6FF"), ("琥珀黄", "#FFD452"), ("珊瑚红", "#FF6B6B"),
                        ("翡翠绿", "#4CD97B"), ("紫罗兰", "#C08CFF")
                    })
                    {
                        string hx = chex;
                        var mi = new MenuItem
                        {
                            Header = cname,
                            IsCheckable = true,
                            IsChecked = string.Equals(hit.TextColorHex ?? "", hx, StringComparison.OrdinalIgnoreCase)
                        };
                        mi.Click += (_, _) => SetNoteTextColor(hit, hx);
                        tcMenu.Items.Add(mi);
                    }
                    menu.Items.Add(tcMenu);

                    var targetNotes = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Note).ToList();
                    if (targetNotes.Count == 0) targetNotes.Add(hit);

                    var miCenter = new MenuItem { Header = "文字居中", IsCheckable = true, IsChecked = hit.TextCentered };
                    miCenter.Click += (_, _) => SetNotesCentered(targetNotes, !hit.TextCentered);
                    menu.Items.Add(miCenter);

                    var miAutoFit = new MenuItem { Header = "自适应文字大小", IsCheckable = true, IsChecked = hit.AutoFitSize };
                    miAutoFit.Click += (_, _) => SetNotesAutoFit(targetNotes, !hit.AutoFitSize);
                    menu.Items.Add(miAutoFit);

                    menu.Items.Add(Item(hit.DarkTheme ? "切换亮色便签" : "切换深色便签", () => { PushUndo(); hit.DarkTheme = !hit.DarkTheme; MarkDirty(); UpdateNoteBar(); Surface.InvalidateVisual(); }));

                    if (!string.IsNullOrEmpty(hit.BoundParentId))
                    {
                        var parent = _doc.Items.FirstOrDefault(p => p.Id == hit.BoundParentId);
                        if (parent != null)
                            menu.Items.Add(Item("选中绑定的素材", () => { Surface.SetSelection(new HashSet<string> { parent.Id }); UpdateVideoScrubber(); }));
                        menu.Items.Add(Item("解除与素材绑定", () => UnbindNote(hit)));
                    }
                    menu.Items.Add(new Separator());
                }
                else
                {
                    if (hit.Type == BoardItemType.Color)
                        menu.Items.Add(Item("复制色值", () => CopyItemToClipboard(hit), "Ctrl+C"));

                    var existingNotes = _doc.Items.Where(n => n.Type == BoardItemType.Note && n.BoundParentId == hit.Id).ToList();
                    if (existingNotes.Count == 0)
                    {
                        menu.Items.Add(Item("创建头顶便签（绑定文字）", () => CreateHeadNoteFor(hit)));
                    }
                    else
                    {
                        menu.Items.Add(Item("编辑头顶便签...", () => OpenNoteEditor(existingNotes[0])));
                        menu.Items.Add(Item("选中头顶便签", () => { Surface.SetSelection(new HashSet<string> { existingNotes[0].Id }); UpdateVideoScrubber(); }));
                        menu.Items.Add(Item("解除头顶便签绑定", () =>
                        {
                            PushUndo();
                            foreach (var bn in existingNotes) bn.BoundParentId = string.Empty;
                            MarkDirty();
                            UpdateNoteBar();
                            Surface.InvalidateVisual();
                            ShowToast("已解除便签绑定");
                        }));
                    }

                    menu.Items.Add(Item(string.IsNullOrWhiteSpace(hit.Caption) ? "添加简短描述标签..." : "编辑简短描述标签...", () => OpenCaptionEditor(hit), "F2"));
                    if (!string.IsNullOrWhiteSpace(hit.Caption))
                    {
                        menu.Items.Add(Item("复制文字描述", () =>
                        {
                            ScreenCaptureService.CopyTextToClipboard(hit.Caption);
                            ShowToast("已复制文字描述");
                        }));
                        menu.Items.Add(Item("清除文字描述", () =>
                        {
                            PushUndo();
                            hit.Caption = string.Empty;
                            MarkDirty();
                            Surface.InvalidateVisual();
                        }));
                    }
                    menu.Items.Add(Item(Surface.SelectedIds.Count > 1 ? $"贴到桌面 ({Surface.SelectedIds.Count} 项)" : "贴到桌面", PinSelectedToDesktop, "T"));
                    menu.Items.Add(new Separator());
                }

                menu.Items.Add(Item("将选中项打组", GroupSelectedItems, "Ctrl+G"));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("灰度查看 (明暗对比)", ToggleGrayscaleSelected, "G"));
                menu.Items.Add(Item("水平翻转", () => FlipSelected(true), "H"));
                menu.Items.Add(Item("垂直翻转", () => FlipSelected(false), "V"));
                menu.Items.Add(Item("向左旋转 90°", () => RotateSelected(-90), "["));
                menu.Items.Add(Item("向右旋转 90°", () => RotateSelected(90), "]"));

                var opMenu = new MenuItem { Header = "不透明度" };
                foreach (double o in new[] { 1.0, 0.85, 0.7, 0.5, 0.3 })
                {
                    double ov = o;
                    opMenu.Items.Add(Item($"{(int)(ov * 100)}%", () => SetOpacitySelected(ov)));
                }
                menu.Items.Add(opMenu);

                var zMenu = new MenuItem { Header = "排列层级" };
                zMenu.Items.Add(Item("置于顶层", BringSelectedToFront));
                zMenu.Items.Add(Item("置于底层", SendSelectedToBack));
                menu.Items.Add(zMenu);

                if (Surface.SelectedIds.Count >= 2)
                {
                    var alignMenu = new MenuItem { Header = "对齐选中项" };
                    alignMenu.Items.Add(Item("左对齐", () => AlignSelected("Left")));
                    alignMenu.Items.Add(Item("右对齐", () => AlignSelected("Right")));
                    alignMenu.Items.Add(Item("顶对齐", () => AlignSelected("Top")));
                    alignMenu.Items.Add(Item("底对齐", () => AlignSelected("Bottom")));
                    alignMenu.Items.Add(Item("水平居中", () => AlignSelected("CenterX")));
                    alignMenu.Items.Add(Item("垂直居中", () => AlignSelected("CenterY")));
                    menu.Items.Add(alignMenu);
                }

                menu.Items.Add(Item(hit.Locked ? "解锁" : "锁定位置", ToggleLockSelected, "L"));
                menu.Items.Add(new Separator());

                if (!string.IsNullOrEmpty(hit.File))
                {
                    string full = BoardStorageService.ResolveItemPath(_projectDir, hit);
                    menu.Items.Add(Item("在资源管理器中定位", () =>
                    {
                        if (File.Exists(full))
                            Process.Start("explorer.exe", $"/select,\"{full}\"");
                    }));
                    menu.Items.Add(Item("复制图像/文件到剪贴板", () => CopyItemToClipboard(hit), hit.Type == BoardItemType.Image ? "Ctrl+C" : null));
                }
                menu.Items.Add(Item("从画布移除", () => RemoveSelected(deleteFiles: false), "Delete"));
                if (!string.IsNullOrEmpty(hit.File) && !hit.Missing)
                    menu.Items.Add(Item("移除并删除源文件...", () => RemoveSelected(deleteFiles: true)));
            }
        }
        else
        {
            menu.Items.Add(Item("粘贴剪贴板内容", () => PasteFromClipboard("ContextMenu"), "Ctrl+V"));
            menu.Items.Add(Item("导入图片 / GIF / 视频...", () => ImportFilesAt(worldPt)));
            menu.Items.Add(Item("新建文字便签", () => CreateNoteAt(worldPt)));
            menu.Items.Add(Item("新建分组框", () => CreateGroupAt(worldPt)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("自动排列全部素材", () => { PushUndo(); BoardStorageService.AutoPackLayout(_doc.Items); FitAll(); MarkDirty(); }));
            menu.Items.Add(Item("适配全部内容", FitAll, "F"));
            menu.Items.Add(Item(_doc.Camera.ShowGrid ? "隐藏背景网格点" : "显示背景网格点", () => { _doc.Camera.ShowGrid = !_doc.Camera.ShowGrid; MarkDirty(); Surface.InvalidateVisual(); }));

            var bgMenu = new MenuItem { Header = "画布背景色" };
            foreach (var (label, hex) in new[] { ("深灰（PureRef 默认）", "#23252A"), ("纯黑", "#141518"), ("中性灰", "#3E424B"), ("浅灰", "#E6EAF2") })
            {
                bgMenu.Items.Add(Item(label, () => { _doc.Camera.BackgroundHex = hex; MarkDirty(); Surface.InvalidateVisual(); }));
            }
            menu.Items.Add(bgMenu);
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("刷新目录检测新增文件", () => SyncFolderChanges(isManualRefresh: true)));
            menu.Items.Add(Item("清理未引用文件...", CleanupUnreferencedInteractive));
            menu.Items.Add(Item("将当前画布另存为新文件夹...", SaveAsNewFolderInteractive));
            menu.Items.Add(Item("打开工程文件夹", () => Process.Start("explorer.exe", _projectDir)));
        }

        menu.PlacementTarget = Surface;
        menu.IsOpen = true;
    }

    // ─── Board Actions ────────────────────────────────────────────────────────
    private void ToggleGrayscaleSelected()
    {
        if (Surface.SelectedIds.Count == 0) return;
        PushUndo();
        foreach (var it in _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id) && i.Type != BoardItemType.Group))
            it.Grayscale = !it.Grayscale;
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void ToggleLockSelected()
    {
        if (Surface.SelectedIds.Count == 0) return;
        PushUndo();
        foreach (var it in _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)))
            it.Locked = !it.Locked;
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void FlipSelected(bool horizontal)
    {
        if (Surface.SelectedIds.Count == 0) return;
        PushUndo();
        foreach (var it in _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id) && !i.Locked && i.Type != BoardItemType.Group))
        {
            if (horizontal) it.FlipX = !it.FlipX;
            else it.FlipY = !it.FlipY;
        }
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void RotateSelected(double delta)
    {
        if (Surface.SelectedIds.Count == 0) return;
        PushUndo();
        foreach (var it in _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id) && !i.Locked && i.Type != BoardItemType.Group))
            it.Rotation = (it.Rotation + delta) % 360;
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void CreateGroupAt(Point worldPt, string title = "新分组")
    {
        PushUndo();
        var group = new BoardItem
        {
            Type = BoardItemType.Group,
            Text = title,
            ColorHex = "#3A8DFF",
            X = worldPt.X,
            Y = worldPt.Y,
            Width = 420,
            Height = 300,
            ZIndex = _doc.Items.Count == 0 ? 0 : _doc.Items.Min(i => i.ZIndex) - 1
        };
        _doc.Items.Add(group);
        BoardStorageService.NormalizeZIndices(_doc);
        Surface.SetSelection(new HashSet<string> { group.Id });
        MarkDirty();
        UpdateStatusText();
        Surface.InvalidateVisual();
        OpenGroupTitleEditor(group);
    }

    private void GroupSelectedItems()
    {
        var members = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id) && i.Type != BoardItemType.Group).ToList();
        if (members.Count == 0)
        {
            var center = Surface.ScreenToWorld(new Point(Surface.ActualWidth * 0.5, Surface.ActualHeight * 0.5));
            CreateGroupAt(new Point(center.X - 210, center.Y - 150));
            return;
        }

        var bounds = BoardStorageService.ComputeCombinedBounds(members);
        if (bounds.IsEmpty) return;

        bool hasCaption = members.Any(i => i.Type != BoardItemType.Note && !string.IsNullOrWhiteSpace(i.Caption));
        double padSide = 26;
        double padTop = hasCaption ? 56 : 28;
        double padBottom = 26;

        PushUndo();
        var group = new BoardItem
        {
            Type = BoardItemType.Group,
            Text = "新分组",
            ColorHex = "#3A8DFF",
            X = bounds.X - padSide,
            Y = bounds.Y - padTop,
            Width = bounds.Width + padSide * 2,
            Height = bounds.Height + padTop + padBottom,
            ZIndex = _doc.Items.Count == 0 ? 0 : _doc.Items.Min(i => i.ZIndex) - 1
        };
        _doc.Items.Add(group);
        BoardStorageService.NormalizeZIndices(_doc);
        Surface.SetSelection(new HashSet<string> { group.Id });
        MarkDirty();
        UpdateStatusText();
        Surface.InvalidateVisual();
        OpenGroupTitleEditor(group);
    }

    private void UngroupSelected()
    {
        var groups = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Group).ToList();
        if (groups.Count == 0) return;

        PushUndo();
        foreach (var g in groups) _doc.Items.Remove(g);
        Surface.SetSelection(new HashSet<string>());
        MarkDirty();
        UpdateStatusText();
        Surface.InvalidateVisual();
        ShowToast($"已解散 {groups.Count} 个分组（素材已保留）");
    }

    private void FitGroupToEnclosed(BoardItem group)
    {
        var gb = group.GetWorldBounds();
        var enclosed = _doc.Items.Where(i => i.Type != BoardItemType.Group && gb.Contains(i.GetCenter())).ToList();
        if (enclosed.Count == 0) { ShowToast("分组内暂无素材"); return; }

        var bounds = BoardStorageService.ComputeCombinedBounds(enclosed);
        bool hasCaption = enclosed.Any(i => i.Type != BoardItemType.Note && !string.IsNullOrWhiteSpace(i.Caption));
        double padSide = 26;
        double padTop = hasCaption ? 56 : 28;
        double padBottom = 26;

        PushUndo();
        group.X = bounds.X - padSide;
        group.Y = bounds.Y - padTop;
        group.Width = bounds.Width + padSide * 2;
        group.Height = bounds.Height + padTop + padBottom;
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void RemoveGroupWithContents(BoardItem group)
    {
        var gb = group.GetWorldBounds();
        var enclosed = _doc.Items.Where(i => i.Type != BoardItemType.Group && gb.Contains(i.GetCenter())).ToList();
        if (enclosed.Count > 0 &&
            MessageBox.Show(this, $"确定移除分组「{group.Text}」及内部的 {enclosed.Count} 项素材吗？（不删除磁盘文件）", "删除分组", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        PushUndo();
        var removedFiles = new List<string>();
        foreach (var it in enclosed)
        {
            _media?.RemoveItem(it.Id);
            _thumbs?.InvalidateItem(it.Id);
            _doc.Items.Remove(it);
            if (!string.IsNullOrEmpty(it.File))
            {
                AddIgnoredFile(it.File);
                removedFiles.Add(it.File);
            }
        }
        _doc.Items.Remove(group);
        Surface.SetSelection(new HashSet<string>());
        MarkDirty();
        UpdateStatusText();
        Surface.InvalidateVisual();
        DiagnosticLog.Info("Board", $"RemoveGroupWithContents group='{group.Text}' removed={enclosed.Count} files=[{string.Join(", ", removedFiles.Take(10))}] ignoredTotal={_doc.IgnoredFiles.Count}");
    }

    private void SetOpacitySelected(double opacity)
    {
        PushUndo();
        foreach (var it in _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)))
            it.Opacity = opacity;
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void BringSelectedToFront()
    {
        PushUndo();
        int next = BoardStorageService.NextZIndex(_doc);
        foreach (var it in _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).OrderBy(i => i.ZIndex))
            it.ZIndex = next++;
        BoardStorageService.NormalizeZIndices(_doc);
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void SendSelectedToBack()
    {
        PushUndo();
        int z = -Surface.SelectedIds.Count;
        foreach (var it in _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).OrderBy(i => i.ZIndex))
            it.ZIndex = z++;
        BoardStorageService.NormalizeZIndices(_doc);
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void AlignSelected(string mode)
    {
        var list = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).ToList();
        if (list.Count < 2) return;
        PushUndo();
        BoardStorageService.AlignItems(list, mode);
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void RemoveSelected(bool deleteFiles)
    {
        var targets = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).ToList();
        if (targets.Count == 0) return;

        if (deleteFiles && MessageBox.Show(this, $"确定移除选中的 {targets.Count} 项并删除磁盘上的源文件吗？此操作不可撤销。", "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        PushUndo();
        var removedIds = new HashSet<string>(targets.Select(t => t.Id));
        var removedFiles = new List<string>();
        foreach (var it in targets)
        {
            _media?.RemoveItem(it.Id);
            _thumbs?.InvalidateItem(it.Id);
            _doc.Items.Remove(it);
            if (!string.IsNullOrEmpty(it.File))
            {
                removedFiles.Add(it.File);
                if (deleteFiles)
                {
                    RemoveIgnoredFile(it.File);
                    string full = BoardStorageService.ResolveItemPath(_projectDir, it);
                    try { if (File.Exists(full)) File.Delete(full); } catch { }
                }
                else
                {
                    AddIgnoredFile(it.File);
                }
            }
        }
        // Detach any surviving head-notes whose parent card was deleted
        foreach (var note in _doc.Items.Where(n => n.Type == BoardItemType.Note && removedIds.Contains(n.BoundParentId)))
            note.BoundParentId = string.Empty;

        Surface.SetSelection(new HashSet<string>());
        MarkDirty();
        UpdateStatusText();
        UpdateVideoScrubber();
        Surface.InvalidateVisual();
        if (!deleteFiles && removedFiles.Count > 0)
            ShowToast("已从画布移除（保留源文件，可在 文件 → 清理未引用文件 中整理）");
        DiagnosticLog.Info("Board", $"RemoveSelected deleteFiles={deleteFiles} count={targets.Count} files=[{string.Join(", ", removedFiles.Take(10))}] ignoredTotal={_doc.IgnoredFiles.Count}");
    }

    private void RelinkItem(BoardItem item)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "重新定位素材文件",
            Filter = "媒体文件|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.gif;*.mp4;*.mov;*.wmv;*.mkv;*.avi|所有文件|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            string rel;
            Interlocked.Increment(ref _selfWritingDepth);
            try
            {
                rel = BoardStorageService.ImportFileIntoProject(_projectDir, dlg.FileName);
                MarkSelfWritten(rel);
            }
            finally
            {
                Interlocked.Decrement(ref _selfWritingDepth);
            }
            RemoveIgnoredFile(rel);
            item.File = rel;
            item.Missing = false;
            _thumbs?.InvalidateItem(item.Id);
            _thumbs?.QueueThumbnailLoad(item);
            MarkDirty();
            UpdateStatusText();
            Surface.InvalidateVisual();
        }
    }

    private void CopyNoteText(BoardItem item)
    {
        if (string.IsNullOrEmpty(item.Text))
        {
            ShowToast("便签内容为空");
            return;
        }
        ScreenCaptureService.CopyTextToClipboard(item.Text);
        ShowToast("已复制便签文字");
    }

    private void CopySelectedToClipboard()
    {
        var selected = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).OrderBy(i => i.Y).ThenBy(i => i.X).ToList();
        if (selected.Count == 0) return;

        if (selected.Count == 1)
        {
            var item = selected[0];
            if (item.Type == BoardItemType.Group) return;
            if (item.Type == BoardItemType.Note) { CopyNoteText(item); return; }
            if (item.Type == BoardItemType.Color)
            {
                ScreenCaptureService.CopyTextToClipboard(item.ColorHex);
                ShowToast($"已复制色值：{item.ColorHex}");
                return;
            }
            CopyItemToClipboard(item);
            return;
        }

        // Multi-select: copy combined text when all selected items are text/color, else copy file list
        if (selected.All(i => i.Type is BoardItemType.Note or BoardItemType.Color))
        {
            var combined = string.Join(Environment.NewLine + Environment.NewLine,
                selected.Select(i => i.Type == BoardItemType.Note ? i.Text : i.ColorHex).Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrEmpty(combined))
            {
                ScreenCaptureService.CopyTextToClipboard(combined);
                ShowToast($"已复制 {selected.Count} 项文字到剪贴板");
            }
            return;
        }

        var files = new StringCollection();
        foreach (var it in selected.Where(i => !string.IsNullOrEmpty(i.File)))
        {
            string full = BoardStorageService.ResolveItemPath(_projectDir, it);
            if (File.Exists(full)) files.Add(full);
        }
        if (files.Count > 0)
        {
            Clipboard.SetFileDropList(files);
            ShowToast($"已复制 {files.Count} 个文件到剪贴板");
        }
    }

    private void CopyItemToClipboard(BoardItem item)
    {
        if (item.Type == BoardItemType.Note) { CopyNoteText(item); return; }
        if (item.Type == BoardItemType.Color)
        {
            ScreenCaptureService.CopyTextToClipboard(item.ColorHex);
            ShowToast($"已复制色值：{item.ColorHex}");
            return;
        }
        string full = BoardStorageService.ResolveItemPath(_projectDir, item);
        if (!File.Exists(full)) return;
        if (item.Type == BoardItemType.Image)
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(full);
            bi.EndInit();
            bi.Freeze();
            ScreenCaptureService.CopyBitmapToClipboard(bi);
            ShowToast("已复制图片到剪贴板");
        }
        else
        {
            Clipboard.SetFileDropList(new StringCollection { full });
            ShowToast("已复制文件到剪贴板");
        }
    }

    private void EditCaptionSelected()
    {
        if (Surface.SelectedIds.Count != 1) return;
        var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id));
        if (sel == null) return;
        if (sel.Type == BoardItemType.Group) OpenGroupTitleEditor(sel);
        else if (sel.Type == BoardItemType.Note) OpenNoteEditor(sel);
        else OpenCaptionEditor(sel);
    }

    private void PinSelectedToDesktop()
    {
        var targets = _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).OrderBy(i => i.ZIndex).ToList();
        if (targets.Count == 0) return;

        int pinned = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            if (PinItemToDesktop(targets[i], i))
                pinned++;
        }
        if (pinned > 0)
            ShowToast(pinned == 1 ? "已贴到桌面（右键贴图可复制/关闭）" : $"已贴出 {pinned} 项到桌面");
    }

    private bool PinItemToDesktop(BoardItem item, int cascadeIndex)
    {
        int offset = cascadeIndex * 28;
        try
        {
            var cfg = _configService.Config;
            if (item.Type == BoardItemType.Group) return false;
            if (item.Type == BoardItemType.Note)
            {
                if (string.IsNullOrWhiteSpace(item.Text)) return false;
                var card = ImageProcessor.RenderTextCard(
                    item.Text, cfg.PinTextCardFontFamily, Math.Clamp(item.FontSize, 12, 36), item.DarkTheme);
                App.CurrentApp.PinManager.PinImageAtCursor(card, "便签贴图", textContent: item.Text, offsetX: offset, offsetY: offset);
                return true;
            }
            if (item.Type == BoardItemType.Color)
            {
                var c = ColorHelper.ParseHexOrDefault(item.ColorHex, Color.FromRgb(32, 160, 255));
                var card = ImageProcessor.RenderColorCard(c);
                App.CurrentApp.PinManager.PinImageAtCursor(card, item.ColorHex, textContent: item.ColorHex, offsetX: offset, offsetY: offset);
                return true;
            }

            if (item.Missing) return false;

            BitmapSource? bmp = null;
            string title = !string.IsNullOrWhiteSpace(item.Caption)
                ? item.Caption
                : Path.GetFileName(item.File);

            if (item.Type == BoardItemType.Image)
            {
                string full = BoardStorageService.ResolveItemPath(_projectDir, item);
                if (!File.Exists(full)) return false;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(full);
                bi.EndInit();
                bi.Freeze();
                bmp = bi;
            }
            else
            {
                bmp = _media?.GetActiveFrame(item.Id)
                      ?? _thumbs?.GetBestImage(item, Math.Max(item.NaturalWidth, item.NaturalHeight), out _);
            }

            if (bmp == null) return false;

            if (item.Grayscale && _thumbs != null)
                bmp = _thumbs.GetGrayscale(bmp);
            bmp = ImageProcessor.RotateFlip(bmp, (int)Math.Round(item.Rotation), item.FlipX, item.FlipY);
            if (!bmp.IsFrozen) bmp.Freeze();

            string? textPayload = string.IsNullOrWhiteSpace(item.Caption) ? null : item.Caption;
            App.CurrentApp.PinManager.PinImageAtCursor(bmp, title, textContent: textPayload, offsetX: offset, offsetY: offset);
            return true;
        }
        catch (Exception ex)
        {
            ShowToast($"贴到桌面失败：{ex.Message}");
            return false;
        }
    }

    private void PasteFromClipboard(string source = "unknown")
    {
        uint seq = Win32.GetClipboardSequenceNumber();
        long now = Environment.TickCount64;
        long elapsed = _lastPasteDoneTick == 0 ? -1 : now - _lastPasteDoneTick;
        if (_isPasting)
        {
            DiagnosticLog.Info("Paste", $"blocked re-entrancy source={source} seq={seq}");
            return;
        }
        // Suppress key-bounce / queued burst pastes of the exact same clipboard snapshot
        if (seq != 0 && seq == _lastPasteSeq && elapsed >= 0 && elapsed < PasteDuplicateCooldownMs)
        {
            DiagnosticLog.Info("Paste", $"blocked cooldown source={source} seq={seq} elapsedMs={elapsed}");
            return;
        }

        _isPasting = true;
        bool pasted = false;
        int before = _doc.Items.Count;
        try
        {
            bool hasDrop = Clipboard.ContainsFileDropList();
            bool hasImg = Clipboard.ContainsImage();
            bool hasText = Clipboard.ContainsText();
            DiagnosticLog.Info("Paste", $"start source={source} seq={seq} lastSeq={_lastPasteSeq} elapsedMs={elapsed} hasDrop={hasDrop} hasImg={hasImg} hasText={hasText} itemsBefore={before}");

            var center = Surface.ScreenToWorld(new Point(Surface.ActualWidth * 0.5, Surface.ActualHeight * 0.5));
            if (hasDrop)
            {
                var rawDrop = Clipboard.GetFileDropList();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var names = new List<string>();
                int idx = 0;
                foreach (string? f in rawDrop)
                {
                    if (string.IsNullOrEmpty(f) || !File.Exists(f)) continue;
                    string full = Path.GetFullPath(f);
                    if (!seen.Add(full)) continue;
                    names.Add(Path.GetFileName(full));
                    AddMediaFile(full, new Point(center.X + idx * 24, center.Y + idx * 24));
                    idx++;
                }
                DiagnosticLog.Info("Paste", $"fileDrop rawCount={rawDrop.Count} uniqueAdded={idx} files=[{string.Join(", ", names.Take(10))}] itemsAfter={_doc.Items.Count}");
                pasted = idx > 0;
                return;
            }
            if (hasImg)
            {
                var img = Clipboard.GetImage();
                if (img != null)
                {
                    var wb = new WriteableBitmap(img);
                    wb.Freeze();
                    AddBitmapFromSnip(wb, "Paste");
                    pasted = true;
                }
                DiagnosticLog.Info("Paste", $"image pasted={pasted} itemsAfter={_doc.Items.Count}");
                return;
            }
            if (hasText)
            {
                string txt = Clipboard.GetText().Trim();
                if (ColorHelper.TryParseColor(txt, out var col))
                {
                    PushUndo();
                    var item = new BoardItem
                    {
                        Type = BoardItemType.Color,
                        ColorHex = ColorHelper.Format(col, ColorFormatMode.Hex),
                        X = center.X - 110,
                        Y = center.Y - 56,
                        Width = 220,
                        Height = 112,
                        ZIndex = BoardStorageService.NextZIndex(_doc)
                    };
                    _doc.Items.Add(item);
                    Surface.SetSelection(new HashSet<string> { item.Id });
                    MarkDirty();
                    UpdateStatusText();
                    Surface.InvalidateVisual();
                    pasted = true;
                    DiagnosticLog.Info("Paste", $"color hex={item.ColorHex} itemsAfter={_doc.Items.Count}");
                    return;
                }
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    CreateNoteAt(new Point(center.X - 140, center.Y - 70), txt);
                    pasted = true;
                    DiagnosticLog.Info("Paste", $"note len={txt.Length} itemsAfter={_doc.Items.Count}");
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("Paste", $"PasteFromClipboard failed source={source} seq={seq}", ex);
            throw;
        }
        finally
        {
            if (pasted)
            {
                _lastPasteSeq = seq;
                _lastPasteDoneTick = Environment.TickCount64;
            }
            _isPasting = false;
        }
    }

    private void OnCanvasDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

        var dropWorld = Surface.ScreenToWorld(e.GetPosition(Surface));
        for (int i = 0; i < files.Length; i++)
            AddMediaFile(files[i], new Point(dropWorld.X + i * 28, dropWorld.Y + i * 28));
    }

    private void CreateNoteAt(Point worldPt, string initialText = "")
    {
        PushUndo();
        var item = new BoardItem
        {
            Type = BoardItemType.Note,
            X = worldPt.X,
            Y = worldPt.Y,
            Width = 280,
            Height = 140,
            Text = initialText,
            DarkTheme = ColorHelper.IsLightColor(ColorHelper.ParseHexOrDefault(_doc.Camera.BackgroundHex, Color.FromRgb(35, 37, 42))) == false,
            ZIndex = BoardStorageService.NextZIndex(_doc)
        };
        _doc.Items.Add(item);
        Surface.SetSelection(new HashSet<string> { item.Id });
        MarkDirty();
        UpdateStatusText();
        Surface.InvalidateVisual();
        if (string.IsNullOrEmpty(initialText))
            OpenNoteEditor(item);
    }

    private void OpenNoteEditor(BoardItem item)
    {
        _editingNote = item;
        _editorMode = EditorMode.Note;
        TxtEditorTitle.Text = "编辑文字便签（Ctrl+Enter 完成）";
        TxtNoteInput.Text = item.Text;
        NoteEditorOverlay.Visibility = Visibility.Visible;
        TxtNoteInput.Focus();
        TxtNoteInput.SelectAll();
    }

    private void OpenCaptionEditor(BoardItem item)
    {
        _editingNote = item;
        _editorMode = EditorMode.Caption;
        TxtEditorTitle.Text = "编辑图片描述（Ctrl+Enter 完成，清空即移除）";
        TxtNoteInput.Text = item.Caption;
        NoteEditorOverlay.Visibility = Visibility.Visible;
        TxtNoteInput.Focus();
        TxtNoteInput.SelectAll();
    }

    private void OpenGroupTitleEditor(BoardItem group)
    {
        _editingNote = group;
        _editorMode = EditorMode.GroupTitle;
        TxtEditorTitle.Text = "编辑分组名称（Enter / Ctrl+Enter 完成）";
        TxtNoteInput.Text = group.Text;
        NoteEditorOverlay.Visibility = Visibility.Visible;
        TxtNoteInput.Focus();
        TxtNoteInput.SelectAll();
    }

    private void NoteSave_Click(object sender, RoutedEventArgs e)
    {
        if (_editingNote != null)
        {
            PushUndo();
            switch (_editorMode)
            {
                case EditorMode.NoteDirectoryTitle:
                    // Caption is serialized and cloned already; notes did not display a media caption.
                    _editingNote.Caption = string.Join(" ", TxtNoteInput.Text.Split(
                        new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();
                    break;
                case EditorMode.Caption:
                    _editingNote.Caption = TxtNoteInput.Text.Trim();
                    break;
                case EditorMode.GroupTitle:
                    string t = TxtNoteInput.Text.Replace("\r", "").Replace("\n", " ").Trim();
                    _editingNote.Text = string.IsNullOrEmpty(t) ? "新分组" : t;
                    break;
                default:
                    _editingNote.Text = TxtNoteInput.Text;
                    if (_editingNote.Type == BoardItemType.Note && _editingNote.AutoFitSize)
                        ApplyNoteAutoFit(_editingNote);
                    break;
            }
            MarkDirty();
            Surface.InvalidateVisual();
        }
        _editingNote = null;
        NoteEditorOverlay.Visibility = Visibility.Collapsed;
        Surface.Focus();
    }

    private void NoteCancel_Click(object sender, RoutedEventArgs e)
    {
        _editingNote = null;
        NoteEditorOverlay.Visibility = Visibility.Collapsed;
        Surface.Focus();
    }

    private void NoteInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; NoteCancel_Click(sender, e); }
        else if (e.Key == Key.Enter && (_editorMode is EditorMode.GroupTitle or EditorMode.NoteDirectoryTitle || (Keyboard.Modifiers & ModifierKeys.Control) != 0))
        {
            e.Handled = true;
            NoteSave_Click(sender, e);
        }
    }

    private void FitSelectedOrAll()
    {
        var targets = Surface.SelectedIds.Count > 0
            ? _doc.Items.Where(i => Surface.SelectedIds.Contains(i.Id)).ToList()
            : _doc.Items;
        var bounds = BoardStorageService.ComputeCombinedBounds(targets);
        if (bounds.IsEmpty) return;
        FitBounds(bounds);
    }

    private void FitAll()
    {
        var bounds = BoardStorageService.ComputeCombinedBounds(_doc.Items);
        if (bounds.IsEmpty) return;
        FitBounds(bounds);
    }

    private void FitBounds(Rect bounds)
    {
        double vw = Math.Max(100, Surface.ActualWidth);
        double vh = Math.Max(100, Surface.ActualHeight);
        double pad = 48;
        double zx = (vw - pad * 2) / Math.Max(1, bounds.Width);
        double zy = (vh - pad * 2) / Math.Max(1, bounds.Height);
        double z = Math.Clamp(Math.Min(zx, zy), 0.05, 4.0);
        _doc.Camera.Zoom = z;
        _doc.Camera.PanX = vw * 0.5 - (bounds.X + bounds.Width * 0.5) * z;
        _doc.Camera.PanY = vh * 0.5 - (bounds.Y + bounds.Height * 0.5) * z;
        Surface.SyncMediaVisibility();
        Surface.InvalidateVisual();
        MarkDirty();
    }

    private void CenterCameraOn(Rect bounds)
    {
        double vw = Math.Max(100, Surface.ActualWidth);
        double vh = Math.Max(100, Surface.ActualHeight);
        double z = _doc.Camera.Zoom;
        _doc.Camera.PanX = vw * 0.5 - (bounds.X + bounds.Width * 0.5) * z;
        _doc.Camera.PanY = vh * 0.5 - (bounds.Y + bounds.Height * 0.5) * z;
        Surface.SyncMediaVisibility();
        Surface.InvalidateVisual();
    }

    // ─── Undo / Redo ──────────────────────────────────────────────────────────
    private void PushUndo()
    {
        _undoStack.Push(_doc.SnapshotLayout());
        _redoStack.Clear();
        if (_undoStack.Count > 50)
        {
            var arr = _undoStack.ToArray();
            _undoStack.Clear();
            for (int i = 49; i >= 0; i--) _undoStack.Push(arr[i]);
        }
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        var beforeFiles = new HashSet<string>(
            _doc.Items.Where(i => !string.IsNullOrEmpty(i.File)).Select(i => BoardStorageService.NormalizeRelative(i.File)),
            StringComparer.OrdinalIgnoreCase);
        int before = _doc.Items.Count;

        _redoStack.Push(_doc.SnapshotLayout());
        _doc = _undoStack.Pop();

        var afterFiles = new HashSet<string>(
            _doc.Items.Where(i => !string.IsNullOrEmpty(i.File)).Select(i => BoardStorageService.NormalizeRelative(i.File)),
            StringComparer.OrdinalIgnoreCase);
        foreach (string f in beforeFiles)
            if (!afterFiles.Contains(f)) _sessionIgnoredFiles.Add(f);
        foreach (string f in afterFiles)
            _sessionIgnoredFiles.Remove(f);

        RebindAfterHistory();
        DiagnosticLog.Info("Board", $"Undo items={before}->{_doc.Items.Count} sessionIgnored={_sessionIgnoredFiles.Count}");
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        int before = _doc.Items.Count;
        _undoStack.Push(_doc.SnapshotLayout());
        _doc = _redoStack.Pop();

        foreach (var it in _doc.Items)
            if (!string.IsNullOrEmpty(it.File))
                _sessionIgnoredFiles.Remove(BoardStorageService.NormalizeRelative(it.File));

        RebindAfterHistory();
        DiagnosticLog.Info("Board", $"Redo items={before}->{_doc.Items.Count} sessionIgnored={_sessionIgnoredFiles.Count}");
    }

    private void RebindAfterHistory()
    {
        BoardStorageService.RefreshMissingFlags(_projectDir, _doc);
        Surface.Bind(_doc, _thumbs, _media);
        Surface.SyncMediaVisibility();
        MarkDirty();
        UpdateStatusText();
    }

    // ─── Video Scrubber & Note Quick Format Bar ──────────────────────────────
    private void UpdateVideoScrubber()
    {
        UpdateNoteBar();
        if (Surface.SelectedIds.Count == 1)
        {
            var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id));
            if (sel?.Type == BoardItemType.Video && !sel.Missing && _media != null)
            {
                var (isPlaying, pos, dur) = _media.GetVideoState(sel.Id);
                double total = dur > 0 ? dur : Math.Max(0.1, sel.DurationSeconds);
                VideoBar.Visibility = Visibility.Visible;
                BtnVidPlay.Content = sel.AutoPlay && isPlaying ? "❚❚" : "▶";
                BtnVidSpeed.Content = $"{sel.PlaybackRate:0.0}×";
                if (!_draggingVideoSlider)
                {
                    VidSlider.Maximum = Math.Max(0.1, total);
                    VidSlider.Value = Math.Clamp(pos, 0, VidSlider.Maximum);
                }
                TxtVidTime.Text = $"{TimeSpan.FromSeconds(pos):mm\\:ss} / {TimeSpan.FromSeconds(total):mm\\:ss}";
                return;
            }
        }
        VideoBar.Visibility = Visibility.Collapsed;
    }

    private void UpdateNoteBar()
    {
        if (Surface.SelectedIds.Count == 1)
        {
            var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id));
            if (sel?.Type == BoardItemType.Note)
            {
                NoteBar.Visibility = Visibility.Visible;
                _updatingNoteBar = true;
                try
                {
                    ComboBoxItem? match = null;
                    double bestDiff = double.MaxValue;
                    foreach (var obj in CmbNoteSize.Items)
                    {
                        if (obj is ComboBoxItem cbi && double.TryParse(cbi.Tag?.ToString(), out double sz))
                        {
                            double d = Math.Abs(sz - sel.FontSize);
                            if (d < bestDiff) { bestDiff = d; match = cbi; }
                        }
                    }
                    CmbNoteSize.SelectedItem = match;
                    BtnNoteCenter.IsChecked = sel.TextCentered;
                    BtnNoteAutoFit.IsChecked = sel.AutoFitSize;
                    BtnNoteTheme.Content = sel.DarkTheme ? "暗底" : "亮底";
                    BtnNoteUnbind.Visibility = !string.IsNullOrEmpty(sel.BoundParentId) && _doc.Items.Any(p => p.Id == sel.BoundParentId)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
                finally { _updatingNoteBar = false; }
                return;
            }
        }
        NoteBar.Visibility = Visibility.Collapsed;
    }

    private void CreateHeadNoteFor(BoardItem parent)
    {
        PushUndo();
        double noteW = Math.Max(200, parent.Width);
        double noteH = 74;
        var rad = parent.Rotation * Math.PI / 180.0;
        double aabbHH = Math.Abs(parent.Width * 0.5 * Math.Sin(rad)) + Math.Abs(parent.Height * 0.5 * Math.Cos(rad));
        var center = parent.GetCenter();
        double topY = center.Y - aabbHH;

        var note = new BoardItem
        {
            Type = BoardItemType.Note,
            BoundParentId = parent.Id,
            X = center.X - noteW * 0.5,
            Y = topY - noteH - 12,
            Width = noteW,
            Height = noteH,
            FontSize = 15,
            DarkTheme = !ColorHelper.IsLightColor(ColorHelper.ParseHexOrDefault(_doc.Camera.BackgroundHex, Color.FromRgb(35, 37, 42))),
            Text = string.Empty,
            ZIndex = BoardStorageService.NextZIndex(_doc)
        };
        _doc.Items.Add(note);
        Surface.SetSelection(new HashSet<string> { note.Id });
        MarkDirty();
        UpdateStatusText();
        UpdateVideoScrubber();
        Surface.InvalidateVisual();
        OpenNoteEditor(note);
    }

    private void SetNoteFontSize(BoardItem note, double size)
    {
        PushUndo();
        note.FontSize = Math.Clamp(size, 10, 72);
        if (note.AutoFitSize) ApplyNoteAutoFit(note);
        MarkDirty();
        UpdateNoteBar();
        Surface.InvalidateVisual();
    }

    private void ApplyNoteAutoFit(BoardItem note)
    {
        bool isBound = !string.IsNullOrEmpty(note.BoundParentId) && _doc.Items.Any(p => p.Id == note.BoundParentId);
        var size = Controls.BoardCanvasSurface.MeasureNoteAutoSize(note, isBound);
        double oldCenterX = note.X + note.Width * 0.5;
        double oldBottom = note.Y + note.Height;
        note.Width = size.Width;
        note.Height = size.Height;
        if (isBound)
        {
            // Keep bound head-notes centered horizontally and anchored flush above their parent card
            note.X = oldCenterX - size.Width * 0.5;
            note.Y = oldBottom - size.Height;
        }
        else if (note.TextCentered)
        {
            note.X = oldCenterX - size.Width * 0.5;
        }
    }

    private void BindNotesToTarget(IReadOnlyList<BoardItem> notes, BoardItem target)
    {
        PushUndo();
        foreach (var note in notes)
        {
            note.BoundParentId = target.Id;
            if (note.AutoFitSize) ApplyNoteAutoFit(note);
        }
        MarkDirty();
        UpdateNoteBar();
        Surface.InvalidateVisual();
        ShowToast(notes.Count == 1 ? "已将便签绑定到此素材" : $"已将 {notes.Count} 个便签绑定到此素材");
    }

    private void SetNotesCentered(IReadOnlyList<BoardItem> notes, bool centered)
    {
        PushUndo();
        foreach (var n in notes) n.TextCentered = centered;
        MarkDirty();
        UpdateNoteBar();
        Surface.InvalidateVisual();
    }

    private void SetNotesAutoFit(IReadOnlyList<BoardItem> notes, bool autoFit)
    {
        PushUndo();
        foreach (var n in notes)
        {
            n.AutoFitSize = autoFit;
            if (autoFit) ApplyNoteAutoFit(n);
        }
        MarkDirty();
        UpdateNoteBar();
        Surface.InvalidateVisual();
    }

    private void NoteCenterToggle_Click(object sender, RoutedEventArgs e)
    {
        var n = GetSelectedSingleNote();
        if (n != null) SetNotesCentered(new[] { n }, BtnNoteCenter.IsChecked == true);
    }

    private void NoteAutoFitToggle_Click(object sender, RoutedEventArgs e)
    {
        var n = GetSelectedSingleNote();
        if (n != null) SetNotesAutoFit(new[] { n }, BtnNoteAutoFit.IsChecked == true);
    }

    private void SetNoteTextColor(BoardItem note, string hex)
    {
        PushUndo();
        note.TextColorHex = hex;
        MarkDirty();
        Surface.InvalidateVisual();
    }

    private void UnbindNote(BoardItem note)
    {
        PushUndo();
        note.BoundParentId = string.Empty;
        MarkDirty();
        UpdateNoteBar();
        Surface.InvalidateVisual();
        ShowToast("已解除与素材的绑定");
    }

    private BoardItem? GetSelectedSingleNote() =>
        Surface.SelectedIds.Count == 1
            ? _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Note)
            : null;

    private void NoteFontDec_Click(object sender, RoutedEventArgs e)
    {
        var n = GetSelectedSingleNote();
        if (n != null) SetNoteFontSize(n, Math.Max(10, n.FontSize - 2));
    }

    private void NoteFontInc_Click(object sender, RoutedEventArgs e)
    {
        var n = GetSelectedSingleNote();
        if (n != null) SetNoteFontSize(n, Math.Min(72, n.FontSize + 2));
    }

    private void NoteFontCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingNoteBar) return;
        var n = GetSelectedSingleNote();
        if (n != null && CmbNoteSize.SelectedItem is ComboBoxItem cbi && double.TryParse(cbi.Tag?.ToString(), out double sz))
            SetNoteFontSize(n, sz);
    }

    private void NoteColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        var n = GetSelectedSingleNote();
        if (n != null && sender is FrameworkElement fe)
            SetNoteTextColor(n, fe.Tag as string ?? string.Empty);
    }

    private void NoteThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        var n = GetSelectedSingleNote();
        if (n == null) return;
        PushUndo();
        n.DarkTheme = !n.DarkTheme;
        MarkDirty();
        UpdateNoteBar();
        Surface.InvalidateVisual();
    }

    private void NoteUnbind_Click(object sender, RoutedEventArgs e)
    {
        var n = GetSelectedSingleNote();
        if (n != null) UnbindNote(n);
    }

    private void VidPlayPause_Click(object sender, RoutedEventArgs e)
    {
        var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Video);
        if (sel != null)
        {
            _media?.TogglePlayPause(sel);
            MarkDirty();
            UpdateVideoScrubber();
            Surface.InvalidateVisual();
        }
    }

    private void VidSpeed_Click(object sender, RoutedEventArgs e)
    {
        var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Video);
        if (sel == null) return;
        double[] speeds = { 0.5, 1.0, 1.5, 2.0 };
        int idx = Array.FindIndex(speeds, s => Math.Abs(s - sel.PlaybackRate) < 0.05);
        sel.PlaybackRate = speeds[(idx + 1) % speeds.Length];
        _media?.UpdateVideoOptions(sel);
        MarkDirty();
        UpdateVideoScrubber();
    }

    private void VidSlider_DragStart(object sender, MouseButtonEventArgs e) => _draggingVideoSlider = true;
    private void VidSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _draggingVideoSlider = false;
        var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Video);
        if (sel != null) _media?.SeekVideo(sel, VidSlider.Value);
    }

    private void VidSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_draggingVideoSlider)
        {
            var sel = _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Video);
            if (sel != null) _media?.SeekVideo(sel, e.NewValue);
        }
    }

    // ─── Classic Title Bar Menus ──────────────────────────────────────────────
    private void FileMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MiFile)) return;
        MiRecentProjects.Items.Clear();
        var list = _configService.Config.RecentBoardFolders.Where(Directory.Exists).ToList();
        MiRecentProjects.IsEnabled = list.Count > 0;
        foreach (string dir in list)
        {
            string d = dir;
            var mi = new MenuItem { Header = $"{new DirectoryInfo(d).Name}  —  {d}" };
            mi.Click += (_, _) => LoadProject(d);
            MiRecentProjects.Items.Add(mi);
        }
    }

    private void EditMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MiEdit)) return;
        int selCount = Surface.SelectedIds.Count;
        bool hasSel = selCount > 0;
        var single = selCount == 1 ? _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id)) : null;
        MiUndo.IsEnabled = _undoStack.Count > 0;
        MiRedo.IsEnabled = _redoStack.Count > 0;
        MiCopy.IsEnabled = hasSel;
        MiEditCaption.IsEnabled = single != null;
        MiCopyCaption.IsEnabled = single != null && !string.IsNullOrWhiteSpace(single.Caption);
        MiPinToDesktop.IsEnabled = _doc.Items.Any(i => Surface.SelectedIds.Contains(i.Id) && i.Type != BoardItemType.Group);
        MiGroupSelected.IsEnabled = _doc.Items.Any(i => Surface.SelectedIds.Contains(i.Id) && i.Type != BoardItemType.Group);
        MiUngroupSelected.IsEnabled = _doc.Items.Any(i => Surface.SelectedIds.Contains(i.Id) && i.Type == BoardItemType.Group);
        MiAlign.IsEnabled = selCount >= 2;
        MiGray.IsEnabled = hasSel;
        MiFlipH.IsEnabled = hasSel;
        MiFlipV.IsEnabled = hasSel;
        MiRotL.IsEnabled = hasSel;
        MiRotR.IsEnabled = hasSel;
        MiLock.IsEnabled = hasSel;
        MiRemove.IsEnabled = hasSel;
    }

    private void ViewMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MiView)) return;
        MiFitSel.IsEnabled = Surface.SelectedIds.Count > 0;
        MiShowGrid.IsChecked = _doc.Camera.ShowGrid;
        string bg = (_doc.Camera.BackgroundHex ?? "#23252A").ToUpperInvariant();
        MiBgDark.IsChecked = bg == "#23252A";
        MiBgBlack.IsChecked = bg == "#141518";
        MiBgMid.IsChecked = bg == "#3E424B";
        MiBgLight.IsChecked = bg == "#E6EAF2";
    }

    private void WindowMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MiWindow)) return;
        MiTopmost.IsChecked = Topmost;
        MiClickThrough.IsChecked = _isClickThrough;
    }

    private void MenuOpenProject_Click(object sender, RoutedEventArgs e) => OpenProjectInteractive();
    private void MenuSave_Click(object sender, RoutedEventArgs e) { SaveNow(); ShowToast("已保存工程"); }
    private void MenuPaste_Click(object sender, RoutedEventArgs e) => PasteFromClipboard("TopMenu");
    private void MenuRefresh_Click(object sender, RoutedEventArgs e) => SyncFolderChanges(isManualRefresh: true);
    private void MenuUndo_Click(object sender, RoutedEventArgs e) => Undo();
    private void MenuRedo_Click(object sender, RoutedEventArgs e) => Redo();
    private void MenuCopy_Click(object sender, RoutedEventArgs e) => CopySelectedToClipboard();
    private void MenuEditCaption_Click(object sender, RoutedEventArgs e) => EditCaptionSelected();
    private void MenuCopyCaption_Click(object sender, RoutedEventArgs e)
    {
        var single = Surface.SelectedIds.Count == 1 ? _doc.Items.FirstOrDefault(i => Surface.SelectedIds.Contains(i.Id)) : null;
        if (single != null && !string.IsNullOrWhiteSpace(single.Caption))
        {
            ScreenCaptureService.CopyTextToClipboard(single.Caption);
            ShowToast("已复制文字描述");
        }
    }
    private void MenuPinToDesktop_Click(object sender, RoutedEventArgs e) => PinSelectedToDesktop();
    private void MenuNewGroup_Click(object sender, RoutedEventArgs e)
    {
        var center = Surface.ScreenToWorld(new Point(Surface.ActualWidth * 0.5, Surface.ActualHeight * 0.5));
        CreateGroupAt(new Point(center.X - 210, center.Y - 150));
    }
    private void MenuGroupSelected_Click(object sender, RoutedEventArgs e) => GroupSelectedItems();
    private void MenuUngroupSelected_Click(object sender, RoutedEventArgs e) => UngroupSelected();
    private void MenuSelectAll_Click(object sender, RoutedEventArgs e) =>
        Surface.SetSelection(new HashSet<string>(_doc.Items.Select(i => i.Id)));
    private void MenuAlign_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string mode)
            AlignSelected(mode);
    }
    private void MenuGray_Click(object sender, RoutedEventArgs e) => ToggleGrayscaleSelected();
    private void MenuFlipH_Click(object sender, RoutedEventArgs e) => FlipSelected(true);
    private void MenuFlipV_Click(object sender, RoutedEventArgs e) => FlipSelected(false);
    private void MenuRotL_Click(object sender, RoutedEventArgs e) => RotateSelected(-90);
    private void MenuRotR_Click(object sender, RoutedEventArgs e) => RotateSelected(90);
    private void MenuLock_Click(object sender, RoutedEventArgs e) => ToggleLockSelected();
    private void MenuRemove_Click(object sender, RoutedEventArgs e) => RemoveSelected(deleteFiles: false);
    private void MenuFitSel_Click(object sender, RoutedEventArgs e) => FitSelectedOrAll();
    private void MenuResetZoom_Click(object sender, RoutedEventArgs e)
    {
        double vw = Math.Max(100, Surface.ActualWidth);
        double vh = Math.Max(100, Surface.ActualHeight);
        var centerWorld = Surface.ScreenToWorld(new Point(vw * 0.5, vh * 0.5));
        _doc.Camera.Zoom = 1.0;
        _doc.Camera.PanX = vw * 0.5 - centerWorld.X;
        _doc.Camera.PanY = vh * 0.5 - centerWorld.Y;
        Surface.SyncMediaVisibility();
        Surface.InvalidateVisual();
        MarkDirty();
    }
    private void MenuToggleGrid_Click(object sender, RoutedEventArgs e)
    {
        _doc.Camera.ShowGrid = !_doc.Camera.ShowGrid;
        MarkDirty();
        Surface.InvalidateVisual();
    }
    private void MenuBgColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string hex)
        {
            _doc.Camera.BackgroundHex = hex;
            MarkDirty();
            Surface.InvalidateVisual();
        }
    }

    private void OpenProjectInteractive()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择或新建参考画布工程文件夹",
            SelectedPath = _projectDir
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            LoadProject(dlg.SelectedPath);
    }

    private void SaveAsFolder_Click(object sender, RoutedEventArgs e) => SaveAsNewFolderInteractive();

    private void SaveAsNewFolderInteractive()
    {
        if (string.IsNullOrEmpty(_projectDir)) return;
        string? parent = Path.GetDirectoryName(_projectDir);
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择或新建目标文件夹（将复制当前画布全部素材与布局）",
            SelectedPath = !string.IsNullOrEmpty(parent) && Directory.Exists(parent) ? parent : _projectDir
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            return;

        string target = dlg.SelectedPath;
        if (string.Equals(Path.GetFullPath(target).TrimEnd('\\'), Path.GetFullPath(_projectDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "请选择一个新的目标文件夹，不能与当前工程目录相同。", "另存为", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string existingManifest = BoardStorageService.GetManifestPath(target);
        if (File.Exists(existingManifest))
        {
            if (MessageBox.Show(this, "目标文件夹中已存在一个参考画布工程，是否覆盖保存？", "覆盖确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        try
        {
            SaveNow();
            int copied = BoardStorageService.SaveAsNewFolder(_projectDir, _doc, target);
            LoadProject(target);
            ShowToast($"已另存为工程「{_doc.Name}」（复制 {copied} 个素材）");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"另存为失败：{ex.Message}", "另存为错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportFiles_Click(object sender, RoutedEventArgs e)
    {
        var center = Surface.ScreenToWorld(new Point(Surface.ActualWidth * 0.5, Surface.ActualHeight * 0.5));
        ImportFilesAt(center);
    }

    private void ImportFilesAt(Point worldPt)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入参考素材",
            Multiselect = true,
            Filter = "所有支持媒体|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.tif;*.tiff;*.gif;*.mp4;*.mov;*.m4v;*.wmv;*.mkv;*.avi|图片|*.png;*.jpg;*.jpeg;*.bmp;*.webp|GIF 动图|*.gif|视频|*.mp4;*.mov;*.m4v;*.wmv;*.mkv;*.avi"
        };
        if (dlg.ShowDialog(this) == true)
        {
            for (int i = 0; i < dlg.FileNames.Length; i++)
                AddMediaFile(dlg.FileNames[i], new Point(worldPt.X + i * 28, worldPt.Y + i * 28));
        }
    }

    private void AddNote_Click(object sender, RoutedEventArgs e)
    {
        var center = Surface.ScreenToWorld(new Point(Surface.ActualWidth * 0.5, Surface.ActualHeight * 0.5));
        CreateNoteAt(new Point(center.X - 140, center.Y - 70));
    }

    private void AutoPack_Click(object sender, RoutedEventArgs e)
    {
        if (_doc.Items.Count == 0) return;
        var groups = _doc.Items.Where(i => i.Type == BoardItemType.Group).ToList();
        var targets = groups.Count == 0
            ? _doc.Items
            : _doc.Items.Where(i => i.Type != BoardItemType.Group && !groups.Any(g => g.GetWorldBounds().Contains(i.GetCenter()))).ToList();
        if (targets.Count == 0) { ShowToast("当前素材均在分组内"); return; }

        PushUndo();
        BoardStorageService.AutoPackLayout(targets);
        FitAll();
        MarkDirty();
        ShowToast(groups.Count == 0 ? "已自动排列素材" : "已自动排列未分组素材");
    }

    private void FitAll_Click(object sender, RoutedEventArgs e) => FitAll();
    private void Topmost_Click(object sender, RoutedEventArgs e)
    {
        Topmost = MiTopmost.IsChecked;
        UpdateStatusText();
    }
    private void ClickThrough_Click(object sender, RoutedEventArgs e) => SetClickThrough(MiClickThrough.IsChecked);
    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_projectDir))
            Process.Start("explorer.exe", _projectDir);
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e) => DiagnosticLog.OpenLogDirectory();

    private void CleanupUnreferenced_Click(object sender, RoutedEventArgs e) => CleanupUnreferencedInteractive();

    private void CleanupUnreferencedInteractive()
    {
        if (string.IsNullOrEmpty(_projectDir)) return;
        SaveNow();
        var unused = BoardStorageService.FindUnreferencedMediaFiles(_projectDir, _doc, _sessionIgnoredFiles);
        DiagnosticLog.Info("Cleanup", $"Scan project='{_projectDir}' unreferencedCount={unused.Count}");
        if (unused.Count == 0)
        {
            MessageBox.Show(this, "当前工程目录很干净，没有发现未引用的素材文件。", "清理未引用文件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new CleanupFilesDialog(unused) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedRelativePaths.Count == 0)
            return;

        var (deleted, freed, failures) = BoardStorageService.CleanUnreferencedFiles(
            _projectDir, _doc, dlg.SelectedRelativePaths, _sessionIgnoredFiles);
        SaveNow();
        DiagnosticLog.Info("Cleanup", $"MovedToRecycleBin deleted={deleted} freedBytes={freed} failures={failures.Count}");

        string msg = $"已将 {deleted} 个未引用文件移入回收站（释放 {CleanupFilesDialog.FormatBytes(freed)}）";
        if (failures.Count > 0)
        {
            MessageBox.Show(this,
                $"{msg}\n\n以下文件清理失败：\n" + string.Join("\n", failures.Take(10)),
                "清理未引用文件",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        else
        {
            ShowToast(msg);
        }
    }

    private void ExportZip_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出参考画布工程包",
            Filter = "ZIP 工程包 (*.zip)|*.zip",
            DefaultExt = ".zip",
            FileName = $"{_doc.Name}.zip"
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                int count = BoardStorageService.ExportToZip(_projectDir, _doc, dlg.FileName);
                ShowToast($"已打包 {count} 个文件至 {Path.GetFileName(dlg.FileName)}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"打包失败：{ex.Message}", "导出错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }
}
