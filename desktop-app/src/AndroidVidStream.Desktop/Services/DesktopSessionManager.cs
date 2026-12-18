using System.Diagnostics;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using AndroidVidStream.Desktop.Networking;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Security;

namespace AndroidVidStream.Desktop.Services;

public enum TransportMode
{
    Wireless,
    Usb,
}

public enum SessionState
{
    Disconnected,
    WaitingForPair,
    Ready,
    Streaming,
    Reconnecting,
}

public sealed record StreamConfig(
    string Lens,
    int Width,
    int Height,
    int Fps,
    int BitrateBps);

public sealed record SessionStatusSnapshot(
    TransportMode Mode,
    SessionState State,
    string? ConnectedDeviceName,
    string? ActivePin,
    int LatencyMs,
    IReadOnlyList<string>? TrustedDeviceNames = null);

public interface IDesktopSessionManager : IAsyncDisposable
{
    TransportMode CurrentMode { get; }
    SessionState State { get; }
    string? ActivePin { get; }
    string? ConnectedDeviceName { get; }
    IReadOnlyList<TrustedDeviceRecord> GetTrustedDevices();
    Task ForgetTrustedDevicesAsync(CancellationToken ct = default);

    event Action<SessionStatusSnapshot>? StatusChanged;
    event Action<TelemetryMessage>? TelemetryReceived;
    event Action<PooledPacket>? VideoPacketReceived;
    event Action<string>? ErrorOccurred;

    Task SwitchModeAsync(TransportMode mode, CancellationToken ct = default);
    string RegeneratePin();
    Task<IReadOnlyList<AdbDeviceInfo>> RefreshUsbDevicesAsync(CancellationToken ct = default);
    Task ConnectUsbAsync(AdbDeviceInfo device, CancellationToken ct = default);
    Task StartStreamAsync(StreamConfig config, CancellationToken ct = default);
    Task StopStreamAsync(CancellationToken ct = default);
    Task SwitchCameraAsync(string lens, CancellationToken ct = default);
    Task UpdateStreamConfigAsync(StreamConfig config, CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
}

public sealed class DesktopSessionManager : IDesktopSessionManager
{
    private readonly X509Certificate2 _certificate;
    private readonly PairingManager _pairingManager;
    private readonly AdbUsbBridge _usbBridge;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private WirelessTlsServer? _wirelessServer;
    private MdnsBroadcaster? _mdnsBroadcaster;
    private CancellationTokenSource? _wirelessLoopCts;
    private Task? _wirelessLoopTask;

    private AuthenticatedClientSession? _wirelessSession;
    private UsbClientSession? _usbSession;
    private CancellationTokenSource? _sessionCts;
    private Task? _receiveLoopTask;
    private Task? _heartbeatTask;

    private Stream? _activeStream;
    private int _latencyMs;
    private bool _disposed;

    public TransportMode CurrentMode { get; private set; } = TransportMode.Wireless;
    public SessionState State { get; private set; } = SessionState.Disconnected;
    public string? ActivePin => _pairingManager.ActivePin;
    public string? ConnectedDeviceName { get; private set; }

    public event Action<SessionStatusSnapshot>? StatusChanged;
    public event Action<TelemetryMessage>? TelemetryReceived;
    public event Action<PooledPacket>? VideoPacketReceived;
    public event Action<string>? ErrorOccurred;

    public DesktopSessionManager(string? appDataDir = null)
    {
        var dataDir = appDataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AndroidVidStream");

        _certificate = DeviceCertificateStore.LoadOrCreate(Path.Combine(dataDir, "desktop-identity.pfx"));
        var fp = DeviceCertificateStore.GetSha256FingerprintHex(_certificate);
        var trustedPath = Path.Combine(dataDir, "trusted-devices.json");
        var legacyPath = Path.Combine(dataDir, "paired-tokens.json");
        if (!File.Exists(trustedPath) && File.Exists(legacyPath))
        {
            File.Copy(legacyPath, trustedPath, overwrite: false);
        }

        _pairingManager = new PairingManager(fp, trustedPath);
        _usbBridge = new AdbUsbBridge();
    }

    public IReadOnlyList<TrustedDeviceRecord> GetTrustedDevices() => _pairingManager.GetTrustedDevices();

    public async Task ForgetTrustedDevicesAsync(CancellationToken ct = default)
    {
        await DisconnectAsync(ct).ConfigureAwait(false);
        _pairingManager.ForgetAllTrustedDevices();
        _pairingManager.GeneratePin();
        NotifyStatus();
    }

