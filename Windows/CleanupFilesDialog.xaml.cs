using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnipPin.Models;
using SnipPin.Services;

namespace SnipPin.Windows;

public partial class CleanupFilesDialog : Window
{
    public sealed class Entry
    {
        public required BoardStorageService.UnreferencedMediaFile File { get; init; }
        public bool IsSelected { get; set; } = true;
        public string RelativePath => File.RelativePath;
        public string FileName => Path.GetFileName(File.RelativePath);
        public string FolderHint
        {
            get
            {
                string? dir = Path.GetDirectoryName(File.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                return string.IsNullOrEmpty(dir) ? string.Empty : dir;
            }
        }
        public Visibility FolderHintVisibility => string.IsNullOrEmpty(FolderHint) ? Visibility.Collapsed : Visibility.Visible;
        public string SizeText => FormatBytes(File.SizeBytes);
        public string StatusLabel => File.WasRemovedFromCanvas ? "已从画布移除" : "未加入画布";
        public Brush BadgeBackground => File.WasRemovedFromCanvas
            ? new SolidColorBrush(Color.FromArgb(46, 255, 165, 64))
            : new SolidColorBrush(Color.FromArgb(40, 150, 165, 190));
        public Brush BadgeForeground => File.WasRemovedFromCanvas
            ? new SolidColorBrush(Color.FromRgb(255, 198, 120))
            : new SolidColorBrush(Color.FromRgb(185, 196, 214));
        public BitmapSource? Thumbnail { get; init; }
        public string TypeLabel => File.Type switch
        {
            BoardItemType.Video => "MP4",
            BoardItemType.Gif => "GIF",
            _ => "IMG"
        };
        public Visibility TypeLabelVisibility => Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private readonly List<Entry> _entries;

    public List<string> SelectedRelativePaths { get; private set; } = new();

    public CleanupFilesDialog(IReadOnlyList<BoardStorageService.UnreferencedMediaFile> files)
    {
        InitializeComponent();
        _entries = files.Select(f => new Entry
        {
            File = f,
            IsSelected = true,
            Thumbnail = f.Type == BoardItemType.Image ? TryLoadTinyThumb(f.FullPath) : null
        }).ToList();

        long totalBytes = files.Sum(f => f.SizeBytes);
        TxtSummary.Text = $"发现 {files.Count} 个未引用文件（共 {FormatBytes(totalBytes)}）";
        FileList.ItemsSource = _entries;
        RefreshSelectionSummary();
    }

    private static BitmapSource? TryLoadTinyThumb(string fullPath)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 96;
            bi.StreamSource = fs;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    private void RefreshSelectionSummary()
    {
        var chosen = _entries.Where(e => e.IsSelected).ToList();
        long bytes = chosen.Sum(e => e.File.SizeBytes);
        TxtSelectedInfo.Text = $"已选 {chosen.Count} / {_entries.Count} 个（{FormatBytes(bytes)}）";
        BtnConfirm.Content = $"移入回收站 ({chosen.Count})";
        BtnConfirm.IsEnabled = chosen.Count > 0;
    }

    private void ItemCheck_Changed(object sender, RoutedEventArgs e) => RefreshSelectionSummary();

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var eItem in _entries) eItem.IsSelected = true;
        FileList.Items.Refresh();
        RefreshSelectionSummary();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var eItem in _entries) eItem.IsSelected = false;
        FileList.Items.Refresh();
        RefreshSelectionSummary();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        SelectedRelativePaths = _entries.Where(x => x.IsSelected).Select(x => x.RelativePath).ToList();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }
}
