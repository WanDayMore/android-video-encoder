using System.IO;
using System.Text;
using AndroidVidStream.Desktop.Protocol;

namespace AndroidVidStream.Desktop.Tests.Protocol;

public sealed class PacketFramingTests
{
    [Fact]
    public void PacketHeader_WriteAndRead_PreservesBigEndianWireLayout()
    {
        var flags = PacketHeader.CombineFlags(PacketFlags.Keyframe, SensorOrientation.Deg90);
        var original = new PacketHeader(
            Type: PacketType.VideoFrame,
            Flags: flags,
            PayloadLength: 0x00010203,
            TimestampMs: 0x11223344);

        Span<byte> wire = stackalloc byte[ProtocolConstants.HeaderSize];
        original.WriteTo(wire);

        // Magic 0x4156 big-endian
        Assert.Equal(0x41, wire[0]);
        Assert.Equal(0x56, wire[1]);
        // Version & Type
        Assert.Equal(0x01, wire[2]);
        Assert.Equal((byte)PacketType.VideoFrame, wire[3]);
        // Flags: Keyframe (0x01) | Deg90 (0x01 << 2 = 0x04) = 0x05
        Assert.Equal(0x05, wire[4]);
        // Reserved bytes 5..7
        Assert.Equal(0x00, wire[5]);
        Assert.Equal(0x00, wire[6]);
        Assert.Equal(0x00, wire[7]);
        // PayloadLength big-endian
        Assert.Equal(0x00, wire[8]);
        Assert.Equal(0x01, wire[9]);
        Assert.Equal(0x02, wire[10]);
        Assert.Equal(0x03, wire[11]);
        // TimestampMs big-endian
        Assert.Equal(0x11, wire[12]);
        Assert.Equal(0x22, wire[13]);
        Assert.Equal(0x33, wire[14]);
        Assert.Equal(0x44, wire[15]);

        var parsed = PacketHeader.ReadFrom(wire);
        Assert.Equal(original, parsed);
        Assert.Equal(SensorOrientation.Deg90, parsed.Orientation);
        Assert.True(parsed.Flags.HasFlag(PacketFlags.Keyframe));
    }

