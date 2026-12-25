using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnipPin.Models;
using SnipPin.Services;

namespace SnipPin.Controls;

/// <summary>
/// Renders annotations (including fast live Mosaic/Blur raster layers) in exact 1:1 image pixel coordinates.
/// </summary>
public sealed class AnnotationSurface : FrameworkElement
{
    private BitmapSource? _baseImage;
    private BitmapSource? _rasterCache;
    private readonly List<AnnotationItem> _items = new();
    private readonly Stack<List<AnnotationItem>> _undoStack = new();
    private readonly Stack<List<AnnotationItem>> _redoStack = new();
    private AnnotationItem? _activeItem;
    private int _stepCounter = 1;

    public IReadOnlyList<AnnotationItem> Items => _items;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int NextStepNumber => _stepCounter;

    public event Action? StateChanged;

    public void SetBaseImage(BitmapSource? image)
    {
        _baseImage = image;
        RebuildRasterCache();
        InvalidateVisual();
    }

    public void LoadItems(IEnumerable<AnnotationItem> items)
    {
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        _activeItem = null;
        int maxStep = 0;
        foreach (var it in items)
        {
            _items.Add(it.Clone());
            if (it.Tool == AnnotationTool.Step && it.StepNumber > maxStep)
                maxStep = it.StepNumber;
        }
        _stepCounter = maxStep + 1;
        RebuildRasterCache();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void Clear()
    {
        if (_items.Count == 0 && _undoStack.Count == 0) return;
        _items.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        _activeItem = null;
        _stepCounter = 1;
        RebuildRasterCache();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void BeginItem(AnnotationItem item)
    {
        PushUndoSnapshot();
        _redoStack.Clear();
        if (item.Tool == AnnotationTool.Step)
            item.StepNumber = _stepCounter++;
        _activeItem = item;
        InvalidateVisual();
    }

    public void UpdateActiveItem(Point pt, bool constrainShift)
    {
        if (_activeItem == null) return;

        switch (_activeItem.Tool)
        {
            case AnnotationTool.Brush:
            case AnnotationTool.Marker:
                if (_activeItem.Points.Count == 0 || (pt - _activeItem.Points[^1]).Length >= 1.5)
                    _activeItem.Points.Add(pt);
                break;

            case AnnotationTool.Mosaic:
            case AnnotationTool.Blur:
                if (_activeItem.Points.Count == 0 || (pt - _activeItem.Points[^1]).Length >= 4.0)
                {
                    _activeItem.Points.Add(pt);
                    if (_rasterCache != null)
                    {
                        var recent = _activeItem.Points.Count >= 2
                            ? new[] { _activeItem.Points[^2], _activeItem.Points[^1] }
                            : new[] { _activeItem.Points[^1] };
                        if (_activeItem.Tool == AnnotationTool.Mosaic)
                            _rasterCache = ImageProcessor.ApplyMosaic(_rasterCache, recent, _activeItem.MosaicSize, _activeItem.MosaicSize * 2);
                        else
                            _rasterCache = ImageProcessor.ApplyBlur(_rasterCache, recent, Math.Max(4, _activeItem.MosaicSize / 2 + 2), Math.Max(14, _activeItem.MosaicSize * 2));
                    }
                }
                break;

            case AnnotationTool.Rectangle:
            case AnnotationTool.Ellipse:
                if (constrainShift)
                {
                    double dx = pt.X - _activeItem.Start.X;
                    double dy = pt.Y - _activeItem.Start.Y;
                    double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    _activeItem.End = new Point(
                        _activeItem.Start.X + (dx >= 0 ? side : -side),
                        _activeItem.Start.Y + (dy >= 0 ? side : -side));
                }
                else
                {
                    _activeItem.End = pt;
                }
                break;

            case AnnotationTool.Line:
            case AnnotationTool.Arrow:
                if (constrainShift)
                {
                    double dx = pt.X - _activeItem.Start.X;
                    double dy = pt.Y - _activeItem.Start.Y;
                    double angle = Math.Atan2(dy, dx);
                    double snapped = Math.Round(angle / (Math.PI / 4)) * (Math.PI / 4);
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    _activeItem.End = new Point(
                        _activeItem.Start.X + Math.Cos(snapped) * len,
                        _activeItem.Start.Y + Math.Sin(snapped) * len);
                }
                else
                {
                    _activeItem.End = pt;
                }
                break;

            default:
                _activeItem.End = pt;
                break;
        }

        InvalidateVisual();
    }

    public void CommitActiveItem()
    {
        if (_activeItem == null) return;
        var item = _activeItem;
        _activeItem = null;

        bool keep = item.Tool switch
        {
            AnnotationTool.Text => !string.IsNullOrWhiteSpace(item.Text),
            AnnotationTool.Step => true,
            AnnotationTool.Brush or AnnotationTool.Marker or AnnotationTool.Mosaic or AnnotationTool.Blur => item.Points.Count > 0,
            _ => (item.End - item.Start).Length >= 2.0
        };

        if (keep)
        {
            _items.Add(item);
        }
        else
        {
            if (_undoStack.Count > 0) _undoStack.Pop();
            if (item.Tool == AnnotationTool.Step && _stepCounter > 1) _stepCounter--;
        }

        RebuildRasterCache();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public void AddCommittedItem(AnnotationItem item)
    {
        PushUndoSnapshot();
        _redoStack.Clear();
        if (item.Tool == AnnotationTool.Step)
            item.StepNumber = _stepCounter++;
        _items.Add(item);
        RebuildRasterCache();
        InvalidateVisual();
        StateChanged?.Invoke();
    }

    public bool EraseAt(Point pt)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].HitTest(pt, 9.0))
            {
                PushUndoSnapshot();
                _redoStack.Clear();
                _items.RemoveAt(i);
                RebuildRasterCache();
                InvalidateVisual();
                StateChanged?.Invoke();
                return true;
            }
        }
        return false;
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0) return false;
        _redoStack.Push(CloneItems());
        var prev = _undoStack.Pop();
        _items.Clear();
        _items.AddRange(prev);
        RecalcStepCounter();
        RebuildRasterCache();
        InvalidateVisual();
        StateChanged?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0) return false;
        _undoStack.Push(CloneItems());
        var next = _redoStack.Pop();
        _items.Clear();
        _items.AddRange(next);
        RecalcStepCounter();
        RebuildRasterCache();
        InvalidateVisual();
        StateChanged?.Invoke();
        return true;
    }

    public List<AnnotationItem> CloneItems()
    {
        var copy = new List<AnnotationItem>(_items.Count);
        foreach (var it in _items) copy.Add(it.Clone());
        return copy;
    }

    public BitmapSource? RenderFlattened()
    {
        if (_baseImage == null) return null;
        if (_items.Count == 0) return _baseImage;
        return ImageProcessor.BuildAnnotatedBitmap(_baseImage, _items);
    }

    private void PushUndoSnapshot()
    {
        _undoStack.Push(CloneItems());
        // Cap undo stack
        if (_undoStack.Count > 60)
        {
            var arr = _undoStack.ToArray();
            _undoStack.Clear();
            for (int i = 59; i >= 0; i--)
                _undoStack.Push(arr[i]);
        }
    }

    private void RecalcStepCounter()
    {
        int max = 0;
        foreach (var it in _items)
            if (it.Tool == AnnotationTool.Step && it.StepNumber > max)
                max = it.StepNumber;
        _stepCounter = max + 1;
    }

    private void RebuildRasterCache()
    {
        if (_baseImage == null)
        {
            _rasterCache = null;
            return;
        }

        BitmapSource current = _baseImage;
        foreach (var item in _items)
        {
            if (item.Tool == AnnotationTool.Mosaic)
                current = ImageProcessor.ApplyMosaic(current, item.Points, item.MosaicSize, item.MosaicSize * 2);
            else if (item.Tool == AnnotationTool.Blur)
                current = ImageProcessor.ApplyBlur(current, item.Points, Math.Max(4, item.MosaicSize / 2 + 2), Math.Max(14, item.MosaicSize * 2));
        }
        _rasterCache = current;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_baseImage == null) return;

        // Only paint the cached raster base image when actual raster annotations (Mosaic/Blur) exist.
        // Both SnipOverlayWindow and PinWindow already render the live image underneath AnnotationSurface,
        // so skipping unchanged _baseImage prevents stale cropped pixels from ghosting during selection move/resize.
        if (_rasterCache != null && !ReferenceEquals(_rasterCache, _baseImage))
            dc.DrawImage(_rasterCache, new Rect(0, 0, _baseImage.PixelWidth, _baseImage.PixelHeight));

        foreach (var item in _items)
        {
            if (item.Tool is AnnotationTool.Mosaic or AnnotationTool.Blur)
                continue;
            ImageProcessor.DrawAnnotation(dc, item);
        }

        if (_activeItem != null && _activeItem.Tool is not (AnnotationTool.Mosaic or AnnotationTool.Blur or AnnotationTool.Text))
        {
            ImageProcessor.DrawAnnotation(dc, _activeItem);
        }
    }
}
