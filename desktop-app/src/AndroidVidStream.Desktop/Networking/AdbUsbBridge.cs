using System.IO;
using System.Net;
using System.Net.Sockets;
using AndroidVidStream.Desktop.Protocol;

namespace AndroidVidStream.Desktop.Networking;

public sealed record AdbDeviceInfo(
    string Serial,
    string State,
    string? Model,
    string? Product,
    string? TransportId)
{
    public bool IsReady => string.Equals(State, "device", StringComparison.OrdinalIgnoreCase);

    public string DisplayName => string.IsNullOrWhiteSpace(Model)
        ? Serial
        : Model.Replace('_', ' ');
}

public sealed class UsbClientSession : IAsyncDisposable
{
    private readonly TcpClient _tcpClient;
    private readonly NetworkStream _networkStream;
    private readonly Func<CancellationToken, Task>? _cleanupForwardAsync;
    private int _disposed;

    public string DeviceSerial { get; }
    public string DeviceName { get; }
    public int LocalPort { get; }
    public Stream Stream => _networkStream;

    public UsbClientSession(
        TcpClient tcpClient,
        NetworkStream networkStream,
        string deviceSerial,
        string deviceName,
        int localPort,
        Func<CancellationToken, Task>? cleanupForwardAsync = null)
    {
        _tcpClient = tcpClient;
        _networkStream = networkStream;
        DeviceSerial = deviceSerial;
        DeviceName = deviceName;
        LocalPort = localPort;
        _cleanupForwardAsync = cleanupForwardAsync;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _networkStream.DisposeAsync().ConfigureAwait(false);
        _tcpClient.Dispose();

        if (_cleanupForwardAsync is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _cleanupForwardAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup of ADB forward on teardown.
            }
        }
    }
}

public sealed class AdbUsbBridge : IAsyncDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    private readonly IProcessRunner _processRunner;
    private readonly string _adbExecutablePath;
    private readonly int _localPort;
    private readonly int _remotePort;
    private readonly string _desktopName;
    private readonly object _sync = new();
    private string? _activeForwardedSerial;

    public AdbUsbBridge(
        IProcessRunner? processRunner = null,
        string? adbExecutablePath = null,
        int localPort = ProtocolConstants.UsbPort,
        int remotePort = ProtocolConstants.UsbPort,
        string? desktopName = null)
    {
        _processRunner = processRunner ?? new ProcessRunner();
        _adbExecutablePath = adbExecutablePath ?? ResolveDefaultAdbPath();
        _localPort = localPort;
        _remotePort = remotePort;
        _desktopName = string.IsNullOrWhiteSpace(desktopName) ? Environment.MachineName : desktopName;
    }

    public static string ResolveDefaultAdbPath()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe");
        if (File.Exists(bundled))
        {
            return bundled;
        }

        var androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME")
            ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
        if (!string.IsNullOrWhiteSpace(androidHome))
        {
            var fromEnv = Path.Combine(androidHome, "platform-tools", "adb.exe");
            if (File.Exists(fromEnv))
            {
                return fromEnv;
            }
        }

        var localSdk = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android",
            "Sdk",
            "platform-tools",
            "adb.exe");
        if (File.Exists(localSdk))
        {
            return localSdk;
        }

        return "adb";
    }

    public async Task<IReadOnlyList<AdbDeviceInfo>> ListDevicesAsync(CancellationToken ct = default)
    {
        var result = await _processRunner
            .RunAsync(_adbExecutablePath, "devices -l", CommandTimeout, ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"adb devices failed (exit {result.ExitCode}): {result.StandardError.Trim()}");
        }

        return ParseAdbDevicesOutput(result.StandardOutput);
    }

    public static IReadOnlyList<AdbDeviceInfo> ParseAdbDevicesOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Array.Empty<AdbDeviceInfo>();
        }

        var devices = new List<AdbDeviceInfo>();
        using var reader = new StringReader(output);

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 ||
                trimmed.StartsWith("List of devices attached", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("*", StringComparison.Ordinal))
            {
                continue;
            }

            var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
            {
                continue;
            }

            var serial = tokens[0];
            var state = tokens[1];
            string? model = null;
            string? product = null;
            string? transportId = null;

            for (var i = 2; i < tokens.Length; i++)
            {
                var token = tokens[i];
                if (token.StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                {
                    model = token["model:".Length..];
                }
                else if (token.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                {
                    product = token["product:".Length..];
                }
                else if (token.StartsWith("transport_id:", StringComparison.OrdinalIgnoreCase))
                {
                    transportId = token["transport_id:".Length..];
                }
            }

            devices.Add(new AdbDeviceInfo(serial, state, model, product, transportId));
        }

        return devices;
    }

    public async Task SetupPortForwardAsync(string serial, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);

        var args = $"-s {serial} forward tcp:{_localPort} tcp:{_remotePort}";
        var result = await _processRunner
            .RunAsync(_adbExecutablePath, args, CommandTimeout, ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"adb forward failed (exit {result.ExitCode}): {result.StandardError.Trim()}");
        }

        lock (_sync)
        {
            _activeForwardedSerial = serial;
        }
    }

    public async Task RemovePortForwardAsync(string? serial = null, CancellationToken ct = default)
    {
        string? targetSerial;
        lock (_sync)
        {
            targetSerial = serial ?? _activeForwardedSerial;
            if (targetSerial is not null && targetSerial == _activeForwardedSerial)
            {
                _activeForwardedSerial = null;
            }
        }

        if (string.IsNullOrWhiteSpace(targetSerial))
        {
            return;
        }

        var args = $"-s {targetSerial} forward --remove tcp:{_localPort}";
        await _processRunner
            .RunAsync(_adbExecutablePath, args, CommandTimeout, ct)
            .ConfigureAwait(false);
    }

    public async Task<UsbClientSession> ConnectAsync(AdbDeviceInfo device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!device.IsReady)
        {
            throw new InvalidOperationException($"Device '{device.Serial}' is in state '{device.State}' (expected 'device').");
        }

        await SetupPortForwardAsync(device.Serial, ct).ConfigureAwait(false);

        var tcpClient = new TcpClient
        {
            NoDelay = true,
            ReceiveBufferSize = 64 * 1024,
            SendBufferSize = 64 * 1024,
        };
        try
        {
            await tcpClient.ConnectAsync(IPAddress.Loopback, _localPort, ct).ConfigureAwait(false);
            var stream = tcpClient.GetStream();

            await ControlMessageCodec.WriteControlAsync(
                stream,
                new HelloMessage("USB", AuthToken: null, DeviceName: _desktopName),
                ct: ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            using var ackPacket = await PacketFramer.ReadPacketAsync(stream, ct).ConfigureAwait(false);
            if (ackPacket is null || ackPacket.Header.Type != PacketType.ControlJson)
            {
                throw new ProtocolException("Expected HELLO_ACK control packet over USB tunnel.");
            }

            var response = ControlMessageCodec.Deserialize(ackPacket.Payload.Span);
            if (response is not HelloAckMessage ack ||
                !string.Equals(ack.Status, "READY", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProtocolException($"USB handshake rejected by Android device: {response}.");
            }

            return new UsbClientSession(
                tcpClient,
                stream,
                device.Serial,
                device.DisplayName,
                _localPort,
                token => RemovePortForwardAsync(device.Serial, token));
        }
        catch
        {
            tcpClient.Dispose();
            try
            {
                await RemovePortForwardAsync(device.Serial, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup error when rethrowing original connection failure.
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await RemovePortForwardAsync(ct: cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup on shutdown.
        }
    }
}
