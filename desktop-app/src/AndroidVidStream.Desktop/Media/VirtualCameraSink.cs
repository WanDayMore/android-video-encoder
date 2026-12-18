using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace AndroidVidStream.Desktop.Media;

public enum VirtualCameraMode
{
    Standby,
    Live,
    Reconnecting,
}

public interface IVirtualCameraSink : IDisposable
{
    int OutputWidth { get; }
    int OutputHeight { get; }
    int TargetFps { get; }
    bool IsOpen { get; }
    long FramesWritten { get; }
    string BackendName { get; }

    void Open();
    void PushBgraFrame(PooledVideoFrame frame);
    void PushNv12Frame(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvOffset);
    void Close();
}

/// <summary>
/// Triple-buffered shared-memory Virtual Camera sink compatible with OBS Virtual Camera's
/// DirectShow filter ("OBSVirtualCamVideo") on Windows 10/11.
/// Keeps a constant output geometry and letterboxes incoming frames so conferencing apps
/// never lose the video device handle during mid-stream resolution/lens/rotation changes.
/// </summary>
public sealed class SharedMemoryVirtualCameraSink : IVirtualCameraSink
{
    public const string DefaultMappingName = "OBSVirtualCamVideo";
    public const uint QueueStateInvalid = 0;
    public const uint QueueStateStarting = 1;
    public const uint QueueStateReady = 2;
    public const uint QueueStateStopping = 3;
    public const int FrameHeaderSize = 32;
    public const int BufferCount = 3;

    private readonly object _sync = new();
    private readonly string _mappingName;
    private readonly int _outputWidth;
    private readonly int _outputHeight;
    private readonly int _targetFps;
    private readonly int _nv12FrameSize;
    private readonly int _slotSize;
    private readonly int _totalMappingSize;
    private readonly uint[] _frameOffsets = new uint[BufferCount];
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private unsafe byte* _basePtr;
    private uint _writeIdx;
    private long _framesWritten;
    private bool _isOpen;
    private bool _disposed;

    public int OutputWidth => _outputWidth;
    public int OutputHeight => _outputHeight;
    public int TargetFps => _targetFps;
    public string MappingName => _mappingName;
    public bool IsOpen => Volatile.Read(ref _isOpen);
    public long FramesWritten => Interlocked.Read(ref _framesWritten);
    public string BackendName => $"OBS Virtual Camera ({_mappingName})";

    public SharedMemoryVirtualCameraSink(
        int outputWidth = 1280,
        int outputHeight = 720,
        int targetFps = 30,
        string mappingName = DefaultMappingName)
    {
        if (outputWidth <= 0 || (outputWidth & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(outputWidth), "Output width must be a positive even integer.");
        if (outputHeight <= 0 || (outputHeight & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(outputHeight), "Output height must be a positive even integer.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetFps);
        ArgumentException.ThrowIfNullOrWhiteSpace(mappingName);

        _outputWidth = outputWidth;
        _outputHeight = outputHeight;
        _targetFps = targetFps;
        _mappingName = mappingName;

        _nv12FrameSize = checked(_outputWidth * _outputHeight * 3 / 2);
        var headerAligned = Align32(Marshal.SizeOf<ObsQueueHeader>());
        _slotSize = Align32(FrameHeaderSize + _nv12FrameSize);

        for (var i = 0; i < BufferCount; i++)
        {
            _frameOffsets[i] = (uint)(headerAligned + i * _slotSize);
        }

        _totalMappingSize = checked(headerAligned + BufferCount * _slotSize);
    }

    public unsafe void Open()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isOpen)
            {
                return;
            }

            _mmf = MemoryMappedFile.CreateOrOpen(_mappingName, _totalMappingSize, MemoryMappedFileAccess.ReadWrite);
            _accessor = _mmf.CreateViewAccessor(0, _totalMappingSize, MemoryMappedFileAccess.ReadWrite);

            byte* ptr = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            _basePtr = ptr;

            // Zero header and initialize queue metadata
            new Span<byte>(_basePtr, Align32(Marshal.SizeOf<ObsQueueHeader>())).Clear();

            var header = (ObsQueueHeader*)_basePtr;
            header->WriteIdx = 0;
            header->ReadIdx = 0;
            header->State = QueueStateStarting;
            header->Offset0 = _frameOffsets[0];
            header->Offset1 = _frameOffsets[1];
            header->Offset2 = _frameOffsets[2];
            header->Type = 0; // VIDEO_QUEUE_TYPE_VIDEO (NV12)
            header->Cx = (uint)_outputWidth;
            header->Cy = (uint)_outputHeight;
            header->Interval = (ulong)(10_000_000L / _targetFps); // 100ns units

            Thread.MemoryBarrier();
            header->State = QueueStateReady;
            _writeIdx = 0;
            Volatile.Write(ref _isOpen, true);
        }
    }

