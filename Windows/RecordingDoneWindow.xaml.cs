using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SnipPin.Native;
using SnipPin.Services;
using Clipboard = System.Windows.Clipboard;

namespace SnipPin.Windows;

public partial class RecordingDoneWindow : Window
{
    private readonly DispatcherTimer _autoCloseTimer;
    private string _filePath;
    private readonly RecordFormat _format;

    public RecordingDoneWindow(RecordResult result)
    {
        InitializeComponent();
        _filePath = result.OutputPath;
        _format = result.Format;

        if (_format == RecordFormat.Gif)
        {
            FmtText.Text = "GIF";
            FmtBadge.Background = new SolidColorBrush(Color.FromRgb(142, 68, 224));
        }
        else
        {
            FmtText.Text = "MP4";
            FmtBadge.Background = new SolidColorBrush(Color.FromRgb(32, 138, 255));
        }

        string fileName = Path.GetFileName(_filePath);
        string sizeStr = FormatSize(result.FileSizeBytes);
        InfoText.Text = $"{fileName}  ·  {result.Duration:mm\\:ss}  ·  {result.FrameCount} 帧  ·  {sizeStr}";

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32.HideFromAltTab(hwnd);
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 16;
            Top = wa.Bottom - Height - 16;
        };
        Loaded += (_, _) => _autoCloseTimer.Start();
        Closed += (_, _) => _autoCloseTimer.Stop();
    }

    private void Root_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => _autoCloseTimer.Stop();
    private void Root_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => _autoCloseTimer.Start();

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_filePath))
        {
            try { Process.Start(new ProcessStartInfo(_filePath) { UseShellExecute = true }); } catch { }
        }
        Close();
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_filePath))
        {
            try { Process.Start("explorer.exe", $"/select,\"{_filePath}\""); } catch { }
        }
        Close();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        CopyFileToClipboard(_filePath);
        InfoText.Text = "已复制到剪贴板，可直接 Ctrl+V 发送";
    }

    private void ToBoard_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        if (File.Exists(_filePath))
            App.CurrentApp.SendFileToBoard(_filePath);
        Close();
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        string ext = _format == RecordFormat.Gif ? ".gif" : ".mp4";
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = _format == RecordFormat.Gif ? "另存为 GIF" : "另存为 MP4 视频",
            Filter = _format == RecordFormat.Gif ? "GIF 动图 (*.gif)|*.gif" : "MP4 视频 (*.mp4)|*.mp4",
            DefaultExt = ext,
            FileName = Path.GetFileName(_filePath)
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                File.Copy(_filePath, dlg.FileName, overwrite: true);
                _filePath = dlg.FileName;
                InfoText.Text = $"已另存至：{Path.GetFileName(dlg.FileName)}";
            }
            catch (Exception ex)
            {
                InfoText.Text = $"保存失败：{ex.Message}";
            }
        }
        _autoCloseTimer.Start();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    public static void CopyFileToClipboard(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var files = new StringCollection { path };
            Clipboard.SetFileDropList(files);
        }
        catch { }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }
}
