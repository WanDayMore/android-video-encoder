using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AndroidVidStream.Desktop.Media;
using AndroidVidStream.Desktop.Protocol;
using AndroidVidStream.Desktop.Services;
using AndroidVidStream.Desktop.ViewModels;
using AndroidVidStream.Desktop.Vision;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace AndroidVidStream.Desktop;

public partial class MainWindow : Window
{
    private readonly DesktopSessionManager _sessionManager;
    private readonly MainViewModel _viewModel;
    private readonly IVideoDecoder _videoDecoder;
    private readonly VirtualCameraController _virtualCamera;
    private readonly IVideoRecorder _videoRecorder;
    private readonly VisionPipelineController _visionPipeline;
    private readonly Forms.NotifyIcon _trayIcon;

    // Decoupled bounded decode queue so TCP socket reads never block on decoding or WPF UI rendering.
    // Capacity 12 absorbs normal Wi-Fi bursts without dropping H.264 reference P-frames; if a drop ever
    // occurs under extreme stall, _awaitingKeyframe suppresses broken P-frames until the next IDR.
    private readonly Channel<PooledPacket> _decodeQueue = Channel.CreateBounded<PooledPacket>(
        new BoundedChannelOptions(12)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly CancellationTokenSource _decodeCts = new();
    private readonly Task _decodeWorkerTask;
    private volatile bool _awaitingKeyframe;

    // Single-slot conflating preview frame so WPF renders only the freshest frame via BeginInvoke.
    private PooledVideoFrame? _pendingPreviewFrame;
    private int _previewRenderQueued;
    private WriteableBitmap? _previewBitmap;
    private bool _isExplicitExit;

    public MainWindow()
    {
        InitializeComponent();

        _sessionManager = new DesktopSessionManager();
        _viewModel = new MainViewModel(_sessionManager, action => Dispatcher.BeginInvoke(action));
        _videoDecoder = new MediaFoundationH264Decoder();
        _virtualCamera = new VirtualCameraController();
        _videoRecorder = new MediaFoundationMp4Recorder();
        _visionPipeline = new VisionPipelineController();
        DataContext = _viewModel;

        _visionPipeline.StatusChanged += snapshot => _viewModel.UpdateVisionStatus(snapshot);
        _viewModel.OnVisionSettingsChanged = settings => _visionPipeline.UpdateSettings(settings);

        _viewModel.OnStartRecordingRequested = (dir, w, h, fps, bitrate) =>
        {
            var path = MediaFoundationMp4Recorder.BuildDefaultOutputPath(dir);
            _videoRecorder.Start(path, w, h, fps, bitrate);
            return path;
        };
        _viewModel.OnStopRecordingRequested = () => _videoRecorder.Stop();
        _viewModel.OnBrowseRecordingFolderRequested = () =>
        {
            using var dialog = new Forms.FolderBrowserDialog
            {
                Description = "Select folder for Desktop MP4 recordings",
                SelectedPath = _viewModel.RecordingDirectory,
                UseDescriptionForTitle = true,
            };
            return dialog.ShowDialog() == Forms.DialogResult.OK ? dialog.SelectedPath : null;
        };

        _sessionManager.VideoPacketReceived += OnVideoPacketReceived;
        _sessionManager.StatusChanged += OnSessionStatusChanged;
        _decodeWorkerTask = Task.Run(() => DecodeWorkerLoopAsync(_decodeCts.Token));

        _trayIcon = CreateTrayIcon();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _virtualCamera.Start();
        }
        catch (Exception ex)
        {
            _viewModel.ErrorBannerMessage = $"Virtual camera unavailable: {ex.Message}";
        }

        await _viewModel.InitializeAsync();
    }

    private void OnSessionStatusChanged(SessionStatusSnapshot snapshot)
    {
        var vcamMode = snapshot.State switch
        {
            SessionState.Streaming => VirtualCameraMode.Live,
            SessionState.Reconnecting => VirtualCameraMode.Reconnecting,
            _ => VirtualCameraMode.Standby,
        };

        _virtualCamera.SetMode(vcamMode);
    }

