using System;
using System.Runtime.InteropServices;

namespace SnipPin.Services;

/// <summary>
/// Zero-dependency Windows Media Foundation H.264 MP4 encoder using IMFSinkWriter.
/// Writes top-down RGB32 (BGRA32) frames with positive MF_MT_DEFAULT_STRIDE, matching
/// Media Foundation's standard top-down orientation contract across H.264 MFTs.
/// </summary>
public sealed class MediaFoundationEncoder : IDisposable
{
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_FULL = 0;
    private const int MFVideoInterlace_Progressive = 2;

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");

    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid MF_TRANSCODE_CONTAINERTYPE = new("150ff23f-4abc-478b-ac4f-e1916fba1cca");
    private static readonly Guid MFTranscodeContainerType_MPEG4 = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");

    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly byte[] _frameBuffer;

    private IMFSinkWriter? _writer;
    private uint _streamIndex;
    private bool _mfStarted;
    private bool _finalized;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public int FrameCount { get; private set; }

    public MediaFoundationEncoder(string outputPath, int width, int height, int fps, int bitrateMbps)
    {
        // H.264 requires even dimensions
        _width = Math.Max(2, width & ~1);
        _height = Math.Max(2, height & ~1);
        _stride = _width * 4;
        _frameBuffer = new byte[_stride * _height];

        int hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        _mfStarted = true;

        // Try hardware transforms first, then fallback to Microsoft inbox software H.264 encoder
        try
        {
            InitializeWriter(outputPath, fps, bitrateMbps, enableHardware: true);
        }
        catch
        {
            ReleaseWriter();
            InitializeWriter(outputPath, fps, bitrateMbps, enableHardware: false);
        }
    }

    private void InitializeWriter(string outputPath, int fps, int bitrateMbps, bool enableHardware)
    {
        int hr = MFCreateAttributes(out var attrs, 2);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);

