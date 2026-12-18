using AndroidVidStream.Desktop.Media;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AndroidVidStream.Desktop.Vision;

/// <summary>
/// OpenCV Zoo YuNet ONNX face detector (`face_detection_yunet_2023mar.onnx`, ~232 KB).
/// Auto-detects static vs. dynamic input dimensions (e.g., 640x640), letterboxes input frames
/// to preserve aspect ratio, and outputs normalized face boxes, confidence scores, and
/// 5-point facial landmarks (right eye, left eye, nose, right mouth, left mouth).
/// </summary>
public sealed class YuNetFaceDetector : IObjectDetector
{
    private static readonly int[] Strides = [8, 16, 32];

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int _inputWidth;
    private readonly int _inputHeight;
    private readonly float[] _inputTensorData;
    private readonly object _inferLock = new();
    private bool _disposed;

    public string DetectorName => "YuNet Face (ONNX)";
    public int InputWidth => _inputWidth;
    public int InputHeight => _inputHeight;

    public YuNetFaceDetector(string modelPath, int intraOpThreads = 2)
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
        _inputHeight = dims.Length == 4 && dims[2] > 0 ? dims[2] : 320;
        _inputWidth = dims.Length == 4 && dims[3] > 0 ? dims[3] : 320;
        _inputTensorData = new float[1 * 3 * _inputHeight * _inputWidth];
    }

    public IReadOnlyList<DetectedObject> Detect(PooledVideoFrame frame, float confidenceThreshold)
    {
        ArgumentNullException.ThrowIfNull(frame);

        lock (_inferLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            FillLetterboxedBgrNchwTensor(
                frame,
                _inputTensorData,
                _inputWidth,
                _inputHeight,
                out var scale,
                out var padX,
                out var padY);

            var tensor = new DenseTensor<float>(_inputTensorData, [1, 3, _inputHeight, _inputWidth]);
            var inputs = new List<NamedOnnxValue>(1)
            {
                NamedOnnxValue.CreateFromTensor(_inputName, tensor),
            };

            using var results = _session.Run(inputs);
            var byName = results.ToDictionary(r => r.Name, r => r.AsEnumerable<float>().ToArray(), StringComparer.Ordinal);

            var candidates = new List<DetectedObject>(16);

            foreach (var stride in Strides)
            {
                if (!byName.TryGetValue($"cls_{stride}", out var cls) ||
                    !byName.TryGetValue($"obj_{stride}", out var obj) ||
                    !byName.TryGetValue($"bbox_{stride}", out var bbox) ||
                    !byName.TryGetValue($"kps_{stride}", out var kps))
                {
                    continue;
                }

                var cols = _inputWidth / stride;
                var rows = _inputHeight / stride;

                for (var r = 0; r < rows; r++)
                {
                    for (var c = 0; c < cols; c++)
                    {
                        var idx = r * cols + c;
                        if (idx >= cls.Length || idx >= obj.Length) break;

                        var clsScore = Math.Clamp(cls[idx], 0f, 1f);
                        var objScore = Math.Clamp(obj[idx], 0f, 1f);
                        var score = MathF.Sqrt(clsScore * objScore);
                        if (score < confidenceThreshold) continue;

                        var bIdx = idx * 4;
                        var cx = (c + bbox[bIdx]) * stride;
                        var cy = (r + bbox[bIdx + 1]) * stride;
                        var bw = MathF.Exp(bbox[bIdx + 2]) * stride;
                        var bh = MathF.Exp(bbox[bIdx + 3]) * stride;

                        var x1 = Math.Clamp(((cx - bw * 0.5f) - padX) / scale / frame.Width, 0f, 1f);
                        var y1 = Math.Clamp(((cy - bh * 0.5f) - padY) / scale / frame.Height, 0f, 1f);
                        var x2 = Math.Clamp(((cx + bw * 0.5f) - padX) / scale / frame.Width, 0f, 1f);
                        var y2 = Math.Clamp(((cy + bh * 0.5f) - padY) / scale / frame.Height, 0f, 1f);

                        if (x2 - x1 < 0.01f || y2 - y1 < 0.01f) continue;

                        NormalizedPoint[]? landmarks = null;
                        var kIdx = idx * 10;
                        if (kIdx + 9 < kps.Length)
                        {
                            landmarks = new NormalizedPoint[5];
                            for (var p = 0; p < 5; p++)
                            {
                                var lxIn = (c + kps[kIdx + p * 2]) * stride;
                                var lyIn = (r + kps[kIdx + p * 2 + 1]) * stride;
                                var lx = Math.Clamp((lxIn - padX) / scale / frame.Width, 0f, 1f);
                                var ly = Math.Clamp((lyIn - padY) / scale / frame.Height, 0f, 1f);
                                landmarks[p] = new NormalizedPoint(lx, ly);
                            }
                        }

                        candidates.Add(new DetectedObject(
                            Label: "Face",
                            Confidence: score,
                            X: x1,
                            Y: y1,
                            Width: x2 - x1,
                            Height: y2 - y1,
                            Landmarks: landmarks));
                    }
                }
            }

            return NonMaxSuppression.Filter(candidates, iouThreshold: 0.35f, maxDetections: 10);
        }
    }

    private static unsafe void FillLetterboxedBgrNchwTensor(
        PooledVideoFrame frame,
        float[] dst,
        int targetW,
        int targetH,
        out float scale,
        out float padX,
        out float padY)
    {
        Array.Clear(dst, 0, dst.Length);

        var srcW = frame.Width;
        var srcH = frame.Height;
        var srcStride = frame.Stride;

        scale = MathF.Min((float)targetW / srcW, (float)targetH / srcH);
        var drawW = Math.Clamp((int)MathF.Round(srcW * scale), 1, targetW);
        var drawH = Math.Clamp((int)MathF.Round(srcH * scale), 1, targetH);
        var offsetX = (targetW - drawW) / 2;
        var offsetY = (targetH - drawH) / 2;
        padX = offsetX;
        padY = offsetY;

        var planeSize = targetW * targetH;

        fixed (byte* srcBase = frame.BgraData.Span)
        fixed (float* dstBase = dst)
        {
            var bPlane = dstBase;
            var gPlane = dstBase + planeSize;
            var rPlane = dstBase + planeSize * 2;

            for (var dy = 0; dy < drawH; dy++)
            {
                var sy = dy * srcH / drawH;
                var srcRow = srcBase + sy * srcStride;
                var dstRowOffset = (offsetY + dy) * targetW + offsetX;

                for (var dx = 0; dx < drawW; dx++)
                {
                    var sx = dx * srcW / drawW;
                    var px = srcRow + (sx << 2);
                    var dstIdx = dstRowOffset + dx;
                    bPlane[dstIdx] = px[0];
                    gPlane[dstIdx] = px[1];
                    rPlane[dstIdx] = px[2];
                }
            }
        }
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
