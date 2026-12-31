using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Windows;

namespace SnipPin.Models;

public enum BoardItemType
{
    Image = 0,
    Gif = 1,
    Video = 2,
    Note = 3,
    Color = 4,
    Group = 5
}

public sealed class BoardCamera
{
    public double PanX { get; set; } = 0;
    public double PanY { get; set; } = 0;
    public double Zoom { get; set; } = 1.0;
    public string BackgroundHex { get; set; } = "#23252A";
    public bool ShowGrid { get; set; } = true;

    public BoardCamera Clone() => new()
    {
        PanX = PanX,
        PanY = PanY,
        Zoom = Zoom,
        BackgroundHex = BackgroundHex,
        ShowGrid = ShowGrid
    };
}

public sealed class BoardItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public BoardItemType Type { get; set; } = BoardItemType.Image;
    public string File { get; set; } = string.Empty; // Relative path inside project folder
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 320;
    public double Height { get; set; } = 240;
    public double Rotation { get; set; } = 0; // degrees (0, 90, 180, 270 or arbitrary)
    public bool FlipX { get; set; }
    public bool FlipY { get; set; }
    public double Opacity { get; set; } = 1.0;
    public int ZIndex { get; set; } = 0;
    public bool Locked { get; set; }
    public bool Grayscale { get; set; }

    // Note / Color / Caption / Binding fields
    public string Caption { get; set; } = string.Empty; // Optional upright text label bound above the card
    public string Text { get; set; } = string.Empty;
    public string TextColorHex { get; set; } = string.Empty; // Optional custom text color for Note cards
    public string BoundParentId { get; set; } = string.Empty; // Optional parent card Id for head-notes bound above media
    public string ColorHex { get; set; } = "#FFFDF0";
    public double FontSize { get; set; } = 16.0;
    public bool DarkTheme { get; set; } = false;
    public bool TextCentered { get; set; } = false; // Center note text horizontally and vertically
    public bool AutoFitSize { get; set; } = false;  // Auto-size note frame tightly to its text content

    // Media playback fields (GIF / Video)
    public bool Loop { get; set; } = true;
    public bool Muted { get; set; } = true;
    public double PlaybackRate { get; set; } = 1.0;
    public bool AutoPlay { get; set; } = true;

    // Cached natural metadata
    public int NaturalWidth { get; set; }
    public int NaturalHeight { get; set; }
    public double DurationSeconds { get; set; }

    // Runtime-only state
    [JsonIgnore]
    public bool Missing { get; set; }

    public Rect GetWorldBounds() => new(X, Y, Math.Max(16, Width), Math.Max(16, Height));

    public Point GetCenter() => new(X + Width * 0.5, Y + Height * 0.5);

    public bool HitTest(Point worldPt)
    {
        var center = GetCenter();
        double dx = worldPt.X - center.X;
        double dy = worldPt.Y - center.Y;
        if (Math.Abs(Rotation % 360) > 0.01)
        {
            double rad = -Rotation * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double rx = dx * cos - dy * sin;
            double ry = dx * sin + dy * cos;
            dx = rx;
            dy = ry;
        }
        return Math.Abs(dx) <= Width * 0.5 && Math.Abs(dy) <= Height * 0.5;
    }

    public BoardItem Clone() => new()
    {
        Id = Id,
        Type = Type,
        File = File,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        Rotation = Rotation,
        FlipX = FlipX,
        FlipY = FlipY,
        Opacity = Opacity,
        ZIndex = ZIndex,
        Locked = Locked,
        Grayscale = Grayscale,
        Caption = Caption,
        Text = Text,
        TextColorHex = TextColorHex,
        BoundParentId = BoundParentId,
        ColorHex = ColorHex,
        FontSize = FontSize,
        DarkTheme = DarkTheme,
        TextCentered = TextCentered,
        AutoFitSize = AutoFitSize,
        Loop = Loop,
        Muted = Muted,
        PlaybackRate = PlaybackRate,
        AutoPlay = AutoPlay,
        NaturalWidth = NaturalWidth,
        NaturalHeight = NaturalHeight,
        DurationSeconds = DurationSeconds,
        Missing = Missing
    };
}

public sealed class BoardDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Name { get; set; } = "未命名画布";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public BoardCamera Camera { get; set; } = new();
    public List<BoardItem> Items { get; set; } = new();
    public List<string> IgnoredFiles { get; set; } = new();

    public BoardDocument SnapshotLayout()
    {
        var doc = new BoardDocument
        {
            SchemaVersion = SchemaVersion,
            Name = Name,
            UpdatedAtUtc = UpdatedAtUtc,
            Camera = Camera.Clone(),
            Items = new List<BoardItem>(Items.Count),
            IgnoredFiles = new List<string>(IgnoredFiles)
        };
        foreach (var it in Items)
            doc.Items.Add(it.Clone());
        return doc;
    }
}
