using System.Runtime.InteropServices;

namespace MockAndroidSender;

public sealed record EncodedH264AccessUnit(
    byte[]? CodecConfigAnnexB,
    byte[] FrameAnnexB,
    bool IsKeyframe,
    uint TimestampMs);

/// <summary>
/// Synthesizes animated SMPTE-style color bars in NV12 memory buffers and encodes them
/// to real Annex-B H.264 (Baseline profile, zero B-frames) using Windows MediaFoundation's
/// built-in CLSID_CMSH264EncoderMFT — zero disk writes and zero external FFmpeg binaries.
/// </summary>
public sealed class SyntheticH264Generator : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupLite = 1;

    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);

    private const uint MftMessageNotifyBeginStreaming = 0x10000000;
    private const uint MftMessageNotifyEndStreaming = 0x10000001;
    private const uint MftMessageNotifyEndOfStream = 0x10000002;
    private const uint MftMessageNotifyStartOfStream = 0x10000003;

    private static readonly Guid ClsidCmsH264EncoderMft = new("6CA50344-051A-4DED-9779-A43305165E35");
    private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MfMtAvgBitrate = new("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
    private static readonly Guid MfMtInterlaceMode = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MfMtFrameRate = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    private static readonly Guid MfMtMpeg2Profile = new("AD76A80B-2D5C-4E0B-B375-64E520137036");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private static readonly object MfLock = new();
    private static int _mfRefCount;

    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly long _frameDuration100Ns;
    private readonly byte[] _nv12Buffer;

    private IMFTransform? _mft;
    private int _outputBufferSize;
    private bool _outputProvidesSamples;
    private int _frameIndex;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public int Fps => _fps;

    public SyntheticH264Generator(int width = 640, int height = 360, int fps = 30, int bitrateBps = 2_000_000)
    {
        if (width <= 0 || (width & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0 || (height & 1) != 0) throw new ArgumentOutOfRangeException(nameof(height));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);

        _width = width;
        _height = height;
        _fps = fps;
        _frameDuration100Ns = 10_000_000L / fps;
        _nv12Buffer = new byte[checked(width * height * 3 / 2)];

        AcquireMediaFoundation();
        try
        {
            InitializeEncoder(bitrateBps);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public EncodedH264AccessUnit? GenerateNextFrame(bool frontCameraTint = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mft is null)
        {
            return null;
        }

        var idx = _frameIndex++;
        var timestampMs = (uint)(idx * 1000L / _fps);
        FillAnimatedColorBarsNv12(_nv12Buffer, _width, _height, idx, frontCameraTint);

        FeedNv12Sample(_mft, _nv12Buffer, idx * _frameDuration100Ns, _frameDuration100Ns);
        return DrainEncodedFrame(_mft, timestampMs);
    }

    private void InitializeEncoder(int bitrateBps)
    {
        var type = Type.GetTypeFromCLSID(ClsidCmsH264EncoderMft)
            ?? throw new InvalidOperationException("Windows MediaFoundation H.264 Encoder MFT is not registered.");
        _mft = (IMFTransform)(Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Failed to instantiate CMSH264EncoderMFT."));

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

        // MediaFoundation H.264 Encoder requires OutputType to be set BEFORE InputType.
        ThrowIfFailed(MFCreateMediaType(out var outType), nameof(MFCreateMediaType));
        try
        {
            ThrowIfFailed(outType.SetGUID(MfMtMajorType, MfMediaTypeVideo), "Out MajorType");
            ThrowIfFailed(outType.SetGUID(MfMtSubtype, MfVideoFormatH264), "Out Subtype H264");
            ThrowIfFailed(outType.SetUINT32(MfMtAvgBitrate, (uint)bitrateBps), "Out Bitrate");
            ThrowIfFailed(outType.SetUINT32(MfMtInterlaceMode, 2), "Out Progressive");
            ThrowIfFailed(outType.SetUINT64(MfMtFrameSize, PackUInt64(_width, _height)), "Out FrameSize");
            ThrowIfFailed(outType.SetUINT64(MfMtFrameRate, PackUInt64(_fps, 1)), "Out FrameRate");
            outType.SetUINT32(MfMtMpeg2Profile, 66); // Baseline profile -> zero B-frames
            ThrowIfFailed(_mft.SetOutputType(0, outType, 0), "SetOutputType");
        }
        finally
        {
            Marshal.FinalReleaseComObject(outType);
        }

        ThrowIfFailed(MFCreateMediaType(out var inType), nameof(MFCreateMediaType));
        try
        {
            ThrowIfFailed(inType.SetGUID(MfMtMajorType, MfMediaTypeVideo), "In MajorType");
            ThrowIfFailed(inType.SetGUID(MfMtSubtype, MfVideoFormatNv12), "In Subtype NV12");
            ThrowIfFailed(inType.SetUINT32(MfMtInterlaceMode, 2), "In Progressive");
            ThrowIfFailed(inType.SetUINT64(MfMtFrameSize, PackUInt64(_width, _height)), "In FrameSize");
            ThrowIfFailed(inType.SetUINT64(MfMtFrameRate, PackUInt64(_fps, 1)), "In FrameRate");
            ThrowIfFailed(_mft.SetInputType(0, inType, 0), "SetInputType");
        }
        finally
        {
            Marshal.FinalReleaseComObject(inType);
        }

        ThrowIfFailed(_mft.GetOutputStreamInfo(0, out var streamInfo), "GetOutputStreamInfo");
        _outputBufferSize = (int)Math.Max(streamInfo.cbSize, (uint)(_width * _height));
        const uint MftOutputStreamProvidesSamples = 0x00000100;
        _outputProvidesSamples = (streamInfo.dwFlags & MftOutputStreamProvidesSamples) != 0;

        ThrowIfFailed(_mft.ProcessMessage(MftMessageNotifyBeginStreaming, IntPtr.Zero), "BeginStreaming");
        ThrowIfFailed(_mft.ProcessMessage(MftMessageNotifyStartOfStream, IntPtr.Zero), "StartOfStream");
    }

    private static void FeedNv12Sample(IMFTransform mft, ReadOnlySpan<byte> nv12, long sampleTime100Ns, long duration100Ns)
    {
        ThrowIfFailed(MFCreateSample(out var sample), nameof(MFCreateSample));
        try
        {
            ThrowIfFailed(MFCreateMemoryBuffer((uint)nv12.Length, out var buffer), nameof(MFCreateMemoryBuffer));
            try
            {
                ThrowIfFailed(buffer.Lock(out var ptr, out _, out _), "Lock");
                try
                {
                    unsafe
                    {
                        nv12.CopyTo(new Span<byte>(ptr.ToPointer(), nv12.Length));
                    }
                }
                finally
                {
                    buffer.Unlock();
                }

                ThrowIfFailed(buffer.SetCurrentLength((uint)nv12.Length), "SetCurrentLength");
                ThrowIfFailed(sample.AddBuffer(buffer), "AddBuffer");
                sample.SetSampleTime(sampleTime100Ns);
                sample.SetSampleDuration(duration100Ns);

                var hr = mft.ProcessInput(0, sample, 0);
                if (hr != 0 && hr != unchecked((int)0xC00D36B5))
                {
                    ThrowIfFailed(hr, "ProcessInput");
                }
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

    private EncodedH264AccessUnit? DrainEncodedFrame(IMFTransform mft, uint timestampMs)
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

            if (hr == MfETransformNeedMoreInput || hr == MfETransformStreamChange)
            {
                if (buffers[0].pSample != IntPtr.Zero) Marshal.Release(buffers[0].pSample);
                if (buffers[0].pEvents != IntPtr.Zero) Marshal.Release(buffers[0].pEvents);
                return null;
            }

            ThrowIfFailed(hr, "ProcessOutput");

            byte[] rawBytes;
            var outPtr = buffers[0].pSample;
            var outSample = (IMFSample)Marshal.GetObjectForIUnknown(outPtr);
            try
            {
                ThrowIfFailed(outSample.ConvertToContiguousBuffer(out var mediaBuf), "ConvertToContiguousBuffer");
                try
                {
                    ThrowIfFailed(mediaBuf.Lock(out var ptr, out _, out var len), "OutLock");
                    try
                    {
                        rawBytes = new byte[len];
                        Marshal.Copy(ptr, rawBytes, 0, (int)len);
                    }
                    finally
                    {
                        mediaBuf.Unlock();
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(mediaBuf);
                }
            }
            finally
            {
                Marshal.Release(outPtr);
                if (allocatedSample is null) Marshal.FinalReleaseComObject(outSample);
                if (buffers[0].pEvents != IntPtr.Zero) Marshal.Release(buffers[0].pEvents);
            }

            return ParseAnnexBAccessUnit(rawBytes, timestampMs);
        }
        finally
        {
            if (allocatedBuffer is not null) Marshal.FinalReleaseComObject(allocatedBuffer);
            if (allocatedSample is not null) Marshal.FinalReleaseComObject(allocatedSample);
        }
    }

    public static EncodedH264AccessUnit ParseAnnexBAccessUnit(byte[] rawAnnexB, uint timestampMs)
    {
        var nalOffsets = FindStartCodes(rawAnnexB);
        using var configStream = new MemoryStream();
        using var frameStream = new MemoryStream();
        var isKeyframe = false;

        for (var i = 0; i < nalOffsets.Count; i++)
        {
            var (start, scLen) = nalOffsets[i];
            var end = i + 1 < nalOffsets.Count ? nalOffsets[i + 1].Start : rawAnnexB.Length;
            var nalHeaderPos = start + scLen;
            if (nalHeaderPos >= end)
            {
                continue;
            }

            var nalType = rawAnnexB[nalHeaderPos] & 0x1F;
            if (nalType is 7 or 8) // SPS or PPS
            {
                configStream.Write(rawAnnexB, start, end - start);
            }
            else
            {
                if (nalType == 5) // IDR slice
                {
                    isKeyframe = true;
                }

                frameStream.Write(rawAnnexB, start, end - start);
            }
        }

        var config = configStream.Length > 0 ? configStream.ToArray() : null;
        var frame = frameStream.Length > 0 ? frameStream.ToArray() : rawAnnexB;
        return new EncodedH264AccessUnit(config, frame, isKeyframe, timestampMs);
    }

    private static List<(int Start, int Length)> FindStartCodes(byte[] data)
    {
        var list = new List<(int, int)>();
        for (var i = 0; i < data.Length - 3; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    list.Add((i, 3));
                    i += 2;
                }
                else if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    list.Add((i, 4));
                    i += 3;
                }
            }
        }

        return list;
    }

    /// <summary>
    /// Fills an NV12 frame with 7 SMPTE-like vertical color bars and a moving white scan box
    /// so decoded frames are immediately recognizable visually and verifiable in tests.
    /// </summary>
    private static void FillAnimatedColorBarsNv12(Span<byte> nv12, int width, int height, int frameIndex, bool frontCameraTint)
    {
        // (Y, U, V) tuples for: White, Yellow, Cyan, Green, Magenta, Red, Blue
        ReadOnlySpan<(byte Y, byte U, byte V)> bars = frontCameraTint
            ? [(235, 128, 128), (170, 166, 16), (145, 54, 34), (106, 202, 222), (81, 90, 240), (41, 240, 110), (210, 16, 146)]
            : [(235, 128, 128), (210, 16, 146), (170, 166, 16), (145, 54, 34), (106, 202, 222), (81, 90, 240), (41, 240, 110)];

        var yPlaneSize = width * height;
        var yPlane = nv12.Slice(0, yPlaneSize);
        var uvPlane = nv12.Slice(yPlaneSize, yPlaneSize / 2);

        var scanX = (frameIndex * 12) % width;
        var scanWidth = Math.Max(16, width / 16);

        for (var y = 0; y < height; y++)
        {
            var yRow = y * width;
            var writeUv = (y & 1) == 0;
            var uvRow = (y >> 1) * width;
            var inScanBand = y >= height * 3 / 4 && y < height * 7 / 8;

            for (var x = 0; x < width; x++)
            {
                var barIdx = Math.Clamp(x * bars.Length / width, 0, bars.Length - 1);
                var (py, pu, pv) = bars[barIdx];

                if (inScanBand && ((x - scanX + width) % width) < scanWidth)
                {
                    py = 235;
                    pu = 128;
                    pv = 128;
                }

                yPlane[yRow + x] = py;
                if (writeUv && (x & 1) == 0)
                {
                    uvPlane[uvRow + x] = pu;
                    uvPlane[uvRow + x + 1] = pv;
                }
            }
        }
    }

    private static ulong PackUInt64(int hi, int lo) => ((ulong)(uint)hi << 32) | (uint)lo;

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
        lock (MfLock)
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
        lock (MfLock)
        {
            if (_mfRefCount <= 0) return;
            _mfRefCount--;
            if (_mfRefCount == 0) _ = MFShutdown();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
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
                // Ignore teardown errors.
            }

            Marshal.FinalReleaseComObject(_mft);
            _mft = null;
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
