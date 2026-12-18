using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Security;

namespace AndroidVidStream.Desktop.Networking;

public sealed class AuthenticatedClientSession : IAsyncDisposable
{
    private readonly TcpClient _tcpClient;

    public SslStream SslStream { get; }
    public Stream Stream => SslStream;
    public string DeviceName { get; }
    public bool WasNewlyPaired { get; }

    public AuthenticatedClientSession(
        TcpClient tcpClient,
        SslStream sslStream,
        string deviceName,
        bool wasNewlyPaired)
    {
        _tcpClient = tcpClient;
        SslStream = sslStream;
        DeviceName = deviceName;
        WasNewlyPaired = wasNewlyPaired;
    }

    public async ValueTask DisposeAsync()
    {
        await SslStream.DisposeAsync().ConfigureAwait(false);
        _tcpClient.Dispose();
    }
}

public sealed class WirelessTlsServer : IAsyncDisposable
{
    private readonly X509Certificate2 _serverCertificate;
    private readonly PairingManager _pairingManager;
    private readonly TcpListener _listener;
    private bool _started;

    public int BoundPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public WirelessTlsServer(
        X509Certificate2 serverCertificate,
        PairingManager pairingManager,
        IPAddress? bindAddress = null,
        int port = ProtocolConstants.WirelessPort)
    {
        _serverCertificate = serverCertificate ?? throw new ArgumentNullException(nameof(serverCertificate));
        _pairingManager = pairingManager ?? throw new ArgumentNullException(nameof(pairingManager));
        _listener = new TcpListener(bindAddress ?? IPAddress.Any, port);
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _listener.Start();
        _started = true;
    }

    public void Stop()
    {
        if (!_started)
        {
            return;
        }

        _listener.Stop();
        _started = false;
    }

    public async Task<AuthenticatedClientSession?> AcceptNextClientAsync(CancellationToken ct = default)
    {
        if (!_started)
        {
            throw new InvalidOperationException("Server must be started before accepting clients.");
        }

        var tcpClient = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        tcpClient.NoDelay = true;
        tcpClient.ReceiveBufferSize = 64 * 1024;
        tcpClient.SendBufferSize = 64 * 1024;

        var sslStream = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            var tlsOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = _serverCertificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };

            await sslStream.AuthenticateAsServerAsync(tlsOptions, ct).ConfigureAwait(false);

            using var firstPacket = await PacketFramer.ReadPacketAsync(sslStream, ct).ConfigureAwait(false);
            if (firstPacket is null || firstPacket.Header.Type != PacketType.ControlJson)
            {
                await DisposeConnectionAsync(tcpClient, sslStream).ConfigureAwait(false);
                return null;
            }

            var message = ControlMessageCodec.Deserialize(firstPacket.Payload.Span);

            switch (message)
            {
                case PairRequestMessage pairReq:
                    if (_pairingManager.TryPair(pairReq, out var authToken, out var errorReason) && authToken is not null)
                    {
                        await ControlMessageCodec.WriteControlAsync(sslStream, new PairOkMessage(authToken), ct: ct).ConfigureAwait(false);
                        await sslStream.FlushAsync(ct).ConfigureAwait(false);
                        return new AuthenticatedClientSession(tcpClient, sslStream, pairReq.DeviceName, wasNewlyPaired: true);
                    }

                    await ControlMessageCodec.WriteControlAsync(
                        sslStream,
                        new PairErrorMessage(errorReason ?? "INVALID_PIN"),
                        ct: ct).ConfigureAwait(false);
                    await sslStream.FlushAsync(ct).ConfigureAwait(false);
                    await DisposeConnectionAsync(tcpClient, sslStream).ConfigureAwait(false);
                    return null;

                case HelloMessage hello:
                    if (string.Equals(hello.Transport, "WIRELESS", StringComparison.OrdinalIgnoreCase) &&
                        _pairingManager.IsAuthorizedToken(hello.AuthToken, hello.DeviceName))
                    {
                        await ControlMessageCodec.WriteControlAsync(sslStream, new HelloAckMessage("READY"), ct: ct).ConfigureAwait(false);
                        await sslStream.FlushAsync(ct).ConfigureAwait(false);
                        return new AuthenticatedClientSession(tcpClient, sslStream, hello.DeviceName, wasNewlyPaired: false);
                    }

                    await ControlMessageCodec.WriteControlAsync(sslStream, new HelloAckMessage("UNAUTHORIZED"), ct: ct).ConfigureAwait(false);
                    await sslStream.FlushAsync(ct).ConfigureAwait(false);
                    await DisposeConnectionAsync(tcpClient, sslStream).ConfigureAwait(false);
                    return null;

                default:
                    await DisposeConnectionAsync(tcpClient, sslStream).ConfigureAwait(false);
                    return null;
            }
        }
        catch
        {
            await DisposeConnectionAsync(tcpClient, sslStream).ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask DisposeConnectionAsync(TcpClient tcpClient, SslStream sslStream)
    {
        await sslStream.DisposeAsync().ConfigureAwait(false);
        tcpClient.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
