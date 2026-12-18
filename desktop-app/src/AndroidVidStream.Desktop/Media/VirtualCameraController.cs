namespace AndroidVidStream.Desktop.Media;

/// <summary>
/// Manages the Virtual Camera sink lifecycle, routing live decoded video frames when streaming
/// and continuously refreshing Standby / Reconnecting slates when idle or interrupted.
/// </summary>
public sealed class VirtualCameraController : IDisposable
{
    private readonly IVirtualCameraSink _sink;
    private readonly PooledVideoFrame _standbySlate;
    private readonly PooledVideoFrame _reconnectingSlate;
    private readonly TimeSpan _slateInterval;

    private CancellationTokenSource? _cts;
    private Task? _tickerTask;
    private int _mode = (int)VirtualCameraMode.Standby;
    private long _lastLiveFrameTick;
    private bool _disposed;

    public VirtualCameraMode Mode => (VirtualCameraMode)Volatile.Read(ref _mode);
    public bool IsActive => _sink.IsOpen;
    public long FramesWritten => _sink.FramesWritten;
    public string BackendName => _sink.BackendName;

    public VirtualCameraController(
        IVirtualCameraSink? sink = null,
        TimeSpan? slateInterval = null)
    {
        _sink = sink ?? new SharedMemoryVirtualCameraSink();
        _slateInterval = slateInterval ?? TimeSpan.FromMilliseconds(66); // ~15 fps slate keepalive
        _standbySlate = SlateFrameGenerator.CreateStandbySlate(_sink.OutputWidth, _sink.OutputHeight);
        _reconnectingSlate = SlateFrameGenerator.CreateReconnectingSlate(_sink.OutputWidth, _sink.OutputHeight);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sink.IsOpen)
        {
            return;
        }

        _sink.Open();
        PushCurrentSlate();

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _tickerTask = Task.Run(() => SlateKeepaliveLoopAsync(token), token);
    }

    public void SetMode(VirtualCameraMode mode)
    {
        Volatile.Write(ref _mode, (int)mode);
        if (mode != VirtualCameraMode.Live && _sink.IsOpen)
        {
            PushCurrentSlate();
        }
    }

    public void PushLiveFrame(PooledVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_disposed || !_sink.IsOpen)
        {
            return;
        }

        Volatile.Write(ref _mode, (int)VirtualCameraMode.Live);
        Volatile.Write(ref _lastLiveFrameTick, Environment.TickCount64);
        _sink.PushBgraFrame(frame);
    }

    public void PushLiveNv12Frame(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvOffset)
    {
        if (_disposed || !_sink.IsOpen)
        {
            return;
        }

        Volatile.Write(ref _mode, (int)VirtualCameraMode.Live);
        Volatile.Write(ref _lastLiveFrameTick, Environment.TickCount64);
        _sink.PushNv12Frame(nv12, width, height, yStride, uvOffset);
    }

    private void PushCurrentSlate()
    {
        if (!_sink.IsOpen)
        {
            return;
        }

        var slate = Mode == VirtualCameraMode.Reconnecting ? _reconnectingSlate : _standbySlate;
        _sink.PushBgraFrame(slate);
    }

    private async Task SlateKeepaliveLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_slateInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var currentMode = Mode;
                if (currentMode == VirtualCameraMode.Live)
                {
                    // If stream stalls transiently (>2s without a frame), leave last frame until SessionState transitions.
                    continue;
                }

                PushCurrentSlate();
            }
        }
        catch (OperationCanceledException)
        {
            // Clean stop.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_cts is not null)
        {
            _cts.Cancel();
            try
            {
                _tickerTask?.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Ignore cancellation exceptions on teardown.
            }

            _cts.Dispose();
            _cts = null;
        }

        _sink.Dispose();
        _standbySlate.Dispose();
        _reconnectingSlate.Dispose();
    }
}
