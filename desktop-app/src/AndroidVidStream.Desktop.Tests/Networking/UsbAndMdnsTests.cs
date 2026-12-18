using System.Net;
using System.Net.Sockets;
using AndroidVidStream.Desktop.Networking;
using AndroidVidStream.Desktop.Protocol;
using Makaretu.Dns;

namespace AndroidVidStream.Desktop.Tests.Networking;

public sealed class UsbAndMdnsTests
{
    [Fact]
    public void AdbUsbBridge_ParsesAdbDevicesLongOutputCorrectly()
    {
        const string sampleOutput = """
            * daemon not running; starting now at tcp:5037
            * daemon started successfully
            List of devices attached
            38291FDH20004A         device product:shiba model:Pixel_8 device:shiba transport_id:4
            emulator-5554          unauthorized transport_id:5
            R5CR10ABCDE            offline product:o1q model:SM_G991U transport_id:6
            """;

        var devices = AdbUsbBridge.ParseAdbDevicesOutput(sampleOutput);

        Assert.Equal(3, devices.Count);

        Assert.Equal("38291FDH20004A", devices[0].Serial);
        Assert.Equal("device", devices[0].State);
        Assert.True(devices[0].IsReady);
        Assert.Equal("Pixel_8", devices[0].Model);
        Assert.Equal("Pixel 8", devices[0].DisplayName);
        Assert.Equal("shiba", devices[0].Product);
        Assert.Equal("4", devices[0].TransportId);

        Assert.Equal("emulator-5554", devices[1].Serial);
        Assert.False(devices[1].IsReady);
        Assert.Equal("emulator-5554", devices[1].DisplayName);

        Assert.Equal("R5CR10ABCDE", devices[2].Serial);
        Assert.False(devices[2].IsReady);
        Assert.Equal("SM G991U", devices[2].DisplayName);
    }

    [Fact]
    public async Task AdbUsbBridge_ForwardsPortCompletesUsbHelloAndRemovesForwardOnDispose()
    {
        using var mockAndroidServer = new TcpListener(IPAddress.Loopback, 0);
        mockAndroidServer.Start();
        var port = ((IPEndPoint)mockAndroidServer.LocalEndpoint).Port;

        var runner = new FakeProcessRunner();
        await using var bridge = new AdbUsbBridge(
            processRunner: runner,
            adbExecutablePath: "adb",
            localPort: port,
            remotePort: port,
            desktopName: "DESKTOP-TEST");

        var device = new AdbDeviceInfo("38291FDH20004A", "device", "Pixel_8", "shiba", "4");

        // Simulate Android TCP server on 127.0.0.1:<port>
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await mockAndroidServer.AcceptTcpClientAsync();
            await using var stream = accepted.GetStream();

            using var helloPacket = await PacketFramer.ReadPacketAsync(stream);
            Assert.NotNull(helloPacket);
            Assert.Equal(PacketType.ControlJson, helloPacket!.Header.Type);

            var hello = Assert.IsType<HelloMessage>(ControlMessageCodec.Deserialize(helloPacket.Payload.Span));
            Assert.Equal("USB", hello.Transport);
            Assert.Null(hello.AuthToken);
            Assert.Equal("DESKTOP-TEST", hello.DeviceName);

            await ControlMessageCodec.WriteControlAsync(stream, new HelloAckMessage("READY"));
            await stream.FlushAsync();
        });

        await using (var session = await bridge.ConnectAsync(device))
        {
            Assert.Equal("38291FDH20004A", session.DeviceSerial);
            Assert.Equal("Pixel 8", session.DeviceName);
            Assert.Equal(port, session.LocalPort);
        }

        await serverTask;

        Assert.Equal(2, runner.RecordedCommands.Count);
        Assert.Equal($"-s 38291FDH20004A forward tcp:{port} tcp:{port}", runner.RecordedCommands[0]);
        Assert.Equal($"-s 38291FDH20004A forward --remove tcp:{port}", runner.RecordedCommands[1]);
    }

    [Fact]
    public void MdnsBroadcaster_BuildsExpectedProtocolServiceProfileAndTxtRecords()
    {
        const string fullFp = "0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef";

        var txt = MdnsBroadcaster.BuildTxtRecords("STUDIO-PC", fullFp);
        Assert.Equal("STUDIO-PC", txt["host"]);
        Assert.Equal("1", txt["ver"]);
        Assert.Equal("0123456789abcdef", txt["fp"]);

        var profile = MdnsBroadcaster.CreateServiceProfile("STUDIO-PC", fullFp, ProtocolConstants.WirelessPort);
        Assert.Equal("STUDIO-PC._androidvidstream._tcp.local", profile.FullyQualifiedName.ToString());

        var srv = Assert.Single(profile.Resources.OfType<SRVRecord>());
        Assert.Equal((ushort)ProtocolConstants.WirelessPort, srv.Port);

        var txtRecord = Assert.Single(profile.Resources.OfType<TXTRecord>());
        Assert.Contains("host=STUDIO-PC", txtRecord.Strings);
        Assert.Contains("ver=1", txtRecord.Strings);
        Assert.Contains("fp=0123456789abcdef", txtRecord.Strings);
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public List<string> RecordedCommands { get; } = [];

        public Task<ProcessExecutionResult> RunAsync(
            string fileName,
            string arguments,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            RecordedCommands.Add(arguments);
            return Task.FromResult(new ProcessExecutionResult(0, string.Empty, string.Empty));
        }
    }
}
