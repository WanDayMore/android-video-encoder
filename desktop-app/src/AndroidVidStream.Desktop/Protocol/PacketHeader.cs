using System.Buffers.Binary;

namespace AndroidVidStream.Desktop.Protocol;

public static class ProtocolConstants
{
    public const ushort Magic = 0x4156; // "AV"
    public const byte Version = 1;
    public const int HeaderSize = 16;

    public const int WirelessPort = 27183;
    public const int UsbPort = 27184;
    public const string MdnsServiceType = "_androidvidstream._tcp.local.";

    public const uint MaxVideoPayloadBytes = 4 * 1024 * 1024; // 4 MiB
    public const uint MaxControlPayloadBytes = 64 * 1024;     // 64 KiB
    public const int HeartbeatIntervalMs = 2000;
    public const int HeartbeatTimeoutMs = 6000;
}

public enum PacketType : byte
{
    VideoFrame = 0x01,
    VideoConfig = 0x02,
    ControlJson = 0x10,
    HeartbeatPing = 0x20,
    HeartbeatPong = 0x21,
}

[Flags]
public enum PacketFlags : byte
{
    None = 0x00,
    Keyframe = 0x01,
    Config = 0x02,
    OrientationMask = 0x0C,
}

public enum SensorOrientation : byte
{
    Deg0 = 0,
    Deg90 = 1,
    Deg180 = 2,
    Deg270 = 3,
}

public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
    public ProtocolException(string message, Exception innerException) : base(message, innerException) { }
}

public readonly record struct PacketHeader(
    PacketType Type,
    PacketFlags Flags,
    uint PayloadLength,
    uint TimestampMs,
    ushort Magic = ProtocolConstants.Magic,
    byte Version = ProtocolConstants.Version)
{
    public SensorOrientation Orientation => (SensorOrientation)(((byte)Flags & (byte)PacketFlags.OrientationMask) >> 2);

    public static PacketFlags CombineFlags(PacketFlags flags, SensorOrientation orientation)
    {
        var cleared = (byte)flags & ~(byte)PacketFlags.OrientationMask;
        var oriented = ((byte)orientation & 0x03) << 2;
        return (PacketFlags)(cleared | oriented);
    }

    public static uint GetMaxPayloadLength(PacketType type) => type switch
    {
        PacketType.VideoFrame or PacketType.VideoConfig => ProtocolConstants.MaxVideoPayloadBytes,
        PacketType.ControlJson => ProtocolConstants.MaxControlPayloadBytes,
        PacketType.HeartbeatPing or PacketType.HeartbeatPong => 0,
        _ => throw new ProtocolException($"Unsupported packet type: 0x{(byte)type:X2}")
    };

    public static bool IsDefinedType(byte rawType) => rawType is
        (byte)PacketType.VideoFrame or
        (byte)PacketType.VideoConfig or
        (byte)PacketType.ControlJson or
        (byte)PacketType.HeartbeatPing or
        (byte)PacketType.HeartbeatPong;

    public void Validate()
    {
        if (Magic != ProtocolConstants.Magic)
            throw new ProtocolException($"Invalid magic 0x{Magic:X4}; expected 0x{ProtocolConstants.Magic:X4}.");

        if (Version != ProtocolConstants.Version)
            throw new ProtocolException($"Unsupported protocol version {Version}; expected {ProtocolConstants.Version}.");

        if (!IsDefinedType((byte)Type))
            throw new ProtocolException($"Unknown packet type 0x{(byte)Type:X2}.");

        var maxLen = GetMaxPayloadLength(Type);
        if (PayloadLength > maxLen)
            throw new ProtocolException($"Payload length {PayloadLength} exceeds maximum {maxLen} for packet type {Type}.");
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ProtocolConstants.HeaderSize)
            throw new ArgumentException($"Destination span must be at least {ProtocolConstants.HeaderSize} bytes.", nameof(destination));

        Validate();

        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(0, 2), Magic);
        destination[2] = Version;
        destination[3] = (byte)Type;
        destination[4] = (byte)Flags;
        destination[5] = 0;
        destination[6] = 0;
        destination[7] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), PayloadLength);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(12, 4), TimestampMs);
    }

    public static PacketHeader ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ProtocolConstants.HeaderSize)
            throw new ArgumentException($"Source span must be at least {ProtocolConstants.HeaderSize} bytes.", nameof(source));

        var magic = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(0, 2));
        var version = source[2];
        var rawType = source[3];
        var flags = (PacketFlags)source[4];
        var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(8, 4));
        var timestampMs = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(12, 4));

        var header = new PacketHeader(
            Type: (PacketType)rawType,
            Flags: flags,
            PayloadLength: payloadLength,
            TimestampMs: timestampMs,
            Magic: magic,
            Version: version);

        header.Validate();
        return header;
    }
}
