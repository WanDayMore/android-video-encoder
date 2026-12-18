using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using AndroidVidStream.Desktop.Media;
using AndroidVidStream.Desktop.Networking;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Security;
using MockAndroidSender;

namespace AndroidVidStream.Desktop.Tests.Integration;

public sealed class DesktopEndToEndTests
{
    [Fact]
    public async Task EndToEnd_SyntheticH264OverTls_DecodesTransformsAndFeedsVirtualCamera()
    {
        using var cert = DeviceCertificateStore.CreateEphemeral();
        var serverFp = DeviceCertificateStore.GetSha256FingerprintHex(cert);
        var pairing = new PairingManager(serverFp);
        var pin = pairing.GeneratePin();

        await using var server = new WirelessTlsServer(cert, pairing, IPAddress.Loopback, port: 0);
        server.Start();

        var mappingName = "AndroidVidStreamE2E_" + Guid.NewGuid().ToString("N");
        using var decoder = new MediaFoundationH264Decoder(320, 180);
        using var vcamSink = new SharedMemoryVirtualCameraSink(outputWidth: 320, outputHeight: 180, targetFps: 30, mappingName: mappingName);
        vcamSink.Open();

        // Mock Android producer task: TLS connect -> PIN pair -> wait for CMD_START_STREAM -> stream real H.264 color bars
        var producerTask = Task.Run(async () =>
        {
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, server.BoundPort);

            string? observedFp = null;
            await using var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, remoteCert, _, _) =>
                {
                    using var x509 = new X509Certificate2(remoteCert!);
                    observedFp = DeviceCertificateStore.GetSha256FingerprintHex(x509);
                    return true;
                });

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            });

            var nonce = "e2e-nonce-01";
            var hmac = PairingManager.ComputePairingHmacHex(pin, nonce, observedFp!);
            await ControlMessageCodec.WriteControlAsync(ssl, new PairRequestMessage(nonce, hmac, "MockPixel8"));
            await ssl.FlushAsync();

            using var pairReply = await PacketFramer.ReadPacketAsync(ssl);
            Assert.NotNull(pairReply);
            Assert.IsType<PairOkMessage>(ControlMessageCodec.Deserialize(pairReply!.Payload.Span));

            // Wait for Desktop's CMD_START_STREAM
            using var startPkt = await PacketFramer.ReadPacketAsync(ssl);
            Assert.NotNull(startPkt);
            var startCmd = Assert.IsType<CmdStartStreamMessage>(ControlMessageCodec.Deserialize(startPkt!.Payload.Span));

            using var generator = new SyntheticH264Generator(startCmd.Width, startCmd.Height, startCmd.Fps, startCmd.BitrateBps);
            var sentFrames = 0;
            for (var i = 0; i < 20 && sentFrames < 6; i++)
            {
                var au = generator.GenerateNextFrame();
                if (au is null)
                {
                    continue;
                }

                if (au.CodecConfigAnnexB is not null)
                {
                    await PacketFramer.WritePacketAsync(ssl, PacketType.VideoConfig, au.CodecConfigAnnexB, au.TimestampMs, PacketFlags.Config);
                }

                var flags = au.IsKeyframe ? PacketFlags.Keyframe : PacketFlags.None;
                await PacketFramer.WritePacketAsync(ssl, PacketType.VideoFrame, au.FrameAnnexB, au.TimestampMs, flags);
                await ssl.FlushAsync();
                sentFrames++;
            }
        });

        // Desktop side: accept TLS client -> send CMD_START_STREAM -> decode H.264 -> mirror -> push to Virtual Camera
        await using var session = await server.AcceptNextClientAsync();
        Assert.NotNull(session);
        Assert.Equal("MockPixel8", session!.DeviceName);

        await ControlMessageCodec.WriteControlAsync(
            session.Stream,
            new CmdStartStreamMessage("BACK", 320, 180, 30, 1_500_000));
        await session.Stream.FlushAsync();

        var decodedFrames = 0;
        while (decodedFrames < 3)
        {
            using var pkt = await PacketFramer.ReadPacketAsync(session.Stream);
            if (pkt is null)
            {
                break;
            }

            if (pkt.Header.Type == PacketType.VideoConfig)
            {
                decoder.SetCodecConfig(pkt.Payload.Span);
            }
            else if (pkt.Header.Type == PacketType.VideoFrame)
            {
                var isKeyframe = pkt.Header.Flags.HasFlag(PacketFlags.Keyframe);
                using var decoded = decoder.DecodeAccessUnit(pkt.Payload.Span, pkt.Header.TimestampMs, isKeyframe);
                if (decoded is not null)
                {
                    Assert.Equal(320, decoded.Width);
                    Assert.Equal(180, decoded.Height);

                    using var mirrored = FrameTransformPipeline.TransformBgra32(decoded, rotationDegrees: 0, mirrorHorizontal: true);
                    vcamSink.PushBgraFrame(mirrored);
                    decodedFrames++;
                }
            }
        }

        await producerTask;

        Assert.True(decodedFrames >= 3, $"Expected at least 3 decoded H.264 frames, got {decodedFrames}.");
        Assert.True(vcamSink.FramesWritten >= 3);

        // Verify the Virtual Camera shared-memory consumer sees READY state and non-black color-bar pixels
        using var consumerMmf = MemoryMappedFile.OpenExisting(mappingName, MemoryMappedFileRights.Read);
        using var reader = consumerMmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        reader.Read(0, out SharedMemoryVirtualCameraSink.ObsQueueHeader header);

        Assert.Equal(SharedMemoryVirtualCameraSink.QueueStateReady, header.State);
        Assert.True(header.WriteIdx >= 3);

        var latestSlot = header.WriteIdx % SharedMemoryVirtualCameraSink.BufferCount;
        var slotOffset = latestSlot switch { 0 => header.Offset0, 1 => header.Offset1, _ => header.Offset2 };

        // Because the horizontal mirror flipped the left white bar (Y≈235) to the right edge (x≈300),
        // sample near x=300, y=20 to prove real H.264 decode + mirror + NV12 conversion succeeded!
        var mirroredWhiteY = reader.ReadByte(slotOffset + SharedMemoryVirtualCameraSink.FrameHeaderSize + (20 * 320) + 300);
        Assert.InRange(mirroredWhiteY, (byte)200, (byte)255);
    }
}
