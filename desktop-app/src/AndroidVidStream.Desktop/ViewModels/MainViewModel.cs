using System.Collections.ObjectModel;
using System.IO;
using AndroidVidStream.Desktop.Networking;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Services;
using AndroidVidStream.Desktop.Vision;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidVidStream.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IDesktopSessionManager _sessionManager;
    private readonly Action<Action> _dispatchToUi;

    public ObservableCollection<AdbDeviceInfo> UsbDevices { get; } = [];

    public IReadOnlyList<string> LensOptions { get; } = ["BACK", "FRONT"];
    public IReadOnlyList<string> ResolutionOptions { get; } = ["720p", "1080p"];
    public IReadOnlyList<int> FpsOptions { get; } = [30, 60];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWirelessMode))]
    [NotifyPropertyChangedFor(nameof(IsUsbMode))]
    [NotifyPropertyChangedFor(nameof(TransportBadge))]
    private TransportMode _selectedMode = TransportMode.Wireless;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    [NotifyPropertyChangedFor(nameof(IsStreaming))]
    [NotifyPropertyChangedFor(nameof(ShowStandbySlate))]
    [NotifyPropertyChangedFor(nameof(PrimaryActionLabel))]
    [NotifyPropertyChangedFor(nameof(VirtualCamStatus))]
    [NotifyPropertyChangedFor(nameof(TelemetryPillText))]
    private SessionState _state = SessionState.Disconnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedPin))]
    private string _pairingPin = "------";

    [ObservableProperty]
    private string? _connectedDeviceName;

    [ObservableProperty]
    private AdbDeviceInfo? _selectedUsbDevice;

    [ObservableProperty]
    private string _selectedLens = "BACK";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryPillText))]
    private string _selectedResolution = "720p";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryPillText))]
    private int _selectedFps = 30;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BitrateLabel))]
    private double _bitrateMbps = 3.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RotationLabel))]
    private int _rotationDegrees;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MirrorLabel))]
    private bool _isMirrored;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryPillText))]
    private int _latencyMs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryPillText))]
    private double _liveFps;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryPillText))]
    private string? _decodedResolution;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TelemetryPillText))]
    private int _decodeMs;

    private int _decodedFrameCounter;
    private double _accumulatedDecodeMs;
    private long _lastFpsSampleTicks = Environment.TickCount64;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorBannerMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingButtonLabel))]
    [NotifyPropertyChangedFor(nameof(RecordingBadgeText))]
    private bool _isRecording;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingBadgeText))]
    private string _recordingElapsedText = "00:00";

    [ObservableProperty]
    private string _recordingDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "AndroidVidStream");

    [ObservableProperty]
    private string? _lastSavedRecordingText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrustedDevices))]
    [NotifyPropertyChangedFor(nameof(TrustedDevicesSummary))]
    private string? _trustedDeviceNameList;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CvToggleLabel))]
    private bool _isCvEnabled;

    [ObservableProperty]
    private bool _detectFaces = true;

    [ObservableProperty]
    private bool _detectHands = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CvConfidenceLabel))]
    private double _cvConfidenceThreshold = 0.55;

    [ObservableProperty]
    private string _cvStatusText = "CV Overlay Off";

    public Func<string, int, int, int, int, string?>? OnStartRecordingRequested { get; set; }
    public Func<string?>? OnStopRecordingRequested { get; set; }
    public Func<string?>? OnBrowseRecordingFolderRequested { get; set; }
    public Action<VisionSettings>? OnVisionSettingsChanged { get; set; }

    public bool IsWirelessMode => SelectedMode == TransportMode.Wireless;
    public bool IsUsbMode => SelectedMode == TransportMode.Usb;
    public bool IsConnected => State is SessionState.Ready or SessionState.Streaming;
    public bool IsStreaming => State == SessionState.Streaming;
    public bool ShowStandbySlate => !IsStreaming;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBannerMessage);
    public bool HasTrustedDevices => !string.IsNullOrWhiteSpace(TrustedDeviceNameList);
    public string TrustedDevicesSummary => HasTrustedDevices
        ? $"Trusted: {TrustedDeviceNameList} (auto-connects without PIN)"
        : "No trusted phone paired yet";

    public string RecordingButtonLabel => IsRecording ? "Stop Recording" : "Start Recording (.mp4)";
    public string RecordingBadgeText => IsRecording ? $"REC {RecordingElapsedText}" : string.Empty;
    public string CvToggleLabel => IsCvEnabled ? "CV Graphics: ON" : "CV Graphics: OFF";
    public string CvConfidenceLabel => $"{(int)Math.Round(CvConfidenceThreshold * 100)}%";

    public string PrimaryActionLabel => IsStreaming ? "Stop Camera" : "Start Camera";
    public string TransportBadge => SelectedMode == TransportMode.Wireless ? "TLS 1.3" : "USB";
    public string VirtualCamStatus => State switch
    {
        SessionState.Streaming => "Active in Apps",
        SessionState.Reconnecting => "Reconnecting Slate",
        _ => "Standby Slate",
    };
    public string BitrateLabel => $"{BitrateMbps:0.0} Mbps";
    public string RotationLabel => $"Rotate ({RotationDegrees}°)";
    public string MirrorLabel => IsMirrored ? "Mirror: ON" : "Mirror: OFF";

    public string FormattedPin => PairingPin.Length == 6
        ? $"{PairingPin[..3]} {PairingPin[3..]}"
        : PairingPin;

    public string TelemetryPillText => State switch
    {
        SessionState.Streaming => $"LIVE • {DecodedResolution ?? SelectedResolution} {(LiveFps > 0 ? $"{LiveFps:0}fps" : $"{SelectedFps}fps")} • {LatencyMs}ms net • {DecodeMs}ms dec",
        SessionState.Ready => $"READY • {ConnectedDeviceName ?? "Android"}",
        SessionState.Reconnecting => "RECONNECTING • Fallback Slate",
        SessionState.WaitingForPair => "WAITING • Pair via PIN",
        _ => "IDLE • Disconnected",
    };

    public void RecordDecodedFrame(int width, int height, double decodeElapsedMs = 0)
    {
        _decodedFrameCounter++;
        _accumulatedDecodeMs += decodeElapsedMs;
        var now = Environment.TickCount64;
        var elapsedMs = now - _lastFpsSampleTicks;
        if (elapsedMs >= 1000)
        {
            var count = Math.Max(_decodedFrameCounter, 1);
            var fps = count * 1000.0 / elapsedMs;
            var avgDecMs = (int)Math.Round(_accumulatedDecodeMs / count);
            _decodedFrameCounter = 0;
            _accumulatedDecodeMs = 0;
            _lastFpsSampleTicks = now;
            var resText = $"{width}x{height}";
            _dispatchToUi(() =>
            {
                LiveFps = fps;
                DecodedResolution = resText;
                DecodeMs = avgDecMs;
            });
        }
    }

    public MainViewModel(IDesktopSessionManager sessionManager, Action<Action>? dispatchToUi = null)
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _dispatchToUi = dispatchToUi ?? (action => action());

        _sessionManager.StatusChanged += OnSessionStatusChanged;
        _sessionManager.TelemetryReceived += OnTelemetryReceived;
        _sessionManager.ErrorOccurred += OnErrorOccurred;
    }

    public Task InitializeAsync() => SelectWirelessModeAsync();

    [RelayCommand]
    private async Task SelectWirelessModeAsync()
    {
        ErrorBannerMessage = null;
        try
        {
            SelectedMode = TransportMode.Wireless;
            await _sessionManager.SwitchModeAsync(TransportMode.Wireless);
            if (!string.IsNullOrWhiteSpace(_sessionManager.ActivePin))
            {
                PairingPin = _sessionManager.ActivePin;
            }
        }
        catch (Exception ex)
        {
            ErrorBannerMessage = $"Failed to start Wireless host: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SelectUsbModeAsync()
    {
        ErrorBannerMessage = null;
        try
        {
            SelectedMode = TransportMode.Usb;
            await _sessionManager.SwitchModeAsync(TransportMode.Usb);
            await RefreshUsbDevicesAsync();
        }
        catch (Exception ex)
        {
            ErrorBannerMessage = $"Failed to switch to USB mode: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RegeneratePin()
    {
        ErrorBannerMessage = null;
        PairingPin = _sessionManager.RegeneratePin();
    }

    [RelayCommand]
    private async Task RefreshUsbDevicesAsync()
    {
        ErrorBannerMessage = null;
        try
        {
            var devices = await _sessionManager.RefreshUsbDevicesAsync();
            UsbDevices.Clear();
            foreach (var d in devices)
            {
                UsbDevices.Add(d);
            }

            SelectedUsbDevice = UsbDevices.FirstOrDefault(d => d.IsReady) ?? UsbDevices.FirstOrDefault();
        }
        catch (Exception ex)
        {
            ErrorBannerMessage = $"ADB scan failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ConnectSelectedUsbDeviceAsync()
    {
        if (SelectedUsbDevice is null)
        {
            ErrorBannerMessage = "Select a connected Android device first.";
            return;
        }

        ErrorBannerMessage = null;
        try
        {
            await _sessionManager.ConnectUsbAsync(SelectedUsbDevice);
        }
        catch (Exception ex)
        {
            ErrorBannerMessage = $"USB connection failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleStreamAsync()
    {
        ErrorBannerMessage = null;
        try
        {
            if (IsStreaming)
            {
                await _sessionManager.StopStreamAsync();
            }
            else
            {
                await _sessionManager.StartStreamAsync(BuildCurrentStreamConfig());
            }
        }
        catch (Exception ex)
        {
            ErrorBannerMessage = $"Camera command failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ApplyCameraSettingsAsync()
    {
        if (!IsStreaming)
        {
            return;
        }

        ErrorBannerMessage = null;
        try
        {
            await _sessionManager.SwitchCameraAsync(SelectedLens);
            await _sessionManager.UpdateStreamConfigAsync(BuildCurrentStreamConfig());
        }
        catch (Exception ex)
        {
            ErrorBannerMessage = $"Failed to update camera settings: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Rotate90()
    {
        RotationDegrees = (RotationDegrees + 90) % 360;
    }

    [RelayCommand]
    private void ToggleMirror()
    {
        IsMirrored = !IsMirrored;
    }

    [RelayCommand]
    private void DismissError()
    {
        ErrorBannerMessage = null;
    }

    [RelayCommand]
    private async Task ForgetTrustedDevicesAsync()
    {
        ErrorBannerMessage = null;
        try
        {
            await _sessionManager.ForgetTrustedDevicesAsync();
            TrustedDeviceNameList = null;
            if (!string.IsNullOrWhiteSpace(_sessionManager.ActivePin))
            {
                PairingPin = _sessionManager.ActivePin;
            }
        }
        catch (Exception ex)
        {
            ErrorBannerMessage = $"Failed to clear trusted devices: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleRecording()
    {
        ErrorBannerMessage = null;
        try
        {
            if (IsRecording)
            {
                StopRecordingIfActive();
                return;
            }

            if (!IsStreaming)
            {
                ErrorBannerMessage = "Start the camera before recording footage.";
                return;
            }

            var cfg = BuildCurrentStreamConfig();
            var startedPath = OnStartRecordingRequested?.Invoke(
                RecordingDirectory,
                cfg.Width,
                cfg.Height,
                cfg.Fps,
                Math.Max(cfg.BitrateBps, 4_000_000));

            if (!string.IsNullOrWhiteSpace(startedPath))
            {
                IsRecording = true;
                RecordingElapsedText = "00:00";
                LastSavedRecordingText = $"Recording to {Path.GetFileName(startedPath)}...";
            }
        }
        catch (Exception ex)
        {
            IsRecording = false;
            ErrorBannerMessage = $"Recording failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleCvOverlay()
    {
        IsCvEnabled = !IsCvEnabled;
    }

    partial void OnIsCvEnabledChanged(bool value) => PushVisionSettings();
    partial void OnDetectFacesChanged(bool value) => PushVisionSettings();
    partial void OnDetectHandsChanged(bool value) => PushVisionSettings();
    partial void OnCvConfidenceThresholdChanged(double value) => PushVisionSettings();

    private void PushVisionSettings()
    {
        OnVisionSettingsChanged?.Invoke(new VisionSettings(
            Enabled: IsCvEnabled,
            DetectFaces: DetectFaces,
            DetectHands: DetectHands,
            ConfidenceThreshold: (float)Math.Clamp(CvConfidenceThreshold, 0.25, 0.95)));
    }

    public void UpdateVisionStatus(VisionStatusSnapshot snapshot)
    {
        _dispatchToUi(() => CvStatusText = snapshot.StatusText);
    }

    [RelayCommand]
    private void BrowseRecordingFolder()
    {
        var picked = OnBrowseRecordingFolderRequested?.Invoke();
        if (!string.IsNullOrWhiteSpace(picked))
        {
            RecordingDirectory = picked;
        }
    }

    public void StopRecordingIfActive()
    {
        if (!IsRecording) return;
        IsRecording = false;
        var savedPath = OnStopRecordingRequested?.Invoke();
        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            LastSavedRecordingText = $"Saved: {Path.GetFileName(savedPath)}";
        }
    }

    public void UpdateRecordingElapsed(TimeSpan elapsed)
    {
        var formatted = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        _dispatchToUi(() => RecordingElapsedText = formatted);
    }

    public async Task ShutdownAsync()
    {
        StopRecordingIfActive();
        if (IsStreaming)
        {
            try
            {
                await _sessionManager.StopStreamAsync();
            }
            catch
            {
                // Best-effort stop on app exit.
            }
        }

        await _sessionManager.DisposeAsync();
    }

    public StreamConfig BuildCurrentStreamConfig()
    {
        var (width, height) = SelectedResolution == "1080p" ? (1920, 1080) : (1280, 720);
        var bitrateBps = (int)Math.Round(BitrateMbps * 1_000_000);
        return new StreamConfig(SelectedLens, width, height, SelectedFps, bitrateBps);
    }

    private void OnSessionStatusChanged(SessionStatusSnapshot snapshot)
    {
        _dispatchToUi(() =>
        {
            SelectedMode = snapshot.Mode;
            State = snapshot.State;
            ConnectedDeviceName = snapshot.ConnectedDeviceName;
            LatencyMs = snapshot.LatencyMs;
            if (!string.IsNullOrWhiteSpace(snapshot.ActivePin))
            {
                PairingPin = snapshot.ActivePin;
            }

            if (snapshot.TrustedDeviceNames is not null)
            {
                TrustedDeviceNameList = snapshot.TrustedDeviceNames.Count > 0
                    ? string.Join(", ", snapshot.TrustedDeviceNames)
                    : null;
            }

            if (snapshot.State != SessionState.Streaming && IsRecording)
            {
                StopRecordingIfActive();
            }
        });
    }

    private void OnTelemetryReceived(TelemetryMessage telemetry)
    {
        _dispatchToUi(() =>
        {
            LiveFps = telemetry.Fps;
        });
    }

    private void OnErrorOccurred(string message)
    {
        _dispatchToUi(() =>
        {
            ErrorBannerMessage = message;
        });
    }
}