    [Fact]
    public async Task PacketFramer_RoundTripsMultiplePackets_OverFragmentedStream()
    {
        using var backing = new MemoryStream();
        var videoPayload = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84 };
        var configPayload = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E };

        await PacketFramer.WritePacketAsync(backing, PacketType.VideoConfig, configPayload, timestampMs: 100, flags: PacketFlags.Config);
        await PacketFramer.WritePacketAsync(backing, PacketType.VideoFrame, videoPayload, timestampMs: 133, flags: PacketFlags.Keyframe);
        await PacketFramer.WritePacketAsync(backing, PacketType.HeartbeatPing, ReadOnlyMemory<byte>.Empty, timestampMs: 200);

        backing.Position = 0;
        using var fragmented = new SingleByteReadStream(backing);

        using var pkt1 = await PacketFramer.ReadPacketAsync(fragmented);
        Assert.NotNull(pkt1);
        Assert.Equal(PacketType.VideoConfig, pkt1.Header.Type);
        Assert.Equal(100u, pkt1.Header.TimestampMs);
        Assert.Equal(configPayload, pkt1.Payload.ToArray());

        using var pkt2 = await PacketFramer.ReadPacketAsync(fragmented);
        Assert.NotNull(pkt2);
        Assert.Equal(PacketType.VideoFrame, pkt2.Header.Type);
        Assert.Equal(PacketFlags.Keyframe, pkt2.Header.Flags);
        Assert.Equal(133u, pkt2.Header.TimestampMs);
        Assert.Equal(videoPayload, pkt2.Payload.ToArray());

        using var pkt3 = await PacketFramer.ReadPacketAsync(fragmented);
        Assert.NotNull(pkt3);
        Assert.Equal(PacketType.HeartbeatPing, pkt3.Header.Type);
        Assert.Equal(0u, pkt3.Header.PayloadLength);
        Assert.True(pkt3.Payload.IsEmpty);
        Assert.Equal(200u, pkt3.Header.TimestampMs);

        // Clean EOF returns null
        var eof = await PacketFramer.ReadPacketAsync(fragmented);
        Assert.Null(eof);
    }

    [Fact]
    public void PacketHeader_RejectsInvalidMagicVersionTypeAndOversizedPayload()
    {
        var valid = new byte[ProtocolConstants.HeaderSize];
        new PacketHeader(PacketType.ControlJson, PacketFlags.None, 16, 1).WriteTo(valid);

        // Bad magic
        var badMagic = (byte[])valid.Clone();
        badMagic[0] = 0xFF;
        Assert.Throws<ProtocolException>(() => PacketHeader.ReadFrom(badMagic));

        // Bad version
        var badVersion = (byte[])valid.Clone();
        badVersion[2] = 0x02;
        Assert.Throws<ProtocolException>(() => PacketHeader.ReadFrom(badVersion));

        // Unknown packet type
        var badType = (byte[])valid.Clone();
        badType[3] = 0x99;
        Assert.Throws<ProtocolException>(() => PacketHeader.ReadFrom(badType));

        // Oversized control payload (> 64 KiB)
        Assert.Throws<ProtocolException>(() =>
            new PacketHeader(PacketType.ControlJson, PacketFlags.None, ProtocolConstants.MaxControlPayloadBytes + 1, 0).Validate());

        // Oversized video payload (> 4 MiB)
        Assert.Throws<ProtocolException>(() =>
            new PacketHeader(PacketType.VideoFrame, PacketFlags.None, ProtocolConstants.MaxVideoPayloadBytes + 1, 0).Validate());

        // Non-zero heartbeat payload
        Assert.Throws<ProtocolException>(() =>
            new PacketHeader(PacketType.HeartbeatPong, PacketFlags.None, 1, 0).Validate());
    }

    [Fact]
    public async Task PacketFramer_ThrowsEndOfStreamOnTruncatedHeaderOrPayload()
    {
        using var truncatedHeader = new MemoryStream(new byte[] { 0x41, 0x56, 0x01, 0x01 });
        await Assert.ThrowsAsync<EndOfStreamException>(() => PacketFramer.ReadPacketAsync(truncatedHeader).AsTask());

        using var truncatedPayload = new MemoryStream();
        await PacketFramer.WritePacketAsync(truncatedPayload, PacketType.VideoFrame, new byte[20], timestampMs: 1);
        truncatedPayload.SetLength(ProtocolConstants.HeaderSize + 5);
        truncatedPayload.Position = 0;

        await Assert.ThrowsAsync<EndOfStreamException>(() => PacketFramer.ReadPacketAsync(truncatedPayload).AsTask());
    }

    [Fact]
    public async Task ControlMessageCodec_RoundTripsAllProtocolMessages()
    {
        ControlMessage[] messages =
        [
            new PairRequestMessage("aabbcc", "deadbeef", "Pixel 8"),
            new PairOkMessage("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"),
            new PairErrorMessage("INVALID_PIN"),
            new HelloMessage("USB", null, "Desktop-PC"),
            new HelloAckMessage("READY"),
            new CmdStartStreamMessage("BACK", 1280, 720, 30, 3_000_000),
            new CmdStopStreamMessage(),
            new CmdSwitchCameraMessage("FRONT"),
            new CmdSetResolutionMessage(1920, 1080, 60, 5_000_000),
            new TelemetryMessage(29.9, 2_980_000, 84, 34.5),
        ];

        using var stream = new MemoryStream();
        foreach (var msg in messages)
        {
            await ControlMessageCodec.WriteControlAsync(stream, msg, timestampMs: 42);
        }

        stream.Position = 0;
        foreach (var expected in messages)
        {
            using var packet = await PacketFramer.ReadPacketAsync(stream);
            Assert.NotNull(packet);
            Assert.Equal(PacketType.ControlJson, packet.Header.Type);
            var actual = ControlMessageCodec.Deserialize(packet.Payload.Span);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void ControlMessageCodec_RejectsUnknownOrMalformedJson()
    {
        var unknownType = Encoding.UTF8.GetBytes("""{"type":"CMD_UNKNOWN"}""");
        Assert.Throws<ProtocolException>(() => ControlMessageCodec.Deserialize(unknownType));

        var missingType = Encoding.UTF8.GetBytes("""{"foo":"bar"}""");
        Assert.Throws<ProtocolException>(() => ControlMessageCodec.Deserialize(missingType));

        var malformed = Encoding.UTF8.GetBytes("{not-json");
        Assert.Throws<ProtocolException>(() => ControlMessageCodec.Deserialize(malformed));
    }

    private sealed class SingleByteReadStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, Math.Min(count, 1));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer.Slice(0, Math.Min(buffer.Length, 1)), cancellationToken);
    }
}
