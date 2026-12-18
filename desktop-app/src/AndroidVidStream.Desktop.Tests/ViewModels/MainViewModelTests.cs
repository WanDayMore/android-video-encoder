using AndroidVidStream.Desktop.Networking;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Services;
using AndroidVidStream.Desktop.ViewModels;

namespace AndroidVidStream.Desktop.Tests.ViewModels;

public sealed class MainViewModelTests
{
    [Fact]
    public async Task MainViewModel_ModeSwitchingAndPinRegeneration_UpdatesStateCleanly()
    {
        var fake = new FakeSessionManager();
        var vm = new MainViewModel(fake);

        await vm.InitializeAsync();
        Assert.Equal(TransportMode.Wireless, vm.SelectedMode);
        Assert.True(vm.IsWirelessMode);
        Assert.Equal("TLS 1.3", vm.TransportBadge);
        Assert.Equal("123 456", vm.FormattedPin);

        vm.RegeneratePinCommand.Execute(null);
        Assert.Equal("654 321", vm.FormattedPin);

        await vm.SelectUsbModeCommand.ExecuteAsync(null);
        Assert.Equal(TransportMode.Usb, vm.SelectedMode);
        Assert.True(vm.IsUsbMode);
        Assert.Equal("USB", vm.TransportBadge);
        Assert.Single(vm.UsbDevices);
        Assert.Equal("Pixel 8", vm.SelectedUsbDevice?.DisplayName);
    }

    [Fact]
    public async Task MainViewModel_StreamLifecycleAndCameraSettings_DispatchesCommands()
    {
        var fake = new FakeSessionManager();
        var vm = new MainViewModel(fake);

        fake.EmitStatus(TransportMode.Usb, SessionState.Ready, "Pixel 8", null, 12);
        Assert.True(vm.IsConnected);
        Assert.Equal("Start Camera", vm.PrimaryActionLabel);

        vm.SelectedLens = "FRONT";
        vm.SelectedResolution = "1080p";
        vm.SelectedFps = 60;
        vm.BitrateMbps = 4.5;

        await vm.ToggleStreamCommand.ExecuteAsync(null);
        Assert.NotNull(fake.LastStartConfig);
        Assert.Equal("FRONT", fake.LastStartConfig!.Lens);
        Assert.Equal(1920, fake.LastStartConfig.Width);
        Assert.Equal(1080, fake.LastStartConfig.Height);
        Assert.Equal(60, fake.LastStartConfig.Fps);
        Assert.Equal(4_500_000, fake.LastStartConfig.BitrateBps);
        Assert.True(vm.IsStreaming);
        Assert.Equal("Stop Camera", vm.PrimaryActionLabel);
        Assert.Equal("Active in Apps", vm.VirtualCamStatus);

        vm.SelectedLens = "BACK";
        await vm.ApplyCameraSettingsCommand.ExecuteAsync(null);
        Assert.Equal("BACK", fake.LastSwitchedLens);
        Assert.NotNull(fake.LastUpdatedConfig);

        // Tray exit teardown must stop stream before disposing session
        await vm.ShutdownAsync();
        Assert.True(fake.StopCalled);
        Assert.True(fake.Disposed);
    }

    [Fact]
    public void MainViewModel_RotationMirrorAndInlineErrors_WorkDeterministically()
    {
        var fake = new FakeSessionManager();
        var vm = new MainViewModel(fake);

        Assert.Equal(0, vm.RotationDegrees);
        vm.Rotate90Command.Execute(null);
        Assert.Equal(90, vm.RotationDegrees);
        vm.Rotate90Command.Execute(null);
        vm.Rotate90Command.Execute(null);
        vm.Rotate90Command.Execute(null);
        Assert.Equal(0, vm.RotationDegrees);

        Assert.False(vm.IsMirrored);
        vm.ToggleMirrorCommand.Execute(null);
        Assert.True(vm.IsMirrored);
        Assert.Equal("Mirror: ON", vm.MirrorLabel);

        fake.EmitError("ADB not found");
        Assert.True(vm.HasError);
        Assert.Equal("ADB not found", vm.ErrorBannerMessage);

        vm.DismissErrorCommand.Execute(null);
        Assert.False(vm.HasError);
    }