    public unsafe void PushBgraFrame(PooledVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        lock (_sync)
        {
            if (!_isOpen || _basePtr == null)
            {
                return;
            }

            var nextIdx = unchecked(_writeIdx + 1);
            var slotIndex = (int)(nextIdx % BufferCount);
            var slotPtr = _basePtr + _frameOffsets[slotIndex];

            // Write 32-byte frame header (timestamp in 100ns units at offset 0)
            new Span<byte>(slotPtr, FrameHeaderSize).Clear();
            var timestamp100Ns = (ulong)(_clock.ElapsedTicks * 10_000_000L / Stopwatch.Frequency);
            *(ulong*)slotPtr = timestamp100Ns;

            // Convert/letterbox BGRA32 directly into shared-memory NV12 frame payload (zero extra copies)
            var nv12Dest = new Span<byte>(slotPtr + FrameHeaderSize, _nv12FrameSize);
            SlateFrameGenerator.Bgra32ToLetterboxedNv12(frame, nv12Dest, _outputWidth, _outputHeight);

            Thread.MemoryBarrier();

            var header = (ObsQueueHeader*)_basePtr;
            header->WriteIdx = nextIdx;
            header->ReadIdx = nextIdx;
            _writeIdx = nextIdx;
            Interlocked.Increment(ref _framesWritten);
        }
    }

    public unsafe void PushNv12Frame(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvOffset)
    {
        lock (_sync)
        {
            if (!_isOpen || _basePtr == null)
            {
                return;
            }

            var nextIdx = unchecked(_writeIdx + 1);
            var slotIndex = (int)(nextIdx % BufferCount);
            var slotPtr = _basePtr + _frameOffsets[slotIndex];

            new Span<byte>(slotPtr, FrameHeaderSize).Clear();
            var timestamp100Ns = (ulong)(_clock.ElapsedTicks * 10_000_000L / Stopwatch.Frequency);
            *(ulong*)slotPtr = timestamp100Ns;

            var nv12Dest = new Span<byte>(slotPtr + FrameHeaderSize, _nv12FrameSize);
            FrameTransformPipeline.CopyOrLetterboxNv12(nv12, width, height, yStride, uvOffset, nv12Dest, _outputWidth, _outputHeight);

            Thread.MemoryBarrier();

            var header = (ObsQueueHeader*)_basePtr;
            header->WriteIdx = nextIdx;
            header->ReadIdx = nextIdx;
            _writeIdx = nextIdx;
            Interlocked.Increment(ref _framesWritten);
        }
    }

    public unsafe void Close()
    {
        lock (_sync)
        {
            if (!_isOpen)
            {
                return;
            }

            Volatile.Write(ref _isOpen, false);

            if (_basePtr != null)
            {
                var header = (ObsQueueHeader*)_basePtr;
                header->State = QueueStateStopping;
                Thread.MemoryBarrier();
                _accessor?.SafeMemoryMappedViewHandle.ReleasePointer();
                _basePtr = null;
            }

            _accessor?.Dispose();
            _accessor = null;

            _mmf?.Dispose();
            _mmf = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Close();
    }

    private static int Align32(int size) => (size + 31) & ~31;

    [StructLayout(LayoutKind.Sequential)]
    public struct ObsQueueHeader
    {
        public uint WriteIdx;   // Offset 0
        public uint ReadIdx;    // Offset 4
        public uint State;      // Offset 8
        public uint Offset0;    // Offset 12
        public uint Offset1;    // Offset 16
        public uint Offset2;    // Offset 20
        public uint Type;       // Offset 24
        public uint Cx;         // Offset 28
        public uint Cy;         // Offset 32
        // 4 bytes natural alignment padding on x64 before ulong
        public ulong Interval;  // Offset 40
        public uint Reserved0;  // Offset 48
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
        public uint Reserved6;
        public uint Reserved7;  // Offset 76..79 (total 80 bytes)
    }
}
