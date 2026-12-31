using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnipPin.Models;
using SnipPin.Services;

namespace SnipPin.Controls;

public sealed class BoardCanvasSurface : FrameworkElement
{
    private BoardDocument _doc = new();
    private BoardThumbnailService? _thumbs;
    private BoardMediaHost? _media;
    private HashSet<string> _selectedIds = new();
    private Rect _marqueeWorld = Rect.Empty;
    private bool _showMarquee;
    private readonly Dictionary<string, Rect> _captionScreenRects = new();
    private readonly Dictionary<string, Rect> _groupHeaderScreenRects = new();
    private string? _hoveredId;

    public BoardDocument Document => _doc;
    public HashSet<string> SelectedIds => _selectedIds;

    public void Bind(BoardDocument doc, BoardThumbnailService? thumbs, BoardMediaHost? media)
    {
        _doc = doc;
        _thumbs = thumbs;
        _media = media;
        InvalidateVisual();
    }

    public void SetSelection(HashSet<string> ids)
    {
        _selectedIds = ids;
        InvalidateVisual();
    }

    public void SetHovered(string? id)
    {
        if (_hoveredId == id) return;
        _hoveredId = id;
        InvalidateVisual();
    }

    public void SetMarquee(Rect worldRect, bool visible)
    {
        _marqueeWorld = worldRect;
        _showMarquee = visible;
        InvalidateVisual();
    }

    public Point ScreenToWorld(Point screenPt)
    {
        double z = Math.Max(0.05, _doc.Camera.Zoom);
        return new Point((screenPt.X - _doc.Camera.PanX) / z, (screenPt.Y - _doc.Camera.PanY) / z);
    }

    public Point WorldToScreen(Point worldPt)
    {
        double z = Math.Max(0.05, _doc.Camera.Zoom);
        return new Point(worldPt.X * z + _doc.Camera.PanX, worldPt.Y * z + _doc.Camera.PanY);
    }

    public Rect GetWorldViewport(double viewW, double viewH)
    {
        var tl = ScreenToWorld(new Point(0, 0));
        var br = ScreenToWorld(new Point(viewW, viewH));
        return new Rect(tl, br);
    }

    public BoardItem? HitTestItem(Point worldPt)
    {
        for (int i = _doc.Items.Count - 1; i >= 0; i--)
        {
            var it = _doc.Items[i];
            if (it.HitTest(worldPt))
                return it;
        }
        return null;
    }

    public BoardItem? HitTestItemOrCaption(Point screenPt)
    {
        var worldPt = ScreenToWorld(screenPt);

        // 1. Non-group items (topmost first): caption pill or card body
        foreach (var it in _doc.Items.Where(i => i.Type != BoardItemType.Group).OrderByDescending(i => i.ZIndex))
        {
            if (_captionScreenRects.TryGetValue(it.Id, out var capRect) && capRect.Contains(screenPt))
                return it;
            if (it.HitTest(worldPt))
                return it;
        }

        // 2. Group frames (topmost first): header tab or border band only so empty interior passes through to marquee select
        foreach (var g in _doc.Items.Where(i => i.Type == BoardItemType.Group).OrderByDescending(i => i.ZIndex))
        {
            if (_groupHeaderScreenRects.TryGetValue(g.Id, out var hdrRect) && hdrRect.Contains(screenPt))
                return g;
            var tl = WorldToScreen(new Point(g.X, g.Y));
            var br = WorldToScreen(new Point(g.X + g.Width, g.Y + g.Height));
            var sr = new Rect(tl, br);
            const double edgeTol = 8.0;
            bool inOuter = sr.Left - edgeTol <= screenPt.X && screenPt.X <= sr.Right + edgeTol
                        && sr.Top - edgeTol <= screenPt.Y && screenPt.Y <= sr.Bottom + edgeTol;
            bool inInner = sr.Left + edgeTol < screenPt.X && screenPt.X < sr.Right - edgeTol
                        && sr.Top + edgeTol < screenPt.Y && screenPt.Y < sr.Bottom - edgeTol;
            if (inOuter && !inInner)
                return g;
        }
        return null;
    }

    public bool IsOnCaption(BoardItem item, Point screenPt) =>
        _captionScreenRects.TryGetValue(item.Id, out var capRect) && capRect.Contains(screenPt);

