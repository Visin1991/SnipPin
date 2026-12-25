using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnipPin.Models;

namespace SnipPin.Services;

/// <summary>
/// Manages disk-backed thumbnail caching (.snippin/thumbs/), natural dimension probing,
/// grayscale conversion cache, and bounded LRU full-resolution image decoding so large
/// reference boards stay fast and low-memory.
/// </summary>
public sealed class BoardThumbnailService : IDisposable
{
    private const int ThumbMaxWidth = 512;
    private const int MaxFullResCacheItems = 24;

    private readonly string _projectDir;
    private readonly string _thumbsDir;
    private readonly ConcurrentDictionary<string, BitmapSource> _thumbs = new();
    private readonly ConcurrentDictionary<string, byte> _pendingThumbs = new();

    private readonly object _lruLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> _fullResMap = new();
    private readonly LinkedList<(string Key, BitmapSource Image)> _fullResLru = new();
    private readonly ConcurrentDictionary<string, byte> _pendingFullRes = new();

    private readonly ConcurrentDictionary<BitmapSource, BitmapSource> _grayscaleCache = new();

    public event Action<BoardItem>? ThumbnailReady;

    public BoardThumbnailService(string projectDir)
    {
        _projectDir = projectDir;
        _thumbsDir = BoardStorageService.GetThumbsDir(projectDir);
        if (!Directory.Exists(_thumbsDir))
            Directory.CreateDirectory(_thumbsDir);
    }

    public BitmapSource? GetBestImage(BoardItem item, double screenPixelMaxDim, out bool isGrayApplied)
    {
        isGrayApplied = false;
        if (item.Missing) return null;

        BitmapSource? chosen = null;

        // If displayed large on screen and it's a static image, prefer full-resolution LOD
        if (item.Type == BoardItemType.Image && screenPixelMaxDim > 580)
        {
            chosen = TryGetFullRes(item);
            if (chosen == null)
                QueueFullResLoad(item);
        }

        if (chosen == null)
        {
            if (_thumbs.TryGetValue(item.Id, out var thumb))
                chosen = thumb;
            else
                QueueThumbnailLoad(item);
        }

        if (chosen != null && item.Grayscale)
        {
            chosen = GetGrayscale(chosen);
            isGrayApplied = true;
        }
        return chosen;
    }

    public BitmapSource GetGrayscale(BitmapSource source)
    {
        if (_grayscaleCache.TryGetValue(source, out var cached))
            return cached;

        try
        {
            var g = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
            var bgr = new FormatConvertedBitmap(g, PixelFormats.Bgr32, null, 0);
            bgr.Freeze();
            if (_grayscaleCache.Count > 120)
                _grayscaleCache.Clear();
            _grayscaleCache[source] = bgr;
            return bgr;
        }
        catch
        {
            return source;
        }
    }

    public void InvalidateItem(string itemId)
    {
        _thumbs.TryRemove(itemId, out _);
        lock (_lruLock)
        {
            if (_fullResMap.TryGetValue(itemId, out var node))
            {
                _fullResLru.Remove(node);
                _fullResMap.Remove(itemId);
            }
        }
    }

    public void QueueThumbnailLoad(BoardItem item)
    {
        if (item.Type is BoardItemType.Note or BoardItemType.Color or BoardItemType.Group || item.Missing)
            return;
        if (!_pendingThumbs.TryAdd(item.Id, 0))
            return;

        string fullPath = BoardStorageService.ResolveItemPath(_projectDir, item);
        _ = Task.Run(() =>
        {
            try
            {
                if (!File.Exists(fullPath))
                {
                    item.Missing = true;
                    ThumbnailReady?.Invoke(item);
                    return;
                }

                var fi = new FileInfo(fullPath);
                string cacheFile = Path.Combine(_thumbsDir, ComputeCacheKey(item.File, fi.Length, fi.LastWriteTimeUtc.Ticks) + ".png");

                BitmapSource? thumb = null;
                if (File.Exists(cacheFile))
                {
                    thumb = LoadPngFrozen(cacheFile);
                    if (item.NaturalWidth <= 0 || item.NaturalHeight <= 0)
                        ProbeDimensions(item, fullPath);
                }
                else
                {
                    thumb = GenerateAndCacheThumbnail(item, fullPath, cacheFile);
                }

                if (thumb != null)
                {
                    _thumbs[item.Id] = thumb;
                    ThumbnailReady?.Invoke(item);
                }
            }
            catch { }
            finally
            {
                _pendingThumbs.TryRemove(item.Id, out _);
            }
        });
    }

