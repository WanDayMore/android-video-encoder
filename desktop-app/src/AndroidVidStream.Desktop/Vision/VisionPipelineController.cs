using System.Diagnostics;
using AndroidVidStream.Desktop.Media;

namespace AndroidVidStream.Desktop.Vision;

public sealed record VisionStatusSnapshot(
    bool IsReady,
    bool IsInitializing,
    int FaceCount,
    int HandCount,
    int InferenceMs,
    string StatusText);

/// <summary>
/// Asynchronous single-slot latest-frame Computer Vision worker.
/// Never blocks the live decode/render loop: when enabled, accepts a lightweight frame copy
/// only when idle and publishes the latest detected Faces & Hands atomically for zero-latency compositing.
/// </summary>
public sealed class VisionPipelineController : IDisposable
{
    private readonly ModelDownloadManager _modelManager;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private IObjectDetector? _faceDetector;
    private IObjectDetector? _handDetector;
    private VisionSettings _settings = new();
    private IReadOnlyList<DetectedObject> _latestDetections = Array.Empty<DetectedObject>();
    private int _inferenceInFlight;
    private bool _initializing;
    private bool _disposed;

    public event Action<VisionStatusSnapshot>? StatusChanged;

    public VisionSettings Settings => Volatile.Read(ref _settings);
    public IReadOnlyList<DetectedObject> LatestDetections => Volatile.Read(ref _latestDetections);

    public VisionPipelineController(
        ModelDownloadManager? modelManager = null,
        IObjectDetector? faceDetector = null,
        IObjectDetector? handDetector = null)
    {
        _modelManager = modelManager ?? new ModelDownloadManager();
        _faceDetector = faceDetector;
        _handDetector = handDetector;
    }

    public void UpdateSettings(VisionSettings settings)
    {
        Volatile.Write(ref _settings, settings);

        if (!settings.Enabled)
        {
            Volatile.Write(ref _latestDetections, Array.Empty<DetectedObject>());
            StatusChanged?.Invoke(new VisionStatusSnapshot(
                IsReady: _faceDetector is not null || _handDetector is not null,
                IsInitializing: false,
                FaceCount: 0,
                HandCount: 0,
                InferenceMs: 0,
                StatusText: "CV Overlay Off"));
            return;
        }

        if (_faceDetector is null || _handDetector is null)
        {
            _ = EnsureModelsLoadedAsync();
        }
    }

    public async Task EnsureModelsLoadedAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || (_faceDetector is not null && _handDetector is not null))
            {
                return;
            }

            _initializing = true;
            StatusChanged?.Invoke(new VisionStatusSnapshot(
                IsReady: false,
                IsInitializing: true,
                FaceCount: 0,
                HandCount: 0,
                InferenceMs: 0,
                StatusText: "Loading ONNX Face & Hand models..."));

            if (_faceDetector is null)
            {
                var yunetPath = await _modelManager.EnsureYuNetModelAsync(ct).ConfigureAwait(false);
                _faceDetector = new YuNetFaceDetector(yunetPath);
            }

            if (_handDetector is null)
            {
                var palmPath = await _modelManager.EnsurePalmModelAsync(ct).ConfigureAwait(false);
                _handDetector = new MediaPipeHandDetector(palmPath);
            }

            _initializing = false;
            StatusChanged?.Invoke(new VisionStatusSnapshot(
                IsReady: true,
                IsInitializing: false,
                FaceCount: 0,
                HandCount: 0,
                InferenceMs: 0,
                StatusText: "CV Ready (Face + Hand ONNX)"));
        }
        catch (Exception ex)
        {
            _initializing = false;
            StatusChanged?.Invoke(new VisionStatusSnapshot(
                IsReady: false,
                IsInitializing: false,
                FaceCount: 0,
                HandCount: 0,
                InferenceMs: 0,
                StatusText: $"CV init failed: {ex.Message}"));
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// Non-blocking submission of a decoded frame for asynchronous CV detection.
    /// Returns immediately if CV is disabled, still loading, or an inference pass is already running.
    /// </summary>
    public void TrySubmitFrame(PooledVideoFrame source)
    {
        var settings = Settings;
        if (_disposed || !settings.Enabled || _initializing)
        {
            return;
        }

        if ((!settings.DetectFaces || _faceDetector is null) &&
            (!settings.DetectHands || _handDetector is null))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _inferenceInFlight, 1, 0) != 0)
        {
            return;
        }

        // Clone frame into a pooled buffer for the background worker so the caller can dispose/render immediately.
        var clone = PooledVideoFrame.Rent(source.Width, source.Height, source.TimestampMs);
        source.BgraData.Span.CopyTo(clone.WritableBgraSpan);

        _ = Task.Run(() =>
        {
            try
            {
                RunSingleInferencePass(clone, settings);
            }
            catch
            {
                // Keep live video running cleanly on transient inference errors.
            }
            finally
            {
                clone.Dispose();
                Interlocked.Exchange(ref _inferenceInFlight, 0);
            }
        });
    }

    private void RunSingleInferencePass(PooledVideoFrame frame, VisionSettings settings)
    {
        var startTicks = Stopwatch.GetTimestamp();
        var merged = new List<DetectedObject>(8);
        var faceCount = 0;
        var handCount = 0;

        if (settings.DetectFaces && _faceDetector is not null)
        {
            var faces = _faceDetector.Detect(frame, settings.ConfidenceThreshold);
            faceCount = faces.Count;
            merged.AddRange(faces);
        }

        if (settings.DetectHands && _handDetector is not null)
        {
            var hands = _handDetector.Detect(frame, settings.ConfidenceThreshold);
            handCount = hands.Count;
            merged.AddRange(hands);
        }

        var elapsedMs = (int)Math.Round((Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);

        if (Settings.Enabled)
        {
            Volatile.Write(ref _latestDetections, merged);
            StatusChanged?.Invoke(new VisionStatusSnapshot(
                IsReady: true,
                IsInitializing: false,
                FaceCount: faceCount,
                HandCount: handCount,
                InferenceMs: elapsedMs,
                StatusText: $"{faceCount} face · {handCount} hand · {elapsedMs}ms CV"));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Volatile.Write(ref _latestDetections, Array.Empty<DetectedObject>());
        _faceDetector?.Dispose();
        _handDetector?.Dispose();
        _faceDetector = null;
        _handDetector = null;
        _initLock.Dispose();
    }
}