    private sealed class FakeSessionManager : IDesktopSessionManager
    {
        public TransportMode CurrentMode { get; private set; } = TransportMode.Wireless;
        public SessionState State { get; private set; } = SessionState.Disconnected;
        public string? ActivePin { get; private set; } = "123456";
        public string? ConnectedDeviceName { get; private set; }
        public IReadOnlyList<AndroidVidStream.Desktop.Security.TrustedDeviceRecord> GetTrustedDevices() => [];
        public Task ForgetTrustedDevicesAsync(CancellationToken ct = default) => Task.CompletedTask;

        public StreamConfig? LastStartConfig { get; private set; }
        public StreamConfig? LastUpdatedConfig { get; private set; }
        public string? LastSwitchedLens { get; private set; }
        public bool StopCalled { get; private set; }
        public bool Disposed { get; private set; }

        public event Action<SessionStatusSnapshot>? StatusChanged;
        public event Action<TelemetryMessage>? TelemetryReceived;
        public event Action<PooledPacket>? VideoPacketReceived;
        public event Action<string>? ErrorOccurred;

        public Task SwitchModeAsync(TransportMode mode, CancellationToken ct = default)
        {
            CurrentMode = mode;
            State = mode == TransportMode.Wireless ? SessionState.WaitingForPair : SessionState.Disconnected;
            EmitStatus(CurrentMode, State, ConnectedDeviceName, ActivePin, 0);
            return Task.CompletedTask;
        }

        public string RegeneratePin()
        {
            ActivePin = "654321";
            return ActivePin;
        }

        public Task<IReadOnlyList<AdbDeviceInfo>> RefreshUsbDevicesAsync(CancellationToken ct = default)
        {
            IReadOnlyList<AdbDeviceInfo> list = [new AdbDeviceInfo("SER1", "device", "Pixel_8", "shiba", "1")];
            return Task.FromResult(list);
        }

        public Task ConnectUsbAsync(AdbDeviceInfo device, CancellationToken ct = default)
        {
            ConnectedDeviceName = device.DisplayName;
            State = SessionState.Ready;
            EmitStatus(TransportMode.Usb, State, ConnectedDeviceName, null, 0);
            return Task.CompletedTask;
        }

        public Task StartStreamAsync(StreamConfig config, CancellationToken ct = default)
        {
            LastStartConfig = config;
            State = SessionState.Streaming;
            EmitStatus(CurrentMode, State, ConnectedDeviceName, ActivePin, 15);
            return Task.CompletedTask;
        }

        public Task StopStreamAsync(CancellationToken ct = default)
        {
            StopCalled = true;
            State = SessionState.Ready;
            EmitStatus(CurrentMode, State, ConnectedDeviceName, ActivePin, 0);
            return Task.CompletedTask;
        }

        public Task SwitchCameraAsync(string lens, CancellationToken ct = default)
        {
            LastSwitchedLens = lens;
            return Task.CompletedTask;
        }

        public Task UpdateStreamConfigAsync(StreamConfig config, CancellationToken ct = default)
        {
            LastUpdatedConfig = config;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken ct = default)
        {
            State = SessionState.Disconnected;
            ConnectedDeviceName = null;
            EmitStatus(CurrentMode, State, null, ActivePin, 0);
            return Task.CompletedTask;
        }

        public void EmitStatus(TransportMode mode, SessionState state, string? device, string? pin, int latencyMs)
        {
            CurrentMode = mode;
            State = state;
            ConnectedDeviceName = device;
            ActivePin = pin;
            StatusChanged?.Invoke(new SessionStatusSnapshot(mode, state, device, pin, latencyMs));
        }

        public void EmitError(string message) => ErrorOccurred?.Invoke(message);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _ = TelemetryReceived;
            _ = VideoPacketReceived;
            return ValueTask.CompletedTask;
        }
    }
}
