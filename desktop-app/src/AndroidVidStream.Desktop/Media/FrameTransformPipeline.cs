using System.Runtime.InteropServices;

namespace AndroidVidStream.Desktop.Media;

public static class FrameTransformPipeline
{
    public static bool NeedsTransform(int rotationDegrees, bool mirrorHorizontal) =>
        NormalizeRotation(rotationDegrees) != 0 || mirrorHorizontal;

    public static int NormalizeRotation(int rotationDegrees)
    {
        var normalized = ((rotationDegrees % 360) + 360) % 360;
        return normalized switch
        {
            0 or 90 or 180 or 270 => normalized,
            _ => throw new ArgumentOutOfRangeException(nameof(rotationDegrees), rotationDegrees, "Rotation must be a multiple of 90 degrees.")
        };
    }

    /// <summary>
    /// Converts an NV12 frame (Y plane + interleaved UV plane) into a pooled BGRA32 frame in memory
    /// using unsafe pointer iteration for minimal per-frame decode latency.
    /// </summary>
    public static unsafe PooledVideoFrame Nv12ToBgra32(
        ReadOnlySpan<byte> nv12,
        int width,
        int height,
        int yStride,
        int uvOffset,
        int uvStride,
        uint timestampMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(yStride, width);
        ArgumentOutOfRangeException.ThrowIfLessThan(uvStride, width);

        var output = PooledVideoFrame.Rent(width, height, timestampMs);
        try
        {
            var dst = output.WritableBgraSpan;
            var dstStride = output.Stride;

            fixed (byte* srcBase = nv12)
            fixed (byte* dstBase = dst)
            {
                var uvBase = srcBase + uvOffset;

                for (var row = 0; row < height; row++)
                {
                    var yRow = srcBase + row * yStride;
                    var uvRow = uvBase + (row >> 1) * uvStride;
                    var dstRow = dstBase + row * dstStride;

                    for (var col = 0; col < width; col++)
                    {
                        var c = yRow[col] - 16;
                        var uvIdx = col & ~1;
                        var d = uvRow[uvIdx] - 128;
                        var e = uvRow[uvIdx + 1] - 128;

                        var c298 = 298 * c + 128;
                        var r = (c298 + 409 * e) >> 8;
                        var g = (c298 - 100 * d - 208 * e) >> 8;
                        var b = (c298 + 516 * d) >> 8;

                        var px = dstRow + (col << 2);
                        px[0] = ClampToByte(b);
                        px[1] = ClampToByte(g);
                        px[2] = ClampToByte(r);
                        px[3] = 255;
                    }
                }
            }

            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Fast-path direct NV12 copy or aspect-preserving letterbox into the virtual camera's NV12 buffer,
    /// avoiding a redundant NV12 -> BGRA32 -> NV12 round-trip when no rotation/mirror is active.
    /// </summary>
    public static void CopyOrLetterboxNv12(
        ReadOnlySpan<byte> srcNv12,
        int srcWidth,
        int srcHeight,
        int srcYStride,
        int srcUvOffset,
        Span<byte> dstNv12,
        int dstWidth,
        int dstHeight)
    {
        var dstYSize = checked(dstWidth * dstHeight);
        var dstUvSize = dstYSize / 2;
        if (dstNv12.Length < dstYSize + dstUvSize)
        {
            throw new ArgumentException("Destination NV12 span is too small.", nameof(dstNv12));
        }

        var dstY = dstNv12.Slice(0, dstYSize);
        var dstUv = dstNv12.Slice(dstYSize, dstUvSize);

        // 1:1 exact geometry fast path (single memcpy when stride matches)
        if (srcWidth == dstWidth && srcHeight == dstHeight)
        {
            if (srcYStride == dstWidth)
            {
                srcNv12.Slice(0, dstYSize).CopyTo(dstY);
                srcNv12.Slice(srcUvOffset, dstUvSize).CopyTo(dstUv);
            }
            else
            {
                for (var row = 0; row < dstHeight; row++)
                {
                    srcNv12.Slice(row * srcYStride, dstWidth).CopyTo(dstY.Slice(row * dstWidth, dstWidth));
                }

                var halfH = dstHeight >> 1;
                for (var row = 0; row < halfH; row++)
                {
                    srcNv12.Slice(srcUvOffset + row * srcYStride, dstWidth).CopyTo(dstUv.Slice(row * dstWidth, dstWidth));
                }
            }

            return;
        }

        // Aspect-preserving NV12 scale/letterbox directly in YUV space
        var scale = Math.Min((double)dstWidth / srcWidth, (double)dstHeight / srcHeight);
        var drawW = Math.Clamp((int)Math.Round(srcWidth * scale), 2, dstWidth) & ~1;
        var drawH = Math.Clamp((int)Math.Round(srcHeight * scale), 2, dstHeight) & ~1;
        var offsetX = ((dstWidth - drawW) / 2) & ~1;
        var offsetY = ((dstHeight - drawH) / 2) & ~1;

        if (drawW != dstWidth || drawH != dstHeight)
        {
            dstY.Fill(16);
            dstUv.Fill(128);
        }

        for (var dy = 0; dy < drawH; dy++)
        {
            var sy = dy * srcHeight / drawH;
            var srcRow = sy * srcYStride;
            var dstRow = (offsetY + dy) * dstWidth + offsetX;

            for (var dx = 0; dx < drawW; dx++)
            {
                var sx = dx * srcWidth / drawW;
                dstY[dstRow + dx] = srcNv12[srcRow + sx];
            }
        }

        var drawHalfH = drawH >> 1;
        var drawHalfW = drawW >> 1;
        var srcHalfH = srcHeight >> 1;
        var srcHalfW = srcWidth >> 1;
        var dstUvOffsetY = offsetY >> 1;

        for (var dy = 0; dy < drawHalfH; dy++)
        {
            var sy = dy * srcHalfH / drawHalfH;
            var srcRow = srcUvOffset + sy * srcYStride;
            var dstRow = (dstUvOffsetY + dy) * dstWidth + offsetX;

            for (var dx = 0; dx < drawHalfW; dx++)
            {
                var sx = (dx * srcHalfW / drawHalfW) << 1;
                var dstIdx = dstRow + (dx << 1);
                dstUv[dstIdx] = srcNv12[srcRow + sx];
                dstUv[dstIdx + 1] = srcNv12[srcRow + sx + 1];
            }
        }
    }

    /// <summary>
    /// Applies clockwise rotation (0/90/180/270) followed by optional horizontal mirror into a new pooled BGRA32 frame.
    /// </summary>
    public static PooledVideoFrame TransformBgra32(
        PooledVideoFrame source,
        int rotationDegrees,
        bool mirrorHorizontal)
    {
        ArgumentNullException.ThrowIfNull(source);

        var rot = NormalizeRotation(rotationDegrees);
        var srcW = source.Width;
        var srcH = source.Height;
        var swapDims = rot is 90 or 270;
        var dstW = swapDims ? srcH : srcW;
        var dstH = swapDims ? srcW : srcH;

        var dest = PooledVideoFrame.Rent(dstW, dstH, source.TimestampMs);
        try
        {
            var srcPixels = MemoryMarshal.Cast<byte, uint>(source.BgraData.Span);
            var dstPixels = MemoryMarshal.Cast<byte, uint>(dest.WritableBgraSpan);
            var srcPixelStride = source.Stride >> 2;
            var dstPixelStride = dest.Stride >> 2;

            for (var sy = 0; sy < srcH; sy++)
            {
                var srcRow = sy * srcPixelStride;
                for (var sx = 0; sx < srcW; sx++)
                {
                    int dx;
                    int dy;
                    switch (rot)
                    {
                        case 0:
                            dx = sx;
                            dy = sy;
                            break;
                        case 90:
                            dx = srcH - 1 - sy;
                            dy = sx;
                            break;
                        case 180:
                            dx = srcW - 1 - sx;
                            dy = srcH - 1 - sy;
                            break;
                        default: // 270
                            dx = sy;
                            dy = srcW - 1 - sx;
                            break;
                    }

                    if (mirrorHorizontal)
                    {
                        dx = dstW - 1 - dx;
                    }

                    dstPixels[dy * dstPixelStride + dx] = srcPixels[srcRow + sx];
                }
            }

            return dest;
        }
        catch
        {
            dest.Dispose();
            throw;
        }
    }

    private static byte ClampToByte(int value) =>
        value <= 0 ? (byte)0 : value >= 255 ? (byte)255 : (byte)value;
}
