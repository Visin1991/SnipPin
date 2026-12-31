using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using SnipPin.Models;
using SnipPin.Services;
using SnipPin.Windows;
using Application = System.Windows.Application;

namespace SnipPin;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private SnipOverlayWindow? _activeOverlay;
    private SettingsWindow? _settingsWindow;
    private AboutWindow? _aboutWindow;
    private UpdateDialog? _updateDialog;
    private BoardWindow? _boardWindow;
    private bool _checkingUpdates;

    private ScreenRecorderService? _activeRecorder;
    private RecordingBorderWindow? _recordingBorder;
    private RecordingBarWindow? _recordingBar;
    private PreRecordBarWindow? _preRecordBar;
    private CountdownOverlayWindow? _countdownOverlay;
    private System.Threading.CancellationTokenSource? _countdownCts;
    private bool _recordingFinalizing;

    public static App CurrentApp => (App)Current;

    public ConfigService ConfigService { get; private set; } = null!;
    public HistoryService HistoryService { get; private set; } = null!;
    public PinManager PinManager { get; private set; } = null!;
    public HotkeyService HotkeyService { get; private set; } = null!;
    public TrayService TrayService { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\SnipPin_SingleInstance_Mutex", out bool isNew);
        if (!isNew)
        {
            System.Windows.MessageBox.Show("SnipPin 已在系统托盘运行。\n默认快捷键：F1 截图，F3 贴图。", "SnipPin", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ConfigService = new ConfigService();
        HistoryService = new HistoryService(() => ConfigService.Config.MaxHistoryCount);
        PinManager = new PinManager(ConfigService);
        HotkeyService = new HotkeyService();

        TrayService = new TrayService(
            ConfigService,
            HistoryService,
            PinManager,
            onSnip: () => StartSnip(quickSave: false),
            onQuickSave: () => StartSnip(quickSave: true),
            onRecordVideo: () => ToggleOrStartRecord(RecordFormat.Mp4),
            onRecordGif: () => ToggleOrStartRecord(RecordFormat.Gif),
            onStopRecording: () => _ = StopRecordingAsync(),
            isRecording: () => _activeRecorder != null || _countdownCts != null || _preRecordBar != null,
            onPin: PinFromClipboard,
            onOpenBoard: f => OpenBoard(f),
            onTogglePins: () => PinManager.ToggleAllVisibility(),
            onToggleClickThrough: ToggleClickThroughAll,
            onOpenSettings: OpenSettings,
            onRefreshHotkeys: RefreshHotkeyPriority,
            onCheckUpdates: () => _ = CheckForUpdatesAsync(manual: true),
            onOpenAbout: OpenAbout,
            onExit: ExitApp);

        RegisterGlobalHotkeys();
        DiagnosticLog.Info("App", $"Startup {UpdateService.CurrentVersionTag} trayLeftClick={ConfigService.Config.TrayLeftClickAction} autoSaveOnCopy={ConfigService.Config.AutoSaveOnCopy} board='{ConfigService.Config.ActiveBoardFolder}'");

        DispatcherUnhandledException += (_, args) =>
        {
            DiagnosticLog.Error("App", "Unhandled dispatcher exception", args.Exception);
            args.Handled = true;
            TrayService?.ShowTip("SnipPin 运行提示", args.Exception.Message, ToolTipIcon.Warning);
        };

        var cfg = ConfigService.Config;
        if (HotkeyService.RegistrationFailures.Count == 0 && HotkeyService.PriorityOverrides.Count == 0)
        {
            TrayService.ShowTip(
                "SnipPin 已就绪",
                $"{cfg.HotkeySnip.ToDisplayString()} 截图 · {cfg.HotkeyRecordVideo.ToDisplayString()} 录视频 · {cfg.HotkeyRecordGif.ToDisplayString()} 录 GIF · {cfg.HotkeyPin.ToDisplayString()} 贴图",
                ToolTipIcon.Info,
                3000);
        }

        // Optional command-line quick trigger (e.g., --snip or --settings)
        foreach (string arg in e.Args)
        {
            if (string.Equals(arg, "--snip", StringComparison.OrdinalIgnoreCase))
                Dispatcher.BeginInvoke(() => StartSnip(false));
            else if (string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase))
                Dispatcher.BeginInvoke(OpenSettings);
            else if (string.Equals(arg, "--board", StringComparison.OrdinalIgnoreCase))
                Dispatcher.BeginInvoke(() => OpenBoard(null));
        }

        // Silent background update check shortly after launch
        if (ConfigService.Config.AutoCheckUpdates)
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                await System.Threading.Tasks.Task.Delay(6000);
                await Dispatcher.InvokeAsync(() => _ = CheckForUpdatesAsync(manual: false));
            });
        }
    }

    public async System.Threading.Tasks.Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingUpdates)
        {
            if (manual) TrayService?.ShowTip("检查更新", "正在检查更新，请稍候...");
            return;
        }
        if (_updateDialog != null)
        {
            _updateDialog.Activate();
            return;
        }

        _checkingUpdates = true;
        try
        {
            var res = await UpdateService.CheckForUpdatesAsync(ConfigService.Config);
            if (!res.Success)
            {
                if (manual)
                    System.Windows.MessageBox.Show(res.ErrorMessage ?? "检查更新失败", "SnipPin 检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!res.HasUpdate || res.Latest == null)
            {
                if (manual)
                    System.Windows.MessageBox.Show($"当前已是最新版本（{UpdateService.CurrentVersionTag}）。", "SnipPin 检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!manual && string.Equals(ConfigService.Config.IgnoredUpdateVersion, res.Latest.DisplayVersion, StringComparison.OrdinalIgnoreCase))
                return;

            var dlg = new UpdateDialog(res.Latest, ConfigService, ExitApp);
            _updateDialog = dlg;
            dlg.Closed += (_, _) => _updateDialog = null;
            dlg.Show();
        }
        finally
        {
            _checkingUpdates = false;
        }
    }

    public void RegisterGlobalHotkeys()
    {
        HotkeyService.UnregisterAll();
        var cfg = ConfigService.Config;
        HotkeyService.Register("截图", cfg.HotkeySnip, () => Dispatcher.BeginInvoke(() => StartSnip(false)));
        HotkeyService.Register("快速截图保存", cfg.HotkeyQuickSave, () => Dispatcher.BeginInvoke(() => StartSnip(true)));
        HotkeyService.Register("录制视频 (MP4)", cfg.HotkeyRecordVideo, () => Dispatcher.BeginInvoke(() => ToggleOrStartRecord(RecordFormat.Mp4)));
        HotkeyService.Register("录制 GIF", cfg.HotkeyRecordGif, () => Dispatcher.BeginInvoke(() => ToggleOrStartRecord(RecordFormat.Gif)));
        HotkeyService.Register("贴图", cfg.HotkeyPin, () => Dispatcher.BeginInvoke(PinFromClipboard));
        HotkeyService.Register("参考画布", cfg.HotkeyBoard, () => Dispatcher.BeginInvoke(() => OpenBoard(null)));
        HotkeyService.Register("显示/隐藏贴图", cfg.HotkeyTogglePins, () => Dispatcher.BeginInvoke(() => PinManager.ToggleAllVisibility()));
        HotkeyService.Register("切换鼠标穿透", cfg.HotkeyToggleClickThrough, () => Dispatcher.BeginInvoke(ToggleClickThroughAll));
        if (cfg.PrioritizeHotkeys)
            HotkeyService.EnablePriority();

        ShowHotkeyStatus();
    }

    private void RefreshHotkeyPriority()
    {
        HotkeyService.EnablePriority();
        if (!ShowHotkeyStatus())
            TrayService.ShowTip("SnipPin", "已重新应用热键优先模式。");
    }

    private bool ShowHotkeyStatus()
    {
        var failures = HotkeyService.RegistrationFailures;
        if (failures.Count > 0)
            TrayService.ShowTip("部分热键未生效", string.Join("\n", failures) + "\n可在偏好设置中修改热键。",
                ToolTipIcon.Warning, 4000);
        else if (HotkeyService.PriorityOverrides is { Count: > 0 } overrides)
            TrayService.ShowTip("SnipPin 正在优先处理冲突热键", string.Join("、", overrides) + "\n可在偏好设置中关闭。");
        else
            return false;
        return true;
    }

    public void ToggleOrStartRecord(RecordFormat format)
    {
        if (_preRecordBar != null)
        {
            _preRecordBar.Activate();
            return;
        }
        if (_activeRecorder != null || _countdownCts != null)
        {
            _ = StopRecordingAsync();
            return;
        }
        StartSnip(quickSave: false, recordMode: format);
    }

    public void StartSnip(bool quickSave, RecordFormat? recordMode = null)
    {
        if (_activeOverlay != null)
        {
            _activeOverlay.Activate();
            return;
        }

        var snapshot = ScreenCaptureService.CaptureVirtualScreen();
        var detector = new WindowDetectorService();
        if (ConfigService.Config.AutoDetectWindows)
            detector.Snapshot(snapshot.VirtualBounds, ConfigService.Config.AutoDetectChildControls);

        var overlay = new SnipOverlayWindow(snapshot, detector, ConfigService.Config, HistoryService, quickSave, recordMode);
        _activeOverlay = overlay;
        overlay.Closed += (_, _) =>
        {
            _activeOverlay = null;
            var res = overlay.Result;
            if (res == null) return;

            switch (res.Action)
            {
                case SnipAction.Pin when res.Image != null:
                    PinManager.PinImageExact(res.Image, res.ScreenRect, "截图贴图");
                    break;
                case SnipAction.SendToBoard when res.Image != null:
                    SendBitmapToBoard(res.Image, "Snip");
                    break;
                case SnipAction.RecordVideo:
                    BeginRecordingFlow(res.ScreenRect, RecordFormat.Mp4);
                    break;
                case SnipAction.RecordGif:
                    BeginRecordingFlow(res.ScreenRect, RecordFormat.Gif);
                    break;
                case SnipAction.Copy when !string.IsNullOrEmpty(res.SavedPath):
                    TrayService.ShowTip("已复制并自动保存", Path.GetFileName(res.SavedPath));
                    break;
                case SnipAction.Save when !string.IsNullOrEmpty(res.SavedPath):
                    TrayService.ShowTip("截图已保存", res.SavedPath);
                    break;
                case SnipAction.CopyColor when !string.IsNullOrEmpty(res.SavedPath):
                    TrayService.ShowTip("色值已复制", res.SavedPath);
                    break;
            }
        };
        overlay.Show();
    }

    private void BeginRecordingFlow(PixelRect screenRect, RecordFormat initialFormat)
    {
        if (_activeRecorder != null || _countdownCts != null || _recordingFinalizing || _preRecordBar != null)
            return;

        // Normalize even dimensions for H.264 MP4 compatibility
        int w = Math.Max(4, screenRect.Width & ~1);
        int h = Math.Max(4, screenRect.Height & ~1);
        var normalized = new PixelRect(screenRect.X, screenRect.Y, w, h);

        _recordingBorder = new RecordingBorderWindow(normalized);
        _recordingBorder.SetCountdown(true);
        _recordingBorder.Show();

        var preBar = new PreRecordBarWindow(normalized, initialFormat, ConfigService.Config);
        _preRecordBar = preBar;
        preBar.Closed += (_, _) =>
        {
            _preRecordBar = null;
            var choice = preBar.Result;
            if (choice == null || !choice.Start)
            {
                CloseRecordingChrome();
                return;
            }

            // Persist user's chosen pre-record settings
            var cfg = ConfigService.Config;
            if (choice.Format == RecordFormat.Gif)
            {
                cfg.GifFps = choice.Fps;
                cfg.GifQuality = choice.GifQuality;
                cfg.GifMaxWidth = choice.GifMaxWidth;
            }
            else
            {
                cfg.VideoFps = choice.Fps;
                cfg.VideoBitrateMbps = choice.VideoBitrateMbps;
            }
            cfg.RecordCountdownSeconds = choice.CountdownSeconds;
            cfg.RecordCursor = choice.RecordCursor;
            ConfigService.Save(cfg, applyStartup: false);

            _ = StartRecordingWithCountdownAsync(normalized, choice.Format, choice.CountdownSeconds);
        };
        preBar.Show();
    }

    private async System.Threading.Tasks.Task StartRecordingWithCountdownAsync(PixelRect normalized, RecordFormat format, int countdownSeconds)
    {
        _recordingBorder?.SetCountdown(countdownSeconds > 0);
        _recordingBar = new RecordingBarWindow(
            normalized,
            format,
            onPauseToggle: ToggleRecordingPause,
            onStop: () => _ = StopRecordingAsync(),
            onCancel: () => _ = CancelRecordingAsync());
        _recordingBar.Show();

        if (countdownSeconds > 0)
        {
            _countdownCts = new CancellationTokenSource();
            var token = _countdownCts.Token;
            _countdownOverlay = new CountdownOverlayWindow(normalized, countdownSeconds);
            _countdownOverlay.Show();
            try
            {
                for (int s = countdownSeconds; s >= 1; s--)
                {
                    _recordingBar.ShowCountdown(s);
                    _countdownOverlay.SetNumber(s);
                    await System.Threading.Tasks.Task.Delay(1000, token);
                }
            }
            catch (OperationCanceledException)
            {
                _countdownCts?.Dispose();
                _countdownCts = null;
                CloseRecordingChrome();
                return;
            }
            finally
            {
                try { _countdownOverlay?.Close(); } catch { }
                _countdownOverlay = null;
            }
            _countdownCts?.Dispose();
            _countdownCts = null;
        }

        _recordingBorder?.SetCountdown(false);
        string ext = format == RecordFormat.Gif ? ".gif" : ".mp4";
        string outputPath = ConfigService.BuildRecordFilePath(ext);
        var recorder = new ScreenRecorderService(normalized, format, outputPath, ConfigService.Config);
        _activeRecorder = recorder;
        _recordingBar.AttachRecorder(recorder);
        recorder.Start();
    }

    private void ToggleRecordingPause()
    {
        if (_activeRecorder == null) return;
        _activeRecorder.TogglePause();
        bool paused = _activeRecorder.IsPaused;
        _recordingBorder?.SetPaused(paused);
        _recordingBar?.SetPaused(paused);
    }

    private async System.Threading.Tasks.Task StopRecordingAsync()
    {
        if (_preRecordBar != null)
        {
            _preRecordBar.Close();
            return;
        }
        if (_countdownCts != null)
        {
            _countdownCts.Cancel();
            return;
        }
        if (_activeRecorder == null || _recordingFinalizing)
            return;

        _recordingFinalizing = true;
        var recorder = _activeRecorder;
        _recordingBar?.ShowSaving();

        RecordResult result;
        try
        {
            result = await recorder.StopAsync();
        }
        finally
        {
            recorder.Dispose();
            _activeRecorder = null;
            _recordingFinalizing = false;
            CloseRecordingChrome();
        }

        if (result.Cancelled)
        {
            TrayService.ShowTip("录制已取消", "临时文件已清理", ToolTipIcon.Info, 1800);
            return;
        }

        if (!result.Success)
        {
            TrayService.ShowTip("录制失败", result.ErrorMessage ?? "未知错误", ToolTipIcon.Error, 3500);
            return;
        }

        if (ConfigService.Config.CopyFileAfterRecord)
            RecordingDoneWindow.CopyFileToClipboard(result.OutputPath);

        var done = new RecordingDoneWindow(result);
        done.Show();
    }

    private async System.Threading.Tasks.Task CancelRecordingAsync()
    {
        if (_preRecordBar != null)
        {
            _preRecordBar.Close();
            return;
        }
        if (_countdownCts != null)
        {
            _countdownCts.Cancel();
            return;
        }
        if (_activeRecorder == null || _recordingFinalizing)
            return;

        _recordingFinalizing = true;
        var recorder = _activeRecorder;
        try
        {
            await recorder.CancelAsync();
        }
        finally
        {
            recorder.Dispose();
            _activeRecorder = null;
            _recordingFinalizing = false;
            CloseRecordingChrome();
        }
        TrayService.ShowTip("录制已取消", "录制内容已丢弃", ToolTipIcon.Info, 1800);
    }

    private void CloseRecordingChrome()
    {
        try { _preRecordBar?.Close(); } catch { }
        try { _countdownOverlay?.Close(); } catch { }
        try { _recordingBar?.Close(); } catch { }
        try { _recordingBorder?.Close(); } catch { }
        _preRecordBar = null;
        _countdownOverlay = null;
        _recordingBar = null;
        _recordingBorder = null;
    }

    private void PinFromClipboard()
    {
        if (!PinManager.PinFromClipboard(out string msg))
            TrayService.ShowTip("贴图提示", msg, ToolTipIcon.Info);
    }

    private void ToggleClickThroughAll()
    {
        if (_boardWindow is { IsClickThrough: true })
        {
            _boardWindow.SetClickThrough(false);
            TrayService.ShowTip("鼠标穿透", "已恢复参考画布鼠标操作");
            return;
        }
        PinManager.ToggleClickThroughAll();
        TrayService.ShowTip("鼠标穿透", PinManager.HasClickThrough ? "所有贴图已设为鼠标穿透" : "已恢复所有贴图鼠标操作");
    }

    public string EnsureActiveBoardFolder()
    {
        string dir = ConfigService.Config.ActiveBoardFolder;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(ConfigService.Config.SaveDirectory, "DefaultBoard");
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        return dir;
    }

    public BoardWindow OpenBoard(string? folder = null)
    {
        string target = !string.IsNullOrWhiteSpace(folder) ? folder : EnsureActiveBoardFolder();
        if (_boardWindow != null)
        {
            if (!string.IsNullOrWhiteSpace(folder) && !string.Equals(_boardWindow.CurrentProjectDir, target, StringComparison.OrdinalIgnoreCase))
                _boardWindow.LoadProject(target);
            if (_boardWindow.WindowState == WindowState.Minimized)
                _boardWindow.WindowState = WindowState.Normal;
            _boardWindow.Activate();
            return _boardWindow;
        }

        var win = new BoardWindow(ConfigService, target);
        _boardWindow = win;
        win.Closed += (_, _) => _boardWindow = null;
        win.Show();
        return win;
    }

    public void SendBitmapToBoard(System.Windows.Media.Imaging.BitmapSource bitmap, string prefix = "Snip")
    {
        DiagnosticLog.Info("App", $"SendBitmapToBoard prefix={prefix} size={bitmap.PixelWidth}x{bitmap.PixelHeight} seq={Native.Win32.GetClipboardSequenceNumber()}");
        var board = OpenBoard(null);
        // Ensure loaded before adding if newly created
        if (board.IsLoaded)
            board.AddBitmapFromSnip(bitmap, prefix);
        else
            board.Loaded += (_, _) => board.AddBitmapFromSnip(bitmap, prefix);
    }

    public void SendFileToBoard(string filePath)
    {
        DiagnosticLog.Info("App", $"SendFileToBoard file='{System.IO.Path.GetFileName(filePath)}'");
        var board = OpenBoard(null);
        if (board.IsLoaded)
            board.AddMediaFile(filePath);
        else
            board.Loaded += (_, _) => board.AddMediaFile(filePath);
    }

    private void OpenSettings()
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(ConfigService, HotkeyService, RegisterGlobalHotkeys);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void OpenAbout()
    {
        if (_aboutWindow != null)
        {
            _aboutWindow.Activate();
            return;
        }
        _aboutWindow = new AboutWindow();
        _aboutWindow.Closed += (_, _) => _aboutWindow = null;
        _aboutWindow.Show();
    }

    private bool _exiting;

    private void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _countdownCts?.Cancel();
        CloseRecordingChrome();
        _activeRecorder?.Dispose();
        _activeRecorder = null;
        try { _boardWindow?.Close(); } catch { }
        _boardWindow = null;
        PinManager?.CloseAll();
        TrayService?.Dispose();
        HotkeyService?.Dispose();
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_exiting)
        {
            TrayService?.Dispose();
            HotkeyService?.Dispose();
            _singleInstanceMutex?.Dispose();
        }
        base.OnExit(e);
    }
}
