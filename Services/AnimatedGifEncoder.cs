using System;
using System.Collections.Generic;
using System.IO;

namespace SnipPin.Services;

public enum GifQualityPreset
{
    Compact = 0,   // 64 colors, stronger noise tolerance, smallest size
    Balanced = 1,  // 128 colors, moderate tolerance, shared GCT reuse (default)
    High = 2       // 256 colors, low tolerance, sharpest color fidelity
}

/// <summary>
/// Pure C# GIF89a animated encoder optimized for screen recordings:
/// - Exact + perceptual-tolerance frame deduplication
/// - Shared Global Color Table (GCT) reuse across frames (0-byte palette overhead on typical UI recordings)
/// - Minimal power-of-two palette + LZW minCodeSize
/// - Tight transparent dirty-rect delta sub-frames compared against actual rendered pixels (no drift)
/// - Median-Cut quantization + RGB555 lookup cache + fast hash-based LZW compression
/// </summary>
public sealed class AnimatedGifEncoder : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly int _width;
    private readonly int _height;
    private readonly int _maxColors;
    private readonly int _colorTolerance;
    private readonly double _gctReuseMaxAvgErr;

    private bool _headerWritten;
    private bool _finished;

    // Global color table written once in header (when available)
    private byte[]? _gctPalette;
    private int _gctSize;
    private int _gctBits;
    private byte _gctTransparentIdx;
    private int _gctOpaqueCount;

    // Actual RGB currently shown by the GIF player (prevents tolerance drift)
    private byte[]? _prevRenderedBgra;
    private byte[]? _pendingBgra;
    private int _pendingDelayMs;
    private bool _hasPending;
    public int FrameCount { get; private set; }

    public AnimatedGifEncoder(string outputPath, int width, int height, GifQualityPreset quality = GifQualityPreset.Balanced)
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
        (_maxColors, _colorTolerance, _gctReuseMaxAvgErr) = GetPresetParams(quality);
    }

    public AnimatedGifEncoder(Stream stream, int width, int height, GifQualityPreset quality = GifQualityPreset.Balanced)
    {
        _stream = stream;
        _ownsStream = false;
        _width = width;
        _height = height;
        (_maxColors, _colorTolerance, _gctReuseMaxAvgErr) = GetPresetParams(quality);
    }

    private static (int MaxColors, int Tolerance, double GctReuseAvgErr) GetPresetParams(GifQualityPreset quality) => quality switch
    {
        GifQualityPreset.Compact => (64, 14, 24.0),
        GifQualityPreset.High => (256, 2, 7.0),
        _ => (128, 8, 15.0)
    };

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

        // Fast exact-duplicate coalescing
        if (_pendingBgra!.AsSpan(0, expected).SequenceEqual(bgraPixels.AsSpan(0, expected)))
        {
            _pendingDelayMs += delayMs;
            return;
        }

        // Perceptual near-duplicate coalescing (absorbs ClearType/Acrylic +-2 shimmer with zero lost duration)
        if (_colorTolerance > 0 && FramesWithinTolerance(_pendingBgra!, bgraPixels, expected, _colorTolerance))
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

        int cs = Math.Clamp((int)Math.Round(_pendingDelayMs / 10.0), 2, 65000);

        if (!_headerWritten)
        {
            // Build optimal Global Color Table from first frame (reserving 1 slot for transparency)
            int maxOpaque = Math.Max(2, _maxColors - 1);
            var opaqueColors = BuildMedianCutPalette(_pendingBgra, _width, _height, 0, 0, _width, _height, maxOpaque, null, 0);
            int opaqueCount = opaqueColors.Length / 3;
            int totalNeeded = Math.Max(4, opaqueCount + 1);
            (_gctSize, _gctBits) = NextPowerOfTwo(totalNeeded, _maxColors);
            _gctOpaqueCount = Math.Min(opaqueCount, _gctSize - 1);
            _gctTransparentIdx = (byte)(_gctSize - 1);

            _gctPalette = new byte[_gctSize * 3];
            Buffer.BlockCopy(opaqueColors, 0, _gctPalette, 0, _gctOpaqueCount * 3);

            WriteHeaderAndLoop(_gctPalette, _gctBits);
            _headerWritten = true;

            _prevRenderedBgra = new byte[_pendingBgra.Length];
            EncodeFullFrame(_pendingBgra, cs, useGlobalTable: true);
            FrameCount++;
            return;
        }

        // Check dirty rect against actual rendered pixels currently displayed on screen
        var (minX, minY, boxW, boxH, changedPixels) = FindDirtyRect(_prevRenderedBgra!, _pendingBgra, _width, _height, _colorTolerance);
        if (boxW <= 0 || boxH <= 0)
        {
            // Visually unchanged (within tolerance): fold duration into previous frame
            return;
        }

        long fullArea = (long)_width * _height;
        long boxArea = (long)boxW * boxH;
        bool useDelta = changedPixels < (long)(boxArea * 0.90) || boxArea < (long)(fullArea * 0.85);

        if (useDelta)
            EncodeDeltaFrame(_prevRenderedBgra!, _pendingBgra, minX, minY, boxW, boxH, cs);
        else
            EncodeFullFrame(_pendingBgra, cs, useGlobalTable: false);

        FrameCount++;
    }

    private void WriteHeaderAndLoop(byte[] gctRgb, int gctBits)
    {
        _stream.Write("GIF89a"u8);
        WriteUInt16((ushort)_width);
        WriteUInt16((ushort)_height);
        // GCT flag (0x80) | color resolution 8-bit (0x70) | GCT size bits (gctBits - 1)
        int sizeField = Math.Clamp(gctBits - 1, 0, 7);
        _stream.WriteByte((byte)(0x80 | 0x70 | sizeField));
        _stream.WriteByte(0x00); // Bg color index
        _stream.WriteByte(0x00); // Pixel aspect ratio
        _stream.Write(gctRgb, 0, gctRgb.Length);

        // NETSCAPE2.0 infinite loop extension
        _stream.WriteByte(0x21);
        _stream.WriteByte(0xFF);
        _stream.WriteByte(0x0B);
        _stream.Write("NETSCAPE2.0"u8);
        _stream.WriteByte(0x03);
        _stream.WriteByte(0x01);
        WriteUInt16(0x0000);
        _stream.WriteByte(0x00);
    }

    private void EncodeFullFrame(byte[] bgra, int delayCentiseconds, bool useGlobalTable)
    {
        byte[] palOpaque;
        int palBits;
        bool emitLct;

        if (useGlobalTable && _gctPalette != null)
        {
            palOpaque = _gctPalette;
            palBits = _gctBits;
            emitLct = false;
        }
        else if (_gctPalette != null && CanReuseGlobalPalette(bgra, 0, 0, _width, _height, null, 0))
        {
            palOpaque = _gctPalette;
            palBits = _gctBits;
            emitLct = false;
        }
        else
        {
            var rawPal = BuildMedianCutPalette(bgra, _width, _height, 0, 0, _width, _height, _maxColors, null, 0);
            int rawCount = Math.Max(2, rawPal.Length / 3);
            int lctSize;
            (lctSize, palBits) = NextPowerOfTwo(rawCount, _maxColors);
            palOpaque = new byte[lctSize * 3];
            Buffer.BlockCopy(rawPal, 0, palOpaque, 0, Math.Min(rawPal.Length, palOpaque.Length));
            emitLct = true;
        }

        int searchCount = (!emitLct && _gctPalette != null) ? _gctOpaqueCount : palOpaque.Length / 3;
        var lut = new short[32768];
        Array.Fill(lut, (short)-1);

        int count = _width * _height;
        byte[] indices = new byte[count];
        for (int i = 0, p = 0; i < count; i++, p += 4)
        {
            byte b = bgra[p];
            byte g = bgra[p + 1];
            byte r = bgra[p + 2];
            byte idx = MapColor(r, g, b, palOpaque, searchCount, lut);
            indices[i] = idx;

            if (_prevRenderedBgra != null)
            {
                int pi = idx * 3;
                _prevRenderedBgra[p] = palOpaque[pi + 2];
                _prevRenderedBgra[p + 1] = palOpaque[pi + 1];
                _prevRenderedBgra[p + 2] = palOpaque[pi];
                _prevRenderedBgra[p + 3] = 255;
            }
        }

        int minCodeSize = Math.Max(2, palBits);
        WriteGraphicControlExtension(delayCentiseconds, hasTransparency: false, transparentIndex: 0);
        WriteImageDescriptor(0, 0, _width, _height, emitLct ? palOpaque : null, palBits);
        WriteLzwData(indices, minCodeSize);
    }

    private void EncodeDeltaFrame(byte[] prevRendered, byte[] currBgra, int x0, int y0, int bw, int bh, int delayCentiseconds)
    {
        bool reuseGct = _gctPalette != null && CanReuseGlobalPalette(currBgra, x0, y0, bw, bh, prevRendered, _colorTolerance);

        byte[] palRgb;
        int palBits;
        int opaqueLimit;
        byte transparentIdx;
        bool emitLct;

        if (reuseGct)
        {
            palRgb = _gctPalette!;
            palBits = _gctBits;
            opaqueLimit = _gctOpaqueCount;
            transparentIdx = _gctTransparentIdx;
            emitLct = false;
        }
        else
        {
            int maxOpaque = Math.Max(2, _maxColors - 1);
            var rawPal = BuildMedianCutPalette(currBgra, _width, _height, x0, y0, bw, bh, maxOpaque, prevRendered, _colorTolerance);
            int opaqueCount = Math.Max(1, rawPal.Length / 3);
            int lctSize;
            (lctSize, palBits) = NextPowerOfTwo(opaqueCount + 1, _maxColors);
            palRgb = new byte[lctSize * 3];
            opaqueLimit = Math.Min(opaqueCount, lctSize - 1);
            Buffer.BlockCopy(rawPal, 0, palRgb, 0, opaqueLimit * 3);
            transparentIdx = (byte)(lctSize - 1);
            emitLct = true;
        }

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
                if (IsWithinTolerance(r, g, b, prevRendered[p + 2], prevRendered[p + 1], prevRendered[p], _colorTolerance))
                {
                    indices[dst++] = transparentIdx;
                }
                else
                {
                    byte idx = MapColor(r, g, b, palRgb, opaqueLimit, lut);
                    indices[dst++] = idx;

                    // Record exact quantized pixel displayed by GIF player
                    int pi = idx * 3;
                    prevRendered[p] = palRgb[pi + 2];
                    prevRendered[p + 1] = palRgb[pi + 1];
                    prevRendered[p + 2] = palRgb[pi];
                    prevRendered[p + 3] = 255;
                }
            }
        }

        int minCodeSize = Math.Max(2, palBits);
        WriteGraphicControlExtension(delayCentiseconds, hasTransparency: true, transparentIndex: transparentIdx);
        WriteImageDescriptor(x0, y0, bw, bh, emitLct ? palRgb : null, palBits);
        WriteLzwData(indices, minCodeSize);
    }

    private bool CanReuseGlobalPalette(byte[] bgra, int x0, int y0, int bw, int bh, byte[]? prevRendered, int tol)
    {
        if (_gctPalette == null || _gctOpaqueCount <= 0) return false;

        long area = (long)bw * bh;
        int step = Math.Max(1, (int)Math.Sqrt(area / 1200.0));
        double totalDist = 0;
        int sampled = 0;

        var lut = new short[32768];
        Array.Fill(lut, (short)-1);

        for (int y = y0; y < y0 + bh; y += step)
        {
            int row = y * _width * 4;
            for (int x = x0; x < x0 + bw; x += step)
            {
                int p = row + x * 4;
                byte b = bgra[p];
                byte g = bgra[p + 1];
                byte r = bgra[p + 2];
                if (prevRendered != null && IsWithinTolerance(r, g, b, prevRendered[p + 2], prevRendered[p + 1], prevRendered[p], tol))
                    continue;

                byte idx = MapColor(r, g, b, _gctPalette, _gctOpaqueCount, lut);
                int pi = idx * 3;
                int dr = r - _gctPalette[pi];
                int dg = g - _gctPalette[pi + 1];
                int db = b - _gctPalette[pi + 2];
                totalDist += Math.Sqrt(dr * dr + dg * dg + db * db);
                sampled++;
            }
        }

        if (sampled == 0) return true;
        return (totalDist / sampled) <= _gctReuseMaxAvgErr;
    }

    private void WriteGraphicControlExtension(int delayCs, bool hasTransparency, byte transparentIndex)
    {
        _stream.WriteByte(0x21);
        _stream.WriteByte(0xF9);
        _stream.WriteByte(0x04);
        byte packed = (byte)((1 << 2) | (hasTransparency ? 1 : 0)); // Disposal 1 = leave previous
        _stream.WriteByte(packed);
        WriteUInt16((ushort)Math.Clamp(delayCs, 2, 65000));
        _stream.WriteByte(transparentIndex);
        _stream.WriteByte(0x00);
    }

    private void WriteImageDescriptor(int x, int y, int w, int h, byte[]? localPaletteRgb, int palBits)
    {
        _stream.WriteByte(0x2C);
        WriteUInt16((ushort)x);
        WriteUInt16((ushort)y);
        WriteUInt16((ushort)w);
        WriteUInt16((ushort)h);

        if (localPaletteRgb != null)
        {
            int sizeField = Math.Clamp(palBits - 1, 0, 7);
            _stream.WriteByte((byte)(0x80 | sizeField));
            _stream.Write(localPaletteRgb, 0, localPaletteRgb.Length);
        }
        else
        {
            _stream.WriteByte(0x00); // Reuse Global Color Table (0 bytes overhead!)
        }
    }

    private void WriteLzwData(byte[] indices, int minCodeSize)
    {
        _stream.WriteByte((byte)minCodeSize);
        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        int nextCode = eoiCode + 1;
        int codeSize = minCodeSize + 1;
        int maxCode = 1 << codeSize;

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
        _stream.WriteByte(0x00);
    }

    private static (int Size, int Bits) NextPowerOfTwo(int needed, int maxCap)
    {
        int size = 2;
        int bits = 1;
        while (size < needed && size < maxCap)
        {
            size <<= 1;
            bits++;
        }
        return (Math.Min(size, 256), Math.Min(bits, 8));
    }

    private static byte MapColor(byte r, byte g, byte b, byte[] paletteRgb, int palCount, short[] lut)
    {
        int key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
        short cached = lut[key];
        if (cached >= 0) return (byte)cached;

        int bestIdx = 0;
        int bestDist = int.MaxValue;
        for (int i = 0, p = 0; i < palCount; i++, p += 3)
        {
            int dr = r - paletteRgb[p];
            int dg = g - paletteRgb[p + 1];
            int db = b - paletteRgb[p + 2];
            int d = dr * dr * 3 + dg * dg * 4 + db * db * 2;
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
        int maxColors, byte[]? prevRendered, int tol)
    {
        long area = (long)bw * bh;
        int step = Math.Max(1, (int)Math.Sqrt(area / 18000.0));
        var samples = new List<uint>(Math.Min(22000, (int)Math.Max(16, area / (step * step))));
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
                if (prevRendered != null && IsWithinTolerance(r, g, b, prevRendered[p + 2], prevRendered[p + 1], prevRendered[p], tol))
                    continue;
                uint rgb = ((uint)r << 16) | ((uint)g << 8) | b;
                samples.Add(rgb);
                if (unique.Count <= maxColors)
                    unique.Add(rgb);
            }
        }

        if (samples.Count == 0)
            return new byte[3];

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

    private static bool IsWithinTolerance(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2, int tol)
    {
        return Math.Abs(r1 - r2) <= tol && Math.Abs(g1 - g2) <= tol && Math.Abs(b1 - b2) <= tol;
    }

    private static bool FramesWithinTolerance(byte[] a, byte[] b, int length, int tol)
    {
        if (tol <= 0) return a.AsSpan(0, length).SequenceEqual(b.AsSpan(0, length));
        for (int i = 0; i < length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > tol || Math.Abs(a[i + 1] - b[i + 1]) > tol || Math.Abs(a[i + 2] - b[i + 2]) > tol)
                return false;
        }
        return true;
    }

    private static (int MinX, int MinY, int Width, int Height, long Changed) FindDirtyRect(
        byte[] prevRendered, byte[] curr, int width, int height, int tol)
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
                if (!IsWithinTolerance(curr[p + 2], curr[p + 1], curr[p], prevRendered[p + 2], prevRendered[p + 1], prevRendered[p], tol))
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