    /// <summary>
    /// Runs on the socket receive thread: enqueues packets non-blockingly while preserving
    /// H.264 reference-frame integrity. Never drops a single P-frame without gating until the next IDR.
    /// </summary>
    private void OnVideoPacketReceived(PooledPacket packet)
    {
        var isConfig = packet.Header.Type == PacketType.VideoConfig;
        var isKeyframe = packet.Header.Flags.HasFlag(PacketFlags.Keyframe);

        if (isConfig)
        {
            if (!_decodeQueue.Writer.TryWrite(packet))
            {
                if (_decodeQueue.Reader.TryRead(out var evicted))
                {
                    evicted.Dispose();
                }

                if (!_decodeQueue.Writer.TryWrite(packet))
                {
                    packet.Dispose();
                }
            }

            return;
        }

        if (isKeyframe)
        {
            _awaitingKeyframe = false;
            if (!_decodeQueue.Writer.TryWrite(packet))
            {
                // Flush stale backlog so the fresh IDR decodes cleanly immediately.
                while (_decodeQueue.Reader.TryRead(out var stale))
                {
                    stale.Dispose();
                }

                if (!_decodeQueue.Writer.TryWrite(packet))
                {
                    packet.Dispose();
                }
            }

            return;
        }

        // Non-keyframe P-frame: never feed into H.264 decoder if a prior reference frame was dropped.
        if (_awaitingKeyframe)
        {
            packet.Dispose();
            return;
        }

        if (!_decodeQueue.Writer.TryWrite(packet))
        {
            _awaitingKeyframe = true;
            packet.Dispose();
        }
    }

