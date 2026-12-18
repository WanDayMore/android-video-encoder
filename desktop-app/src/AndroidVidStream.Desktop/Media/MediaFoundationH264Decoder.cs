using System.Buffers;
using System.Runtime.InteropServices;

namespace AndroidVidStream.Desktop.Media;

/// <summary>
/// Windows MediaFoundation H.264 MFT decoder (CLSID_CMSH264DecoderMFT) with AVLowLatencyMode.
/// Decodes Annex-B H.264 NAL units into pooled BGRA32 frames in memory with zero disk writes.
/// </summary>
public sealed class MediaFoundationH264Decoder : IVideoDecoder
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupLite = 1;

    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    private const int MfENoMoreTypes = unchecked((int)0xC00D36B9);

    private const uint MftMessageCommandFlush = 0x00000000;
    private const uint MftMessageNotifyBeginStreaming = 0x10000000;
    private const uint MftMessageNotifyEndStreaming = 0x10000001;
    private const uint MftMessageNotifyEndOfStream = 0x10000002;
    private const uint MftMessageNotifyStartOfStream = 0x10000003;

    private static readonly Guid ClsidCmsH264DecoderMft = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MfMtDefaultStride = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MfMtMinimumDisplayAperture = new("D7388766-18FE-48C6-A177-EE894867C8C4");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private static readonly object MfLifecycleLock = new();
    private static int _mfRefCount;

    private readonly object _decodeLock = new();
    private readonly AnnexBNalAssembler _assembler = new();
    private IMFTransform? _mft;
    private int _width;
    private int _height;
    private int _codedHeight;
    private int _yStride;
    private int _outputBufferSize;
    private bool _outputProvidesSamples;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;

    public MediaFoundationH264Decoder(int initialWidth = 1280, int initialHeight = 720)
    {
        _width = initialWidth;
        _height = initialHeight;
        _codedHeight = initialHeight;
        _yStride = initialWidth;

        AcquireMediaFoundation();
        try
        {
            InitializeMft(initialWidth, initialHeight);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void SetCodecConfig(ReadOnlySpan<byte> spsPpsAnnexB)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _assembler.SetCodecConfig(spsPpsAnnexB);
    }

    public void Reset()
    {
        lock (_decodeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _assembler.Reset();
            _mft?.ProcessMessage(MftMessageCommandFlush, IntPtr.Zero);
        }
    }

    public PooledVideoFrame? DecodeAccessUnit(ReadOnlySpan<byte> nalData, uint timestampMs, bool isKeyframe) =>
        DecodeAccessUnit(nalData, timestampMs, isKeyframe, onRawNv12: null);

    public PooledVideoFrame? DecodeAccessUnit(
        ReadOnlySpan<byte> nalData,
        uint timestampMs,
        bool isKeyframe,
        RawNv12FrameCallback? onRawNv12)
    {
        if (nalData.IsEmpty)
        {
            return null;
        }

        lock (_decodeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mft is null)
            {
                return null;
            }

            var assembled = _assembler.AssemblePooled(nalData, isKeyframe, out var assembledLen);
            PooledVideoFrame? preDrained = null;
            try
            {
                if (!TryFeedInputSample(_mft, assembled.AsSpan(0, assembledLen), timestampMs))
                {
                    // MFT_E_NOTACCEPTING: drain buffered output first, then retry feeding this reference frame.
                    preDrained = DrainLatestOutputFrame(_mft, timestampMs, onRawNv12);
                    TryFeedInputSample(_mft, assembled.AsSpan(0, assembledLen), timestampMs);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(assembled);
            }

            var postDrained = DrainLatestOutputFrame(_mft, timestampMs, onRawNv12);
            if (postDrained is not null)
            {
                preDrained?.Dispose();
                return postDrained;
            }

            return preDrained;
        }
    }

    private void InitializeMft(int initialWidth, int initialHeight)
    {
        var mftType = Type.GetTypeFromCLSID(ClsidCmsH264DecoderMft)
            ?? throw new InvalidOperationException("Windows MediaFoundation H.264 Decoder MFT (CMSH264DecoderMFT) is not registered.");

        var instance = Activator.CreateInstance(mftType)
            ?? throw new InvalidOperationException("Failed to instantiate CMSH264DecoderMFT.");

        _mft = (IMFTransform)instance;

        // Enable low-latency decoding (no B-frame reordering lag).
        if (_mft.GetAttributes(out var attrs) == 0 && attrs is not null)
        {
            try
            {
                attrs.SetUINT32(CodecApiAvLowLatencyMode, 1);
            }
            finally
            {
                Marshal.FinalReleaseComObject(attrs);
            }
        }

        ThrowIfFailed(MFCreateMediaType(out var inputType), nameof(MFCreateMediaType));
        try
        {
            ThrowIfFailed(inputType.SetGUID(MfMtMajorType, MfMediaTypeVideo), "SetGUID MajorType");
            ThrowIfFailed(inputType.SetGUID(MfMtSubtype, MfVideoFormatH264), "SetGUID H264");
            ThrowIfFailed(inputType.SetUINT64(MfMtFrameSize, PackFrameSize(initialWidth, initialHeight)), "SetUINT64 FrameSize");
            ThrowIfFailed(_mft.SetInputType(0, inputType, 0), "SetInputType");
        }
        finally
        {
            Marshal.FinalReleaseComObject(inputType);
        }

        ConfigureNv12OutputType(_mft);

        ThrowIfFailed(_mft.ProcessMessage(MftMessageNotifyBeginStreaming, IntPtr.Zero), "NotifyBeginStreaming");
        ThrowIfFailed(_mft.ProcessMessage(MftMessageNotifyStartOfStream, IntPtr.Zero), "NotifyStartOfStream");
    }

    private void ConfigureNv12OutputType(IMFTransform mft)
    {
        uint index = 0;
        while (true)
        {
            var hr = mft.GetOutputAvailableType(0, index++, out var candidate);
            if (hr == MfENoMoreTypes)
            {
                throw new InvalidOperationException("H.264 MFT did not offer an NV12 output media type.");
            }

            ThrowIfFailed(hr, "GetOutputAvailableType");
            try
            {
                if (candidate.GetGUID(MfMtSubtype, out var subtype) == 0 && subtype == MfVideoFormatNv12)
                {
                    ThrowIfFailed(mft.SetOutputType(0, candidate, 0), "SetOutputType NV12");

                    if (candidate.GetUINT64(MfMtFrameSize, out var packedSize) == 0)
                    {
                        _width = (int)(packedSize >> 32);
                        _codedHeight = (int)(packedSize & 0xFFFFFFFF);
                        _height = _codedHeight;
                    }

                    // H.264 macroblock-aligned coded height (e.g., 1088 for 1080p, 192 for 180p)
                    // carries the visible crop window in MF_MT_MINIMUM_DISPLAY_APERTURE.
                    unsafe
                    {
                        MfVideoArea area = default;
                        if (candidate.GetBlob(MfMtMinimumDisplayAperture, (IntPtr)(&area), (uint)sizeof(MfVideoArea), out var blobLen) == 0 &&
                            blobLen == (uint)sizeof(MfVideoArea) &&
                            area.Width > 0 &&
                            area.Height > 0)
                        {
                            _width = area.Width;
                            _height = area.Height;
                        }
                    }

                    if (candidate.GetUINT32(MfMtDefaultStride, out var strideVal) == 0 && strideVal > 0)
                    {
                        _yStride = (int)strideVal;
                    }
                    else
                    {
                        _yStride = _width;
                    }

                    ThrowIfFailed(mft.GetOutputStreamInfo(0, out var streamInfo), "GetOutputStreamInfo");
                    _outputBufferSize = (int)Math.Max(streamInfo.cbSize, (uint)(_yStride * _codedHeight * 3 / 2));
                    const uint MftOutputStreamProvidesSamples = 0x00000100;
                    _outputProvidesSamples = (streamInfo.dwFlags & MftOutputStreamProvidesSamples) != 0;
                    return;
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(candidate);
            }
        }
    }

    private static bool TryFeedInputSample(IMFTransform mft, ReadOnlySpan<byte> data, uint timestampMs)
    {
        ThrowIfFailed(MFCreateSample(out var sample), nameof(MFCreateSample));
        try
        {
            ThrowIfFailed(MFCreateMemoryBuffer((uint)data.Length, out var buffer), nameof(MFCreateMemoryBuffer));
            try
            {
                ThrowIfFailed(buffer.Lock(out var ptr, out _, out _), "IMFMediaBuffer.Lock");
                try
                {
                    unsafe
                    {
                        data.CopyTo(new Span<byte>(ptr.ToPointer(), data.Length));
                    }
                }
                finally
                {
                    buffer.Unlock();
                }

                ThrowIfFailed(buffer.SetCurrentLength((uint)data.Length), "SetCurrentLength");
                ThrowIfFailed(sample.AddBuffer(buffer), "AddBuffer");
                sample.SetSampleTime((long)timestampMs * 10_000L); // ms -> 100ns units

                var hr = mft.ProcessInput(0, sample, 0);
                if (hr == unchecked((int)0xC00D36B5)) // MFT_E_NOTACCEPTING
                {
                    return false;
                }

                ThrowIfFailed(hr, "ProcessInput");
                return true;
            }
            finally
            {
                Marshal.FinalReleaseComObject(buffer);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(sample);
        }
    }

    private PooledVideoFrame? DrainLatestOutputFrame(
        IMFTransform mft,
        uint fallbackTimestampMs,
        RawNv12FrameCallback? onRawNv12)
    {
        PooledVideoFrame? latest = null;

        for (var attempt = 0; attempt < 8; attempt++)
        {
            IMFSample? allocatedSample = null;
            IMFMediaBuffer? allocatedBuffer = null;

            try
            {
                var outputBuffer = new MftOutputDataBuffer { dwStreamID = 0 };
                if (!_outputProvidesSamples)
                {
                    ThrowIfFailed(MFCreateSample(out allocatedSample), nameof(MFCreateSample));
                    ThrowIfFailed(MFCreateMemoryBuffer((uint)_outputBufferSize, out allocatedBuffer), nameof(MFCreateMemoryBuffer));
                    ThrowIfFailed(allocatedSample.AddBuffer(allocatedBuffer), "AddBuffer");
                    outputBuffer.pSample = Marshal.GetIUnknownForObject(allocatedSample);
                }

                var buffers = new[] { outputBuffer };
                var hr = mft.ProcessOutput(0, 1, buffers, out _);

                if (hr == MfETransformNeedMoreInput)
                {
                    ReleaseBufferPointers(buffers[0], allocatedSample is not null);
                    break;
                }

                if (hr == MfETransformStreamChange)
                {
                    ReleaseBufferPointers(buffers[0], allocatedSample is not null);
                    ConfigureNv12OutputType(mft);
                    continue;
                }

                ThrowIfFailed(hr, "ProcessOutput");

                var outSamplePtr = buffers[0].pSample;
                if (outSamplePtr != IntPtr.Zero)
                {
                    var sampleObj = (IMFSample)Marshal.GetObjectForIUnknown(outSamplePtr);
                    try
                    {
                        var frame = ConvertSampleToBgra(sampleObj, fallbackTimestampMs, onRawNv12);
                        latest?.Dispose();
                        latest = frame;
                    }
                    finally
                    {
                        Marshal.Release(outSamplePtr);
                        if (allocatedSample is null)
                        {
                            Marshal.FinalReleaseComObject(sampleObj);
                        }
                    }
                }

                if (buffers[0].pEvents != IntPtr.Zero)
                {
                    Marshal.Release(buffers[0].pEvents);
                }
            }
            finally
            {
                if (allocatedBuffer is not null)
                {
                    Marshal.FinalReleaseComObject(allocatedBuffer);
                }

                if (allocatedSample is not null)
                {
                    Marshal.FinalReleaseComObject(allocatedSample);
                }
            }
        }

        return latest;
    }

    private static void ReleaseBufferPointers(MftOutputDataBuffer buf, bool callerAllocated)
    {
        if (buf.pSample != IntPtr.Zero && !callerAllocated)
        {
            Marshal.Release(buf.pSample);
        }
        else if (buf.pSample != IntPtr.Zero && callerAllocated)
        {
            Marshal.Release(buf.pSample);
        }

        if (buf.pEvents != IntPtr.Zero)
        {
            Marshal.Release(buf.pEvents);
        }
    }

    private PooledVideoFrame ConvertSampleToBgra(
        IMFSample sample,
        uint fallbackTimestampMs,
        RawNv12FrameCallback? onRawNv12)
    {
        var tsMs = fallbackTimestampMs;
        if (sample.GetSampleTime(out var sampleTime100Ns) == 0 && sampleTime100Ns >= 0)
        {
            tsMs = (uint)(sampleTime100Ns / 10_000L);
        }

        ThrowIfFailed(sample.ConvertToContiguousBuffer(out var mediaBuffer), "ConvertToContiguousBuffer");
        try
        {
            ThrowIfFailed(mediaBuffer.Lock(out var ptr, out _, out var currentLength), "OutputBuffer.Lock");
            try
            {
                unsafe
                {
                    var span = new ReadOnlySpan<byte>(ptr.ToPointer(), (int)currentLength);
                    var uvOffset = _yStride * _codedHeight;
                    onRawNv12?.Invoke(span, _width, _height, _yStride, uvOffset);
                    return FrameTransformPipeline.Nv12ToBgra32(
                        span,
                        _width,
                        _height,
                        _yStride,
                        uvOffset,
                        _yStride,
                        tsMs);
                }
            }
            finally
            {
                mediaBuffer.Unlock();
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(mediaBuffer);
        }
    }

    private static ulong PackFrameSize(int width, int height) =>
        ((ulong)(uint)width << 32) | (uint)height;

    private static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr, new IntPtr(-1));
            throw new COMException($"{operation} failed with HRESULT 0x{hr:X8}", hr);
        }
    }

    private static void AcquireMediaFoundation()
    {
        lock (MfLifecycleLock)
        {
            if (_mfRefCount == 0)
            {
                ThrowIfFailed(MFStartup(MfVersion, MfStartupLite), nameof(MFStartup));
            }

            _mfRefCount++;
        }
    }

    private static void ReleaseMediaFoundation()
    {
        lock (MfLifecycleLock)
        {
            if (_mfRefCount <= 0)
            {
                return;
            }

            _mfRefCount--;
            if (_mfRefCount == 0)
            {
                _ = MFShutdown();
            }
        }
    }

    public void Dispose()
    {
        lock (_decodeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_mft is not null)
            {
                try
                {
                    _mft.ProcessMessage(MftMessageNotifyEndOfStream, IntPtr.Zero);
                    _mft.ProcessMessage(MftMessageNotifyEndStreaming, IntPtr.Zero);
                }
                catch
                {
                    // Ignore teardown errors on already-stopped MFT.
                }

                Marshal.FinalReleaseComObject(_mft);
                _mft = null;
            }
        }

        ReleaseMediaFoundation();
    }

    #region MediaFoundation P/Invoke & COM Interop

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MfVideoArea
    {
        public short OffsetXFract;
        public short OffsetXValue;
        public short OffsetYFract;
        public short OffsetYValue;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftOutputStreamInfo
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftOutputDataBuffer
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out uint pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, uint matchType, out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out uint pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, uint matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out uint pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, uint matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, IntPtr pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("BF94C121-5B05-4E6F-8000-BA598961414D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFTransform
    {
        [PreserveSig] int GetStreamLimits(out uint pdwInputMinimum, out uint pdwInputMaximum, out uint pdwOutputMinimum, out uint pdwOutputMaximum);
        [PreserveSig] int GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
        [PreserveSig] int GetStreamIDs(uint dwInputIDArraySize, IntPtr pdwInputIDs, uint dwOutputIDArraySize, IntPtr pdwOutputIDs);
        [PreserveSig] int GetInputStreamInfo(uint dwInputStreamID, IntPtr pStreamInfo);
        [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MftOutputStreamInfo pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes pAttributes);
        [PreserveSig] int GetInputStreamAttributes(uint dwInputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int GetOutputStreamAttributes(uint dwOutputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int DeleteInputStream(uint dwStreamID);
        [PreserveSig] int AddInputStreams(uint cStreams, IntPtr adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(uint dwInputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int GetInputCurrentType(uint dwInputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetOutputCurrentType(uint dwOutputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetInputStatus(uint dwInputStreamID, out uint pdwFlags);
        [PreserveSig] int GetOutputStatus(out uint pdwFlags);
        [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        [PreserveSig] int ProcessEvent(uint dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(uint eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, [In, Out, MarshalAs(UnmanagedType.LPArray)] MftOutputDataBuffer[] pOutputSamples, out uint pdwStatus);
    }

    #endregion
}
