using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Services;

namespace SnipPin.Windows;

public partial class BoardWindow
{
    private const double DirectoryMargin = 12;
    private const double DirectoryBubbleSize = 42;
    private const double DirectoryGap = 8;
    private Point _directoryAnchor = new(1, 0);
    private Point? _directoryPress;
    private Point _directoryOrigin;
    private bool _directoryDragging;
    private DispatcherTimer? _directoryTravel;
    private int _directoryFilter;
    private readonly HashSet<string> _collapsedDirectoryGroups = new(StringComparer.Ordinal);
    private bool _directoryRefreshQueued;

    public void ShowNoteDirectory() => NoteDirectoryBubble.IsChecked = true;

    private void DirectoryToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (DirectoryPanel is null || NoteDirectoryRows is null) return;
        bool open = NoteDirectoryBubble.IsChecked == true;
        DirectoryPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) RefreshNoteDirectory();
    }

    private void DirectoryFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string index } && int.TryParse(index, out int filter))
            _directoryFilter = filter;
        if (NoteDirectoryRows is not null && NoteDirectoryBubble?.IsChecked == true)
            RefreshNoteDirectory();
    }

    private void QueueDirectoryRefresh()
    {
        if (NoteDirectoryBubble?.IsChecked != true || _directoryRefreshQueued) return;
        _directoryRefreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _directoryRefreshQueued = false;
            if (NoteDirectoryBubble.IsChecked == true) RefreshNoteDirectory(preserveScroll: true);
        });
    }

    private void DirectoryLayer_SizeChanged(object sender, SizeChangedEventArgs e) =>
        PlaceDirectoryControls();

    private void DirectoryBubble_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        NoteDirectoryBubble.Focus();
        _directoryPress = e.GetPosition(DirectoryLayer);
        _directoryOrigin = GetDirectoryBubblePosition();
        _directoryDragging = false;
        if (!NoteDirectoryBubble.CaptureMouse()) _directoryPress = null;
    }

    private void DirectoryBubble_Move(object sender, MouseEventArgs e)
    {
        if (_directoryPress is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(DirectoryLayer) - start;
        if (!_directoryDragging && Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _directoryDragging = true;
        MoveDirectoryBubble(_directoryOrigin + delta);
        e.Handled = true;
    }

    private void DirectoryBubble_Up(object sender, MouseButtonEventArgs e)
    {
        if (_directoryPress is null) return;
        bool click = !_directoryDragging;
        _directoryPress = null;
        _directoryDragging = false;
        NoteDirectoryBubble.ReleaseMouseCapture();
        if (click) NoteDirectoryBubble.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            NoteDirectoryBubble.IsChecked != true);
        e.Handled = true;
    }

    private void DirectoryBubble_LostCapture(object sender, MouseEventArgs e)
    {
        _directoryPress = null;
        _directoryDragging = false;
    }

    private Point GetDirectoryBubblePosition()
    {
        double rangeX = Math.Max(0, DirectoryLayer.ActualWidth - DirectoryBubbleSize - 2 * DirectoryMargin);
        double rangeY = Math.Max(0, DirectoryLayer.ActualHeight - DirectoryBubbleSize - 2 * DirectoryMargin);
        return new Point(DirectoryMargin + rangeX * _directoryAnchor.X, DirectoryMargin + rangeY * _directoryAnchor.Y);
    }

    private void MoveDirectoryBubble(Point target)
    {
        var w = Math.Max(1, DirectoryLayer.ActualWidth - DirectoryBubbleSize - 2 * DirectoryMargin);
        var h = Math.Max(1, DirectoryLayer.ActualHeight - DirectoryBubbleSize - 2 * DirectoryMargin);
        _directoryAnchor = new Point(Math.Clamp((target.X - DirectoryMargin) / w, 0, 1),
                                     Math.Clamp((target.Y - DirectoryMargin) / h, 0, 1));
        PlaceDirectoryControls();
    }

    private void PlaceDirectoryControls()
    {
        if (DirectoryLayer is null || DirectoryPanel is null || DirectoryScroll is null || NoteDirectoryBubble is null) return;
        double w = DirectoryLayer.ActualWidth, h = DirectoryLayer.ActualHeight;
        if (w <= 0 || h <= 0) return;
        var bubble = GetDirectoryBubblePosition();
        Canvas.SetLeft(NoteDirectoryBubble, bubble.X);
        Canvas.SetTop(NoteDirectoryBubble, bubble.Y);
        if (DirectoryPanel.Visibility != Visibility.Visible) return;

        // Reserve stable space for the header/filter. A panel that cannot fit beside the bubble
        // has a shorter scroll region so it can always fit above or below it.
        double panelW = Math.Max(1, Math.Min(300, w - 2 * DirectoryMargin));
        DirectoryPanel.Width = panelW;
        double leftSpace = bubble.X - DirectoryMargin - DirectoryGap;
        double rightSpace = w - DirectoryMargin - bubble.X - DirectoryBubbleSize - DirectoryGap;
        double topSpace = bubble.Y - DirectoryMargin - DirectoryGap;
        double bottomSpace = h - DirectoryMargin - bubble.Y - DirectoryBubbleSize - DirectoryGap;
        bool beside = Math.Max(leftSpace, rightSpace) >= panelW;
        double maxH = beside ? h - 2 * DirectoryMargin : Math.Max(topSpace, bottomSpace);
        maxH = Math.Max(1, maxH);
        DirectoryPanel.MaxHeight = maxH;
        DirectoryScroll.MaxHeight = Math.Clamp(maxH - 82, 0, 250);
        DirectoryPanel.Measure(new Size(panelW, maxH));
        double panelH = Math.Min(maxH, DirectoryPanel.DesiredSize.Height);
        double x = beside ? (rightSpace >= leftSpace ? bubble.X + DirectoryBubbleSize + DirectoryGap : bubble.X - DirectoryGap - panelW)
                          : bubble.X + DirectoryBubbleSize / 2 - panelW / 2;
        double y = beside ? bubble.Y : (bottomSpace >= topSpace ? bubble.Y + DirectoryBubbleSize + DirectoryGap : bubble.Y - DirectoryGap - panelH);
        Canvas.SetLeft(DirectoryPanel, Math.Clamp(x, DirectoryMargin, Math.Max(DirectoryMargin, w - panelW - DirectoryMargin)));
        Canvas.SetTop(DirectoryPanel, Math.Clamp(y, DirectoryMargin, Math.Max(DirectoryMargin, h - panelH - DirectoryMargin)));
    }

    private static string? FirstDirectoryLine(string? text) => (text ?? "").Split(
        new[] { '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    private static string DirectoryTitle(BoardItem item, IReadOnlyDictionary<string, string> boundTitles)
    {
        if (item.Type == BoardItemType.Group)
            return string.IsNullOrWhiteSpace(item.Text) ? "未命名分组" : item.Text.Trim();
        if (boundTitles.TryGetValue(item.Id, out var boundTitle)) return boundTitle;
        if (!string.IsNullOrWhiteSpace(item.Caption)) return item.Caption.Trim();
        if (item.Type == BoardItemType.Note)
            return FirstDirectoryLine(item.Text) ?? "空白便签";
        if (!string.IsNullOrWhiteSpace(item.File))
        {
            var filename = Path.GetFileNameWithoutExtension(item.File);
            if (!string.IsNullOrWhiteSpace(filename)) return filename;
        }
        return item.Type switch
        {
            BoardItemType.Video => "未命名视频", BoardItemType.Image => "未命名截图",
            BoardItemType.Gif => "未命名动图",
            BoardItemType.Color => string.IsNullOrWhiteSpace(item.ColorHex) ? "色卡" : item.ColorHex,
            _ => "未命名素材"
        };
    }

    private (HashSet<string> Merged, Dictionary<string,string> Titles) CollectDirectoryBindings()
    {
        var byId = _doc.Items.GroupBy(item => item.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var merged = new HashSet<string>(StringComparer.Ordinal);
        var titles = new Dictionary<string,string>(StringComparer.Ordinal);
        var labels = _doc.Items.Where(item => !string.IsNullOrWhiteSpace(item.BoundParentId))
            .OrderBy(item => item.ZIndex);
        var ranked = new Dictionary<string,int>(StringComparer.Ordinal);
        foreach (var label in labels)
        {
            // Suppress a linked card only if it leads to an actual surviving parent.
            // Broken references and cycles remain ordinary visible items.
            var visited = new HashSet<string>(StringComparer.Ordinal) { label.Id };
            var target = label;
            int depth = 0;
            bool valid = true;
            while (!string.IsNullOrWhiteSpace(target.BoundParentId))
            {
                if (!byId.TryGetValue(target.BoundParentId, out var parent)
                    || parent.Type == BoardItemType.Group || !visited.Add(parent.Id))
                {
                    valid = false;
                    break;
                }
                target = parent;
                depth++;
            }
            if (!valid || depth == 0) continue;
            merged.Add(label.Id);
            var title = FirstDirectoryLine(label.Text) ?? FirstDirectoryLine(label.Caption);
            if (title is not null && (!ranked.TryGetValue(target.Id, out int prior) || depth < prior))
            {
                titles[target.Id] = title;
                ranked[target.Id] = depth;
            }
        }
        return (merged, titles);
    }

    private static string DirectoryKind(BoardItem item) => item.Type switch
    {
        BoardItemType.Note => "便签", BoardItemType.Video => "视频",
        BoardItemType.Gif => "动图", BoardItemType.Color => "色卡", _ => "截图"
    };

    private void RefreshNoteDirectory(bool preserveScroll = false)
    {
        var scroll = preserveScroll ? DirectoryScroll.VerticalOffset : 0;
        NoteDirectoryRows.Children.Clear();
        var groups = _doc.Items.Where(item => item.Type == BoardItemType.Group)
            .OrderBy(item => item.Y).ThenBy(item => item.X).ToArray();
        var (merged, boundTitles) = CollectDirectoryBindings();
        string TitleFor(BoardItem item) => DirectoryTitle(item, boundTitles);
        var entries = _doc.Items
            .Where(item => item.Type != BoardItemType.Group && !merged.Contains(item.Id) && (_directoryFilter switch
            {
                1 => item.Type == BoardItemType.Note,
                2 => item.Type == BoardItemType.Video,
                3 => item.Type == BoardItemType.Image,
                _ => true
            }))
            .OrderBy(item => item.Y).ThenBy(item => item.X).ToArray();

        // SnipPin groups are spatial: a card belongs when its center is inside the frame.
        // For overlapping frames, pick the tightest one so each card is listed once.
        var orderedFrames = groups.Select(group => (Group: group, Bounds: group.GetWorldBounds()))
            .OrderBy(x => x.Bounds.Width * x.Bounds.Height).ThenByDescending(x => x.Group.ZIndex).ToArray();
        var groupItems = groups.ToDictionary(g => g.Id, _ => new List<BoardItem>());
        var loose = new List<BoardItem>();
        foreach (var entry in entries)
        {
            var frame = orderedFrames.FirstOrDefault(x => x.Bounds.Contains(entry.GetCenter())).Group;
            if (frame is null) loose.Add(entry);
            else groupItems[frame.Id].Add(entry);
        }

        var labels = entries.GroupBy(TitleFor, StringComparer.CurrentCultureIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.CurrentCultureIgnoreCase);
        var seen = new Dictionary<string,int>(StringComparer.CurrentCultureIgnoreCase);
        void AddRow(BoardItem item, bool nested)
        {
            string id = item.Id, title = TitleFor(item);
            if (labels[title] > 1)
            {
                seen.TryGetValue(title, out var ordinal);
                seen[title] = ++ordinal;
                title = $"{title}（{ordinal}）";
            }
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            label.Children.Add(new TextBlock
            {
                Text = DirectoryKind(item), Foreground = Brushes.LightSteelBlue,
                FontSize = 10, Width = 31, VerticalAlignment = VerticalAlignment.Center
            });
            label.Children.Add(new TextBlock
            {
                Text = title, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = nested ? 151 : 170,
                VerticalAlignment = VerticalAlignment.Center
            });
            var button = new Button
            {
                Style = (Style)DirectoryLayer.FindResource("DirectoryRowButton"), Focusable = true,
                Margin = new Thickness(nested ? 14 : 0, 2, 0, 2), Height = 31,
                HorizontalAlignment = HorizontalAlignment.Stretch, ToolTip = title, Content = label,
                Tag = id
            };
            if (Surface.SelectedIds.Contains(id))
                button.Background = new SolidColorBrush(Color.FromRgb(37, 57, 83));
            AutomationProperties.SetName(button, title);
            button.Click += (_, _) => JumpToDirectoryEntry(id);
            NoteDirectoryRows.Children.Add(button);
        }
        void AddHeading(string title, int count)
        {
            var heading = new TextBlock
            {
                Text = $"{title} · {count}", Foreground = Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold, FontSize = 11.5, Margin = new Thickness(6, 8, 4, 3),
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = title
            };
            NoteDirectoryRows.Children.Add(heading);
        }

        var visibleGroups = groups.Where(group => _directoryFilter <= 0 || groupItems[group.Id].Count > 0).ToArray();
        foreach (var group in visibleGroups)
        {
            var id = group.Id;
            var members = groupItems[id];
            var title = TitleFor(group);
            bool expanded = !_collapsedDirectoryGroups.Contains(id);
            var header = new System.Windows.Controls.Primitives.ToggleButton
            {
                Style = (Style)DirectoryLayer.FindResource("DirectoryGroupButton"),
                Content = $"{title} · {members.Count}",
                IsChecked = expanded, IsEnabled = members.Count > 0,
                ToolTip = expanded ? "折叠分组" : "展开分组", Tag = id
            };
            AutomationProperties.SetName(header, title);
            void ToggleGroup(object sender, RoutedEventArgs e)
            {
                if (header.IsChecked == true) _collapsedDirectoryGroups.Remove(id);
                else _collapsedDirectoryGroups.Add(id);
                bool restoreFocus = header.IsKeyboardFocused;
                RefreshNoteDirectory(preserveScroll: true);
                if (restoreFocus)
                    NoteDirectoryRows.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>()
                        .FirstOrDefault(button => Equals(button.Tag, id))?.Focus();
            }
            header.Checked += ToggleGroup;
            header.Unchecked += ToggleGroup;
            NoteDirectoryRows.Children.Add(header);
            if (expanded)
                foreach (var member in members) AddRow(member, nested: true);
        }
        if (loose.Count > 0 && visibleGroups.Length > 0) AddHeading("未分组", loose.Count);
        foreach (var entry in loose) AddRow(entry, nested: false);
        DirectoryCount.Text = $"{entries.Length} 项";
        NoteDirectoryEmpty.Text = "这个分类还没有内容。";
        NoteDirectoryEmpty.Visibility = NoteDirectoryRows.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DirectoryScroll.ScrollToVerticalOffset(scroll);
        PlaceDirectoryControls();
    }

    private void JumpToDirectoryEntry(string id)
    {
        var item = _doc.Items.FirstOrDefault(entry => entry.Id == id && entry.Type != BoardItemType.Group);
        if (item is null) return;
        // Keep the list open so other entries can be selected until the bubble is toggled.
        StopDirectoryTravel(save: false);
        Surface.SetSelection(new HashSet<string> { id });
        UpdateNoteBar();
        UpdateVideoScrubber();
        Surface.Focus();

        Rect bounds = BoardStorageService.ComputeCombinedBounds(new[] { item });
        if (bounds.IsEmpty) return;
        var camera = _doc.Camera;
        double width = Math.Max(100, Surface.ActualWidth), height = Math.Max(100, Surface.ActualHeight);
        double fromZoom = camera.Zoom;
        double fitLimit = Math.Max(0.05, Math.Min((width - 96) / Math.Max(1, bounds.Width),
                                                   (height - 96) / Math.Max(1, bounds.Height)));
        // Keep a little breathing room around the target, with a restrained final zoom.
        double framedZoom = Math.Min(fitLimit, Math.Clamp(fitLimit * .88, fromZoom * .82, fromZoom * 1.30));
        double targetZoom = Math.Clamp(framedZoom, 0.05, 6.0);
        double fromPanX = camera.PanX, fromPanY = camera.PanY;
        double targetX = bounds.X + bounds.Width / 2, targetY = bounds.Y + bounds.Height / 2;
        double fromScreenX = targetX * fromZoom + fromPanX, fromScreenY = targetY * fromZoom + fromPanY;
        double distance = new Vector(fromScreenX - width / 2, fromScreenY - height / 2).Length;
        double reveal = .045 + .18 * Math.Clamp(distance / Math.Max(480, width * 1.5), 0, 1);
        void SetCamera(double position, double zoomProgress, double breath = 0)
        {
            double zoom = Math.Max(0.05, fromZoom * Math.Pow(targetZoom / fromZoom, zoomProgress) * (1 - reveal * breath));
            double x = fromScreenX + (Math.Max(100, Surface.ActualWidth) / 2 - fromScreenX) * position;
            double y = fromScreenY + (Math.Max(100, Surface.ActualHeight) / 2 - fromScreenY) * position;
            camera.Zoom = zoom;
            camera.PanX = x - targetX * zoom;
            camera.PanY = y - targetY * zoom;
            Surface.SyncMediaVisibility();
            Surface.InvalidateVisual();
        }
        if (!SystemParameters.ClientAreaAnimation || (distance < 1 && Math.Abs(fromZoom - targetZoom) < .001))
        {
            SetCamera(1, 1);
            MarkDirty();
            return;
        }

        double duration = Math.Clamp(275 + distance * .18, 300, 610);
        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
        _directoryTravel = timer;
        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, watch.Elapsed.TotalMilliseconds / duration);
            // Smootherstep has zero velocity and acceleration at both ends.
            double eased = t * t * t * (10 + t * (-15 + t * 6));
            double breath = Math.Sin(Math.PI * t);
            SetCamera(eased, eased, breath * breath);
            if (t >= 1) StopDirectoryTravel(save: true);
        };
        timer.Start();
    }

    private void StopDirectoryTravel(bool save)
    {
        if (_directoryTravel is null) return;
        _directoryTravel.Stop();
        _directoryTravel = null;
        if (save) MarkDirty();
    }

    private void OpenNoteDirectoryTitleEditor(BoardItem note)
    {
        NoteDirectoryBubble.IsChecked = false;
        _editingNote = note;
        _editorMode = EditorMode.NoteDirectoryTitle;
        TxtEditorTitle.Text = "设置目录标题（Enter 保存；留空则使用便签首行）";
        TxtNoteInput.Text = note.Caption;
        NoteEditorOverlay.Visibility = Visibility.Visible;
        TxtNoteInput.Focus();
        TxtNoteInput.SelectAll();
    }

    private void NoteDirectoryRename_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelectedSingleNote() is { } note) OpenNoteDirectoryTitleEditor(note);
    }
}
