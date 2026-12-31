using System;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using SnipPin.Models;

namespace SnipPin.Services;

public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ConfigService _configService;
    private readonly HistoryService _historyService;
    private readonly PinManager _pinManager;

    private readonly Action _onSnip;
    private readonly Action _onQuickSave;
    private readonly Action _onRecordVideo;
    private readonly Action _onRecordGif;
    private readonly Action _onStopRecording;
    private readonly Func<bool> _isRecording;
    private readonly Action _onPin;
    private readonly Action<string?> _onOpenBoard;
    private readonly Action _onTogglePins;
    private readonly Action _onToggleClickThrough;
    private readonly Action _onOpenSettings;
    private readonly Action _onRefreshHotkeys;
    private readonly Action _onCheckUpdates;
    private readonly Action _onOpenAbout;
    private readonly Action _onExit;
    private readonly Icon _icon;

    public TrayService(
        ConfigService configService,
        HistoryService historyService,
        PinManager pinManager,
        Action onSnip,
        Action onQuickSave,
        Action onRecordVideo,
        Action onRecordGif,
        Action onStopRecording,
        Func<bool> isRecording,
        Action onPin,
        Action<string?> onOpenBoard,
        Action onTogglePins,
        Action onToggleClickThrough,
        Action onOpenSettings,
        Action onRefreshHotkeys,
        Action onCheckUpdates,
        Action onOpenAbout,
        Action onExit)
    {
        _configService = configService;
        _historyService = historyService;
        _pinManager = pinManager;
        _onSnip = onSnip;
        _onQuickSave = onQuickSave;
        _onRecordVideo = onRecordVideo;
        _onRecordGif = onRecordGif;
        _onStopRecording = onStopRecording;
        _isRecording = isRecording;
        _onPin = onPin;
        _onOpenBoard = onOpenBoard;
        _onTogglePins = onTogglePins;
        _onToggleClickThrough = onToggleClickThrough;
        _onOpenSettings = onOpenSettings;
        _onRefreshHotkeys = onRefreshHotkeys;
        _onCheckUpdates = onCheckUpdates;
        _onOpenAbout = onOpenAbout;
        _onExit = onExit;

        _icon = LoadAppIcon();
        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "SnipPin - 截图与贴图工具",
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            var action = _configService.Config.TrayLeftClickAction;
            DiagnosticLog.Info("Tray", $"MouseClick Left action={action}");
            switch (action)
            {
                case TrayLeftClickAction.OpenBoard:
                    _onOpenBoard(null);
                    break;
                case TrayLeftClickAction.Snip:
                    _onSnip();
                    break;
            }
        };
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && _configService.Config.TrayLeftClickAction == TrayLeftClickAction.None)
            {
                DiagnosticLog.Info("Tray", "MouseDoubleClick Left -> Snip");
                _onSnip();
            }
        };

        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) => RebuildMenu(menu);
        _notifyIcon.ContextMenuStrip = menu;
        RebuildMenu(menu);
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"));
            if (streamInfo != null)
            {
                using var ms = new MemoryStream();
                streamInfo.Stream.CopyTo(ms);
                ms.Position = 0;
                return new Icon(ms);
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    private void RebuildMenu(ContextMenuStrip menu)
    {
        menu.Items.Clear();
        var cfg = _configService.Config;

        menu.Items.Add($"截图  ({cfg.HotkeySnip.ToDisplayString()})", null, (_, _) => _onSnip());
        menu.Items.Add($"快速截图保存  ({cfg.HotkeyQuickSave.ToDisplayString()})", null, (_, _) => _onQuickSave());
        if (_isRecording())
        {
            var stopItem = new ToolStripMenuItem("■ 停止录制并保存") { ForeColor = System.Drawing.Color.Crimson };
            stopItem.Click += (_, _) => _onStopRecording();
            menu.Items.Add(stopItem);
        }
        else
        {
            menu.Items.Add($"录制视频 (MP4)  ({cfg.HotkeyRecordVideo.ToDisplayString()})", null, (_, _) => _onRecordVideo());
            menu.Items.Add($"录制 GIF 动图  ({cfg.HotkeyRecordGif.ToDisplayString()})", null, (_, _) => _onRecordGif());
        }
        menu.Items.Add($"贴图  ({cfg.HotkeyPin.ToDisplayString()})", null, (_, _) => _onPin());
        menu.Items.Add($"参考画布  ({cfg.HotkeyBoard.ToDisplayString()})", null, (_, _) => _onOpenBoard(null));

        if (cfg.RecentBoardFolders.Count > 0)
        {
            var recentMenu = new ToolStripMenuItem("最近参考工程");
            foreach (string folder in cfg.RecentBoardFolders)
            {
                if (!Directory.Exists(folder)) continue;
                string f = folder;
                var ri = new ToolStripMenuItem($"{new DirectoryInfo(f).Name}  —  {f}");
                ri.Click += (_, _) => _onOpenBoard(f);
                recentMenu.DropDownItems.Add(ri);
            }
            if (recentMenu.DropDownItems.Count > 0)
                menu.Items.Add(recentMenu);
        }
        menu.Items.Add(new ToolStripSeparator());

        var togglePins = new ToolStripMenuItem($"显示/隐藏所有贴图  ({cfg.HotkeyTogglePins.ToDisplayString()})")
        {
            Enabled = _pinManager.Count > 0
        };
        togglePins.Click += (_, _) => _onTogglePins();
        menu.Items.Add(togglePins);

        var ctItem = new ToolStripMenuItem(_pinManager.HasClickThrough ? "恢复所有贴图操作" : "开启所有贴图穿透")
        {
            Enabled = _pinManager.Count > 0
        };
        ctItem.Click += (_, _) => _onToggleClickThrough();
        menu.Items.Add(ctItem);

        var closePins = new ToolStripMenuItem($"关闭所有贴图 ({_pinManager.Count})")
        {
            Enabled = _pinManager.Count > 0
        };
        closePins.Click += (_, _) => _pinManager.CloseAll();
        menu.Items.Add(closePins);

        menu.Items.Add(new ToolStripSeparator());

        var historyMenu = new ToolStripMenuItem("最近截图历史");
        if (_historyService.Items.Count == 0)
        {
            historyMenu.DropDownItems.Add(new ToolStripMenuItem("(暂无记录)") { Enabled = false });
        }
        else
        {
            int take = Math.Min(8, _historyService.Items.Count);
            for (int i = 0; i < take; i++)
            {
                var item = _historyService.Items[i];
                var hi = new ToolStripMenuItem(item.Summary);
                hi.Click += (_, _) =>
                {
                    if (item.CroppedResult != null)
                        _pinManager.PinImageAtCursor(item.CroppedResult, $"历史 {item.Timestamp:HH:mm:ss}");
                };
                historyMenu.DropDownItems.Add(hi);
            }
            historyMenu.DropDownItems.Add(new ToolStripSeparator());
            historyMenu.DropDownItems.Add("清空历史", null, (_, _) => _historyService.Clear());
        }
        menu.Items.Add(historyMenu);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("偏好设置...", null, (_, _) => _onOpenSettings());
        if (cfg.PrioritizeHotkeys)
            menu.Items.Add("重新取得热键优先权", null, (_, _) => _onRefreshHotkeys());
        menu.Items.Add("打开日志目录", null, (_, _) => DiagnosticLog.OpenLogDirectory());
        menu.Items.Add("检查更新...", null, (_, _) => _onCheckUpdates());
        menu.Items.Add("关于 SnipPin", null, (_, _) => _onOpenAbout());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => _onExit());
    }

    public void ShowTip(string title, string text, ToolTipIcon icon = ToolTipIcon.Info, int timeoutMs = 2200)
    {
        if (!_configService.Config.ShowTrayNotifications) return;
        _notifyIcon.ShowBalloonTip(timeoutMs, title, text, icon);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _icon.Dispose();
    }
}
