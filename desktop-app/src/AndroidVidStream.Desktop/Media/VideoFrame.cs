using System.Buffers;

namespace AndroidVidStream.Desktop.Media;

public sealed class PooledVideoFrame : IDisposable
{
    private byte[]? _rentedBuffer;

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int ByteLength { get; }
    public uint TimestampMs { get; }

    public ReadOnlyMemory<byte> BgraData =>
        new ReadOnlyMemory<byte>(
            Volatile.Read(ref _rentedBuffer) ?? throw new ObjectDisposedException(nameof(PooledVideoFrame)),
            0,
            ByteLength);

    public Span<byte> WritableBgraSpan =>
        (Volatile.Read(ref _rentedBuffer) ?? throw new ObjectDisposedException(nameof(PooledVideoFrame)))
            .AsSpan(0, ByteLength);

    public PooledVideoFrame(int width, int height, int stride, uint timestampMs, byte[] rentedBuffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, width * 4);
        ArgumentNullException.ThrowIfNull(rentedBuffer);

        var byteLength = checked(stride * height);
        if (rentedBuffer.Length < byteLength)
        {
            throw new ArgumentException($"Buffer length {rentedBuffer.Length} is smaller than required {byteLength} bytes.", nameof(rentedBuffer));
        }

        Width = width;
        Height = height;
        Stride = stride;
        ByteLength = byteLength;
        TimestampMs = timestampMs;
        _rentedBuffer = rentedBuffer;
    }

    public static PooledVideoFrame Rent(int width, int height, uint timestampMs)
    {
        var stride = checked(width * 4);
        var byteLength = checked(stride * height);
        var buffer = ArrayPool<byte>.Shared.Rent(byteLength);
        return new PooledVideoFrame(width, height, stride, timestampMs, buffer);
    }

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _rentedBuffer, null);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

public delegate void RawNv12FrameCallback(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvOffset);

public interface IVideoDecoder : IDisposable
{
    int Width { get; }
    int Height { get; }

    void SetCodecConfig(ReadOnlySpan<byte> spsPpsAnnexB);
    PooledVideoFrame? DecodeAccessUnit(ReadOnlySpan<byte> nalData, uint timestampMs, bool isKeyframe);
    PooledVideoFrame? DecodeAccessUnit(
        ReadOnlySpan<byte> nalData,
        uint timestampMs,
        bool isKeyframe,
        RawNv12FrameCallback? onRawNv12) =>
        DecodeAccessUnit(nalData, timestampMs, isKeyframe);
    void Reset();
}

public sealed class AnnexBNalAssembler
{
    private readonly object _sync = new();
    private byte[]? _spsPpsConfig;
    private bool _configSentSinceReset;

    public bool HasCodecConfig
    {
        get
        {
            lock (_sync)
            {
                return _spsPpsConfig is { Length: > 0 };
            }
        }
    }

    public void SetCodecConfig(ReadOnlySpan<byte> spsPpsAnnexB)
    {
        if (spsPpsAnnexB.IsEmpty)
        {
            return;
        }

        lock (_sync)
        {
            _spsPpsConfig = spsPpsAnnexB.ToArray();
            _configSentSinceReset = false;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _configSentSinceReset = false;
        }
    }

    /// <summary>
    /// Rents a pooled buffer containing the Annex-B access unit ready for decoding,
    /// prepending cached SPS/PPS on keyframes or on the first frame after config/reset.
    /// Caller must return the rented buffer to <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public byte[] AssemblePooled(ReadOnlySpan<byte> frameNal, bool isKeyframe, out int totalLength)
    {
        byte[]? configToPrepend = null;
        lock (_sync)
        {
            if (_spsPpsConfig is { Length: > 0 } && (isKeyframe || !_configSentSinceReset))
            {
                configToPrepend = _spsPpsConfig;
                _configSentSinceReset = true;
            }
        }

        var configLen = configToPrepend?.Length ?? 0;
        totalLength = checked(configLen + frameNal.Length);
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(totalLength, 1));

        if (configToPrepend is not null)
        {
            configToPrepend.AsSpan().CopyTo(rented.AsSpan(0, configLen));
        }

        frameNal.CopyTo(rented.AsSpan(configLen, frameNal.Length));
        return rented;
    }
}