        try
        {
            attrs.SetGUID(in MF_TRANSCODE_CONTAINERTYPE, in MFTranscodeContainerType_MPEG4);
            attrs.SetUINT32(in MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, enableHardware ? 1u : 0u);

            hr = MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, attrs, out _writer);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            Marshal.ReleaseComObject(attrs);
        }

        // Output H.264 video stream
        hr = MFCreateMediaType(out var outType);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        try
        {
            outType.SetGUID(in MF_MT_MAJOR_TYPE, in MFMediaType_Video);
            outType.SetGUID(in MF_MT_SUBTYPE, in MFVideoFormat_H264);
            outType.SetUINT32(in MF_MT_AVG_BITRATE, (uint)Math.Clamp(bitrateMbps, 1, 25) * 1_000_000u);
            outType.SetUINT32(in MF_MT_INTERLACE_MODE, (uint)MFVideoInterlace_Progressive);
            outType.SetUINT64(in MF_MT_FRAME_SIZE, PackPair((uint)_width, (uint)_height));
            outType.SetUINT64(in MF_MT_FRAME_RATE, PackPair((uint)Math.Clamp(fps, 1, 120), 1u));
            outType.SetUINT64(in MF_MT_PIXEL_ASPECT_RATIO, PackPair(1u, 1u));

            _writer!.AddStream(outType, out _streamIndex);
        }
        finally
        {
            Marshal.ReleaseComObject(outType);
        }

        // Input RGB32 (top-down BGRA with positive MF_MT_DEFAULT_STRIDE)
        hr = MFCreateMediaType(out var inType);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        try
        {
            inType.SetGUID(in MF_MT_MAJOR_TYPE, in MFMediaType_Video);
            inType.SetGUID(in MF_MT_SUBTYPE, in MFVideoFormat_RGB32);
            inType.SetUINT32(in MF_MT_INTERLACE_MODE, (uint)MFVideoInterlace_Progressive);
            inType.SetUINT64(in MF_MT_FRAME_SIZE, PackPair((uint)_width, (uint)_height));
            inType.SetUINT64(in MF_MT_FRAME_RATE, PackPair((uint)Math.Clamp(fps, 1, 120), 1u));
            inType.SetUINT64(in MF_MT_PIXEL_ASPECT_RATIO, PackPair(1u, 1u));
            inType.SetUINT32(in MF_MT_DEFAULT_STRIDE, (uint)_stride);

            _writer!.SetInputMediaType(_streamIndex, inType, null);
        }
        finally
        {
            Marshal.ReleaseComObject(inType);
        }

        _writer!.BeginWriting();
    }

    /// <summary>
    /// Writes a top-down BGRA32 frame at the given timestamp and duration (in 100-ns units).
    /// </summary>
    public void WriteFrame(byte[] topDownBgra, int srcWidth, int srcHeight, long sampleTime100ns, long duration100ns)
    {
        if (_disposed || _finalized || _writer == null)
            return;

        int srcStride = srcWidth * 4;
        int bufLen = _frameBuffer.Length;
        bool exactMatch = srcStride == _stride && srcHeight == _height && topDownBgra.Length >= bufLen;
        if (!exactMatch)
        {
            int copyBytes = Math.Min(_stride, srcStride);
            int copyRows = Math.Min(_height, srcHeight);
            Array.Clear(_frameBuffer, 0, bufLen);
            // Keep top-down order (positive MF_MT_DEFAULT_STRIDE = top-down in Media Foundation)
            for (int y = 0; y < copyRows; y++)
                Buffer.BlockCopy(topDownBgra, y * srcStride, _frameBuffer, y * _stride, copyBytes);
        }

        int hr = MFCreateMemoryBuffer((uint)bufLen, out var buffer);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);

        IMFMediaBuffer? bufObj = buffer;
        IMFSample? sample = null;
        try
        {
            bufObj.Lock(out IntPtr pData, out _, out _);
            try
            {
                Marshal.Copy(exactMatch ? topDownBgra : _frameBuffer, 0, pData, bufLen);
            }
            finally
            {
                bufObj.Unlock();
            }
            bufObj.SetCurrentLength((uint)bufLen);

            hr = MFCreateSample(out sample);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            sample.AddBuffer(bufObj);
            sample.SetSampleTime(sampleTime100ns);
            sample.SetSampleDuration(Math.Max(10_000, duration100ns));

            _writer.WriteSample(_streamIndex, sample);
            FrameCount++;
        }
        finally
        {
            if (sample != null) Marshal.ReleaseComObject(sample);
            Marshal.ReleaseComObject(bufObj);
        }
    }

    public void Finish()
    {
        if (_finalized) return;
        _finalized = true;
        if (_writer != null && FrameCount > 0)
        {
            try { _writer.Finalize_(); } catch { }
        }
    }

    private void ReleaseWriter()
    {
        if (_writer != null)
        {
            try { Marshal.ReleaseComObject(_writer); } catch { }
            _writer = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Finish();
        ReleaseWriter();
        if (_mfStarted)
        {
            try { MFShutdown(); } catch { }
            _mfStarted = false;
        }
        _disposed = true;
    }

    private static ulong PackPair(uint high, uint low) => ((ulong)high << 32) | low;

    // ─── Media Foundation Native Exports ──────────────────────────────────────
    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(
        string pwszOutputURL,
        IntPtr pByteStream,
        IMFAttributes pAttributes,
        out IMFSinkWriter ppSinkWriter);

    // ─── COM Interfaces (exact SDK vtable slot order) ─────────────────────────
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    private interface IMFAttributes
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
        // IMFAttributes (30 methods)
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
        // IMFMediaType (5 methods)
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
        // IMFAttributes (30 methods)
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
        // IMFSample (14 methods)
        void GetSampleFlags();
        void SetSampleFlags(uint dwSampleFlags);
        void GetSampleTime();
        void SetSampleTime(long hnsSampleTime);
        void GetSampleDuration();
        void SetSampleDuration(long hnsSampleDuration);
        void GetBufferCount();
        void GetBufferByIndex();
        void ConvertToContiguousBuffer();
        void AddBuffer(IMFMediaBuffer pBuffer);
        void RemoveBufferByIndex();
        void RemoveAllBuffers();
        void GetTotalLength();
        void CopyToBuffer();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d")]
    private interface IMFSinkWriter
    {
        void AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        void SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
        void BeginWriting();
        void WriteSample(uint dwStreamIndex, IMFSample pSample);
        void SendStreamTick();
        void PlaceMarker();
        void NotifyEndOfSegment();
        void Flush(uint dwStreamIndex);
        void Finalize_();
        void GetServiceForStream();
        void GetStatistics();
    }
}
