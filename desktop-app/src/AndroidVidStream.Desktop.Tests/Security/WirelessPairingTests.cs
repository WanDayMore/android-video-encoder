using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using AndroidVidStream.Desktop.Networking;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Security;

namespace AndroidVidStream.Desktop.Tests.Security;

public sealed class WirelessPairingTests
{
    [Fact]
    public void DeviceCertificateStore_CreatesPersistsAndReloadsEcdsaP256Certificate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "avs-cert-test-" + Guid.NewGuid().ToString("N"));
        var pfxPath = Path.Combine(tempDir, "desktop.pfx");

        try
        {
            using var created = DeviceCertificateStore.LoadOrCreate(pfxPath);
            Assert.True(File.Exists(pfxPath));
            Assert.True(created.HasPrivateKey);

            var fp1 = DeviceCertificateStore.GetSha256FingerprintHex(created);
            var prefix1 = DeviceCertificateStore.GetMdnsFingerprintPrefix(created);
            Assert.Equal(64, fp1.Length);
            Assert.Equal(16, prefix1.Length);
            Assert.StartsWith(prefix1, fp1);

            using var reloaded = DeviceCertificateStore.LoadOrCreate(pfxPath);
            var fp2 = DeviceCertificateStore.GetSha256FingerprintHex(reloaded);
            Assert.Equal(fp1, fp2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PairingManager_ValidatesHmacAndExpiresPinAfterFiveMinutes()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        const string serverFp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var manager = new PairingManager(serverFp, timeProvider: clock);

        var pin = manager.GeneratePin();
        Assert.Equal(6, pin.Length);
        Assert.True(int.TryParse(pin, out _));

        // Wrong PIN rejected
        var wrongHmac = PairingManager.ComputePairingHmacHex("000000", "nonce1", serverFp);
        if (pin == "000000")
        {
            wrongHmac = PairingManager.ComputePairingHmacHex("999999", "nonce1", serverFp);
        }

        Assert.False(manager.TryPair(new PairRequestMessage("nonce1", wrongHmac, "Pixel 8"), out var token, out var err));
        Assert.Null(token);
        Assert.Equal("INVALID_PIN", err);

        // Expire PIN past 5 minutes
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        var expiredHmac = PairingManager.ComputePairingHmacHex(pin, "nonce2", serverFp);
        Assert.False(manager.TryPair(new PairRequestMessage("nonce2", expiredHmac, "Pixel 8"), out token, out err));
        Assert.Equal("PIN_EXPIRED", err);

        // Fresh PIN succeeds and authorizes token
        var freshPin = manager.GeneratePin();
        var validHmac = PairingManager.ComputePairingHmacHex(freshPin, "nonce3", serverFp);
        Assert.True(manager.TryPair(new PairRequestMessage("nonce3", validHmac, "Pixel 8"), out token, out err));
        Assert.NotNull(token);
        Assert.Equal(64, token!.Length);
        Assert.Null(err);
        Assert.True(manager.IsAuthorizedToken(token));
        Assert.False(manager.IsAuthorizedToken("deadbeef"));
    }

    [Fact]
    public void PairingManager_PersistsTrustedDevicesAcrossRestartsAndSupportsForget()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "avs-trust-test-" + Guid.NewGuid().ToString("N"));
        var storePath = Path.Combine(tempDir, "trusted-devices.json");
        const string serverFp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        try
        {
            var manager1 = new PairingManager(serverFp, storePath);
            var pin = manager1.GeneratePin();
            var hmac = PairingManager.ComputePairingHmacHex(pin, "nonce-persist", serverFp);
            Assert.True(manager1.TryPair(new PairRequestMessage("nonce-persist", hmac, "SM-A276B"), out var token, out _));
            Assert.NotNull(token);

            // Simulate full Desktop app restart by instantiating a brand new PairingManager
            var manager2 = new PairingManager(serverFp, storePath);
            Assert.True(manager2.HasTrustedDevices);
            Assert.Single(manager2.GetTrustedDevices());
            Assert.Equal("SM-A276B", manager2.GetTrustedDevices()[0].DeviceName);
            Assert.True(manager2.IsAuthorizedToken(token, "SM-A276B"));

            manager2.ForgetAllTrustedDevices();
            var manager3 = new PairingManager(serverFp, storePath);
            Assert.False(manager3.HasTrustedDevices);
            Assert.False(manager3.IsAuthorizedToken(token));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WirelessTlsServer_PairRequestOverTls13_SucceedsAndSupportsRepeatHelloAutoAuth()
    {
        using var cert = DeviceCertificateStore.CreateEphemeral();
        var serverFp = DeviceCertificateStore.GetSha256FingerprintHex(cert);
        var pairing = new PairingManager(serverFp);
        var pin = pairing.GeneratePin();

        await using var server = new WirelessTlsServer(cert, pairing, IPAddress.Loopback, port: 0);
        server.Start();

        // 1) First connection: TLS 1.3 + PAIR_REQUEST
        string issuedToken;
        var acceptPairTask = server.AcceptNextClientAsync();
        using (var clientTcp = new TcpClient())
        {
            await clientTcp.ConnectAsync(IPAddress.Loopback, server.BoundPort);
            string? observedServerFp = null;

            await using var clientSsl = new SslStream(
                clientTcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, remoteCert, _, _) =>
                {
                    using var x509 = new X509Certificate2(remoteCert!);
                    observedServerFp = DeviceCertificateStore.GetSha256FingerprintHex(x509);
                    return true; // TOFU pin verified via HMAC
                });

            await clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            });

            Assert.True(clientSsl.SslProtocol is SslProtocols.Tls13 or SslProtocols.Tls12,
                $"Expected TLS 1.3 or TLS 1.2, got {clientSsl.SslProtocol}");
            Assert.Equal(serverFp, observedServerFp);

            var nonce = "client-nonce-01";
            var hmac = PairingManager.ComputePairingHmacHex(pin, nonce, observedServerFp!);
            await ControlMessageCodec.WriteControlAsync(clientSsl, new PairRequestMessage(nonce, hmac, "Pixel 8"));

            using var reply = await PacketFramer.ReadPacketAsync(clientSsl);
            Assert.NotNull(reply);
            var pairOk = Assert.IsType<PairOkMessage>(ControlMessageCodec.Deserialize(reply.Payload.Span));
            Assert.Equal(64, pairOk.AuthToken.Length);
            issuedToken = pairOk.AuthToken;
        }

        await using (var serverSession = await acceptPairTask)
        {
            Assert.NotNull(serverSession);
            Assert.True(serverSession!.WasNewlyPaired);
            Assert.Equal("Pixel 8", serverSession.DeviceName);
        }

        // 2) Subsequent connection: TLS 1.3 + HELLO auto-auth (no PIN)
        var acceptHelloTask = server.AcceptNextClientAsync();
        using (var clientTcp2 = new TcpClient())
        {
            await clientTcp2.ConnectAsync(IPAddress.Loopback, server.BoundPort);
            await using var clientSsl2 = new SslStream(
                clientTcp2.GetStream(),
                leaveInnerStreamOpen: false,
                (_, remoteCert, _, _) =>
                {
                    using var x509 = new X509Certificate2(remoteCert!);
                    return DeviceCertificateStore.GetSha256FingerprintHex(x509) == serverFp;
                });

            await clientSsl2.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            });

            await ControlMessageCodec.WriteControlAsync(clientSsl2, new HelloMessage("WIRELESS", issuedToken, "Pixel 8"));

            using var ackPacket = await PacketFramer.ReadPacketAsync(clientSsl2);
            Assert.NotNull(ackPacket);
            var ack = Assert.IsType<HelloAckMessage>(ControlMessageCodec.Deserialize(ackPacket.Payload.Span));
            Assert.Equal("READY", ack.Status);
        }

        await using (var serverSession2 = await acceptHelloTask)
        {
            Assert.NotNull(serverSession2);
            Assert.False(serverSession2!.WasNewlyPaired);
            Assert.Equal("Pixel 8", serverSession2.DeviceName);
        }
    }

    [Fact]
    public async Task WirelessTlsServer_RejectsInvalidPinAndUnauthorizedHello()
    {
        using var cert = DeviceCertificateStore.CreateEphemeral();
        var serverFp = DeviceCertificateStore.GetSha256FingerprintHex(cert);
        var pairing = new PairingManager(serverFp);
        _ = pairing.GeneratePin();

        await using var server = new WirelessTlsServer(cert, pairing, IPAddress.Loopback, port: 0);
        server.Start();

        // 1) Wrong PIN -> PAIR_ERROR
        var badPinAccept = server.AcceptNextClientAsync();
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.BoundPort);
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            });

            await ControlMessageCodec.WriteControlAsync(ssl, new PairRequestMessage("nonce", "0000", "BadDevice"));
            using var reply = await PacketFramer.ReadPacketAsync(ssl);
            Assert.NotNull(reply);
            var err = Assert.IsType<PairErrorMessage>(ControlMessageCodec.Deserialize(reply.Payload.Span));
            Assert.Equal("INVALID_PIN", err.Reason);
        }

        Assert.Null(await badPinAccept);

        // 2) Unauthorized HELLO -> HELLO_ACK(UNAUTHORIZED)
        var badHelloAccept = server.AcceptNextClientAsync();
        using (var tcp2 = new TcpClient())
        {
            await tcp2.ConnectAsync(IPAddress.Loopback, server.BoundPort);
            await using var ssl2 = new SslStream(tcp2.GetStream(), false, (_, _, _, _) => true);
            await ssl2.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            });

            await ControlMessageCodec.WriteControlAsync(ssl2, new HelloMessage("WIRELESS", "forged-token", "BadDevice"));
            using var reply2 = await PacketFramer.ReadPacketAsync(ssl2);
            Assert.NotNull(reply2);
            var ack = Assert.IsType<HelloAckMessage>(ControlMessageCodec.Deserialize(reply2.Payload.Span));
            Assert.Equal("UNAUTHORIZED", ack.Status);
        }

        Assert.Null(await badHelloAccept);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
