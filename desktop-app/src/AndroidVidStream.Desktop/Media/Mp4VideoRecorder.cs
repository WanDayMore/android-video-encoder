using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace AndroidVidStream.Desktop.Media;

public interface IVideoRecorder : IDisposable
{
    bool IsRecording { get; }
    string? CurrentFilePath { get; }
    TimeSpan Elapsed { get; }
    long FramesRecorded { get; }

    void Start(string outputFilePath, int width = 1280, int height = 720, int fps = 30, int bitrateBps = 4_000_000);
    void WriteBgraFrame(PooledVideoFrame frame);
    void WriteNv12Frame(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvOffset);
    string? Stop();
}

/// <summary>
/// Records Desktop video frames to a local H.264 `.mp4` file via Windows MediaFoundation IMFSinkWriter.
/// Runs the ENTIRE COM SinkWriter lifecycle on a single dedicated ApartmentState.MTA background thread
/// fed by a tiny bounded (3-frame) ArrayPool queue so WPF STA UI threads never deadlock,
/// live decoding never stalls, and RAM usage stays under ~4 MB even on 8 GB laptops.
/// </summary>
public sealed class MediaFoundationMp4Recorder : IVideoRecorder
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupLite = 1;
    private const int MaxQueuedFrames = 3;

    private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MfMtAvgBitrate = new("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
    private static readonly Guid MfMtInterlaceMode = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MfMtFrameRate = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    private static readonly Guid MfMtPixelAspectRatio = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfSinkWriterDisableThrottling = new("08B845D8-2B74-4AFE-9D53-BE16D2D5AE4F");

    private static readonly object MfLock = new();
    private static int _mfRefCount;

    private readonly object _lifecycleLock = new();
    private BlockingCollection<PooledNv12Job>? _queue;
    private Thread? _writerThread;
    private Stopwatch? _stopwatch;
    private string? _currentFilePath;
    private int _width;
    private int _height;
    private int _nv12ByteCount;
    private long _framesRecorded;
    private bool _isRecording;
    private bool _disposed;

    public bool IsRecording => Volatile.Read(ref _isRecording);
    public string? CurrentFilePath => _currentFilePath;
    public TimeSpan Elapsed => _stopwatch?.Elapsed ?? TimeSpan.Zero;
    public long FramesRecorded => Interlocked.Read(ref _framesRecorded);

    private readonly record struct PooledNv12Job(byte[] Buffer, int ByteLength, long Timestamp100Ns);

    public MediaFoundationMp4Recorder()
    {
        AcquireMediaFoundation();
    }

    public static string BuildDefaultOutputPath(string directory)
    {
        Directory.CreateDirectory(directory);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        return Path.Combine(directory, $"AndroidVidStream_{stamp}.mp4");
    }

    public void Start(string outputFilePath, int width = 1280, int height = 720, int fps = 30, int bitrateBps = 4_000_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);
        if (width <= 0 || (width & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0 || (height & 1) != 0) throw new ArgumentOutOfRangeException(nameof(height));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isRecording)
            {
                StopLocked();
            }

            var parentDir = Path.GetDirectoryName(outputFilePath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            _width = width;
            _height = height;
            _nv12ByteCount = checked(width * height * 3 / 2);
            Interlocked.Exchange(ref _framesRecorded, 0);

            var queue = new BlockingCollection<PooledNv12Job>(MaxQueuedFrames);
            var initSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var thread = new Thread(() => RunMtaWriterLoop(outputFilePath, width, height, fps, bitrateBps, queue, initSignal))
            {
                Name = "AndroidVidStream-Mp4Writer-MTA",
                IsBackground = true,
            };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();

            // Wait for IMFSinkWriter creation & BeginWriting on the MTA thread (never blocks with COM STA deadlock)
            if (!initSignal.Task.Wait(TimeSpan.FromSeconds(5)))
            {
                queue.CompleteAdding();
                throw new TimeoutException("Timed out initializing MediaFoundation MP4 SinkWriter.");
            }

            initSignal.Task.GetAwaiter().GetResult();

            _queue = queue;
            _writerThread = thread;
            _currentFilePath = outputFilePath;
            _stopwatch = Stopwatch.StartNew();
            Volatile.Write(ref _isRecording, true);
        }
    }

    public void WriteBgraFrame(PooledVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!IsRecording) return;

        var queue = _queue;
        var sw = _stopwatch;
        if (queue is null || sw is null || queue.IsAddingCompleted) return;

        var byteCount = _nv12ByteCount;
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            SlateFrameGenerator.Bgra32ToLetterboxedNv12(frame, rented.AsSpan(0, byteCount), _width, _height);
            var ts100Ns = sw.ElapsedTicks * 10_000_000L / Stopwatch.Frequency;
            if (!queue.TryAdd(new PooledNv12Job(rented, byteCount, ts100Ns)))
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public void WriteNv12Frame(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvOffset)
    {
        if (!IsRecording) return;

        var queue = _queue;
        var sw = _stopwatch;
        if (queue is null || sw is null || queue.IsAddingCompleted) return;

        var byteCount = _nv12ByteCount;
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            FrameTransformPipeline.CopyOrLetterboxNv12(nv12, width, height, yStride, uvOffset, rented.AsSpan(0, byteCount), _width, _height);
            var ts100Ns = sw.ElapsedTicks * 10_000_000L / Stopwatch.Frequency;
            if (!queue.TryAdd(new PooledNv12Job(rented, byteCount, ts100Ns)))
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public string? Stop()
    {
        lock (_lifecycleLock)
        {
            return StopLocked();
        }
    }

    private string? StopLocked()
    {
        if (!_isRecording && _writerThread is null)
        {
            return _currentFilePath;
        }

        Volatile.Write(ref _isRecording, false);
        _stopwatch?.Stop();
        var savedPath = _currentFilePath;

        var queue = _queue;
        var thread = _writerThread;
        _queue = null;
        _writerThread = null;

        try
        {
            queue?.CompleteAdding();
            thread?.Join(TimeSpan.FromSeconds(5));
        }
        finally
        {
            queue?.Dispose();
        }

        return savedPath;
    }

    private void RunMtaWriterLoop(
        string outputFilePath,
        int width,
        int height,
        int fps,
        int bitrateBps,
        BlockingCollection<PooledNv12Job> queue,
        TaskCompletionSource initSignal)
    {
        IMFSinkWriter? sinkWriter = null;
        uint streamIndex = 0;
        var frameDuration100Ns = 10_000_000L / fps;
        long lastSampleTime100Ns = -1;

        try
        {
            IMFAttributes? attrs = null;
            IMFMediaType? outType = null;
            IMFMediaType? inType = null;

            try
            {
                if (MFCreateAttributes(out attrs, 1) == 0 && attrs is not null)
                {
                    // Disable SinkWriter throttling and avoid hardware-transform hangs without DXGI manager.
                    attrs.SetUINT32(MfSinkWriterDisableThrottling, 1);
                }

                ThrowIfFailed(
                    MFCreateSinkWriterFromURL(outputFilePath, IntPtr.Zero, attrs, out sinkWriter),
                    nameof(MFCreateSinkWriterFromURL));

                ThrowIfFailed(MFCreateMediaType(out outType), nameof(MFCreateMediaType));
                ThrowIfFailed(outType.SetGUID(MfMtMajorType, MfMediaTypeVideo), "Out MajorType");
                ThrowIfFailed(outType.SetGUID(MfMtSubtype, MfVideoFormatH264), "Out Subtype H264");
                ThrowIfFailed(outType.SetUINT32(MfMtAvgBitrate, (uint)bitrateBps), "Out Bitrate");
                ThrowIfFailed(outType.SetUINT32(MfMtInterlaceMode, 2), "Out Progressive");
                ThrowIfFailed(outType.SetUINT64(MfMtFrameSize, PackUInt64(width, height)), "Out FrameSize");
                ThrowIfFailed(outType.SetUINT64(MfMtFrameRate, PackUInt64(fps, 1)), "Out FrameRate");
                ThrowIfFailed(outType.SetUINT64(MfMtPixelAspectRatio, PackUInt64(1, 1)), "Out PAR");
                ThrowIfFailed(sinkWriter.AddStream(outType, out streamIndex), "AddStream");

                ThrowIfFailed(MFCreateMediaType(out inType), nameof(MFCreateMediaType));
                ThrowIfFailed(inType.SetGUID(MfMtMajorType, MfMediaTypeVideo), "In MajorType");
                ThrowIfFailed(inType.SetGUID(MfMtSubtype, MfVideoFormatNv12), "In Subtype NV12");
                ThrowIfFailed(inType.SetUINT32(MfMtInterlaceMode, 2), "In Progressive");
                ThrowIfFailed(inType.SetUINT64(MfMtFrameSize, PackUInt64(width, height)), "In FrameSize");
                ThrowIfFailed(inType.SetUINT64(MfMtFrameRate, PackUInt64(fps, 1)), "In FrameRate");
                ThrowIfFailed(inType.SetUINT64(MfMtPixelAspectRatio, PackUInt64(1, 1)), "In PAR");
                ThrowIfFailed(sinkWriter.SetInputMediaType(streamIndex, inType, null), "SetInputMediaType");

                ThrowIfFailed(sinkWriter.BeginWriting(), "BeginWriting");
            }
            finally
            {
                if (inType is not null) Marshal.FinalReleaseComObject(inType);
                if (outType is not null) Marshal.FinalReleaseComObject(outType);
                if (attrs is not null) Marshal.FinalReleaseComObject(attrs);
            }

            initSignal.TrySetResult();

            foreach (var job in queue.GetConsumingEnumerable())
            {
                try
                {
                    var sampleTime = job.Timestamp100Ns;
                    if (sampleTime <= lastSampleTime100Ns)
                    {
                        sampleTime = lastSampleTime100Ns + 10_000L; // Strictly monotonic (+1ms)
                    }

                    lastSampleTime100Ns = sampleTime;
                    WriteSingleNv12Sample(sinkWriter, streamIndex, job.Buffer, job.ByteLength, sampleTime, frameDuration100Ns);
                    Interlocked.Increment(ref _framesRecorded);
                }
                catch
                {
                    // Skip single write error without leaking buffer or hanging shutdown.
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(job.Buffer);
                }
            }

            if (Interlocked.Read(ref _framesRecorded) > 0)
            {
                sinkWriter.FinalizeWriting();
            }
        }
        catch (Exception ex)
        {
            initSignal.TrySetException(ex);
        }
        finally
        {
            while (queue.TryTake(out var leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }

            if (sinkWriter is not null)
            {
                Marshal.FinalReleaseComObject(sinkWriter);
            }
        }
    }

    private static void WriteSingleNv12Sample(
        IMFSinkWriter sinkWriter,
        uint streamIndex,
        byte[] nv12Buffer,
        int byteLength,
        long sampleTime100Ns,
        long duration100Ns)
    {
        IMFSample? sample = null;
        IMFMediaBuffer? buffer = null;
        try
        {
            ThrowIfFailed(MFCreateSample(out sample), nameof(MFCreateSample));
            ThrowIfFailed(MFCreateMemoryBuffer((uint)byteLength, out buffer), nameof(MFCreateMemoryBuffer));
            ThrowIfFailed(buffer.Lock(out var ptr, out _, out _), "Lock");
            try
            {
                Marshal.Copy(nv12Buffer, 0, ptr, byteLength);
            }
            finally
            {
                buffer.Unlock();
            }

            ThrowIfFailed(buffer.SetCurrentLength((uint)byteLength), "SetCurrentLength");
            ThrowIfFailed(sample.AddBuffer(buffer), "AddBuffer");
            sample.SetSampleTime(sampleTime100Ns);
            sample.SetSampleDuration(duration100Ns);

            ThrowIfFailed(sinkWriter.WriteSample(streamIndex, sample), "WriteSample");
        }
        finally
        {
            if (buffer is not null) Marshal.FinalReleaseComObject(buffer);
            if (sample is not null) Marshal.FinalReleaseComObject(sample);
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
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }

        ReleaseMediaFoundation();
    }

    #region MediaFoundation SinkWriter P/Invoke & COM Interop

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string? pwszOutputURL,
        IntPtr pByteStream,
        IMFAttributes? pAttributes,
        out IMFSinkWriter ppSinkWriter);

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

    [ComImport, Guid("3137F1CD-FE5E-4805-A5D8-FB477448CB3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(uint dwStreamIndex, IntPtr pvContext);
        [PreserveSig] int NotifyEndOfSegment(uint dwStreamIndex);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int FinalizeWriting();
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, in Guid guidService, in Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetStatistics(uint dwStreamIndex, IntPtr pStats);
    }

    #endregion
}