    public bool IsOnGroupHeader(BoardItem item, Point screenPt) =>
        _groupHeaderScreenRects.TryGetValue(item.Id, out var hdrRect) && hdrRect.Contains(screenPt);

    /// <summary>
    /// Hit-tests resize handles of a single selected unlocked item (in screen-pixel tolerance).
    /// Returns: 0=None, 1=TopLeft, 2=TopRight, 3=BottomRight, 4=BottomLeft, 5=Top, 6=Right, 7=Bottom, 8=Left.
    /// Notes and Groups expose all 8 handles for free horizontal/vertical stretching.
    /// </summary>
    public int HitTestCornerHandle(BoardItem item, Point screenPt, double radiusPx = 9.0)
    {
        if (item.Locked) return 0;
        var handles = GetScreenResizeHandles(item);
        for (int i = 0; i < handles.Length; i++)
        {
            if (Math.Abs(screenPt.X - handles[i].X) <= radiusPx &&
                Math.Abs(screenPt.Y - handles[i].Y) <= radiusPx)
                return i + 1;
        }
        return 0;
    }

    public Point[] GetScreenResizeHandles(BoardItem item)
    {
        var c = GetScreenCorners(item);
        if (item.Type is not (BoardItemType.Note or BoardItemType.Group))
            return c;
        return new[]
        {
            c[0], c[1], c[2], c[3],
            new Point((c[0].X + c[1].X) * 0.5, (c[0].Y + c[1].Y) * 0.5), // 5=Top
            new Point((c[1].X + c[2].X) * 0.5, (c[1].Y + c[2].Y) * 0.5), // 6=Right
            new Point((c[2].X + c[3].X) * 0.5, (c[2].Y + c[3].Y) * 0.5), // 7=Bottom
            new Point((c[3].X + c[0].X) * 0.5, (c[3].Y + c[0].Y) * 0.5)  // 8=Left
        };
    }

    public Point[] GetScreenCorners(BoardItem item)
    {
        var c = item.GetCenter();
        double hw = item.Width * 0.5;
        double hh = item.Height * 0.5;
        double rad = item.Rotation * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);

