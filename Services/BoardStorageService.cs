using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Windows;
using SnipPin.Models;

namespace SnipPin.Services;

public static class BoardStorageService
{
    public const string ManifestFileName = "snippin.board.json";
    public const string CacheFolderName = ".snippin";
    public const string ThumbsFolderName = "thumbs";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff"
    };

    private static readonly HashSet<string> GifExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".wmv", ".mkv", ".avi"
    };

    public static BoardItemType? ClassifyFile(string path)
    {
        string ext = Path.GetExtension(path);
        if (ImageExtensions.Contains(ext)) return BoardItemType.Image;
        if (GifExtensions.Contains(ext)) return BoardItemType.Gif;
        if (VideoExtensions.Contains(ext)) return BoardItemType.Video;
        return null;
    }

    public static string GetManifestPath(string projectDir) => Path.Combine(projectDir, ManifestFileName);
    public static string GetThumbsDir(string projectDir) => Path.Combine(projectDir, CacheFolderName, ThumbsFolderName);

    public static BoardDocument LoadOrCreate(string projectDir)
    {
        if (!Directory.Exists(projectDir))
            Directory.CreateDirectory(projectDir);

        string manifestPath = GetManifestPath(projectDir);
        BoardDocument doc;
        if (File.Exists(manifestPath))
        {
            try
            {
                string json = File.ReadAllText(manifestPath);
                doc = JsonSerializer.Deserialize<BoardDocument>(json, JsonOptions) ?? NewDocument(projectDir);
            }
            catch
            {
                doc = NewDocument(projectDir);
            }
        }
        else
        {
            doc = NewDocument(projectDir);
        }

        doc.Camera ??= new BoardCamera();
        doc.Items ??= new List<BoardItem>();
        doc.IgnoredFiles ??= new List<string>();
        if (string.IsNullOrWhiteSpace(doc.Name))
            doc.Name = new DirectoryInfo(projectDir).Name;

        doc.Camera.Zoom = Math.Clamp(doc.Camera.Zoom, 0.05, 16.0);
        if (string.IsNullOrWhiteSpace(doc.Camera.BackgroundHex))
            doc.Camera.BackgroundHex = "#23252A";

        // Validate file existence flags (relative path check)
        RefreshMissingFlags(projectDir, doc);

        // Normalize Z-index ordering cleanly
        NormalizeZIndices(doc);

        return doc;
    }

    private static BoardDocument NewDocument(string projectDir) => new()
    {
        SchemaVersion = 1,
        Name = new DirectoryInfo(projectDir).Name,
        UpdatedAtUtc = DateTime.UtcNow,
        Camera = new BoardCamera(),
        Items = new List<BoardItem>()
    };

    public static void SaveAtomic(string projectDir, BoardDocument doc)
    {
        if (!Directory.Exists(projectDir))
            Directory.CreateDirectory(projectDir);

        doc.UpdatedAtUtc = DateTime.UtcNow;
        doc.SchemaVersion = 1;

        string targetPath = GetManifestPath(projectDir);
        string tmpPath = targetPath + ".tmp";

        string json = JsonSerializer.Serialize(doc, JsonOptions);
        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var sw = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
        {
            sw.Write(json);
            sw.Flush();
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(targetPath))
            File.Replace(tmpPath, targetPath, null);
        else
            File.Move(tmpPath, targetPath);
    }

    public static string ResolveItemPath(string projectDir, BoardItem item)
    {
        if (string.IsNullOrWhiteSpace(item.File)) return string.Empty;
        if (Path.IsPathRooted(item.File)) return item.File;
        return Path.GetFullPath(Path.Combine(projectDir, item.File));
    }

    public static void RefreshMissingFlags(string projectDir, BoardDocument doc)
    {
        foreach (var item in doc.Items)
        {
            if (item.Type is BoardItemType.Note or BoardItemType.Color or BoardItemType.Group)
            {
                item.Missing = false;
                continue;
            }
            string full = ResolveItemPath(projectDir, item);
            item.Missing = string.IsNullOrEmpty(full) || !File.Exists(full);
        }
    }

    public static void NormalizeZIndices(BoardDocument doc)
    {
        var sorted = doc.Items.OrderBy(i => i.ZIndex).ToList();
        for (int i = 0; i < sorted.Count; i++)
            sorted[i].ZIndex = i;
    }

    public static int NextZIndex(BoardDocument doc)
        => doc.Items.Count == 0 ? 0 : doc.Items.Max(i => i.ZIndex) + 1;

    /// <summary>
    /// Finds media files in projectDir (excluding .snippin cache, tracked items, and ignored files)
    /// that are not yet tracked in doc.Items. When onlyRelativePaths is provided, only inspects those paths.
    /// </summary>
    public static List<(string RelativePath, BoardItemType Type)> ScanUnregisteredMedia(
        string projectDir,
        BoardDocument doc,
        ISet<string>? extraIgnored = null,
        ISet<string>? onlyRelativePaths = null)
    {
        var results = new List<(string, BoardItemType)>();
        if (!Directory.Exists(projectDir)) return results;

        var tracked = new HashSet<string>(
            doc.Items
                .Where(i => !string.IsNullOrWhiteSpace(i.File))
                .Select(i => NormalizeRelative(i.File)),
            StringComparer.OrdinalIgnoreCase);

        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.IgnoredFiles != null)
        {
            foreach (string f in doc.IgnoredFiles)
                if (!string.IsNullOrWhiteSpace(f)) ignored.Add(NormalizeRelative(f));
        }
        if (extraIgnored != null)
        {
            foreach (string f in extraIgnored)
                if (!string.IsNullOrWhiteSpace(f)) ignored.Add(NormalizeRelative(f));
        }

        IEnumerable<string> candidates;
        if (onlyRelativePaths != null)
        {
            if (onlyRelativePaths.Count == 0) return results;
            candidates = onlyRelativePaths
                .Select(r => Path.GetFullPath(Path.Combine(projectDir, r)))
                .Where(File.Exists);
        }
        else
        {
            candidates = Directory.EnumerateFiles(projectDir, "*.*", SearchOption.AllDirectories);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in candidates)
        {
            string rel = Path.GetRelativePath(projectDir, file);
            if (rel.StartsWith("..", StringComparison.Ordinal))
                continue;
            if (rel.StartsWith(CacheFolderName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith(CacheFolderName + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (rel.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            var type = ClassifyFile(file);
            if (!type.HasValue) continue;

            string norm = NormalizeRelative(rel);
            if (tracked.Contains(norm) || ignored.Contains(norm) || !seen.Add(norm))
                continue;
            results.Add((norm, type.Value));
        }

        return results;
    }

    /// <summary>
    /// Copies an external file into projectDir (deduplicating filename collisions) and returns the relative path.
    /// If the file is already inside projectDir, returns its existing relative path directly.
    /// </summary>
    public static string ImportFileIntoProject(string projectDir, string sourcePath)
    {
        if (!Directory.Exists(projectDir))
            Directory.CreateDirectory(projectDir);

        string fullProject = Path.GetFullPath(projectDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullSrc = Path.GetFullPath(sourcePath);

        if (fullSrc.StartsWith(fullProject, StringComparison.OrdinalIgnoreCase))
            return NormalizeRelative(Path.GetRelativePath(projectDir, fullSrc));

        string fileName = Path.GetFileName(fullSrc);
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        foreach (char c in Path.GetInvalidFileNameChars())
            stem = stem.Replace(c, '_');

        string destPath = Path.Combine(projectDir, stem + ext);
        int idx = 1;
        while (File.Exists(destPath))
        {
            destPath = Path.Combine(projectDir, $"{stem}_{idx}{ext}");
            idx++;
        }

        File.Copy(fullSrc, destPath, overwrite: false);
        return NormalizeRelative(Path.GetRelativePath(projectDir, destPath));
    }

    public static string SaveBitmapIntoProject(string projectDir, System.Windows.Media.Imaging.BitmapSource bmp, string prefix = "Snip")
    {
        if (!Directory.Exists(projectDir))
            Directory.CreateDirectory(projectDir);

        string stem = $"{prefix}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
        string destPath = Path.Combine(projectDir, stem + ".png");
        int idx = 1;
        while (File.Exists(destPath))
        {
            destPath = Path.Combine(projectDir, $"{stem}_{idx}.png");
            idx++;
        }

        ScreenCaptureService.SaveBitmapToFile(bmp, destPath);
        return NormalizeRelative(Path.GetRelativePath(projectDir, destPath));
    }

    public sealed record UnreferencedMediaFile(
        string RelativePath,
        string FullPath,
        long SizeBytes,
        BoardItemType Type,
        bool WasRemovedFromCanvas);

    /// <summary>
    /// Lists all media files inside projectDir (excluding .snippin cache and snippin.board.json)
    /// that are NOT currently referenced by any item in doc.Items.
    /// </summary>
    public static List<UnreferencedMediaFile> FindUnreferencedMediaFiles(
        string projectDir,
        BoardDocument doc,
        ISet<string>? sessionIgnored = null)
    {
        var results = new List<UnreferencedMediaFile>();
        if (!Directory.Exists(projectDir)) return results;

        var tracked = new HashSet<string>(
            doc.Items
                .Where(i => !string.IsNullOrWhiteSpace(i.File))
                .Select(i => NormalizeRelative(i.File)),
            StringComparer.OrdinalIgnoreCase);

        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.IgnoredFiles != null)
        {
            foreach (string f in doc.IgnoredFiles)
                if (!string.IsNullOrWhiteSpace(f)) removed.Add(NormalizeRelative(f));
        }
        if (sessionIgnored != null)
        {
            foreach (string f in sessionIgnored)
                if (!string.IsNullOrWhiteSpace(f)) removed.Add(NormalizeRelative(f));
        }

        foreach (string file in Directory.EnumerateFiles(projectDir, "*.*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(projectDir, file);
            if (rel.StartsWith(CacheFolderName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith(CacheFolderName + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (rel.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            var type = ClassifyFile(file);
            if (!type.HasValue) continue;

            string norm = NormalizeRelative(rel);
            if (tracked.Contains(norm)) continue;

            long size = 0;
            try { size = new FileInfo(file).Length; } catch { }
            results.Add(new UnreferencedMediaFile(norm, Path.GetFullPath(file), size, type.Value, removed.Contains(norm)));
        }

        results.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        return results;
    }

    public static void MoveToRecycleBin(string fullPath)
    {
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
            fullPath,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    /// <summary>
    /// Moves selected unreferenced files to Recycle Bin (never deletes files still referenced by doc.Items)
    /// and cleans their entries from IgnoredFiles.
    /// </summary>
    public static (int DeletedCount, long FreedBytes, List<string> Failures) CleanUnreferencedFiles(
        string projectDir,
        BoardDocument doc,
        IEnumerable<string> relativePaths,
        ISet<string>? sessionIgnored = null,
        Action<string>? recycleAction = null)
    {
        recycleAction ??= MoveToRecycleBin;
        var tracked = new HashSet<string>(
            doc.Items
                .Where(i => !string.IsNullOrWhiteSpace(i.File))
                .Select(i => NormalizeRelative(i.File)),
            StringComparer.OrdinalIgnoreCase);

        int deleted = 0;
        long freed = 0;
        var failures = new List<string>();
        string fullProject = Path.GetFullPath(projectDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (string rawRel in relativePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string norm = NormalizeRelative(rawRel);
            if (string.IsNullOrWhiteSpace(norm) || tracked.Contains(norm))
                continue;

            string full = Path.GetFullPath(Path.Combine(projectDir, norm));
            if (!full.StartsWith(fullProject, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!File.Exists(full))
            {
                doc.IgnoredFiles.RemoveAll(f => string.Equals(NormalizeRelative(f), norm, StringComparison.OrdinalIgnoreCase));
                sessionIgnored?.Remove(norm);
                continue;
            }

            try
            {
                long size = new FileInfo(full).Length;
                recycleAction(full);
                deleted++;
                freed += size;
                doc.IgnoredFiles.RemoveAll(f => string.Equals(NormalizeRelative(f), norm, StringComparison.OrdinalIgnoreCase));
                sessionIgnored?.Remove(norm);
            }
            catch (Exception ex)
            {
                failures.Add($"{norm}: {ex.Message}");
            }
        }

        return (deleted, freed, failures);
    }

    public static string NormalizeRelative(string rel) => rel.Replace('\\', '/');

    /// <summary>
    /// Exports board manifest + all referenced media (excluding thumbnail cache) into a shareable ZIP archive.
    /// </summary>
    public static int ExportToZip(string projectDir, BoardDocument doc, string outputZipPath)
    {
        string? outDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            Directory.CreateDirectory(outDir);

        SaveAtomic(projectDir, doc);

        int count = 0;
        if (File.Exists(outputZipPath)) File.Delete(outputZipPath);

        using var zip = ZipFile.Open(outputZipPath, ZipArchiveMode.Create);
        string manifestPath = GetManifestPath(projectDir);
        if (File.Exists(manifestPath))
        {
            zip.CreateEntryFromFile(manifestPath, ManifestFileName, CompressionLevel.Optimal);
            count++;
        }

        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in doc.Items)
        {
            if (item.Type is BoardItemType.Note or BoardItemType.Color or BoardItemType.Group) continue;
            if (string.IsNullOrWhiteSpace(item.File)) continue;

            string norm = NormalizeRelative(item.File);
            if (!added.Add(norm)) continue;

            string full = ResolveItemPath(projectDir, item);
            if (File.Exists(full))
            {
                zip.CreateEntryFromFile(full, norm, CompressionLevel.Fastest);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Saves the current board layout and copies all referenced media files into a new project folder.
    /// Excludes thumbnail cache (.snippin). Returns the number of media files copied.
    /// </summary>
    public static int SaveAsNewFolder(string sourceProjectDir, BoardDocument doc, string targetDir)
    {
        string fullSrc = Path.GetFullPath(sourceProjectDir).TrimEnd(Path.DirectorySeparatorChar);
        string fullDst = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标文件夹不能与当前工程文件夹相同");

        if (!Directory.Exists(fullDst))
            Directory.CreateDirectory(fullDst);

        var cloned = doc.SnapshotLayout();
        cloned.Name = new DirectoryInfo(fullDst).Name;

        int copied = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in cloned.Items)
        {
            if (item.Type is BoardItemType.Note or BoardItemType.Color or BoardItemType.Group) continue;
            if (string.IsNullOrWhiteSpace(item.File)) continue;

            string norm = NormalizeRelative(item.File);
            if (!seen.Add(norm)) continue;

            string srcFile = ResolveItemPath(fullSrc, item);
            if (!File.Exists(srcFile)) continue;

            string dstFile = Path.GetFullPath(Path.Combine(fullDst, norm));
            if (!dstFile.StartsWith(fullDst + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                // External rooted file fallback: copy directly into target root
                string name = Path.GetFileName(srcFile);
                dstFile = Path.Combine(fullDst, name);
                item.File = NormalizeRelative(name);
            }

            string? dstParent = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(dstParent) && !Directory.Exists(dstParent))
                Directory.CreateDirectory(dstParent);

            File.Copy(srcFile, dstFile, overwrite: true);
            copied++;
        }

        SaveAtomic(fullDst, cloned);
        return copied;
    }

    /// <summary>
    /// Computes a clean shelf-packed layout for items (PureRef-style Auto Pack).
    /// </summary>
    public static void AutoPackLayout(IList<BoardItem> items, double gap = 18.0)
    {
        if (items.Count == 0) return;

        // Track bound head-notes so they travel with their parent and reserve vertical space above it
        var boundByParent = items
            .Where(i => i.Type == BoardItemType.Note && !string.IsNullOrEmpty(i.BoundParentId))
            .GroupBy(i => i.BoundParentId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var boundIds = new HashSet<string>(boundByParent.Values.SelectMany(l => l.Select(n => n.Id)));
        var packable = items.Where(i => !boundIds.Contains(i.Id)).ToList();
        if (packable.Count == 0) return;

        double TopPad(BoardItem item)
        {
            if (boundByParent.TryGetValue(item.Id, out var notes) && notes.Count > 0)
                return notes.Max(n => n.Height + 10.0);
            return item.Type is not (BoardItemType.Note or BoardItemType.Group) && !string.IsNullOrWhiteSpace(item.Caption) ? 28.0 : 0.0;
        }

        double BottomPad(BoardItem item)
        {
            bool hasBoundNote = boundByParent.TryGetValue(item.Id, out var notes) && notes.Count > 0;
            bool hasCaption = item.Type is not (BoardItemType.Note or BoardItemType.Group) && !string.IsNullOrWhiteSpace(item.Caption);
            return hasBoundNote && hasCaption ? 28.0 : 0.0;
        }

        // Calculate target row width from total area for a pleasing ~16:10 board aspect ratio
        double totalArea = 0;
        double maxW = 0;
        foreach (var it in packable)
        {
            double tp = TopPad(it);
            double bp = BottomPad(it);
            totalArea += Math.Max(64, it.Width + gap) * Math.Max(64, it.Height + tp + bp + gap);
            if (it.Width > maxW) maxW = it.Width;
        }
        double targetRowW = Math.Max(maxW + gap, Math.Sqrt(totalArea * 1.55));

        // Sort tallest-first for compact shelves, reserving extra vertical space for captions / bound head-notes
        var ordered = packable.OrderByDescending(i => i.Height + TopPad(i) + BottomPad(i)).ToList();
        double curX = 0, curY = 0, rowH = 0;

        foreach (var it in ordered)
        {
            double cap = TopPad(it);
            double bot = BottomPad(it);
            if (curX > 0 && curX + it.Width > targetRowW)
            {
                curX = 0;
                curY += rowH + gap;
                rowH = 0;
            }
            if (!it.Locked)
            {
                double dx = curX - it.X;
                double dy = (curY + cap) - it.Y;
                it.X = curX;
                it.Y = curY + cap;
                if (boundByParent.TryGetValue(it.Id, out var notes))
                {
                    foreach (var n in notes)
                    {
                        if (!n.Locked) { n.X += dx; n.Y += dy; }
                    }
                }
            }
            curX += it.Width + gap;
            if (it.Height + cap + bot > rowH) rowH = it.Height + cap + bot;
        }
    }

    public static void AlignItems(IList<BoardItem> items, string mode)
    {
        var unlocked = items.Where(i => !i.Locked).ToList();
        if (unlocked.Count < 2) return;

        switch (mode)
        {
            case "Left":
                double minX = unlocked.Min(i => i.X);
                foreach (var it in unlocked) it.X = minX;
                break;
            case "Right":
                double maxR = unlocked.Max(i => i.X + i.Width);
                foreach (var it in unlocked) it.X = maxR - it.Width;
                break;
            case "Top":
                double minY = unlocked.Min(i => i.Y);
                foreach (var it in unlocked) it.Y = minY;
                break;
            case "Bottom":
                double maxB = unlocked.Max(i => i.Y + i.Height);
                foreach (var it in unlocked) it.Y = maxB - it.Height;
                break;
            case "CenterX":
                double avgCx = unlocked.Average(i => i.X + i.Width * 0.5);
                foreach (var it in unlocked) it.X = avgCx - it.Width * 0.5;
                break;
            case "CenterY":
                double avgCy = unlocked.Average(i => i.Y + i.Height * 0.5);
                foreach (var it in unlocked) it.Y = avgCy - it.Height * 0.5;
                break;
        }
    }

    public static Rect ComputeCombinedBounds(IEnumerable<BoardItem> items)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        bool any = false;
        foreach (var it in items)
        {
            any = true;
            if (it.X < minX) minX = it.X;
            if (it.Y < minY) minY = it.Y;
            if (it.X + it.Width > maxX) maxX = it.X + it.Width;
            if (it.Y + it.Height > maxY) maxY = it.Y + it.Height;
        }
        return any ? new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY)) : Rect.Empty;
    }

    public static Point FindNextPlacementOrigin(BoardDocument doc, double newW, double newH, double gap = 24.0)
    {
        if (doc.Items.Count == 0) return new Point(0, 0);
        var b = ComputeCombinedBounds(doc.Items);
        return new Point(b.Right + gap, b.Top);
    }
}
