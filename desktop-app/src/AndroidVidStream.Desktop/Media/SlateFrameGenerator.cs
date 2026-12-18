using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace AndroidVidStream.Desktop.Media;

/// <summary>
/// Generates in-memory Standby and Reconnecting BGRA32 slates (zero disk writes) and
/// converts arbitrary-aspect BGRA32 frames into letterboxed NV12 for the virtual camera sink.
/// </summary>
public static class SlateFrameGenerator
{
    public static PooledVideoFrame CreateStandbySlate(int width = 1280, int height = 720) =>
        RenderSlate(
            width,
            height,
            statusLabel: "STANDBY",
            accentColor: Color.FromArgb(0x10, 0xB9, 0x81), // StatusReady
            headline: "AndroidVidStream Virtual Camera",
            subtitle: "Camera paused — click Start Camera on Desktop to go live.");

    public static PooledVideoFrame CreateReconnectingSlate(int width = 1280, int height = 720) =>
        RenderSlate(
            width,
            height,
            statusLabel: "RECONNECTING",
            accentColor: Color.FromArgb(0xF5, 0x9E, 0x0B), // StatusWarning
            headline: "Reconnecting to Android Camera...",
            subtitle: "Connection interrupted — waiting for camera feed to resume.");

    private static PooledVideoFrame RenderSlate(
        int width,
        int height,
        string statusLabel,
        Color accentColor,
        string headline,
        string subtitle)
    {
        var frame = PooledVideoFrame.Rent(width, height, timestampMs: 0);
        try
        {
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // Neutral Slate Dark Mode (#0F1115)
                g.Clear(Color.FromArgb(0x0F, 0x11, 0x15));

                // Center card (#16191F with 1px #272B33 border)
                var cardW = Math.Min(width - 80, 680);
                var cardH = Math.Min(height - 80, 240);
                var cardX = (width - cardW) / 2;
                var cardY = (height - cardH) / 2;

                using var cardBrush = new SolidBrush(Color.FromArgb(0x16, 0x19, 0x1F));
                using var borderPen = new Pen(Color.FromArgb(0x27, 0x2B, 0x33), 2f);
                g.FillRectangle(cardBrush, cardX, cardY, cardW, cardH);
                g.DrawRectangle(borderPen, cardX, cardY, cardW, cardH);

                // Status badge dot + label
                using var accentBrush = new SolidBrush(accentColor);
                using var primaryBrush = new SolidBrush(Color.FromArgb(0xF3, 0xF4, 0xF6));
                using var mutedBrush = new SolidBrush(Color.FromArgb(0x8B, 0x92, 0x9E));

                using var badgeFont = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
                using var titleFont = new Font("Segoe UI", 28f, FontStyle.Bold, GraphicsUnit.Pixel);
                using var subFont = new Font("Segoe UI", 15f, FontStyle.Regular, GraphicsUnit.Pixel);

                using var centerFormat = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                };

                g.FillEllipse(accentBrush, width / 2f - 66f, cardY + 46f, 10f, 10f);
                g.DrawString(statusLabel, badgeFont, accentBrush, new RectangleF(cardX, cardY + 38f, cardW, 26f), centerFormat);
                g.DrawString(headline, titleFont, primaryBrush, new RectangleF(cardX + 20f, cardY + 84f, cardW - 40f, 48f), centerFormat);
                g.DrawString(subtitle, subFont, mutedBrush, new RectangleF(cardX + 24f, cardY + 144f, cardW - 48f, 44f), centerFormat);
            }

            var rect = new Rectangle(0, 0, width, height);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var dst = frame.WritableBgraSpan;
                var rowBytes = width * 4;
                unsafe
                {
                    var srcBase = (byte*)data.Scan0.ToPointer();
                    for (var row = 0; row < height; row++)
                    {
                        var srcSpan = new ReadOnlySpan<byte>(srcBase + row * data.Stride, rowBytes);
                        srcSpan.CopyTo(dst.Slice(row * frame.Stride, rowBytes));
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Converts a BGRA32 frame of any width/height into a letterboxed/pillarboxed NV12 frame
    /// matching dstWidth x dstHeight (preserves aspect ratio without stretching).
    /// </summary>
    public static void Bgra32ToLetterboxedNv12(
        PooledVideoFrame source,
        Span<byte> dstNv12,
        int dstWidth,
        int dstHeight)
    {
        ArgumentNullException.ThrowIfNull(source);

        var yPlaneSize = checked(dstWidth * dstHeight);
        var requiredSize = checked(yPlaneSize + yPlaneSize / 2);
        if (dstNv12.Length < requiredSize)
        {
            throw new ArgumentException($"Destination NV12 span ({dstNv12.Length}) is smaller than required {requiredSize} bytes.", nameof(dstNv12));
        }

        var yPlane = dstNv12.Slice(0, yPlaneSize);
        var uvPlane = dstNv12.Slice(yPlaneSize, yPlaneSize / 2);

        // Compute uniform aspect-preserving viewport inside dstWidth x dstHeight
        var srcW = source.Width;
        var srcH = source.Height;
        var scale = Math.Min((double)dstWidth / srcW, (double)dstHeight / srcH);
        var drawW = Math.Clamp((int)Math.Round(srcW * scale), 2, dstWidth) & ~1;
        var drawH = Math.Clamp((int)Math.Round(srcH * scale), 2, dstHeight) & ~1;
        var offsetX = ((dstWidth - drawW) / 2) & ~1;
        var offsetY = ((dstHeight - drawH) / 2) & ~1;

        // Fill black background (BT.601 studio black: Y=16, U=128, V=128) when letterboxed
        if (drawW != dstWidth || drawH != dstHeight)
        {
            yPlane.Fill(16);
            uvPlane.Fill(128);
        }

        var srcSpan = source.BgraData.Span;
        var srcStride = source.Stride;

        for (var dy = 0; dy < drawH; dy++)
        {
            var sy = dy * srcH / drawH;
            var srcRowOffset = sy * srcStride;
            var dstYRow = (offsetY + dy) * dstWidth + offsetX;
            var writeUv = (dy & 1) == 0;
            var dstUvRow = ((offsetY + dy) >> 1) * dstWidth + offsetX;

            for (var dx = 0; dx < drawW; dx++)
            {
                var sx = dx * srcW / drawW;
                var px = srcRowOffset + (sx << 2);
                var b = srcSpan[px];
                var g = srcSpan[px + 1];
                var r = srcSpan[px + 2];

                var y = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
                yPlane[dstYRow + dx] = ClampToByte(y);

                if (writeUv && (dx & 1) == 0)
                {
                    var u = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                    var v = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                    uvPlane[dstUvRow + dx] = ClampToByte(u);
                    uvPlane[dstUvRow + dx + 1] = ClampToByte(v);
                }
            }
        }
    }

    private static byte ClampToByte(int value) =>
        value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)value;
}
