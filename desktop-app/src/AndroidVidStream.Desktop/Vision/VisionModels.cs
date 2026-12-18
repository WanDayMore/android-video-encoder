namespace AndroidVidStream.Desktop.Vision;

public readonly record struct NormalizedPoint(float X, float Y);

public sealed record DetectedObject(
    string Label,
    float Confidence,
    float X,
    float Y,
    float Width,
    float Height,
    NormalizedPoint[]? Landmarks = null)
{
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float Area => Math.Max(0f, Width) * Math.Max(0f, Height);
}

public sealed record VisionSettings(
    bool Enabled = false,
    bool DetectFaces = true,
    bool DetectHands = true,
    float ConfidenceThreshold = 0.55f);

public interface IObjectDetector : IDisposable
{
    string DetectorName { get; }
    IReadOnlyList<DetectedObject> Detect(Media.PooledVideoFrame frame, float confidenceThreshold);
}

public static class NonMaxSuppression
{
    public static List<DetectedObject> Filter(
        IEnumerable<DetectedObject> candidates,
        float iouThreshold = 0.35f,
        int maxDetections = 20)
    {
        var sorted = candidates
            .Where(c => c.Width > 0f && c.Height > 0f)
            .OrderByDescending(c => c.Confidence)
            .ToList();

        var kept = new List<DetectedObject>(Math.Min(sorted.Count, maxDetections));
        var suppressed = new bool[sorted.Count];

        for (var i = 0; i < sorted.Count && kept.Count < maxDetections; i++)
        {
            if (suppressed[i]) continue;
            var current = sorted[i];
            kept.Add(current);

            for (var j = i + 1; j < sorted.Count; j++)
            {
                if (suppressed[j]) continue;
                if (!string.Equals(current.Label, sorted[j].Label, StringComparison.Ordinal)) continue;
                if (ComputeIoU(current, sorted[j]) > iouThreshold)
                {
                    suppressed[j] = true;
                }
            }
        }

        return kept;
    }

    public static float ComputeIoU(DetectedObject a, DetectedObject b)
    {
        var x1 = Math.Max(a.X, b.X);
        var y1 = Math.Max(a.Y, b.Y);
        var x2 = Math.Min(a.Right, b.Right);
        var y2 = Math.Min(a.Bottom, b.Bottom);

        var interW = Math.Max(0f, x2 - x1);
        var interH = Math.Max(0f, y2 - y1);
        var interArea = interW * interH;
        if (interArea <= 0f) return 0f;

        var union = a.Area + b.Area - interArea;
        return union > 0f ? interArea / union : 0f;
    }
}
