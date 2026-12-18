using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using AndroidVidStream.Desktop.Media;

namespace AndroidVidStream.Desktop.Vision;

/// <summary>
/// Composites anti-aliased CV bounding boxes, class labels, and probability scores
/// directly onto a pooled BGRA32 frame in memory (zero disk writes, zero extra allocations).
/// </summary>
public static class OverlayRenderer
{
    private static readonly Color FaceBoxColor = Color.FromArgb(0xFF, 0x3B, 0x82, 0xF6); // Cobalt Blue
    private static readonly Color HandBoxColor = Color.FromArgb(0xFF, 0x10, 0xB9, 0x81); // Emerald Green
    private static readonly Color DefaultBoxColor = Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B); // Amber
    private static readonly Color LabelBgDark = Color.FromArgb(0xDD, 0x0F, 0x11, 0x15);
    private static readonly Color LabelTextLight = Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6);

    public static unsafe void DrawDetections(
        PooledVideoFrame frame,
        IReadOnlyList<DetectedObject> detections)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (detections.Count == 0)
        {
            return;
        }

        var span = frame.WritableBgraSpan;
        fixed (byte* ptr = span)
        {
            using var bitmap = new Bitmap(
                frame.Width,
                frame.Height,
                frame.Stride,
                PixelFormat.Format32bppArgb,
                (IntPtr)ptr);

            using var g = Graphics.FromImage(bitmap);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            var strokeWidth = Math.Max(2f, frame.Width / 480f);
            var fontSize = Math.Clamp(frame.Width / 72f, 12f, 20f);
            using var font = new Font("Cascadia Mono", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(LabelTextLight);
            using var bgBrush = new SolidBrush(LabelBgDark);

            foreach (var det in detections)
            {
                var x = Math.Clamp(det.X * frame.Width, 0f, frame.Width - 2f);
                var y = Math.Clamp(det.Y * frame.Height, 0f, frame.Height - 2f);
                var w = Math.Clamp(det.Width * frame.Width, 2f, frame.Width - x);
                var h = Math.Clamp(det.Height * frame.Height, 2f, frame.Height - y);

                var color = det.Label switch
                {
                    "Face" => FaceBoxColor,
                    "Hand" => HandBoxColor,
                    _ => DefaultBoxColor,
                };

                using var pen = new Pen(color, strokeWidth);
                g.DrawRectangle(pen, x, y, w, h);

                // Label + probability percentage pill (e.g., "Face 97%")
                var pct = (int)Math.Round(Math.Clamp(det.Confidence, 0f, 1f) * 100f);
                var text = $"{det.Label} {pct}%";
                var measured = g.MeasureString(text, font);
                var pillW = measured.Width + 10f;
                var pillH = measured.Height + 4f;
                var pillX = Math.Clamp(x, 0f, Math.Max(0f, frame.Width - pillW));
                var pillY = y >= pillH + 2f ? y - pillH - 2f : y + 2f;

                using var accentBrush = new SolidBrush(color);
                g.FillRectangle(bgBrush, pillX, pillY, pillW, pillH);
                g.FillRectangle(accentBrush, pillX, pillY, 3f, pillH);
                g.DrawString(text, font, textBrush, pillX + 6f, pillY + 2f);

                // Subtle landmark dots if present (5-point face landmarks)
                if (det.Landmarks is { Length: > 0 })
                {
                    var dotR = Math.Max(2f, strokeWidth);
                    foreach (var pt in det.Landmarks)
                    {
                        var lx = Math.Clamp(pt.X * frame.Width, 0f, frame.Width - 1f);
                        var ly = Math.Clamp(pt.Y * frame.Height, 0f, frame.Height - 1f);
                        g.FillEllipse(accentBrush, lx - dotR, ly - dotR, dotR * 2f, dotR * 2f);
                    }
                }
            }
        }
    }
}
