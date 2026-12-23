using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using SnipPin.Services;

namespace SnipPin.Windows;

public partial class UpdateDialog : Window
{
    private readonly UpdateInfo _info;
    private readonly ConfigService _configService;
    private readonly Action _exitForUpgrade;
    private CancellationTokenSource? _downloadCts;
    private bool _downloading;

    public UpdateDialog(UpdateInfo info, ConfigService configService, Action exitForUpgrade)
    {
        InitializeComponent();
        _info = info;
        _configService = configService;
        _exitForUpgrade = exitForUpgrade;

        TxtTitle.Text = $"发现新版本 {info.DisplayVersion}";
        string sizeText = info.AssetSizeBytes > 0 ? $"  ·  {FormatBytes(info.AssetSizeBytes)}" : string.Empty;
        string dateText = info.PublishedAt.HasValue ? $"  ·  {info.PublishedAt.Value.LocalDateTime:yyyy-MM-dd}" : string.Empty;
        TxtVersionMeta.Text = $"当前 v{UpdateService.CurrentVersionString}  →  最新 {info.DisplayVersion}{sizeText}{dateText}";

        TxtNotes.Text = string.IsNullOrWhiteSpace(info.ReleaseNotes)
            ? "此版本未填写详细更新日志。"
            : info.ReleaseNotes.Trim();

        if (string.IsNullOrWhiteSpace(info.DownloadUrl))
        {
            BtnUpdate.Content = "前往下载";
        }

        Closed += (_, _) => _downloadCts?.Cancel();
    }

    private void Ignore_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _configService.Config;
        cfg.IgnoredUpdateVersion = _info.DisplayVersion;
        _configService.Save(cfg, applyStartup: false);
        Close();
    }

    private void OpenPage_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_info.HtmlUrl))
        {
            try { Process.Start(new ProcessStartInfo(_info.HtmlUrl) { UseShellExecute = true }); } catch { }
        }
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading)
        {
            _downloadCts?.Cancel();
            return;
        }
        Close();
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_info.DownloadUrl))
        {
            OpenPage_Click(sender, e);
            return;
        }

        if (_downloading) return;
        _downloading = true;
        _downloadCts = new CancellationTokenSource();

        BtnUpdate.IsEnabled = false;
        BtnIgnore.IsEnabled = false;
        BtnLater.Content = "取消下载";
        ProgressPanel.Visibility = Visibility.Visible;
        TxtStatus.Text = "正在连接 GitHub Releases...";
        TxtSpeed.Text = string.Empty;
        Bar.Value = 0;

        var progress = new Progress<DownloadProgress>(p =>
        {
            Bar.Value = p.Percentage;
            TxtStatus.Text = $"正在下载 {FormatBytes(p.BytesRead)} / {(p.TotalBytes > 0 ? FormatBytes(p.TotalBytes) : "…")} ({p.Percentage:0}%)";
            TxtSpeed.Text = p.BytesPerSecond > 0 ? $"{FormatBytes((long)p.BytesPerSecond)}/s" : string.Empty;
        });

        try
        {
            string installerPath = await UpdateService.DownloadInstallerAsync(_info, progress, _downloadCts.Token);
            TxtStatus.Text = "校验通过，正在启动安装程序升级...";
            Bar.Value = 100;

            UpdateService.LaunchInstallerForUpgrade(installerPath);
            _exitForUpgrade();
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = "已取消下载";
            ResetButtons();
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"更新失败：{ex.Message}";
            ResetButtons();
        }
    }

    private void ResetButtons()
    {
        _downloading = false;
        _downloadCts?.Dispose();
        _downloadCts = null;
        BtnUpdate.IsEnabled = true;
        BtnIgnore.IsEnabled = true;
        BtnLater.Content = "关闭";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }
}