    public static void ProbeDimensions(BoardItem item, string fullPath)
    {
        try
        {
            if (item.Type == BoardItemType.Video)
            {
                var meta = MediaFoundationVideoReader.Probe(fullPath);
                if (meta.Width > 0 && meta.Height > 0)
                {
                    item.NaturalWidth = meta.Width;
                    item.NaturalHeight = meta.Height;
                }
                if (meta.DurationSeconds > 0)
                    item.DurationSeconds = meta.DurationSeconds;
            }
            else if (item.Type == BoardItemType.Gif)
            {
                var (_, w, h, _) = GifCompositor.ExtractPoster(fullPath, 64);
                if (w > 0 && h > 0)
                {
                    item.NaturalWidth = w;
                    item.NaturalHeight = h;
                }
            }
            else if (item.Type == BoardItemType.Image)
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (dec.Frames.Count > 0)
                {
                    item.NaturalWidth = dec.Frames[0].PixelWidth;
                    item.NaturalHeight = dec.Frames[0].PixelHeight;
                }
            }
        }
        catch { }
    }

    private BitmapSource? GenerateAndCacheThumbnail(BoardItem item, string fullPath, string cacheFile)
    {
        BitmapSource? thumb = null;

        if (item.Type == BoardItemType.Image)
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (dec.Frames.Count > 0)
            {
                item.NaturalWidth = dec.Frames[0].PixelWidth;
                item.NaturalHeight = dec.Frames[0].PixelHeight;
            }
            fs.Position = 0;

            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            if (item.NaturalWidth > ThumbMaxWidth)
                bi.DecodePixelWidth = ThumbMaxWidth;
            bi.StreamSource = fs;
            bi.EndInit();
            bi.Freeze();
            thumb = bi;
        }
        else if (item.Type == BoardItemType.Gif)
        {
            var (poster, w, h, _) = GifCompositor.ExtractPoster(fullPath, ThumbMaxWidth);
            if (w > 0 && h > 0)
            {
                item.NaturalWidth = w;
                item.NaturalHeight = h;
            }
            thumb = poster;
        }
        else if (item.Type == BoardItemType.Video)
        {
            var (poster, meta) = MediaFoundationVideoReader.ExtractPoster(fullPath, ThumbMaxWidth);
            if (meta.Width > 0 && meta.Height > 0)
            {
                item.NaturalWidth = meta.Width;
                item.NaturalHeight = meta.Height;
            }
            if (meta.DurationSeconds > 0)
                item.DurationSeconds = meta.DurationSeconds;
            thumb = poster;
        }

        if (thumb != null)
        {
            try
            {
                if (!Directory.Exists(_thumbsDir))
                    Directory.CreateDirectory(_thumbsDir);
                ScreenCaptureService.SaveBitmapToFile(thumb, cacheFile);
            }
            catch { }
        }
        return thumb;
    }

    private BitmapSource? TryGetFullRes(BoardItem item)
    {
        lock (_lruLock)
        {
            if (_fullResMap.TryGetValue(item.Id, out var node))
            {
                _fullResLru.Remove(node);
                _fullResLru.AddFirst(node);
                return node.Value.Image;
            }
        }
        return null;
    }

    private void QueueFullResLoad(BoardItem item)
    {
        if (!_pendingFullRes.TryAdd(item.Id, 0))
            return;

        string fullPath = BoardStorageService.ResolveItemPath(_projectDir, item);
        _ = Task.Run(() =>
        {
            try
            {
                if (!File.Exists(fullPath)) return;
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = fs;
                bi.EndInit();
                bi.Freeze();

                lock (_lruLock)
                {
                    if (_fullResMap.TryGetValue(item.Id, out var old))
                    {
                        _fullResLru.Remove(old);
                        _fullResMap.Remove(item.Id);
                    }
                    var node = _fullResLru.AddFirst((item.Id, (BitmapSource)bi));
                    _fullResMap[item.Id] = node;

                    while (_fullResLru.Count > MaxFullResCacheItems && _fullResLru.Last != null)
                    {
                        var tail = _fullResLru.Last;
                        _fullResLru.RemoveLast();
                        _fullResMap.Remove(tail.Value.Key);
                    }
                }
                ThumbnailReady?.Invoke(item);
            }
            catch { }
            finally
            {
                _pendingFullRes.TryRemove(item.Id, out _);
            }
        });
    }

    private static BitmapSource? LoadPngFrozen(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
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

    private static string ComputeCacheKey(string relativePath, long length, long ticks)
    {
        string raw = $"{relativePath.ToLowerInvariant()}|{length}|{ticks}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16];
    }

    public void Dispose()
    {
        _thumbs.Clear();
        _grayscaleCache.Clear();
        lock (_lruLock)
        {
            _fullResLru.Clear();
            _fullResMap.Clear();
        }
    }
}
