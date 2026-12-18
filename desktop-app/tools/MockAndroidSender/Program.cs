using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Security;

namespace MockAndroidSender;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var mode = GetArg(args, "--mode") ?? "wireless";
        var host = GetArg(args, "--host") ?? "127.0.0.1";
        var pin = GetArg(args, "--pin");
        var token = GetArg(args, "--token");
        var deviceName = GetArg(args, "--device") ?? "MockPixel8";
        var portArg = GetArg(args, "--port");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            if (string.Equals(mode, "usb", StringComparison.OrdinalIgnoreCase))
            {
                var port = portArg is not null ? int.Parse(portArg) : ProtocolConstants.UsbPort;
                await RunUsbModeAsync(port, cts.Token);
            }
            else
            {
                var port = portArg is not null ? int.Parse(portArg) : ProtocolConstants.WirelessPort;
                await RunWirelessModeAsync(host, port, pin, token, deviceName, cts.Token);
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[MockAndroidSender] Stopped.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[MockAndroidSender] Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task RunWirelessModeAsync(
        string host,
        int port,
        string? pin,
        string? authToken,
        string deviceName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pin) && string.IsNullOrWhiteSpace(authToken))
        {
            throw new ArgumentException("Wireless mode requires --pin <6-digit-pin> or --token <hex-auth-token>.");
        }

        Console.WriteLine($"[MockAndroidSender] Connecting over TLS to {host}:{port}...");
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, port, ct);

        string? serverFp = null;
        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, remoteCert, _, _) =>
            {
                using var x509 = new X509Certificate2(remoteCert!);
                serverFp = DeviceCertificateStore.GetSha256FingerprintHex(x509);
                return true;
            });

        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
        }, ct);

        Console.WriteLine($"[MockAndroidSender] TLS established ({ssl.SslProtocol}), server fp={serverFp?[..16]}...");

        if (!string.IsNullOrWhiteSpace(pin))
        {
            var nonce = Guid.NewGuid().ToString("N");
            var hmac = PairingManager.ComputePairingHmacHex(pin, nonce, serverFp!);
            await ControlMessageCodec.WriteControlAsync(ssl, new PairRequestMessage(nonce, hmac, deviceName), ct: ct);
            await ssl.FlushAsync(ct);

            using var reply = await PacketFramer.ReadPacketAsync(ssl, ct)
                ?? throw new EndOfStreamException("Desktop closed connection during pairing.");
            var msg = ControlMessageCodec.Deserialize(reply.Payload.Span);
            if (msg is PairOkMessage ok)
            {
                Console.WriteLine($"[MockAndroidSender] Paired! auth_token={ok.AuthToken}");
            }
            else
            {
                throw new InvalidOperationException($"Pairing failed: {msg}");
            }
        }
        else
        {
            await ControlMessageCodec.WriteControlAsync(ssl, new HelloMessage("WIRELESS", authToken, deviceName), ct: ct);
            await ssl.FlushAsync(ct);

            using var reply = await PacketFramer.ReadPacketAsync(ssl, ct)
                ?? throw new EndOfStreamException("Desktop closed connection during HELLO.");
            var msg = ControlMessageCodec.Deserialize(reply.Payload.Span);
            if (msg is not HelloAckMessage ack || ack.Status != "READY")
            {
                throw new InvalidOperationException($"HELLO rejected: {msg}");
            }

            Console.WriteLine("[MockAndroidSender] Auto-authenticated (READY).");
        }

        await RunSessionLoopAsync(ssl, ct);
    }

    private static async Task RunUsbModeAsync(int port, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"[MockAndroidSender] USB mock listening on 127.0.0.1:{port}...");

        try
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            client.NoDelay = true;
            await using var stream = client.GetStream();

            using var helloPkt = await PacketFramer.ReadPacketAsync(stream, ct)
                ?? throw new EndOfStreamException("Desktop disconnected before USB HELLO.");
            var hello = ControlMessageCodec.Deserialize(helloPkt.Payload.Span);
            Console.WriteLine($"[MockAndroidSender] Received {hello}; replying HELLO_ACK(READY).");

            await ControlMessageCodec.WriteControlAsync(stream, new HelloAckMessage("READY"), ct: ct);
            await stream.FlushAsync(ct);

            await RunSessionLoopAsync(stream, ct);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task RunSessionLoopAsync(Stream stream, CancellationToken ct)
    {
        var writeLock = new SemaphoreSlim(1, 1);
        CancellationTokenSource? streamCts = null;
        Task? streamTask = null;

        var width = 1280;
        var height = 720;
        var fps = 30;
        var bitrate = 3_000_000;
        var isFront = false;

        async Task RestartProducerAsync()
        {
            if (streamCts is not null)
            {
                await streamCts.CancelAsync();
                if (streamTask is not null)
                {
                    try { await streamTask; } catch (OperationCanceledException) { }
                }

                streamCts.Dispose();
            }

            streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = streamCts.Token;
            var w = width;
            var h = height;
            var f = fps;
            var b = bitrate;

            streamTask = Task.Run(async () =>
            {
                Console.WriteLine($"[MockAndroidSender] Streaming synthetic H.264 {w}x{h}@{f}fps ({b / 1_000_000.0:0.0} Mbps)...");
                using var generator = new SyntheticH264Generator(w, h, f, b);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / f));
                var frameCount = 0;

                while (await timer.WaitForNextTickAsync(token))
                {
                    var au = generator.GenerateNextFrame(frontCameraTint: isFront);
                    if (au is null)
                    {
                        continue;
                    }

                    await writeLock.WaitAsync(token);
                    try
                    {
                        if (au.CodecConfigAnnexB is not null)
                        {
                            await PacketFramer.WritePacketAsync(
                                stream,
                                PacketType.VideoConfig,
                                au.CodecConfigAnnexB,
                                au.TimestampMs,
                                PacketFlags.Config,
                                token);
                        }

                        var flags = au.IsKeyframe ? PacketFlags.Keyframe : PacketFlags.None;
                        await PacketFramer.WritePacketAsync(
                            stream,
                            PacketType.VideoFrame,
                            au.FrameAnnexB,
                            au.TimestampMs,
                            flags,
                            token);

                        if (++frameCount % f == 0)
                        {
                            await ControlMessageCodec.WriteControlAsync(
                                stream,
                                new TelemetryMessage(f, b, 92, 33.4),
                                au.TimestampMs,
                                token);
                        }

                        await stream.FlushAsync(token);
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                }
            }, token);
        }

        try
        {
            Console.WriteLine("[MockAndroidSender] ARMED_IDLE — waiting for Desktop commands (CMD_START_STREAM, etc.)...");
            while (!ct.IsCancellationRequested)
            {
                using var pkt = await PacketFramer.ReadPacketAsync(stream, ct);
                if (pkt is null)
                {
                    break;
                }

                if (pkt.Header.Type == PacketType.HeartbeatPing)
                {
                    await writeLock.WaitAsync(ct);
                    try
                    {
                        await PacketFramer.WritePacketAsync(stream, PacketType.HeartbeatPong, ReadOnlyMemory<byte>.Empty, pkt.Header.TimestampMs, PacketFlags.None, ct);
                        await stream.FlushAsync(ct);
                    }
                    finally
                    {
                        writeLock.Release();
                    }

                    continue;
                }

                if (pkt.Header.Type != PacketType.ControlJson)
                {
                    continue;
                }

                var cmd = ControlMessageCodec.Deserialize(pkt.Payload.Span);
                Console.WriteLine($"[MockAndroidSender] Command received: {cmd}");

                switch (cmd)
                {
                    case CmdStartStreamMessage start:
                        width = start.Width;
                        height = start.Height;
                        fps = start.Fps;
                        bitrate = start.BitrateBps;
                        isFront = string.Equals(start.Lens, "FRONT", StringComparison.OrdinalIgnoreCase);
                        await RestartProducerAsync();
                        break;

                    case CmdSwitchCameraMessage sw:
                        isFront = string.Equals(sw.Lens, "FRONT", StringComparison.OrdinalIgnoreCase);
                        break;

                    case CmdSetResolutionMessage res:
                        width = res.Width;
                        height = res.Height;
                        fps = res.Fps;
                        bitrate = res.BitrateBps;
                        if (streamCts is not null)
                        {
                            await RestartProducerAsync();
                        }
                        break;

                    case CmdStopStreamMessage:
                        if (streamCts is not null)
                        {
                            await streamCts.CancelAsync();
                            if (streamTask is not null)
                            {
                                try { await streamTask; } catch (OperationCanceledException) { }
                            }

                            streamCts.Dispose();
                            streamCts = null;
                            streamTask = null;
                            Console.WriteLine("[MockAndroidSender] Stream stopped (ARMED_IDLE).");
                        }
                        break;
                }
            }
        }
        finally
        {
            if (streamCts is not null)
            {
                await streamCts.CancelAsync();
                streamCts.Dispose();
            }

            writeLock.Dispose();
        }
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
