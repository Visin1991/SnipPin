using System;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnipPin.Services;

public readonly record struct VideoMetadata(int Width, int Height, double DurationSeconds);

/// <summary>
/// Zero-dependency Windows Media Foundation IMFSourceReader video decoder.
/// Supports probing metadata, extracting crisp poster thumbnails, and sequential
/// frame decoding + seeking + looping into top-down BGRA32 BitmapSources so videos
/// render cleanly under arbitrary WPF zoom, rotation, flip, opacity, and grayscale.
/// </summary>
public sealed class MediaFoundationVideoReader : IDisposable
{
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_FULL = 0;

    private const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;
    private const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    private const uint MF_SOURCE_READER_MEDIASOURCE = 0xFFFFFFFF;

    private const uint MF_SOURCE_READERF_ERROR = 0x00000001;
    private const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
    private const uint MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED = 0x00000020;

    private static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid GUID_NULL = Guid.Empty;

    private IMFSourceReader? _reader;
    private bool _mfStarted;
    private bool _disposed;
    private int _stride;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public double DurationSeconds { get; private set; }
    public bool EndOfStream { get; private set; }

    public MediaFoundationVideoReader(string filePath)
    {
        int hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        _mfStarted = true;

        try
        {
            hr = MFCreateAttributes(out var attrs, 1);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            try
            {
                attrs.SetUINT32(in MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1u);
                hr = MFCreateSourceReaderFromURL(filePath, attrs, out _reader);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                Marshal.ReleaseComObject(attrs);
            }

            // Select only video stream (avoid audio decoding overhead)
            _reader!.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);
            _reader.SetStreamSelection(MF_SOURCE_READER_FIRST_VIDEO_STREAM, true);

            // Request RGB32 output
            hr = MFCreateMediaType(out var targetType);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            try
            {
                targetType.SetGUID(in MF_MT_MAJOR_TYPE, in MFMediaType_Video);
                targetType.SetGUID(in MF_MT_SUBTYPE, in MFVideoFormat_RGB32);
                _reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, targetType);
            }
            finally
            {
                Marshal.ReleaseComObject(targetType);
            }

            RefreshCurrentFormat();
            ReadDuration();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static VideoMetadata Probe(string filePath)
    {
        using var r = new MediaFoundationVideoReader(filePath);
        return new VideoMetadata(r.Width, r.Height, r.DurationSeconds);
    }

    public static (BitmapSource? Poster, VideoMetadata Meta) ExtractPoster(string filePath, int maxWidth = 512)
    {
        using var r = new MediaFoundationVideoReader(filePath);
        var meta = new VideoMetadata(r.Width, r.Height, r.DurationSeconds);
        var frame = r.ReadNextFrame(out _);
        if (frame == null)
            return (null, meta);

        if (maxWidth > 0 && frame.PixelWidth > maxWidth)
        {
            double s = (double)maxWidth / frame.PixelWidth;
            var scaled = new TransformedBitmap(frame, new ScaleTransform(s, s));
            var wb = new WriteableBitmap(scaled);
            wb.Freeze();
            return (wb, meta);
        }
        return (frame, meta);
    }

