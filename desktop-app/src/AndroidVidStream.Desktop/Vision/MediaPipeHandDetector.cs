using AndroidVidStream.Desktop.Media;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AndroidVidStream.Desktop.Vision;

/// <summary>
/// OpenCV Zoo / MediaPipe BlazePalm ONNX hand detector (`palm_detection_mediapipe_2023feb.onnx`).
/// Auto-detects NHWC vs NCHW input layout, decodes 2016 SSD palm anchors, and expands each palm
/// box toward the fingers so the displayed "Hand" bounding box frames the full hand cleanly.
/// </summary>
public sealed class MediaPipeHandDetector : IObjectDetector
{
    public const int InputSize = 192;

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly bool _isNhwc;
    private readonly float[] _inputTensorData;
    private readonly (float Cx, float Cy)[] _anchors;
    private readonly object _inferLock = new();
    private bool _disposed;

    public string DetectorName => "MediaPipe Hand (ONNX)";

    public MediaPipeHandDetector(string modelPath, int intraOpThreads = 2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);

        using var options = new SessionOptions
        {
            IntraOpNumThreads = intraOpThreads,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };

        _session = new InferenceSession(modelPath, options);
        _inputName = _session.InputMetadata.Keys.First();
        var dims = _session.InputMetadata[_inputName].Dimensions;
        _isNhwc = dims.Length == 4 && dims[3] == 3;
        _inputTensorData = new float[1 * 3 * InputSize * InputSize];
        _anchors = BuildMediaPipePalmAnchors();
    }

    public IReadOnlyList<DetectedObject> Detect(PooledVideoFrame frame, float confidenceThreshold)
    {
        ArgumentNullException.ThrowIfNull(frame);

        lock (_inferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            FillLetterboxedRgbTensor(
                frame,
                _inputTensorData,
                _isNhwc,
                out var scale,
                out var padX,
                out var padY);

            var shape = _isNhwc
                ? new[] { 1, InputSize, InputSize, 3 }
                : new[] { 1, 3, InputSize, InputSize };

            var tensor = new DenseTensor<float>(_inputTensorData, shape);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(_inputName, tensor),
            };

            using var results = _session.Run(inputs);
            float[]? regressors = null;
            float[]? scores = null;

            foreach (var r in results)
            {
                var t = r.AsTensor<float>();
                var lastDim = t.Dimensions.Length > 0 ? t.Dimensions[^1] : 0;
                if (lastDim == 18)
                {
                    regressors = t.ToArray();
                }
                else if (lastDim == 1)
                {
                    scores = t.ToArray();
                }
            }

            if (regressors is null || scores is null)
            {
                return Array.Empty<DetectedObject>();
            }

            var anchorCount = Math.Min(_anchors.Length, scores.Length);
            var candidates = new List<DetectedObject>(12);

            for (var i = 0; i < anchorCount; i++)
            {
                var score = Sigmoid(scores[i]);
                if (score < confidenceThreshold) continue;

                var regIdx = i * 18;
                if (regIdx + 17 >= regressors.Length) break;

                var (ax, ay) = _anchors[i];
                var palmCx = ax * InputSize + regressors[regIdx];
                var palmCy = ay * InputSize + regressors[regIdx + 1];
                var palmW = MathF.Abs(regressors[regIdx + 2]);
                var palmH = MathF.Abs(regressors[regIdx + 3]);

                // Expand palm center slightly toward middle finger MCP (kp2 - kp0) to frame the full hand
                var wristX = ax * InputSize + regressors[regIdx + 4];
                var wristY = ay * InputSize + regressors[regIdx + 5];
                var midMcpX = ax * InputSize + regressors[regIdx + 8];
                var midMcpY = ay * InputSize + regressors[regIdx + 9];

                var handCx = palmCx + (midMcpX - wristX) * 0.35f;
                var handCy = palmCy + (midMcpY - wristY) * 0.35f;
                var handSize = MathF.Max(palmW, palmH) * 1.65f;

                var x1In = handCx - handSize * 0.5f;
                var y1In = handCy - handSize * 0.5f;
                var x2In = handCx + handSize * 0.5f;
                var y2In = handCy + handSize * 0.5f;

                // Un-letterbox back to original normalized frame coordinates
                var x1 = Math.Clamp(((x1In - padX) / scale) / frame.Width, 0f, 1f);
                var y1 = Math.Clamp(((y1In - padY) / scale) / frame.Height, 0f, 1f);
                var x2 = Math.Clamp(((x2In - padX) / scale) / frame.Width, 0f, 1f);
                var y2 = Math.Clamp(((y2In - padY) / scale) / frame.Height, 0f, 1f);

                if (x2 - x1 < 0.02f || y2 - y1 < 0.02f) continue;

                candidates.Add(new DetectedObject(
                    Label: "Hand",
                    Confidence: score,
                    X: x1,
                    Y: y1,
                    Width: x2 - x1,
                    Height: y2 - y1));
            }

            return NonMaxSuppression.Filter(candidates, iouThreshold: 0.30f, maxDetections: 6);
        }
    }

    /// <summary>
    /// Standard MediaPipe 192x192 Palm Detection SSD anchor grid:
    /// Stride 8 (24x24 x 2 anchors = 1152) + Stride 16 (12x12 x 6 anchors = 864) = 2016 anchors.
    /// </summary>
    public static (float Cx, float Cy)[] BuildMediaPipePalmAnchors()
    {
        var anchors = new List<(float, float)>(2016);

        // Layer 0: stride 8 -> 24x24, 2 anchors per cell
        for (var y = 0; y < 24; y++)
        {
            for (var x = 0; x < 24; x++)
            {
                var cx = (x + 0.5f) / 24f;
                var cy = (y + 0.5f) / 24f;
                anchors.Add((cx, cy));
                anchors.Add((cx, cy));
            }
        }

        // Layer 1: stride 16 -> 12x12, 6 anchors per cell
        for (var y = 0; y < 12; y++)
        {
            for (var x = 0; x < 12; x++)
            {
                var cx = (x + 0.5f) / 12f;
                var cy = (y + 0.5f) / 12f;
                for (var k = 0; k < 6; k++)
                {
                    anchors.Add((cx, cy));
                }
            }
        }

        return anchors.ToArray();
    }

    private static unsafe void FillLetterboxedRgbTensor(
        PooledVideoFrame frame,
        float[] dst,
        bool isNhwc,
        out float scale,
        out float padX,
        out float padY)
    {
        Array.Clear(dst, 0, dst.Length);

        var srcW = frame.Width;
        var srcH = frame.Height;
        var srcStride = frame.Stride;

        scale = MathF.Min((float)InputSize / srcW, (float)InputSize / srcH);
        var drawW = Math.Clamp((int)MathF.Round(srcW * scale), 1, InputSize);
        var drawH = Math.Clamp((int)MathF.Round(srcH * scale), 1, InputSize);
        var offsetX = (InputSize - drawW) / 2;
        var offsetY = (InputSize - drawH) / 2;
        padX = offsetX;
        padY = offsetY;

        const float inv255 = 1f / 255f;
        const int planeSize = InputSize * InputSize;

        fixed (byte* srcBase = frame.BgraData.Span)
        fixed (float* dstBase = dst)
        {
            for (var dy = 0; dy < drawH; dy++)
            {
                var sy = dy * srcH / drawH;
                var srcRow = srcBase + sy * srcStride;
                var outY = offsetY + dy;

                for (var dx = 0; dx < drawW; dx++)
                {
                    var sx = dx * srcW / drawW;
                    var px = srcRow + (sx << 2);
                    var b = px[0] * inv255;
                    var g = px[1] * inv255;
                    var r = px[2] * inv255;
                    var outX = offsetX + dx;

                    if (isNhwc)
                    {
                        var idx = (outY * InputSize + outX) * 3;
                        dstBase[idx] = r;
                        dstBase[idx + 1] = g;
                        dstBase[idx + 2] = b;
                    }
                    else
                    {
                        var idx = outY * InputSize + outX;
                        dstBase[idx] = r;
                        dstBase[planeSize + idx] = g;
                        dstBase[planeSize * 2 + idx] = b;
                    }
                }
            }
        }
    }

    private static float Sigmoid(float x)
    {
        var clamped = Math.Clamp(x, -80f, 80f);
        return 1f / (1f + MathF.Exp(-clamped));
    }

    public void Dispose()
    {
        lock (_inferLock)
        {
            if (_disposed) return;
            _disposed = true;
            _session.Dispose();
        }
    }
}