    public async Task SwitchModeAsync(TransportMode mode, CancellationToken ct = default)
    {
        await DisconnectAsync(ct).ConfigureAwait(false);
        await StopWirelessInfrastructureAsync().ConfigureAwait(false);

        CurrentMode = mode;

        if (mode == TransportMode.Wireless)
        {
            StartWirelessInfrastructure();
            SetState(SessionState.WaitingForPair);
        }
        else
        {
            SetState(SessionState.Disconnected);
        }
    }

    public string RegeneratePin()
    {
        var pin = _pairingManager.GeneratePin();
        NotifyStatus();
        return pin;
    }

    public Task<IReadOnlyList<AdbDeviceInfo>> RefreshUsbDevicesAsync(CancellationToken ct = default) =>
        _usbBridge.ListDevicesAsync(ct);

    public async Task ConnectUsbAsync(AdbDeviceInfo device, CancellationToken ct = default)
    {
        await DisconnectAsync(ct).ConfigureAwait(false);
        await StopWirelessInfrastructureAsync().ConfigureAwait(false);

        CurrentMode = TransportMode.Usb;
        _usbSession = await _usbBridge.ConnectAsync(device, ct).ConfigureAwait(false);
        ConnectedDeviceName = _usbSession.DeviceName;
        StartSessionLoops(_usbSession.Stream);
        SetState(SessionState.Ready);
    }

    public async Task StartStreamAsync(StreamConfig config, CancellationToken ct = default)
    {
        await SendControlAsync(
            new CmdStartStreamMessage(config.Lens, config.Width, config.Height, config.Fps, config.BitrateBps),
            ct).ConfigureAwait(false);
        SetState(SessionState.Streaming);
    }

