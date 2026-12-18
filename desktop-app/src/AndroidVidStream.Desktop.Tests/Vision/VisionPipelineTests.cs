using System.IO;
using AndroidVidStream.Desktop.Media;
using AndroidVidStream.Desktop.Vision;

namespace AndroidVidStream.Desktop.Tests.Vision;

public sealed class VisionPipelineTests
{
    [Fact]
    public void NonMaxSuppression_SuppressesOverlappingSameClassAndKeepsDistinctLabels()
    {
        var candidates = new List<DetectedObject>
        {
            new("Face", 0.95f, 0.20f, 0.20f, 0.30f, 0.30f),
            new("Face", 0.80f, 0.22f, 0.21f, 0.30f, 0.30f), // High IoU with top Face -> suppressed
            new("Hand", 0.88f, 0.21f, 0.20f, 0.28f, 0.28f), // Different label -> kept
            new("Face", 0.90f, 0.65f, 0.20f, 0.25f, 0.25f), // Separate Face -> kept
        };

        var filtered = NonMaxSuppression.Filter(candidates, iouThreshold: 0.35f);

        Assert.Equal(3, filtered.Count);
        Assert.Equal("Face", filtered[0].Label);
        Assert.Equal(0.95f, filtered[0].Confidence);
        Assert.Equal("Face", filtered[1].Label);
        Assert.Equal(0.90f, filtered[1].Confidence);
        Assert.Equal("Hand", filtered[2].Label);
    }

    [Fact]
    public void OverlayRenderer_DrawsBoundingBoxesAndLabelsOntoPooledBgraFrame()
    {
        using var frame = PooledVideoFrame.Rent(320, 180, timestampMs: 1);
        frame.WritableBgraSpan.Clear(); // Pure transparent black

        var detections = new List<DetectedObject>
        {
            new("Face", 0.97f, 0.25f, 0.20f, 0.40f, 0.50f, [new NormalizedPoint(0.40f, 0.35f)]),
            new("Hand", 0.91f, 0.70f, 0.45f, 0.20f, 0.30f),
        };

        OverlayRenderer.DrawDetections(frame, detections);

        // Verify non-zero overlay pixels were painted onto the BGRA buffer
        var nonZeroBytes = 0;
        var span = frame.BgraData.Span;
        for (var i = 0; i < span.Length; i += 4)
        {
            if (span[i + 3] > 0) nonZeroBytes++;
        }

        Assert.True(nonZeroBytes > 200, $"Expected painted bounding box & label pixels, got {nonZeroBytes}.");
    }

    [Fact]
    public void MediaPipeHandDetector_AnchorGridMatches2016ExpectedAnchors()
    {
        var anchors = MediaPipeHandDetector.BuildMediaPipePalmAnchors();
        Assert.Equal(2016, anchors.Length);
        Assert.InRange(anchors[0].Cx, 0f, 0.05f);
        Assert.InRange(anchors[^1].Cx, 0.90f, 1.0f);
    }

    [Fact]
    public void RealOnnxModels_LoadAndRunInferenceWithoutErrorsWhenCached()
    {
        var models = new ModelDownloadManager();
        if (!File.Exists(models.YuNetModelPath) || !File.Exists(models.PalmModelPath))
        {
            // Skip cleanly on offline CI where models are not pre-cached
            return;
        }

        using var frame = PooledVideoFrame.Rent(640, 360, timestampMs: 0);
        frame.WritableBgraSpan.Fill(128);

        using var faceDetector = new YuNetFaceDetector(models.YuNetModelPath);
        var faces = faceDetector.Detect(frame, confidenceThreshold: 0.55f);
        Assert.NotNull(faces);

        using var handDetector = new MediaPipeHandDetector(models.PalmModelPath);
        var hands = handDetector.Detect(frame, confidenceThreshold: 0.55f);
        Assert.NotNull(hands);
    }
}
