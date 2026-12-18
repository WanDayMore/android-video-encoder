using System.Buffers;
using System.IO;

namespace AndroidVidStream.Desktop.Protocol;

public sealed class PooledPacket : IDisposable
{
    private byte[]? _rentedBuffer;
    private readonly int _length;

    public PacketHeader Header { get; }

    public ReadOnlyMemory<byte> Payload =>
        _length == 0
            ? ReadOnlyMemory<byte>.Empty
            : new ReadOnlyMemory<byte>(Volatile.Read(ref _rentedBuffer) ?? throw new ObjectDisposedException(nameof(PooledPacket)), 0, _length);

    public PooledPacket(PacketHeader header, byte[]? rentedBuffer, int length)
    {
        Header = header;
        _rentedBuffer = rentedBuffer;
        _length = length;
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

public static class PacketFramer
{
    public static async ValueTask WritePacketAsync(
        Stream stream,
        PacketType type,
        ReadOnlyMemory<byte> payload,
        uint timestampMs = 0,
        PacketFlags flags = PacketFlags.None,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new PacketHeader(
            Type: type,
            Flags: flags,
            PayloadLength: checked((uint)payload.Length),
            TimestampMs: timestampMs);

        var headerBuffer = ArrayPool<byte>.Shared.Rent(ProtocolConstants.HeaderSize);
        try
        {
            header.WriteTo(headerBuffer.AsSpan(0, ProtocolConstants.HeaderSize));
            await stream.WriteAsync(headerBuffer.AsMemory(0, ProtocolConstants.HeaderSize), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuffer);
        }

        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }
    }

    public static async ValueTask<PooledPacket?> ReadPacketAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var headerBuffer = ArrayPool<byte>.Shared.Rent(ProtocolConstants.HeaderSize);
        PacketHeader header;
        try
        {
            var bytesRead = await ReadExactOrEofAtStartAsync(
                stream,
                headerBuffer.AsMemory(0, ProtocolConstants.HeaderSize),
                ct).ConfigureAwait(false);

            if (bytesRead == 0)
            {
                return null; // Clean EOF on packet boundary
            }

            header = PacketHeader.ReadFrom(headerBuffer.AsSpan(0, ProtocolConstants.HeaderSize));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuffer);
        }

        if (header.PayloadLength == 0)
        {
            return new PooledPacket(header, rentedBuffer: null, length: 0);
        }

        var payloadLength = checked((int)header.PayloadLength);
        var payloadBuffer = ArrayPool<byte>.Shared.Rent(payloadLength);
        try
        {
            await ReadExactAsync(stream, payloadBuffer.AsMemory(0, payloadLength), ct).ConfigureAwait(false);
            return new PooledPacket(header, payloadBuffer, payloadLength);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(payloadBuffer);
            throw;
        }
    }

    private static async ValueTask<int> ReadExactOrEofAtStartAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = await stream.ReadAsync(destination.Slice(totalRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (totalRead == 0)
                {
                    return 0;
                }

                throw new EndOfStreamException($"Stream ended unexpectedly after {totalRead} of {destination.Length} header bytes.");
            }

            totalRead += read;
        }

        return totalRead;
    }

    private static async ValueTask ReadExactAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = await stream.ReadAsync(destination.Slice(totalRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException($"Stream ended unexpectedly after {totalRead} of {destination.Length} payload bytes.");
            }

            totalRead += read;
        }
    }
}