    private void RefreshCurrentFormat()
    {
        _reader!.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var curType);
        try
        {
            int hr = curType.GetUINT64(in MF_MT_FRAME_SIZE, out ulong frameSize);
            if (hr >= 0)
            {
                Width = (int)(frameSize >> 32);
                Height = (int)(frameSize & 0xFFFFFFFF);
            }

            hr = curType.GetUINT32(in MF_MT_DEFAULT_STRIDE, out uint rawStride);
            _stride = hr >= 0 ? unchecked((int)rawStride) : Width * 4;
            if (_stride == 0) _stride = Width * 4;
        }
        finally
        {
            Marshal.ReleaseComObject(curType);
        }
    }

    private void ReadDuration()
    {
        int hr = _reader!.GetPresentationAttribute(MF_SOURCE_READER_MEDIASOURCE, in MF_PD_DURATION, out var prop);
        if (hr >= 0)
        {
            try
            {
                // VT_UI8 = 21, VT_I8 = 20
                if (prop.vt == 21 || prop.vt == 20)
                {
                    ulong hns = unchecked((ulong)prop.data1);
                    DurationSeconds = hns / 10_000_000.0;
                }
            }
            finally
            {
                PropVariantClear(ref prop);
            }
        }
    }

    public void Seek(double seconds, bool frameAccurate = true)
    {
        if (_disposed || _reader == null) return;
        double clamped = Math.Max(0, DurationSeconds > 0 ? Math.Min(seconds, Math.Max(0, DurationSeconds - 0.02)) : seconds);
        var prop = new PROPVARIANT
        {
            vt = 20, // VT_I8
            data1 = (long)(clamped * 10_000_000.0)
        };
        _reader.SetCurrentPosition(in GUID_NULL, in prop);
        EndOfStream = false;

        // H.264 SetCurrentPosition snaps back to the preceding keyframe; skip forward cleanly for accurate scrubbing
        if (frameAccurate && clamped > 0.05)
        {
            long target100ns = (long)((clamped - 0.04) * 10_000_000.0);
            for (int skip = 0; skip < 90; skip++)
            {
                int hr = _reader.ReadSample(
                    MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                    0,
                    out _,
                    out uint flags,
                    out long ts100ns,
                    out var sample);

                if (hr < 0 || (flags & (MF_SOURCE_READERF_ERROR | MF_SOURCE_READERF_ENDOFSTREAM)) != 0)
                {
                    if (sample != null) Marshal.ReleaseComObject(sample);
                    break;
                }
                if (sample != null) Marshal.ReleaseComObject(sample);
                if (ts100ns >= target100ns)
                    break;
            }
        }
    }

    public BitmapSource? ReadNextFrame(out double timestampSeconds)
    {
        timestampSeconds = 0;
        if (_disposed || _reader == null) return null;

        for (int tries = 0; tries < 8; tries++)
        {
            int hr = _reader.ReadSample(
                MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                0,
                out _,
                out uint flags,
                out long ts100ns,
                out var sample);

            if (hr < 0)
            {
                EndOfStream = true;
                return null;
            }

            if ((flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                RefreshCurrentFormat();

            if ((flags & MF_SOURCE_READERF_ERROR) != 0)
            {
                if (sample != null) Marshal.ReleaseComObject(sample);
                EndOfStream = true;
                return null;
            }

            if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
            {
                if (sample != null) Marshal.ReleaseComObject(sample);
                EndOfStream = true;
                return null;
            }

            if (sample == null)
                continue;

            try
            {
                timestampSeconds = Math.Max(0, ts100ns / 10_000_000.0);
                sample.ConvertToContiguousBuffer(out var buffer);
                try
                {
                    buffer.Lock(out IntPtr pData, out _, out uint curLen);
                    try
                    {
                        int w = Width;
                        int h = Height;
                        if (w <= 0 || h <= 0) return null;
                        int dstStride = w * 4;
                        byte[] dst = new byte[dstStride * h];

                        int absStride = Math.Abs(_stride);
                        int minNeeded = absStride * (h - 1) + dstStride;
                        if (curLen < (uint)dstStride * h && curLen < (uint)minNeeded)
                            return null;

                        if (_stride < 0)
                        {
                            // Bottom-up source -> flip to top-down BGRA
                            for (int y = 0; y < h; y++)
                            {
                                IntPtr srcRow = IntPtr.Add(pData, (h - 1 - y) * absStride);
                                Marshal.Copy(srcRow, dst, y * dstStride, dstStride);
                            }
                        }
                        else if (absStride == dstStride)
                        {
                            Marshal.Copy(pData, dst, 0, dst.Length);
                        }
                        else
                        {
                            for (int y = 0; y < h; y++)
                            {
                                IntPtr srcRow = IntPtr.Add(pData, y * absStride);
                                Marshal.Copy(srcRow, dst, y * dstStride, dstStride);
                            }
                        }

                        // Ensure opaque alpha
                        for (int i = 3; i < dst.Length; i += 4)
                            dst[i] = 255;

                        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, dst, dstStride);
                        bmp.Freeze();
                        return bmp;
                    }
                    finally
                    {
                        buffer.Unlock();
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(buffer);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(sample);
            }
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_reader != null)
        {
            try { Marshal.ReleaseComObject(_reader); } catch { }
            _reader = null;
        }
        if (_mfStarted)
        {
            try { MFShutdown(); } catch { }
            _mfStarted = false;
        }
    }

    // ─── Native Exports ───────────────────────────────────────────────────────
    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(
        string pwszURL,
        IMFAttributes? pAttributes,
        out IMFSourceReader ppSourceReader);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public long data1;
        public long data2;
    }

    // ─── COM Interfaces (exact SDK vtable slot order) ─────────────────────────
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    private interface IMFAttributes
    {
        void GetItem();
        void GetItemType();
        void CompareItem();
        void Compare();
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        void GetDouble();
        void GetGUID();
        void GetStringLength();
        void GetString();
        void GetAllocatedString();
        void GetBlobSize();
        void GetBlob();
        void GetAllocatedBlob();
        void GetUnknown();
        void SetItem();
        void DeleteItem();
        void DeleteAllItems();
        void SetUINT32(in Guid guidKey, uint unValue);
        void SetUINT64(in Guid guidKey, ulong unValue);
        void SetDouble(in Guid guidKey, double fValue);
        void SetGUID(in Guid guidKey, in Guid guidValue);
        void SetString();
        void SetBlob();
        void SetUnknown();
        void LockStore();
        void UnlockStore();
        void GetCount();
        void GetItemByIndex();
        void CopyAllItems();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    private interface IMFMediaType
    {
        void GetItem();
        void GetItemType();
        void CompareItem();
        void Compare();
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        void GetDouble();
        void GetGUID();
        void GetStringLength();
        void GetString();
        void GetAllocatedString();
        void GetBlobSize();
        void GetBlob();
        void GetAllocatedBlob();
        void GetUnknown();
        void SetItem();
        void DeleteItem();
        void DeleteAllItems();
        void SetUINT32(in Guid guidKey, uint unValue);
        void SetUINT64(in Guid guidKey, ulong unValue);
        void SetDouble(in Guid guidKey, double fValue);
        void SetGUID(in Guid guidKey, in Guid guidValue);
        void SetString();
        void SetBlob();
        void SetUnknown();
        void LockStore();
        void UnlockStore();
        void GetCount();
        void GetItemByIndex();
        void CopyAllItems();
        void GetMajorType();
        void IsCompressedFormat();
        void IsEqual();
        void GetRepresentation();
        void FreeRepresentation();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    private interface IMFMediaBuffer
    {
        void Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        void Unlock();
        void GetCurrentLength(out uint pcbCurrentLength);
        void SetCurrentLength(uint cbCurrentLength);
        void GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    private interface IMFSample
    {
        void GetItem();
        void GetItemType();
        void CompareItem();
        void Compare();
        void GetUINT32();
        void GetUINT64();
        void GetDouble();
        void GetGUID();
        void GetStringLength();
        void GetString();
        void GetAllocatedString();
        void GetBlobSize();
        void GetBlob();
        void GetAllocatedBlob();
        void GetUnknown();
        void SetItem();
        void DeleteItem();
        void DeleteAllItems();
        void SetUINT32();
        void SetUINT64();
        void SetDouble();
        void SetGUID();
        void SetString();
        void SetBlob();
        void SetUnknown();
        void LockStore();
        void UnlockStore();
        void GetCount();
        void GetItemByIndex();
        void CopyAllItems();
        void GetSampleFlags();
        void SetSampleFlags();
        void GetSampleTime();
        void SetSampleTime();
        void GetSampleDuration();
        void SetSampleDuration();
        void GetBufferCount();
        void GetBufferByIndex();
        void ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        void AddBuffer();
        void RemoveBufferByIndex();
        void RemoveAllBuffers();
        void GetTotalLength();
        void CopyToBuffer();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    private interface IMFSourceReader
    {
        void GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
        void SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
        void GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        void GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        void SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        void SetCurrentPosition(in Guid guidTimeFormat, in PROPVARIANT varPosition);
        [PreserveSig] int ReadSample(
            uint dwStreamIndex,
            uint dwControlFlags,
            out uint pdwActualStreamIndex,
            out uint pdwStreamFlags,
            out long pllTimestamp,
            out IMFSample? ppSample);
        void Flush(uint dwStreamIndex);
        void GetServiceForStream();
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, in Guid guidAttribute, out PROPVARIANT pvarAttribute);
    }
}
