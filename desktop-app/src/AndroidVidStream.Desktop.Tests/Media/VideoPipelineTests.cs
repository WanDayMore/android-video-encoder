using System.Buffers;
using System.Runtime.InteropServices;
using AndroidVidStream.Desktop.Media;

namespace AndroidVidStream.Desktop.Tests.Media;

public sealed class VideoPipelineTests
{
    [Fact]
    public void AnnexBNalAssembler_PrependsSpsPpsOnKeyframeAndSkipsOnPFrame()
    {
        var assembler = new AnnexBNalAssembler();
        var spsPps = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E };
        var idr = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84 };
        var pFrame = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x02 };

        assembler.SetCodecConfig(spsPps);
        Assert.True(assembler.HasCodecConfig);

        var buf1 = assembler.AssemblePooled(idr, isKeyframe: true, out var len1);
        try
        {
            Assert.Equal(spsPps.Length + idr.Length, len1);
            Assert.Equal(spsPps, buf1.AsSpan(0, spsPps.Length).ToArray());
            Assert.Equal(idr, buf1.AsSpan(spsPps.Length, idr.Length).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf1);
        }

        var buf2 = assembler.AssemblePooled(pFrame, isKeyframe: false, out var len2);
        try
        {
            Assert.Equal(pFrame.Length, len2);
            Assert.Equal(pFrame, buf2.AsSpan(0, len2).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf2);
        }
    }

    [Fact]
    public void PooledVideoFrame_DisposesIdempotentlyAndThrowsOnAccessAfterDispose()
    {
        var frame = PooledVideoFrame.Rent(4, 2, timestampMs: 123);
        Assert.Equal(4, frame.Width);
        Assert.Equal(2, frame.Height);
        Assert.Equal(16, frame.Stride);
        Assert.Equal(32, frame.ByteLength);
        Assert.Equal(123u, frame.TimestampMs);

        frame.Dispose();
        frame.Dispose(); // Idempotent

        Assert.Throws<ObjectDisposedException>(() => _ = frame.BgraData);
    }

    [Fact]
    public void Nv12ToBgra32_ConvertsBlackAndWhiteAccurately()
    {
        // 2x2 NV12: Y plane (4 bytes), UV plane (2 bytes)
        var nv12White = new byte[] { 235, 235, 235, 235, 128, 128 };
        using var whiteFrame = FrameTransformPipeline.Nv12ToBgra32(nv12White, 2, 2, yStride: 2, uvOffset: 4, uvStride: 2, timestampMs: 10);
        var whiteSpan = whiteFrame.BgraData.Span;
        Assert.Equal(255, whiteSpan[0]); // B
        Assert.Equal(255, whiteSpan[1]); // G
        Assert.Equal(255, whiteSpan[2]); // R
        Assert.Equal(255, whiteSpan[3]); // A

        var nv12Black = new byte[] { 16, 16, 16, 16, 128, 128 };
        using var blackFrame = FrameTransformPipeline.Nv12ToBgra32(nv12Black, 2, 2, yStride: 2, uvOffset: 4, uvStride: 2, timestampMs: 20);
        var blackSpan = blackFrame.BgraData.Span;
        Assert.Equal(0, blackSpan[0]);
        Assert.Equal(0, blackSpan[1]);
        Assert.Equal(0, blackSpan[2]);
        Assert.Equal(255, blackSpan[3]);
    }

    [Fact]
    public void TransformBgra32_RotatesAndMirrorsPixelCoordinatesAccurately()
    {
        // 2x3 source grid:
        // [1, 2]
        // [3, 4]
        // [5, 6]
        using var src = PooledVideoFrame.Rent(2, 3, timestampMs: 50);
        var srcPixels = MemoryMarshal.Cast<byte, uint>(src.WritableBgraSpan);
        srcPixels[0] = 1; srcPixels[1] = 2;
        srcPixels[2] = 3; srcPixels[3] = 4;
        srcPixels[4] = 5; srcPixels[5] = 6;

        // 90° CW -> 3x2:
        // [5, 3, 1]
        // [6, 4, 2]
        using var rot90 = FrameTransformPipeline.TransformBgra32(src, 90, mirrorHorizontal: false);
        Assert.Equal(3, rot90.Width);
        Assert.Equal(2, rot90.Height);
        Assert.Equal(new uint[] { 5, 3, 1, 6, 4, 2 }, MemoryMarshal.Cast<byte, uint>(rot90.BgraData.Span).ToArray());

        // 180° -> 2x3:
        // [6, 5]
        // [4, 3]
        // [2, 1]
        using var rot180 = FrameTransformPipeline.TransformBgra32(src, 180, mirrorHorizontal: false);
        Assert.Equal(new uint[] { 6, 5, 4, 3, 2, 1 }, MemoryMarshal.Cast<byte, uint>(rot180.BgraData.Span).ToArray());

        // 270° CW -> 3x2:
        // [2, 4, 6]
        // [1, 3, 5]
        using var rot270 = FrameTransformPipeline.TransformBgra32(src, 270, mirrorHorizontal: false);
        Assert.Equal(new uint[] { 2, 4, 6, 1, 3, 5 }, MemoryMarshal.Cast<byte, uint>(rot270.BgraData.Span).ToArray());

        // 0° + Horizontal Mirror -> 2x3:
        // [2, 1]
        // [4, 3]
        // [6, 5]
        using var mirrored = FrameTransformPipeline.TransformBgra32(src, 0, mirrorHorizontal: true);
        Assert.Equal(new uint[] { 2, 1, 4, 3, 6, 5 }, MemoryMarshal.Cast<byte, uint>(mirrored.BgraData.Span).ToArray());
    }

    [Fact]
    public void MediaFoundationH264Decoder_InitializesResetsAndDisposesCleanly()
    {
        using var decoder = new MediaFoundationH264Decoder(1280, 720);
        Assert.Equal(1280, decoder.Width);
        Assert.Equal(720, decoder.Height);

        decoder.SetCodecConfig(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E });
        decoder.Reset();
    }
}