    private async Task DecodeWorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var packet in _decodeQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    ProcessVideoPacket(packet);
                }
                catch
                {
                    // Skip malformed frame without tearing down the decode worker.
                }
                finally
                {
                    packet.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }
        finally
        {
            while (_decodeQueue.Reader.TryRead(out var leftover))
            {
                leftover.Dispose();
            }
        }
    }

    private void ProcessVideoPacket(PooledPacket packet)
    {
        if (packet.Header.Type == PacketType.VideoConfig)
        {
            _videoDecoder.SetCodecConfig(packet.Payload.Span);
            return;
        }

        var startTicks = Stopwatch.GetTimestamp();
        var isKeyframe = packet.Header.Flags.HasFlag(PacketFlags.Keyframe);
        var sensorDegrees = (int)packet.Header.Orientation * 90;
        var totalRotation = (sensorDegrees + _viewModel.RotationDegrees) % 360;
        var mirror = _viewModel.IsMirrored;
        var needsTransform = FrameTransformPipeline.NeedsTransform(totalRotation, mirror);
        var cvEnabled = _visionPipeline.Settings.Enabled;

        // Fast path: when neither rotation/mirror nor CV overlay is active, push decoded NV12 directly
        // to Virtual Camera & dedicated MTA MP4 recorder without waiting for BGRA32 compositing.
        PooledVideoFrame? decoded = _videoDecoder.DecodeAccessUnit(
            packet.Payload.Span,
            packet.Header.TimestampMs,
            isKeyframe,
            onRawNv12: (needsTransform || cvEnabled)
                ? null
                : (nv12, w, h, yStride, uvOffset) =>
                {
                    _virtualCamera.PushLiveNv12Frame(nv12, w, h, yStride, uvOffset);
                    if (_videoRecorder.IsRecording)
                    {
                        _videoRecorder.WriteNv12Frame(nv12, w, h, yStride, uvOffset);
                        _viewModel.UpdateRecordingElapsed(_videoRecorder.Elapsed);
                    }
                });

        if (decoded is null)
        {
            return;
        }

        var decodeMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
        PooledVideoFrame outputFrame;

        if (needsTransform)
        {
            outputFrame = FrameTransformPipeline.TransformBgra32(decoded, totalRotation, mirror);
            decoded.Dispose();
        }
        else
        {
            outputFrame = decoded;
        }

        if (cvEnabled)
        {
            // Submit frame asynchronously for Face/Hand ONNX inference and composite latest detections
            _visionPipeline.TrySubmitFrame(outputFrame);
            var detections = _visionPipeline.LatestDetections;
            if (detections.Count > 0)
            {
                OverlayRenderer.DrawDetections(outputFrame, detections);
            }
        }

        if (needsTransform || cvEnabled)
        {
            _virtualCamera.PushLiveFrame(outputFrame);
            if (_videoRecorder.IsRecording)
            {
                _videoRecorder.WriteBgraFrame(outputFrame);
                _viewModel.UpdateRecordingElapsed(_videoRecorder.Elapsed);
            }
        }

        _viewModel.RecordDecodedFrame(outputFrame.Width, outputFrame.Height, decodeMs);
        QueuePreviewFrame(outputFrame);
    }

    private void QueuePreviewFrame(PooledVideoFrame frame)
    {
        // Replace any unrendered previous preview frame so WPF always displays the latest live frame.
        var stale = Interlocked.Exchange(ref _pendingPreviewFrame, frame);
        stale?.Dispose();

        if (Interlocked.Exchange(ref _previewRenderQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, PresentPendingPreviewFrame);
        }
    }

    private void PresentPendingPreviewFrame()
    {
        Interlocked.Exchange(ref _previewRenderQueued, 0);
        var frame = Interlocked.Exchange(ref _pendingPreviewFrame, null);
        if (frame is null)
        {
            return;
        }

        try
        {
            var width = frame.Width;
            var height = frame.Height;
            if (_previewBitmap is null || _previewBitmap.PixelWidth != width || _previewBitmap.PixelHeight != height)
            {
                _previewBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                PreviewImage.Source = _previewBitmap;
            }

            _previewBitmap.Lock();
            try
            {
                unsafe
                {
                    frame.BgraData.Span.CopyTo(new Span<byte>(_previewBitmap.BackBuffer.ToPointer(), frame.ByteLength));
                }

                _previewBitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
            }
            finally
            {
                _previewBitmap.Unlock();
            }
        }
        finally
        {
            frame.Dispose();
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_isExplicitExit && _viewModel.IsStreaming)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(
                2000,
                "AndroidVidStream",
                "Streaming continues in the background. Right-click the tray icon to stop or exit.",
                Forms.ToolTipIcon.Info);
            return;
        }

        _sessionManager.VideoPacketReceived -= OnVideoPacketReceived;
        _sessionManager.StatusChanged -= OnSessionStatusChanged;
        _decodeQueue.Writer.TryComplete();
        await _decodeCts.CancelAsync();
        try
        {
            await _decodeWorkerTask.WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Ignore shutdown wait timeout.
        }

        Interlocked.Exchange(ref _pendingPreviewFrame, null)?.Dispose();
        _decodeCts.Dispose();

        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        await _viewModel.ShutdownAsync();
        _visionPipeline.Dispose();
        _videoRecorder.Dispose();
        _virtualCamera.Dispose();
        _videoDecoder.Dispose();
        base.OnClosing(e);
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open AndroidVidStream", null, (_, _) => RestoreWindow());
        menu.Items.Add("Stop Camera", null, async (_, _) =>
        {
            if (_viewModel.IsStreaming)
            {
                await _viewModel.ToggleStreamCommand.ExecuteAsync(null);
            }
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) =>
        {
            _isExplicitExit = true;
            Dispatcher.Invoke(Close);
        });

        var icon = new Forms.NotifyIcon
        {
            Icon = Drawing.SystemIcons.Application,
            Text = "AndroidVidStream",
            ContextMenuStrip = menu,
            Visible = true,
        };

        icon.DoubleClick += (_, _) => RestoreWindow();
        return icon;
    }

    private void RestoreWindow()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
    }
}
