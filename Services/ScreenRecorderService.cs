using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SnipPin.Models;
using SnipPin.Native;

namespace SnipPin.Services;

public enum RecordFormat
{
    Mp4 = 0,
    Gif = 1
}

public sealed class RecordResult
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public RecordFormat Format { get; init; }
    public string OutputPath { get; init; } = string.Empty;
    public int FrameCount { get; init; }
    public TimeSpan Duration { get; init; }
    public long FileSizeBytes { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class ScreenRecorderService : IDisposable
{
    private readonly record struct QueuedFrame(byte[] Pixels, long TimestampMs, int DurationMs);

    private readonly PixelRect _region;
    private readonly RecordFormat _format;
    private readonly string _outputPath;
    private readonly int _targetFps;
    private readonly int _bitrateMbps;
    private readonly int _gifMaxWidth;
    private readonly GifQualityPreset _gifQuality;
    private readonly bool _captureCursor;

    private readonly int _outWidth;
    private readonly int _outHeight;
    private readonly bool _needsScale;

    private readonly CancellationTokenSource _cts = new();
    private readonly BlockingCollection<QueuedFrame> _frameQueue = new(boundedCapacity: 24);
    private readonly Stopwatch _clock = new();

    private Thread? _captureThread;
    private Task? _encodeTask;
    private volatile bool _paused;
    private volatile bool _cancelled;
    private long _pausedAccumMs;
    private long _pauseStartMs;
    private int _encodedFrames;
    private int _capturedFrames;
    private string? _encodeError;
    private bool _stopping;

    public RecordFormat Format => _format;
    public string OutputPath => _outputPath;
    public PixelRect Region => _region;
    public bool IsPaused => _paused;
    public int TargetFps => _targetFps;
    public int EncodedFrames => Volatile.Read(ref _encodedFrames);
    public int CapturedFrames => Volatile.Read(ref _capturedFrames);

    public TimeSpan Elapsed
    {
        get
        {
            if (!_clock.IsRunning) return TimeSpan.Zero;
            long raw = _clock.ElapsedMilliseconds;
            long pausedNow = _paused ? (raw - Volatile.Read(ref _pauseStartMs)) : 0;
            return TimeSpan.FromMilliseconds(Math.Max(0, raw - Volatile.Read(ref _pausedAccumMs) - pausedNow));
        }
    }

    public ScreenRecorderService(
        PixelRect screenRegion,
        RecordFormat format,
        string outputPath,
        AppConfig config)
    {
        _format = format;
        _outputPath = outputPath;
        _captureCursor = config.RecordCursor;
        _bitrateMbps = Math.Clamp(config.VideoBitrateMbps, 1, 25);
        _gifMaxWidth = config.GifMaxWidth;
        _gifQuality = (GifQualityPreset)Math.Clamp(config.GifQuality, 0, 2);

        // Ensure valid bounds; H.264 requires even width/height
        int w = Math.Max(4, screenRegion.Width);
        int h = Math.Max(4, screenRegion.Height);
        if (format == RecordFormat.Mp4)
        {
            w &= ~1;
            h &= ~1;
            _targetFps = Math.Clamp(config.VideoFps, 10, 60);
        }
        else
        {
            _targetFps = Math.Clamp(config.GifFps, 4, 24);
        }
        _region = new PixelRect(screenRegion.X, screenRegion.Y, w, h);

        if (format == RecordFormat.Gif && _gifMaxWidth > 0 && w > _gifMaxWidth)
        {
            double scale = (double)_gifMaxWidth / w;
            _outWidth = Math.Max(2, (int)Math.Round(w * scale));
            _outHeight = Math.Max(2, (int)Math.Round(h * scale));
            _needsScale = true;
        }
        else
        {
            _outWidth = w;
            _outHeight = h;
            _needsScale = false;
        }
    }

    public void Start()
    {
        if (_captureThread != null) return;

        string? dir = Path.GetDirectoryName(_outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        _clock.Restart();
        _encodeTask = Task.Run(EncodeLoop);
        _captureThread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "SnipPin_ScreenRecorder_Capture",
            Priority = ThreadPriority.AboveNormal
        };
        _captureThread.Start();
    }

    public void TogglePause()
    {
        if (_stopping) return;
        if (!_paused)
        {
            Volatile.Write(ref _pauseStartMs, _clock.ElapsedMilliseconds);
            _paused = true;
        }
        else
        {
            long delta = Math.Max(0, _clock.ElapsedMilliseconds - Volatile.Read(ref _pauseStartMs));
            Interlocked.Add(ref _pausedAccumMs, delta);
            _paused = false;
        }
    }

    public async Task<RecordResult> StopAsync()
    {
        if (_stopping)
            return new RecordResult { Cancelled = _cancelled, Format = _format, OutputPath = _outputPath };

        _stopping = true;
        var finalDuration = Elapsed;
        _cts.Cancel();

        await Task.Run(() =>
        {
            _captureThread?.Join(3000);
            _frameQueue.CompleteAdding();
            try { _encodeTask?.Wait(); } catch { }
        });

        _clock.Stop();

        if (_cancelled)
        {
            TryDeletePartialFile();
            return new RecordResult { Cancelled = true, Format = _format, OutputPath = _outputPath };
        }

        if (!string.IsNullOrEmpty(_encodeError) || Volatile.Read(ref _encodedFrames) == 0)
        {
            TryDeletePartialFile();
            return new RecordResult
            {
                Success = false,
                Format = _format,
                OutputPath = _outputPath,
                ErrorMessage = _encodeError ?? "未捕获到有效画面帧"
            };
        }

        long size = 0;
        try { if (File.Exists(_outputPath)) size = new FileInfo(_outputPath).Length; } catch { }

        return new RecordResult
        {
            Success = size > 0,
            Format = _format,
            OutputPath = _outputPath,
            FrameCount = Volatile.Read(ref _encodedFrames),
            Duration = finalDuration,
            FileSizeBytes = size
        };
    }

    public async Task CancelAsync()
    {
        _cancelled = true;
        await StopAsync();
    }

    private void CaptureLoop()
    {
        int srcW = _region.Width;
        int srcH = _region.Height;
        int srcStride = srcW * 4;
        int frameIntervalMs = Math.Max(16, (int)Math.Round(1000.0 / _targetFps));

        IntPtr hScreenDC = Win32.GetDC(IntPtr.Zero);
        IntPtr hMemDC = Win32.CreateCompatibleDC(hScreenDC);

        var bmi = new Win32.BITMAPINFO
        {
            bmiHeader = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = srcW,
                biHeight = -srcH, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB
            }
        };

        IntPtr hDib = Win32.CreateDIBSection(hMemDC, ref bmi, Win32.DIB_RGB_COLORS, out IntPtr pBits, IntPtr.Zero, 0);
        IntPtr hOld = Win32.SelectObject(hMemDC, hDib);
        byte[] rawBuf = new byte[srcStride * srcH];

        try
        {
            var token = _cts.Token;
            long nextDueMs = 0;
            long lastActiveTs = -1;

            while (!token.IsCancellationRequested)
            {
                if (_paused)
                {
                    Thread.Sleep(25);
                    continue;
                }

                long activeNow = (long)Elapsed.TotalMilliseconds;
                if (activeNow < nextDueMs)
                {
                    int waitMs = (int)Math.Min(25, nextDueMs - activeNow);
                    if (waitMs > 1) Thread.Sleep(waitMs);
                    continue;
                }

                nextDueMs = activeNow + frameIntervalMs;

                Win32.BitBlt(hMemDC, 0, 0, srcW, srcH, hScreenDC, _region.X, _region.Y, Win32.SRCCOPY | Win32.CAPTUREBLT);
                if (_captureCursor)
                    Win32.DrawCursorOnDC(hMemDC, _region.X, _region.Y);

                Marshal.Copy(pBits, rawBuf, 0, rawBuf.Length);

                // Ensure opaque alpha byte
                for (int i = 3; i < rawBuf.Length; i += 4)
                    rawBuf[i] = 255;

                byte[] frameBytes;
                if (_needsScale)
                {
                    frameBytes = DownscaleBilinear(rawBuf, srcW, srcH, _outWidth, _outHeight);
                }
                else
                {
                    frameBytes = new byte[rawBuf.Length];
                    Buffer.BlockCopy(rawBuf, 0, frameBytes, 0, rawBuf.Length);
                }

                int durationMs = lastActiveTs < 0 ? frameIntervalMs : (int)Math.Clamp(activeNow - lastActiveTs, 16, 1000);
                lastActiveTs = activeNow;

                var qf = new QueuedFrame(frameBytes, activeNow, durationMs);
                if (_frameQueue.TryAdd(qf))
                {
                    Interlocked.Increment(ref _capturedFrames);
                }
                // If queue is full under heavy CPU load, drop this frame cleanly so capture stays responsive
            }
        }
        catch (Exception ex)
        {
            _encodeError ??= ex.Message;
        }
        finally
        {
            Win32.SelectObject(hMemDC, hOld);
            Win32.DeleteObject(hDib);
            Win32.DeleteDC(hMemDC);
            Win32.ReleaseDC(IntPtr.Zero, hScreenDC);
        }
    }

    private void EncodeLoop()
    {
        try
        {
            if (_format == RecordFormat.Mp4)
            {
                using var mp4 = new MediaFoundationEncoder(_outputPath, _outWidth, _outHeight, _targetFps, _bitrateMbps);
                long prevTs100ns = -1;
                foreach (var frame in _frameQueue.GetConsumingEnumerable())
                {
                    if (_cancelled) break;
                    long ts100ns = frame.TimestampMs * 10_000L;
                    if (ts100ns <= prevTs100ns)
                        ts100ns = prevTs100ns + Math.Max(10_000L, frame.DurationMs * 10_000L);
                    long dur100ns = Math.Max(10_000L, frame.DurationMs * 10_000L);
                    mp4.WriteFrame(frame.Pixels, _outWidth, _outHeight, ts100ns, dur100ns);
                    prevTs100ns = ts100ns;
                    Interlocked.Increment(ref _encodedFrames);
                }
                if (!_cancelled) mp4.Finish();
            }
            else
            {
                using var gif = new AnimatedGifEncoder(_outputPath, _outWidth, _outHeight, _gifQuality);
                foreach (var frame in _frameQueue.GetConsumingEnumerable())
                {
                    if (_cancelled) break;
                    gif.AddFrame(frame.Pixels, frame.DurationMs);
                    Interlocked.Increment(ref _encodedFrames);
                }
                if (!_cancelled) gif.Finish();
            }
        }
        catch (Exception ex)
        {
            _encodeError = ex.Message;
        }
    }

    public static byte[] DownscaleBilinear(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        byte[] dst = new byte[dstW * dstH * 4];
        double scaleX = (double)srcW / dstW;
        double scaleY = (double)srcH / dstH;
        int srcStride = srcW * 4;
        int dstStride = dstW * 4;

        for (int y = 0; y < dstH; y++)
        {
            double sy = (y + 0.5) * scaleY - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            double fy = Math.Clamp(sy - y0, 0.0, 1.0);
            int row0 = y0 * srcStride;
            int row1 = y1 * srcStride;
            int dRow = y * dstStride;

            for (int x = 0; x < dstW; x++)
            {
                double sx = (x + 0.5) * scaleX - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                double fx = Math.Clamp(sx - x0, 0.0, 1.0);

                int p00 = row0 + x0 * 4;
                int p10 = row0 + x1 * 4;
                int p01 = row1 + x0 * 4;
                int p11 = row1 + x1 * 4;
                int dp = dRow + x * 4;

                double w00 = (1 - fx) * (1 - fy);
                double w10 = fx * (1 - fy);
                double w01 = (1 - fx) * fy;
                double w11 = fx * fy;

                dst[dp] = (byte)Math.Clamp(src[p00] * w00 + src[p10] * w10 + src[p01] * w01 + src[p11] * w11, 0, 255);
                dst[dp + 1] = (byte)Math.Clamp(src[p00 + 1] * w00 + src[p10 + 1] * w10 + src[p01 + 1] * w01 + src[p11 + 1] * w11, 0, 255);
                dst[dp + 2] = (byte)Math.Clamp(src[p00 + 2] * w00 + src[p10 + 2] * w10 + src[p01 + 2] * w01 + src[p11 + 2] * w11, 0, 255);
                dst[dp + 3] = 255;
            }
        }
        return dst;
    }

    private void TryDeletePartialFile()
    {
        try
        {
            if (File.Exists(_outputPath))
                File.Delete(_outputPath);
        }
        catch { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _frameQueue.Dispose();
        _cts.Dispose();
    }
}
