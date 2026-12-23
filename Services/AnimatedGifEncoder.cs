using System;
using System.Collections.Generic;
using System.IO;

namespace SnipPin.Services;

/// <summary>
/// Pure C# GIF89a animated encoder with frame deduplication, dirty-rect delta sub-frames,
/// Median-Cut 256-color quantization, 15-bit RGB lookup acceleration, and LZW compression.
/// Zero external dependencies.
/// </summary>
public sealed class AnimatedGifEncoder : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly int _width;
    private readonly int _height;
    private bool _headerWritten;
    private bool _finished;

    private byte[]? _prevCommittedBgra;
    private byte[]? _pendingBgra;
    private int _pendingDelayMs;
    private bool _hasPending;
    public int FrameCount { get; private set; }

    public AnimatedGifEncoder(string outputPath, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 65535 || height > 65535)
            throw new ArgumentOutOfRangeException(nameof(width), "GIF 尺寸必须在 1~65535 之间");

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        _stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
        _ownsStream = true;
        _width = width;
        _height = height;
    }

    public AnimatedGifEncoder(Stream stream, int width, int height)
    {
        _stream = stream;
        _ownsStream = false;
        _width = width;
        _height = height;
    }

    public void AddFrame(byte[] bgraPixels, int delayMs)
    {
        if (_finished) throw new ObjectDisposedException(nameof(AnimatedGifEncoder));
        int expected = _width * _height * 4;
        if (bgraPixels.Length < expected)
            throw new ArgumentException("帧数据长度不足", nameof(bgraPixels));

        delayMs = Math.Max(20, delayMs);

        if (!_hasPending)
        {
            _pendingBgra = new byte[expected];
            Buffer.BlockCopy(bgraPixels, 0, _pendingBgra, 0, expected);
            _pendingDelayMs = delayMs;
            _hasPending = true;
            return;
        }

        // Coalesce identical consecutive frames into duration
        if (FramesEqual(_pendingBgra!, bgraPixels, expected))
        {
            _pendingDelayMs += delayMs;
            return;
        }

        FlushPendingFrame();

        if (_pendingBgra == null || _pendingBgra.Length != expected)
            _pendingBgra = new byte[expected];
        Buffer.BlockCopy(bgraPixels, 0, _pendingBgra, 0, expected);
        _pendingDelayMs = delayMs;
        _hasPending = true;
    }

    public void Finish()
    {
        if (_finished) return;
        if (_hasPending)
            FlushPendingFrame();

        if (_headerWritten)
            _stream.WriteByte(0x3B); // GIF Trailer

        _stream.Flush();
        _finished = true;
    }

    private void FlushPendingFrame()
    {
        if (!_hasPending || _pendingBgra == null) return;
        _hasPending = false;

        if (!_headerWritten)
        {
            WriteHeaderAndLoop();
            _headerWritten = true;
        }

        int frameDelayMs = _pendingDelayMs;
        // Split very long static pauses into <= 60s chunks (ushort centiseconds max = 65535)
        int cs = Math.Clamp((int)Math.Round(frameDelayMs / 10.0), 2, 65000);

        if (_prevCommittedBgra == null)
        {
            EncodeFullFrame(_pendingBgra, cs);
            _prevCommittedBgra = new byte[_pendingBgra.Length];
            Buffer.BlockCopy(_pendingBgra, 0, _prevCommittedBgra, 0, _pendingBgra.Length);
        }
        else
        {
            var (minX, minY, boxW, boxH, changedPixels) = FindDirtyRect(_prevCommittedBgra, _pendingBgra, _width, _height);
            if (boxW <= 0 || boxH <= 0)
            {
                return;
            }

            long fullArea = (long)_width * _height;
            long boxArea = (long)boxW * boxH;
            bool useDelta = boxArea < (long)(fullArea * 0.75) || changedPixels < (long)(boxArea * 0.85);

            if (useDelta)
                EncodeDeltaFrame(_prevCommittedBgra, _pendingBgra, minX, minY, boxW, boxH, cs);
            else
                EncodeFullFrame(_pendingBgra, cs);

            Buffer.BlockCopy(_pendingBgra, 0, _prevCommittedBgra, 0, _pendingBgra.Length);
        }

        FrameCount++;
    }

    private void WriteHeaderAndLoop()
    {
        // GIF89a header
        _stream.Write("GIF89a"u8);

        // Logical Screen Descriptor (no global color table; every frame carries an optimal local table)
        WriteUInt16((ushort)_width);
        WriteUInt16((ushort)_height);
        _stream.WriteByte(0x70); // No GCT, 8-bit color resolution
        _stream.WriteByte(0x00); // Bg color index
        _stream.WriteByte(0x00); // Pixel aspect ratio

        // NETSCAPE2.0 infinite loop extension
        _stream.WriteByte(0x21); // Extension introducer
        _stream.WriteByte(0xFF); // Application extension
        _stream.WriteByte(0x0B); // Block size 11
        _stream.Write("NETSCAPE2.0"u8);
        _stream.WriteByte(0x03); // Sub-block size 3
        _stream.WriteByte(0x01); // Loop sub-block ID
        WriteUInt16(0x0000);     // 0 = loop forever
        _stream.WriteByte(0x00); // Block terminator
    }

    private void EncodeFullFrame(byte[] bgra, int delayCentiseconds)
    {
        var palette = BuildMedianCutPalette(bgra, _width, _height, 0, 0, _width, _height, 256, null);
        var lut = new short[32768];
        Array.Fill(lut, (short)-1);

        int count = _width * _height;
        byte[] indices = new byte[count];
        for (int i = 0, p = 0; i < count; i++, p += 4)
        {
            byte b = bgra[p];
            byte g = bgra[p + 1];
            byte r = bgra[p + 2];
            indices[i] = MapColor(r, g, b, palette, lut);
        }

        WriteGraphicControlExtension(delayCentiseconds, hasTransparency: false, transparentIndex: 0);
        WriteImageDescriptor(0, 0, _width, _height, palette);
        WriteLzwData(indices, 8);
    }

    private void EncodeDeltaFrame(byte[] prevBgra, byte[] currBgra, int x0, int y0, int bw, int bh, int delayCentiseconds)
    {
        const byte transparentIdx = 255;
        var palette = BuildMedianCutPalette(currBgra, _width, _height, x0, y0, bw, bh, 255, prevBgra);
        // Ensure palette has exact 256 entries (index 255 reserved for transparency)
        var fullPalette = new byte[256 * 3];
        Buffer.BlockCopy(palette, 0, fullPalette, 0, Math.Min(palette.Length, 255 * 3));

        var lut = new short[32768];
        Array.Fill(lut, (short)-1);

        byte[] indices = new byte[bw * bh];
        int dst = 0;
        for (int y = y0; y < y0 + bh; y++)
        {
            int row = y * _width * 4;
            for (int x = x0; x < x0 + bw; x++)
            {
                int p = row + x * 4;
                byte b = currBgra[p];
                byte g = currBgra[p + 1];
                byte r = currBgra[p + 2];
                if (b == prevBgra[p] && g == prevBgra[p + 1] && r == prevBgra[p + 2])
                {
                    indices[dst++] = transparentIdx;
                }
                else
                {
                    indices[dst++] = MapColor(r, g, b, palette, lut);
                }
            }
        }

        WriteGraphicControlExtension(delayCentiseconds, hasTransparency: true, transparentIndex: transparentIdx);
        WriteImageDescriptor(x0, y0, bw, bh, fullPalette);
        WriteLzwData(indices, 8);
    }

    private void WriteGraphicControlExtension(int delayCs, bool hasTransparency, byte transparentIndex)
    {
        _stream.WriteByte(0x21); // Extension introducer
        _stream.WriteByte(0xF9); // Graphic Control Label
        _stream.WriteByte(0x04); // Block size
        // Disposal method = 1 (leave previous frame in place), transparency bit = 0x01
        byte packed = (byte)((1 << 2) | (hasTransparency ? 1 : 0));
        _stream.WriteByte(packed);
        WriteUInt16((ushort)Math.Clamp(delayCs, 2, 65000));
        _stream.WriteByte(transparentIndex);
        _stream.WriteByte(0x00); // Block terminator
    }

    private void WriteImageDescriptor(int x, int y, int w, int h, byte[] paletteRgb)
    {
        _stream.WriteByte(0x2C); // Image Separator
        WriteUInt16((ushort)x);
        WriteUInt16((ushort)y);
        WriteUInt16((ushort)w);
        WriteUInt16((ushort)h);
        // Local color table flag (0x80) | table size = 7 (2^(7+1) = 256 colors)
        _stream.WriteByte(0x87);

        if (paletteRgb.Length == 256 * 3)
        {
            _stream.Write(paletteRgb, 0, paletteRgb.Length);
        }
        else
        {
            byte[] padded = new byte[256 * 3];
            Buffer.BlockCopy(paletteRgb, 0, padded, 0, Math.Min(paletteRgb.Length, padded.Length));
            _stream.Write(padded, 0, padded.Length);
        }
    }

    private void WriteLzwData(byte[] indices, int minCodeSize)
    {
        _stream.WriteByte((byte)minCodeSize);
        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        int nextCode = eoiCode + 1;
        int codeSize = minCodeSize + 1;
        int maxCode = (1 << codeSize);

        // Open-addressing hash table for (prefix << 8 | suffix) -> code
        const int tableSize = 5003;
        int[] hashKeys = new int[tableSize];
        short[] hashVals = new short[tableSize];
        Array.Fill(hashKeys, -1);

        byte[] blockBuf = new byte[256];
        int blockLen = 0;
        int bitBuf = 0;
        int bitCount = 0;

        void EmitBits(int code, int bits)
        {
            bitBuf |= code << bitCount;
            bitCount += bits;
            while (bitCount >= 8)
            {
                blockBuf[blockLen++] = (byte)(bitBuf & 0xFF);
                bitBuf >>= 8;
                bitCount -= 8;
                if (blockLen == 255)
                {
                    _stream.WriteByte(255);
                    _stream.Write(blockBuf, 0, 255);
                    blockLen = 0;
                }
            }
        }

        EmitBits(clearCode, codeSize);

        int ent = indices[0];
        for (int i = 1; i < indices.Length; i++)
        {
            int c = indices[i];
            int key = (ent << 8) | c;
            int h = (int)((((uint)key * 2654435761u) >> 19) % tableSize);

            bool found = false;
            while (hashKeys[h] != -1)
            {
                if (hashKeys[h] == key)
                {
                    ent = hashVals[h];
                    found = true;
                    break;
                }
                h++;
                if (h == tableSize) h = 0;
            }

            if (!found)
            {
                EmitBits(ent, codeSize);
                if (nextCode < 4096)
                {
                    if (nextCode >= maxCode && codeSize < 12)
                    {
                        codeSize++;
                        maxCode = 1 << codeSize;
                    }
                    hashKeys[h] = key;
                    hashVals[h] = (short)nextCode++;
                }
                else
                {
                    EmitBits(clearCode, codeSize);
                    Array.Fill(hashKeys, -1);
                    nextCode = eoiCode + 1;
                    codeSize = minCodeSize + 1;
                    maxCode = 1 << codeSize;
                }
                ent = c;
            }
        }

        EmitBits(ent, codeSize);
        EmitBits(eoiCode, codeSize);

        if (bitCount > 0)
        {
            blockBuf[blockLen++] = (byte)(bitBuf & 0xFF);
            if (blockLen == 255)
            {
                _stream.WriteByte(255);
                _stream.Write(blockBuf, 0, 255);
                blockLen = 0;
            }
        }

        if (blockLen > 0)
        {
            _stream.WriteByte((byte)blockLen);
            _stream.Write(blockBuf, 0, blockLen);
        }
        _stream.WriteByte(0x00); // Sub-block terminator
    }

    private static byte MapColor(byte r, byte g, byte b, byte[] paletteRgb, short[] lut)
    {
        int key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
        short cached = lut[key];
        if (cached >= 0) return (byte)cached;

        int palCount = paletteRgb.Length / 3;
        int bestIdx = 0;
        int bestDist = int.MaxValue;
        for (int i = 0, p = 0; i < palCount; i++, p += 3)
        {
            int dr = r - paletteRgb[p];
            int dg = g - paletteRgb[p + 1];
            int db = b - paletteRgb[p + 2];
            int d = dr * dr * 3 + dg * dg * 4 + db * db * 2; // perceptual weighting
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
                if (d == 0) break;
            }
        }
        lut[key] = (short)bestIdx;
        return (byte)bestIdx;
    }

    private static byte[] BuildMedianCutPalette(
        byte[] bgra, int width, int height,
        int x0, int y0, int bw, int bh,
        int maxColors, byte[]? prevBgra)
    {
        // Collect sampled colors (stride adapts to keep sampling fast <= ~24k samples)
        long area = (long)bw * bh;
        int step = Math.Max(1, (int)Math.Sqrt(area / 20000.0));
        var samples = new List<uint>(Math.Min(25000, (int)Math.Max(16, area / (step * step))));
        var unique = new HashSet<uint>();

        for (int y = y0; y < y0 + bh; y += step)
        {
            int row = y * width * 4;
            for (int x = x0; x < x0 + bw; x += step)
            {
                int p = row + x * 4;
                byte b = bgra[p];
                byte g = bgra[p + 1];
                byte r = bgra[p + 2];
                if (prevBgra != null && b == prevBgra[p] && g == prevBgra[p + 1] && r == prevBgra[p + 2])
                    continue;
                uint rgb = ((uint)r << 16) | ((uint)g << 8) | b;
                samples.Add(rgb);
                if (unique.Count <= maxColors)
                    unique.Add(rgb);
            }
        }

        if (samples.Count == 0)
            return new byte[3];

        // Exact palette if image has <= maxColors unique colors (crisp lossless UI screenshots!)
        if (unique.Count <= maxColors)
        {
            byte[] exact = new byte[unique.Count * 3];
            int k = 0;
            foreach (uint rgb in unique)
            {
                exact[k++] = (byte)((rgb >> 16) & 0xFF);
                exact[k++] = (byte)((rgb >> 8) & 0xFF);
                exact[k++] = (byte)(rgb & 0xFF);
            }
            return exact;
        }

        // Median cut boxes
        var arr = samples.ToArray();
        var boxes = new List<ColorBox>(maxColors) { new(arr, 0, arr.Length) };

        while (boxes.Count < maxColors)
        {
            int splitIdx = -1;
            int bestScore = -1;
            for (int i = 0; i < boxes.Count; i++)
            {
                var bx = boxes[i];
                if (bx.Count <= 1) continue;
                int score = bx.Range * (bx.Count > 32 ? 2 : 1);
                if (bx.Range > 0 && score > bestScore)
                {
                    bestScore = score;
                    splitIdx = i;
                }
            }
            if (splitIdx < 0) break;

            var target = boxes[splitIdx];
            var (left, right) = target.Split();
            boxes[splitIdx] = left;
            boxes.Add(right);
        }

        byte[] palette = new byte[boxes.Count * 3];
        for (int i = 0; i < boxes.Count; i++)
        {
            var (r, g, b) = boxes[i].Average();
            palette[i * 3] = r;
            palette[i * 3 + 1] = g;
            palette[i * 3 + 2] = b;
        }
        return palette;
    }

    private sealed class ColorBox
    {
        private readonly uint[] _colors;
        private readonly int _start;
        public int Count { get; }
        public int Range { get; }
        private readonly int _widestChannel;

        public ColorBox(uint[] colors, int start, int count)
        {
            _colors = colors;
            _start = start;
            Count = count;

            int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
            for (int i = start; i < start + count; i++)
            {
                uint c = colors[i];
                int r = (int)((c >> 16) & 0xFF);
                int g = (int)((c >> 8) & 0xFF);
                int b = (int)(c & 0xFF);
                if (r < minR) minR = r; if (r > maxR) maxR = r;
                if (g < minG) minG = g; if (g > maxG) maxG = g;
                if (b < minB) minB = b; if (b > maxB) maxB = b;
            }

            int rRange = maxR - minR;
            int gRange = maxG - minG;
            int bRange = maxB - minB;

            if (gRange >= rRange && gRange >= bRange)
            {
                _widestChannel = 8;
                Range = gRange;
            }
            else if (rRange >= bRange)
            {
                _widestChannel = 16;
                Range = rRange;
            }
            else
            {
                _widestChannel = 0;
                Range = bRange;
            }
        }

        public (ColorBox Left, ColorBox Right) Split()
        {
            int shift = _widestChannel;
            Array.Sort(_colors, _start, Count, Comparer<uint>.Create((a, b) =>
                ((int)((a >> shift) & 0xFF)).CompareTo((int)((b >> shift) & 0xFF))));
            int mid = Count / 2;
            return (
                new ColorBox(_colors, _start, mid),
                new ColorBox(_colors, _start + mid, Count - mid));
        }

        public (byte R, byte G, byte B) Average()
        {
            long sr = 0, sg = 0, sb = 0;
            for (int i = _start; i < _start + Count; i++)
            {
                uint c = _colors[i];
                sr += (c >> 16) & 0xFF;
                sg += (c >> 8) & 0xFF;
                sb += c & 0xFF;
            }
            return ((byte)(sr / Count), (byte)(sg / Count), (byte)(sb / Count));
        }
    }

    private static bool FramesEqual(byte[] a, byte[] b, int length)
    {
        return a.AsSpan(0, length).SequenceEqual(b.AsSpan(0, length));
    }

    private static (int MinX, int MinY, int Width, int Height, long Changed) FindDirtyRect(byte[] prev, byte[] curr, int width, int height)
    {
        int minX = width, minY = height, maxX = -1, maxY = -1;
        long changed = 0;
        int stride = width * 4;

        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            bool rowChanged = false;
            for (int x = 0; x < width; x++)
            {
                int p = row + x * 4;
                if (curr[p] != prev[p] || curr[p + 1] != prev[p + 1] || curr[p + 2] != prev[p + 2])
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    rowChanged = true;
                    changed++;
                }
            }
            if (rowChanged)
            {
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        if (maxX < minX || maxY < minY)
            return (0, 0, 0, 0, 0);

        return (minX, minY, maxX - minX + 1, maxY - minY + 1, changed);
    }

    private void WriteUInt16(ushort value)
    {
        _stream.WriteByte((byte)(value & 0xFF));
        _stream.WriteByte((byte)((value >> 8) & 0xFF));
    }

    public void Dispose()
    {
        if (!_finished)
            Finish();
        if (_ownsStream)
            _stream.Dispose();
    }
}
