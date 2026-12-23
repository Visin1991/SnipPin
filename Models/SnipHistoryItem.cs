using System;
using System.Collections.Generic;
using System.Windows.Media.Imaging;

namespace SnipPin.Models;

public sealed class SnipHistoryItem
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public PixelRect Selection { get; init; }
    public PixelRect ScreenOrigin { get; init; }
    public BitmapSource FullScreenshot { get; init; } = null!;
    public BitmapSource? CroppedResult { get; init; }
    public List<AnnotationItem> Annotations { get; init; } = new();

    public string Summary => $"{Timestamp:HH:mm:ss}  ·  {Selection.Width} × {Selection.Height}";
}