    public async Task StopStreamAsync(CancellationToken ct = default)
    {
        if (_activeStream is null)
        {
            SetState(CurrentMode == TransportMode.Wireless ? SessionState.WaitingForPair : SessionState.Disconnected);
            return;
        }

        try
        {
            await SendControlAsync(new CmdStopStreamMessage(), ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors if peer already disconnected.
        }

        SetState(SessionState.Ready);
    }

    public Task SwitchCameraAsync(string lens, CancellationToken ct = default) =>
        SendControlAsync(new CmdSwitchCameraMessage(lens), ct);

    public Task UpdateStreamConfigAsync(StreamConfig config, CancellationToken ct = default) =>
        SendControlAsync(new CmdSetResolutionMessage(config.Width, config.Height, config.Fps, config.BitrateBps), ct);

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        if (_activeStream is not null && State == SessionState.Streaming)
        {
            try
            {
                await SendControlAsync(new CmdStopStreamMessage(), ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort stop command before closing socket.
            }
        }

        if (_sessionCts is not null)
        {
            await _sessionCts.CancelAsync().ConfigureAwait(false);
            _sessionCts.Dispose();
            _sessionCts = null;
        }

        _activeStream = null;
        ConnectedDeviceName = null;
        _latencyMs = 0;

        if (_wirelessSession is not null)
        {
            await _wirelessSession.DisposeAsync().ConfigureAwait(false);
            _wirelessSession = null;
        }

        if (_usbSession is not null)
        {
            await _usbSession.DisposeAsync().ConfigureAwait(false);
            _usbSession = null;
        }

        SetState(CurrentMode == TransportMode.Wireless && _wirelessServer is not null
            ? SessionState.WaitingForPair
            : SessionState.Disconnected);
    }

    private void StartWirelessInfrastructure()
    {
        _pairingManager.GeneratePin();
        var fpPrefix = DeviceCertificateStore.GetMdnsFingerprintPrefix(_certificate);

        _wirelessServer = new WirelessTlsServer(_certificate, _pairingManager);
        _wirelessServer.Start();

        _mdnsBroadcaster = new MdnsBroadcaster(fpPrefix);
        _mdnsBroadcaster.Start();

        _wirelessLoopCts = new CancellationTokenSource();
        _wirelessLoopTask = Task.Run(() => WirelessAcceptLoopAsync(_wirelessLoopCts.Token));
    }

    private async Task StopWirelessInfrastructureAsync()
    {
        if (_wirelessLoopCts is not null)
        {
            await _wirelessLoopCts.CancelAsync().ConfigureAwait(false);
            _wirelessLoopCts.Dispose();
            _wirelessLoopCts = null;
        }

        if (_mdnsBroadcaster is not null)
        {
            _mdnsBroadcaster.Dispose();
            _mdnsBroadcaster = null;
        }

        if (_wirelessServer is not null)
        {
            await _wirelessServer.DisposeAsync().ConfigureAwait(false);
            _wirelessServer = null;
        }

        _wirelessLoopTask = null;
    }

    private async Task WirelessAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _wirelessServer is not null)
        {
            try
            {
                var session = await _wirelessServer.AcceptNextClientAsync(ct).ConfigureAwait(false);
                if (session is null)
                {
                    continue;
                }

                await DisconnectAsync(ct).ConfigureAwait(false);
                _wirelessSession = session;
                ConnectedDeviceName = session.DeviceName;
                StartSessionLoops(session.Stream);
                SetState(SessionState.Ready);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"Wireless listener error: {ex.Message}");
            }
        }
    }

    private void StartSessionLoops(Stream stream)
    {
        _activeStream = stream;
        _sessionCts = new CancellationTokenSource();
        var token = _sessionCts.Token;

        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(stream, token), token);
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(stream, token), token);
    }

    private async Task ReceiveLoopAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var packet = await PacketFramer.ReadPacketAsync(stream, ct).ConfigureAwait(false);
                if (packet is null)
                {
                    break;
                }

                switch (packet.Header.Type)
                {
                    case PacketType.VideoConfig:
                    case PacketType.VideoFrame:
                        var handler = VideoPacketReceived;
                        if (handler is not null)
                        {
                            handler(packet);
                        }
                        else
                        {
                            packet.Dispose();
                        }
                        break;

                    case PacketType.ControlJson:
                        using (packet)
                        {
                            var msg = ControlMessageCodec.Deserialize(packet.Payload.Span);
                            if (msg is TelemetryMessage telemetry)
                            {
                                TelemetryReceived?.Invoke(telemetry);
                            }
                        }
                        break;

                    case PacketType.HeartbeatPing:
                        var pingTs = packet.Header.TimestampMs;
                        packet.Dispose();
                        await WritePacketLockedAsync(stream, PacketType.HeartbeatPong, ReadOnlyMemory<byte>.Empty, pingTs, ct).ConfigureAwait(false);
                        break;

                    case PacketType.HeartbeatPong:
                        var nowMs = (uint)_clock.ElapsedMilliseconds;
                        _latencyMs = (int)Math.Clamp(unchecked(nowMs - packet.Header.TimestampMs) / 2, 0, 9999);
                        packet.Dispose();
                        NotifyStatus();
                        break;

                    default:
                        packet.Dispose();
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal disconnect
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Connection lost: {ex.Message}");
            SetState(SessionState.Reconnecting);
        }
    }

    private async Task HeartbeatLoopAsync(Stream stream, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(ProtocolConstants.HeartbeatIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var ts = (uint)_clock.ElapsedMilliseconds;
                await WritePacketLockedAsync(stream, PacketType.HeartbeatPing, ReadOnlyMemory<byte>.Empty, ts, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal teardown
        }
        catch
        {
            // Receive loop handles disconnect reporting.
        }
    }

    private async Task SendControlAsync(ControlMessage message, CancellationToken ct)
    {
        var stream = _activeStream ?? throw new InvalidOperationException("No Android device is currently connected.");
        var payload = ControlMessageCodec.Serialize(message);
        await WritePacketLockedAsync(stream, PacketType.ControlJson, payload, (uint)_clock.ElapsedMilliseconds, ct).ConfigureAwait(false);
    }

    private async Task WritePacketLockedAsync(
        Stream stream,
        PacketType type,
        ReadOnlyMemory<byte> payload,
        uint timestampMs,
        CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PacketFramer.WritePacketAsync(stream, type, payload, timestampMs, PacketFlags.None, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void SetState(SessionState state)
    {
        State = state;
        NotifyStatus();
    }

    private void NotifyStatus()
    {
        var trustedNames = _pairingManager.GetTrustedDevices().Select(d => d.DeviceName).ToList();
        StatusChanged?.Invoke(new SessionStatusSnapshot(
            CurrentMode,
            State,
            ConnectedDeviceName,
            ActivePin,
            _latencyMs,
            trustedNames));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
        await StopWirelessInfrastructureAsync().ConfigureAwait(false);
        await _usbBridge.DisposeAsync().ConfigureAwait(false);
        _certificate.Dispose();
        _writeLock.Dispose();
    }
}