        Point[] local = { new(-hw, -hh), new(hw, -hh), new(hw, hh), new(-hw, hh) };
        Point[] screen = new Point[4];
        for (int i = 0; i < 4; i++)
        {
            double wx = c.X + local[i].X * cos - local[i].Y * sin;
            double wy = c.Y + local[i].X * sin + local[i].Y * cos;
            screen[i] = WorldToScreen(new Point(wx, wy));
        }
        return screen;
    }

    public void SyncMediaVisibility()
    {
        if (_media == null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var vp = GetWorldViewport(ActualWidth, ActualHeight);
        vp.Inflate(80 / Math.Max(0.05, _doc.Camera.Zoom), 80 / Math.Max(0.05, _doc.Camera.Zoom));

        var visible = new HashSet<string>();
        foreach (var it in _doc.Items)
        {
            if (it.Type is BoardItemType.Gif or BoardItemType.Video)
            {
                var r = it.GetWorldBounds();
                r.Inflate(Math.Max(r.Width, r.Height) * 0.25, Math.Max(r.Width, r.Height) * 0.25);
                if (vp.IntersectsWith(r))
                    visible.Add(it.Id);
            }
        }
        _media.SyncVisibleItems(_doc.Items, visible);
    }

    public RenderTargetBitmap RenderSnapshot(int width, int height)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            RenderScene(dc, width, height);
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        RenderScene(dc, ActualWidth, ActualHeight);
    }

    private void RenderScene(DrawingContext dc, double viewW, double viewH)
    {
        if (viewW <= 0 || viewH <= 0) return;

        var bgColor = ColorHelper.ParseHexOrDefault(_doc.Camera.BackgroundHex, Color.FromRgb(35, 37, 42));
        var bgBrush = new SolidColorBrush(bgColor);
        bgBrush.Freeze();
        dc.DrawRectangle(bgBrush, null, new Rect(0, 0, viewW, viewH));

        double zoom = Math.Clamp(_doc.Camera.Zoom, 0.05, 16.0);

        // Optional subtle infinite dot grid
        if (_doc.Camera.ShowGrid)
            DrawDotGrid(dc, viewW, viewH, bgColor, zoom);

        var worldVp = GetWorldViewport(viewW, viewH);
        double cullPad = 48.0 / zoom;
        worldVp.Inflate(cullPad, cullPad);
        _captionScreenRects.Clear();
        _groupHeaderScreenRects.Clear();
        bool lightCanvas = ColorHelper.IsLightColor(bgColor);

        // Pass 1: Draw Group Frames behind all regular cards
        foreach (var group in _doc.Items.Where(i => i.Type == BoardItemType.Group).OrderBy(i => i.ZIndex))
        {
            var gr = group.GetWorldBounds();
            var gc = gr;
            gc.Inflate(40 / zoom, 60 / zoom);
            if (!worldVp.IntersectsWith(gc)) continue;
            DrawGroupFrame(dc, group, lightCanvas, _selectedIds.Contains(group.Id), _hoveredId == group.Id, zoom);
        }

        // Pass 1.5: Draw subtle binding connectors between head-notes and their parent cards
        DrawBindingConnectors(dc, lightCanvas);

        // Pass 2: Draw regular items ordered by ZIndex
        foreach (var item in _doc.Items.Where(i => i.Type != BoardItemType.Group).OrderBy(i => i.ZIndex))
        {
            var bounds = item.GetWorldBounds();
            var cullRect = bounds;
            double diagPad = Math.Abs(item.Rotation % 360) > 0.1 ? Math.Max(bounds.Width, bounds.Height) * 0.45 : 0;
            cullRect.Inflate(diagPad, diagPad + (string.IsNullOrWhiteSpace(item.Caption) ? 0 : 80 / zoom));
            if (!worldVp.IntersectsWith(cullRect))
                continue;

            DrawItem(dc, item, zoom);
            if (item.Type != BoardItemType.Note && !string.IsNullOrWhiteSpace(item.Caption))
                DrawCaptionPill(dc, item, lightCanvas, _selectedIds.Contains(item.Id));
        }

        // Draw selection outlines & handles in screen space (always crisp 1.5px regardless of zoom!)
        if (_selectedIds.Count > 0)
        {
            var selPen = new Pen(new SolidColorBrush(Color.FromRgb(42, 148, 255)), 1.8);
            selPen.Freeze();
            var lockPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 174, 0)), 1.8) { DashStyle = DashStyles.Dash };
            lockPen.Freeze();
            var handleFill = Brushes.White;
            var handlePen = new Pen(new SolidColorBrush(Color.FromRgb(42, 148, 255)), 1.5);
            handlePen.Freeze();

            bool showHandles = _selectedIds.Count == 1;
            foreach (var item in _doc.Items)
            {
                if (!_selectedIds.Contains(item.Id)) continue;
                var corners = GetScreenCorners(item);
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(corners[0], false, true);
                    ctx.PolyLineTo(new[] { corners[1], corners[2], corners[3] }, true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(null, item.Locked ? lockPen : selPen, geo);

                if (showHandles && !item.Locked)
                {
                    var handles = GetScreenResizeHandles(item);
                    for (int hi = 0; hi < handles.Length; hi++)
                    {
                        var hp = handles[hi];
                        if (hi < 4)
                            dc.DrawRoundedRectangle(handleFill, handlePen, new Rect(hp.X - 4.5, hp.Y - 4.5, 9, 9), 1.5, 1.5);
                        else if (hi is 4 or 6) // Top / Bottom horizontal edge grip
                            dc.DrawRoundedRectangle(handleFill, handlePen, new Rect(hp.X - 7, hp.Y - 3, 14, 6), 2.5, 2.5);
                        else // Right / Left vertical edge grip
                            dc.DrawRoundedRectangle(handleFill, handlePen, new Rect(hp.X - 3, hp.Y - 7, 6, 14), 2.5, 2.5);
                    }
                }
            }
        }

        // Draw marquee box selection
        if (_showMarquee && !_marqueeWorld.IsEmpty)
        {
            var p1 = WorldToScreen(_marqueeWorld.TopLeft);
            var p2 = WorldToScreen(_marqueeWorld.BottomRight);
            var mr = new Rect(p1, p2);
            var fill = new SolidColorBrush(Color.FromArgb(40, 42, 148, 255));
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(64, 168, 255)), 1.2);
            fill.Freeze(); pen.Freeze();
            dc.DrawRectangle(fill, pen, mr);
        }
    }

    private void DrawDotGrid(DrawingContext dc, double viewW, double viewH, Color bg, double zoom)
    {
        double baseStep = 40;
        double screenStep = baseStep * zoom;
        while (screenStep < 22) { baseStep *= 2; screenStep = baseStep * zoom; }
        while (screenStep > 96) { baseStep /= 2; screenStep = baseStep * zoom; }

        bool lightBg = ColorHelper.IsLightColor(bg);
        var dotColor = lightBg ? Color.FromArgb(42, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255);
        var dotBrush = new SolidColorBrush(dotColor);
        dotBrush.Freeze();

        var vp = GetWorldViewport(viewW, viewH);
        double startX = Math.Floor(vp.Left / baseStep) * baseStep;
        double startY = Math.Floor(vp.Top / baseStep) * baseStep;

        for (double wy = startY; wy <= vp.Bottom; wy += baseStep)
        {
            double sy = wy * zoom + _doc.Camera.PanY;
            for (double wx = startX; wx <= vp.Right; wx += baseStep)
            {
                double sx = wx * zoom + _doc.Camera.PanX;
                dc.DrawRectangle(dotBrush, null, new Rect(sx - 0.8, sy - 0.8, 1.6, 1.6));
            }
        }
    }

    private void DrawItem(DrawingContext dc, BoardItem item, double zoom)
    {
        double opacity = Math.Clamp(item.Opacity, 0.1, 1.0);
        var center = item.GetCenter();
        var localRect = new Rect(-item.Width * 0.5, -item.Height * 0.5, item.Width, item.Height);

        dc.PushTransform(new TranslateTransform(_doc.Camera.PanX, _doc.Camera.PanY));
        dc.PushTransform(new ScaleTransform(zoom, zoom));
        dc.PushTransform(new TranslateTransform(center.X, center.Y));
        if (Math.Abs(item.Rotation) > 0.01)
            dc.PushTransform(new RotateTransform(item.Rotation));
        if (item.FlipX || item.FlipY)
            dc.PushTransform(new ScaleTransform(item.FlipX ? -1 : 1, item.FlipY ? -1 : 1));
        if (opacity < 0.999)
            dc.PushOpacity(opacity);

        // Subtle card shadow border
        var shadowBrush = new SolidColorBrush(Color.FromArgb(55, 0, 0, 0));
        shadowBrush.Freeze();
        dc.DrawRectangle(shadowBrush, null, new Rect(localRect.X + 2 / zoom, localRect.Y + 3 / zoom, localRect.Width, localRect.Height));

        if (item.Missing)
        {
            DrawMissingPlaceholder(dc, item, localRect, zoom);
        }
        else if (item.Type == BoardItemType.Note)
        {
            DrawNoteCard(dc, item, localRect);
        }
        else if (item.Type == BoardItemType.Color)
        {
            DrawColorCard(dc, item, localRect);
        }
        else
        {
            BitmapSource? img = _media?.GetActiveFrame(item.Id);
            if (img != null && item.Grayscale && _thumbs != null)
                img = _thumbs.GetGrayscale(img);

            if (img == null && _thumbs != null)
                img = _thumbs.GetBestImage(item, Math.Max(item.Width, item.Height) * zoom, out _);

            if (img != null)
            {
                dc.DrawImage(img, localRect);
            }
            else
            {
                var phBg = new SolidColorBrush(Color.FromRgb(46, 50, 60));
                var phPen = new Pen(new SolidColorBrush(Color.FromRgb(78, 86, 102)), 1.0 / zoom);
                phBg.Freeze(); phPen.Freeze();
                dc.DrawRectangle(phBg, phPen, localRect);
                DrawCenteredText(dc, "加载中...", 13 / Math.Max(0.4, zoom), Color.FromRgb(170, 180, 198), localRect);
            }

            // Type / status pill badges (kept crisp relative to zoom)
            if (item.Type is BoardItemType.Gif or BoardItemType.Video || item.Locked || item.Grayscale)
                DrawCardBadges(dc, item, localRect, zoom);
        }

        // Hover hairline
        if (_hoveredId == item.Id && !_selectedIds.Contains(item.Id))
        {
            var hp = new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), 1.0 / zoom);
            hp.Freeze();
            dc.DrawRectangle(null, hp, localRect);
        }

        if (opacity < 0.999) dc.Pop();
        if (item.FlipX || item.FlipY) dc.Pop();
        if (Math.Abs(item.Rotation) > 0.01) dc.Pop();
        dc.Pop(); // center translate
        dc.Pop(); // zoom
        dc.Pop(); // pan
    }

    private static void DrawMissingPlaceholder(DrawingContext dc, BoardItem item, Rect r, double zoom)
    {
        var bg = new SolidColorBrush(Color.FromRgb(56, 36, 38));
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(235, 110, 95)), 1.5 / zoom) { DashStyle = DashStyles.Dash };
        bg.Freeze(); pen.Freeze();
        dc.DrawRectangle(bg, pen, r);

        string name = string.IsNullOrEmpty(item.File) ? "未知文件" : System.IO.Path.GetFileName(item.File);
        DrawCenteredText(dc, $"素材缺失\n{name}\n(右键重定位)", Math.Clamp(13 / zoom, 9, 22), Color.FromRgb(255, 186, 178), r);
    }

    public static Size MeasureNoteAutoSize(BoardItem item, bool isBound)
    {
        string text = string.IsNullOrWhiteSpace(item.Text) ? "(双击编辑便签)" : item.Text;
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"),
            Math.Clamp(item.FontSize, 10, 72),
            Brushes.White,
            1.0)
        {
            MaxTextWidth = 800
        };
        double padX = isBound ? 20 : 16;
        double padY = 10;
        double w = Math.Max(64, Math.Ceiling(ft.Width) + padX * 2);
        double h = Math.Max(38, Math.Ceiling(ft.Height) + padY * 2);
        return new Size(w, h);
    }

    private void DrawNoteCard(DrawingContext dc, BoardItem item, Rect r)
    {
        var bg = item.DarkTheme ? Color.FromRgb(36, 39, 48) : Color.FromRgb(255, 250, 220);
        var defaultFg = item.DarkTheme ? Color.FromRgb(235, 240, 248) : Color.FromRgb(36, 40, 48);
        var fg = !string.IsNullOrWhiteSpace(item.TextColorHex)
            ? ColorHelper.ParseHexOrDefault(item.TextColorHex, defaultFg)
            : defaultFg;
        bool isBound = !string.IsNullOrEmpty(item.BoundParentId) && _doc.Items.Any(i => i.Id == item.BoundParentId);
        var border = isBound
            ? Color.FromArgb(190, 58, 141, 255)
            : (item.DarkTheme ? Color.FromRgb(74, 82, 98) : Color.FromRgb(226, 212, 152));
        var bgBrush = new SolidColorBrush(bg);
        var borderPen = new Pen(new SolidColorBrush(border), 1.5);
        bgBrush.Freeze(); borderPen.Freeze();
        dc.DrawRoundedRectangle(bgBrush, borderPen, r, 6, 6);

        string text = string.IsNullOrWhiteSpace(item.Text) ? "(双击编辑便签)" : item.Text;
        double maxTextW = Math.Max(20, r.Width - 24);
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"),
            Math.Clamp(item.FontSize, 10, 72),
            new SolidColorBrush(fg),
            1.0)
        {
            MaxTextWidth = maxTextW,
            MaxTextHeight = Math.Max(20, r.Height - 16),
            TextAlignment = item.TextCentered ? TextAlignment.Center : TextAlignment.Left,
            Trimming = TextTrimming.CharacterEllipsis
        };
        double originY = item.TextCentered
            ? r.Y + Math.Max(6, (r.Height - ft.Height) * 0.5)
            : r.Y + 10;
        dc.DrawText(ft, new Point(r.X + 12, originY));

        if (isBound)
        {
            var dotBrush = new SolidColorBrush(Color.FromRgb(58, 141, 255));
            dotBrush.Freeze();
            dc.DrawEllipse(dotBrush, null, new Point(r.Right - 9, r.Top + 9), 3.4, 3.4);
        }
    }

    private void DrawBindingConnectors(DrawingContext dc, bool lightCanvas)
    {
        foreach (var note in _doc.Items)
        {
            if (note.Type != BoardItemType.Note || string.IsNullOrEmpty(note.BoundParentId)) continue;
            var parent = _doc.Items.FirstOrDefault(i => i.Id == note.BoundParentId);
            if (parent == null) continue;

            var pCorners = GetScreenCorners(parent);
            double pMinY = pCorners.Min(c => c.Y);
            double pMidX = (pCorners.Min(c => c.X) + pCorners.Max(c => c.X)) * 0.5;
            var nTop = WorldToScreen(new Point(note.X + note.Width * 0.5, note.Y + note.Height));

            bool active = _selectedIds.Contains(note.Id) || _selectedIds.Contains(parent.Id);
            var lineColor = active
                ? Color.FromArgb(220, 58, 141, 255)
                : (lightCanvas ? Color.FromArgb(115, 42, 120, 220) : Color.FromArgb(125, 88, 166, 255));
            var pen = new Pen(new SolidColorBrush(lineColor), active ? 2.0 : 1.4) { DashStyle = DashStyles.Dash };
            var dot = new SolidColorBrush(lineColor);
            pen.Freeze(); dot.Freeze();

            dc.DrawLine(pen, nTop, new Point(pMidX, pMinY));
            dc.DrawEllipse(dot, null, nTop, 3.0, 3.0);
            dc.DrawEllipse(dot, null, new Point(pMidX, pMinY), 3.0, 3.0);
        }
    }

    private static void DrawColorCard(DrawingContext dc, BoardItem item, Rect r)
    {
        var c = ColorHelper.ParseHexOrDefault(item.ColorHex, Color.FromRgb(32, 160, 255));
        var cardBg = new SolidColorBrush(Color.FromRgb(28, 30, 36));
        var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(70, 76, 90)), 1.2);
        cardBg.Freeze(); borderPen.Freeze();
        dc.DrawRoundedRectangle(cardBg, borderPen, r, 6, 6);

        double swH = Math.Max(20, r.Height * 0.58);
        dc.DrawRoundedRectangle(new SolidColorBrush(c), null, new Rect(r.X + 6, r.Y + 6, Math.Max(10, r.Width - 12), swH - 6), 4, 4);

        double fs = Math.Clamp(r.Height * 0.14, 9, 20);
        var ftHex = new FormattedText(
            ColorHelper.Format(c, ColorFormatMode.Hex),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            fs,
            Brushes.White,
            1.0);
        dc.DrawText(ftHex, new Point(r.X + 10, r.Y + swH + 6));

        if (r.Height >= 76)
        {
            var ftRgb = new FormattedText(
                ColorHelper.FormatRgbFunc(c),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Consolas"),
                Math.Max(8, fs * 0.78),
                new SolidColorBrush(Color.FromRgb(180, 188, 202)),
                1.0);
            dc.DrawText(ftRgb, new Point(r.X + 10, r.Y + swH + 8 + ftHex.Height));
        }
    }

    private void DrawCardBadges(DrawingContext dc, BoardItem item, Rect r, double zoom)
    {
        double inv = 1.0 / Math.Max(0.2, zoom);
        double x = r.X + 6 * inv;
        double y = r.Y + 6 * inv;
        double fs = 10 * inv;

        void DrawPill(string text, Color bgColor)
        {
            var ft = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                fs,
                Brushes.White,
                1.0);
            double pw = ft.Width + 10 * inv;
            double ph = ft.Height + 3 * inv;
            var bb = new SolidColorBrush(bgColor);
            bb.Freeze();
            dc.DrawRoundedRectangle(bb, null, new Rect(x, y, pw, ph), 3 * inv, 3 * inv);
            dc.DrawText(ft, new Point(x + 5 * inv, y + 1.5 * inv));
            x += pw + 4 * inv;
        }

        if (item.Type == BoardItemType.Gif)
            DrawPill(item.AutoPlay ? "GIF" : "GIF ❚❚", Color.FromArgb(215, 130, 62, 214));
        else if (item.Type == BoardItemType.Video)
        {
            string dur = item.DurationSeconds > 0
                ? $" {TimeSpan.FromSeconds(item.DurationSeconds):mm\\:ss}"
                : "";
            DrawPill((item.AutoPlay ? "MP4" : "MP4 ❚❚") + dur, Color.FromArgb(215, 28, 132, 240));
        }

        if (item.Grayscale)
            DrawPill("GRAY", Color.FromArgb(200, 90, 96, 108));
        if (item.Locked)
            DrawPill("LOCK", Color.FromArgb(215, 215, 140, 20));
    }

    private static void DrawCenteredText(DrawingContext dc, string text, double fontSize, Color color, Rect rect)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"),
            Math.Max(8, fontSize),
            new SolidColorBrush(color),
            1.0)
        {
            TextAlignment = TextAlignment.Center,
            MaxTextWidth = Math.Max(20, rect.Width - 16)
        };
        dc.DrawText(ft, new Point(rect.X + 8, rect.Y + Math.Max(4, (rect.Height - ft.Height) * 0.5)));
    }

    private void DrawCaptionPill(DrawingContext dc, BoardItem item, bool lightCanvas, bool selected)
    {
        var corners = GetScreenCorners(item);
        double minX = corners[0].X, maxX = corners[0].X, minY = corners[0].Y, maxY = corners[0].Y;
        for (int i = 1; i < 4; i++)
        {
            if (corners[i].X < minX) minX = corners[i].X;
            if (corners[i].X > maxX) maxX = corners[i].X;
            if (corners[i].Y < minY) minY = corners[i].Y;
            if (corners[i].Y > maxY) maxY = corners[i].Y;
        }
        double screenW = maxX - minX;
        if (screenW < 42) return;

        double maxTextW = Math.Clamp(Math.Max(screenW - 14, 110), 80, 380);
        var fg = lightCanvas ? Color.FromRgb(28, 33, 46) : Color.FromRgb(237, 242, 250);
        var ft = new FormattedText(
            item.Caption.Trim(),
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"),
            12,
            new SolidColorBrush(fg),
            1.0)
        {
            MaxTextWidth = maxTextW,
            MaxTextHeight = 48,
            TextAlignment = TextAlignment.Center,
            Trimming = TextTrimming.CharacterEllipsis
        };

        double pillW = ft.Width + 18;
        double pillH = ft.Height + 8;
        double centerX = (minX + maxX) * 0.5;
        double pillX = centerX - pillW * 0.5;
        double aboveY = minY - pillH - 6;
        var aboveRect = new Rect(pillX, aboveY, pillW, pillH);

        // If a bound head-note occupies the space above this card (at any zoom level),
        // flip the short caption pill cleanly below the card so they never overlap.
        bool blockedAbove = false;
        foreach (var note in _doc.Items)
        {
            if (note.Type != BoardItemType.Note || note.BoundParentId != item.Id) continue;
            var nc = GetScreenCorners(note);
            double nMinX = nc[0].X, nMaxX = nc[0].X, nMinY = nc[0].Y, nMaxY = nc[0].Y;
            for (int i = 1; i < 4; i++)
            {
                if (nc[i].X < nMinX) nMinX = nc[i].X;
                if (nc[i].X > nMaxX) nMaxX = nc[i].X;
                if (nc[i].Y < nMinY) nMinY = nc[i].Y;
                if (nc[i].Y > nMaxY) nMaxY = nc[i].Y;
            }
            var noteScreen = new Rect(nMinX - 6, nMinY - 6, (nMaxX - nMinX) + 12, (nMaxY - nMinY) + 12);
            if (aboveRect.IntersectsWith(noteScreen))
            {
                blockedAbove = true;
                break;
            }
        }

        double pillY = blockedAbove ? maxY + 6 : aboveY;
        var pillRect = new Rect(pillX, pillY, pillW, pillH);

        var bgColor = lightCanvas ? Color.FromArgb(232, 255, 255, 255) : Color.FromArgb(220, 22, 25, 32);
        var borderColor = selected
            ? Color.FromArgb(215, 42, 148, 255)
            : (lightCanvas ? Color.FromArgb(50, 0, 0, 0) : Color.FromArgb(64, 255, 255, 255));
        var bgBrush = new SolidColorBrush(bgColor);
        var borderPen = new Pen(new SolidColorBrush(borderColor), selected ? 1.3 : 1.0);
        bgBrush.Freeze(); borderPen.Freeze();

        dc.DrawRoundedRectangle(bgBrush, borderPen, pillRect, 4, 4);
        // FormattedText with TextAlignment.Center centers lines within [originX, originX + MaxTextWidth]
        dc.DrawText(ft, new Point(centerX - maxTextW * 0.5, pillY + 4));
        _captionScreenRects[item.Id] = pillRect;
    }

    private void DrawGroupFrame(DrawingContext dc, BoardItem group, bool lightCanvas, bool selected, bool hovered, double zoom)
    {
        var accent = ColorHelper.ParseHexOrDefault(group.ColorHex, Color.FromRgb(58, 141, 255));
        var tl = WorldToScreen(new Point(group.X, group.Y));
        var br = WorldToScreen(new Point(group.X + group.Width, group.Y + group.Height));
        var rect = new Rect(tl, br);
        if (rect.Width < 4 || rect.Height < 4) return;

        byte fillAlpha = (byte)(selected ? (lightCanvas ? 30 : 38) : (lightCanvas ? 18 : 24));
        byte borderAlpha = (byte)(selected ? 235 : (hovered ? 195 : 130));
        var fillBrush = new SolidColorBrush(Color.FromArgb(fillAlpha, accent.R, accent.G, accent.B));
        var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(borderAlpha, accent.R, accent.G, accent.B)), selected ? 1.8 : 1.25);
        if (group.Locked) borderPen.DashStyle = DashStyles.Dash;
        fillBrush.Freeze(); borderPen.Freeze();

        double corner = Math.Clamp(8 * Math.Min(1.0, zoom), 3, 10);
        dc.DrawRoundedRectangle(fillBrush, borderPen, rect, corner, corner);

        // Count enclosed non-group items
        var gb = group.GetWorldBounds();
        int memberCount = 0;
        foreach (var it in _doc.Items)
        {
            if (it.Type != BoardItemType.Group && gb.Contains(it.GetCenter()))
                memberCount++;
        }

        // Upright screen-space header tab flush above top-left corner
        string title = string.IsNullOrWhiteSpace(group.Text) ? "新分组" : group.Text.Trim();
        string suffix = memberCount > 0 ? $"  {memberCount}" : "";
        if (group.Locked) suffix += "  LOCK";

        var titleColor = lightCanvas ? Color.FromRgb(26, 32, 44) : Color.FromRgb(238, 243, 252);
        var ftTitle = new FormattedText(
            title,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            12,
            new SolidColorBrush(titleColor),
            1.0)
        {
            MaxTextWidth = Math.Clamp(Math.Max(rect.Width - 36, 90), 90, 320),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

        FormattedText? ftMeta = null;
        if (!string.IsNullOrEmpty(suffix))
        {
            ftMeta = new FormattedText(
                suffix,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Consolas"),
                10.5,
                new SolidColorBrush(lightCanvas ? Color.FromArgb(165, 30, 36, 48) : Color.FromArgb(175, 210, 220, 238)),
                1.0);
        }

        double tabH = Math.Max(22, ftTitle.Height + 6);
        double tabW = 10 + 7 + 6 + ftTitle.Width + (ftMeta?.Width ?? 0) + 10;
        var tabRect = new Rect(rect.Left, rect.Top - tabH - 3, tabW, tabH);

        var tabBg = new SolidColorBrush(lightCanvas
            ? Color.FromArgb(236, 255, 255, 255)
            : Color.FromArgb(230, 24, 27, 35));
        var tabPen = new Pen(new SolidColorBrush(Color.FromArgb(borderAlpha, accent.R, accent.G, accent.B)), selected ? 1.4 : 1.0);
        var dotBrush = new SolidColorBrush(accent);
        tabBg.Freeze(); tabPen.Freeze(); dotBrush.Freeze();

        dc.DrawRoundedRectangle(tabBg, tabPen, tabRect, 4, 4);
        dc.DrawEllipse(dotBrush, null, new Point(tabRect.Left + 11, tabRect.Top + tabH * 0.5), 3.6, 3.6);
        dc.DrawText(ftTitle, new Point(tabRect.Left + 20, tabRect.Top + (tabH - ftTitle.Height) * 0.5));
        if (ftMeta != null)
            dc.DrawText(ftMeta, new Point(tabRect.Left + 20 + ftTitle.Width, tabRect.Top + (tabH - ftMeta.Height) * 0.5 + 0.5));

        _groupHeaderScreenRects[group.Id] = tabRect;
    }
}
