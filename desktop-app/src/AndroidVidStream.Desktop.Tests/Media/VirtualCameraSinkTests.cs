using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using AndroidVidStream.Desktop.Media;

namespace AndroidVidStream.Desktop.Tests.Media;

public sealed class VirtualCameraSinkTests
{
    [Fact]
    public void SharedMemoryVirtualCameraSink_WritesValidObsQueueHeaderAndTripleBuffersFrames()
    {
        var mappingName = "AndroidVidStreamTestCam_" + Guid.NewGuid().ToString("N");
        using var sink = new SharedMemoryVirtualCameraSink(outputWidth: 64, outputHeight: 36, targetFps: 30, mappingName: mappingName);
        sink.Open();

        Assert.True(sink.IsOpen);
        Assert.Equal(80, Marshal.SizeOf<SharedMemoryVirtualCameraSink.ObsQueueHeader>());

        // Open a consumer view of the exact same named shared memory
        using var consumerMmf = MemoryMappedFile.OpenExisting(mappingName, MemoryMappedFileRights.Read);
        using var reader = consumerMmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

        reader.Read(0, out SharedMemoryVirtualCameraSink.ObsQueueHeader initialHeader);
        Assert.Equal(SharedMemoryVirtualCameraSink.QueueStateReady, initialHeader.State);
        Assert.Equal(64u, initialHeader.Cx);
        Assert.Equal(36u, initialHeader.Cy);
        Assert.Equal((ulong)(10_000_000L / 30), initialHeader.Interval);
        Assert.Equal(96u, initialHeader.Offset0); // 80-byte header aligned to 32 bytes
        Assert.True(initialHeader.Offset1 > initialHeader.Offset0);
        Assert.True(initialHeader.Offset2 > initialHeader.Offset1);

        // Push 4 frames of varying input geometries (landscape, HD, portrait rotated) without reopening handle
        using var frame720 = CreateSolidFrame(64, 36, r: 255, g: 255, b: 255);
        using var frame1080 = CreateSolidFrame(128, 72, r: 16, g: 16, b: 16);
        using var framePortrait = CreateSolidFrame(36, 64, r: 200, g: 200, b: 200);

        sink.PushBgraFrame(frame720);
        sink.PushBgraFrame(frame1080);
        sink.PushBgraFrame(framePortrait);
        sink.PushBgraFrame(frame720);

        Assert.Equal(4, sink.FramesWritten);

        reader.Read(0, out SharedMemoryVirtualCameraSink.ObsQueueHeader afterHeader);
        Assert.Equal(4u, afterHeader.WriteIdx);
        Assert.Equal(4u, afterHeader.ReadIdx);

        // Verify white frame payload landed in slot (4 % 3 == 1) with Y ≈ 235
        var slot1Offset = afterHeader.Offset1;
        var sampleY = reader.ReadByte(slot1Offset + SharedMemoryVirtualCameraSink.FrameHeaderSize);
        Assert.InRange(sampleY, (byte)230, (byte)240);

        sink.Close();
        reader.Read(0, out SharedMemoryVirtualCameraSink.ObsQueueHeader closedHeader);
        Assert.Equal(SharedMemoryVirtualCameraSink.QueueStateStopping, closedHeader.State);
    }

    [Fact]
    public void SlateFrameGenerator_LetterboxesPortraitIntoLandscapeWithoutStretching()
    {
        // Portrait 20x40 bright white image letterboxed into 80x40 landscape -> centered 20x40 strip
        using var portraitWhite = CreateSolidFrame(20, 40, r: 255, g: 255, b: 255);
        var nv12 = new byte[80 * 40 * 3 / 2];

        SlateFrameGenerator.Bgra32ToLetterboxedNv12(portraitWhite, nv12, dstWidth: 80, dstHeight: 40);

        // Left pillarbox (x=0, y=20) should be black (Y=16)
        Assert.Equal(16, nv12[20 * 80 + 0]);
        // Right pillarbox (x=79, y=20) should be black (Y=16)
        Assert.Equal(16, nv12[20 * 80 + 79]);
        // Center pixel (x=40, y=20) should be bright white (Y≈235)
        Assert.InRange(nv12[20 * 80 + 40], (byte)230, (byte)240);
    }

    [Fact]
    public async Task VirtualCameraController_SwitchesBetweenStandbyLiveAndReconnectingSlates()
    {
        var mappingName = "AndroidVidStreamTestCtrl_" + Guid.NewGuid().ToString("N");
        var sink = new SharedMemoryVirtualCameraSink(outputWidth: 160, outputHeight: 90, targetFps: 30, mappingName: mappingName);

        using var controller = new VirtualCameraController(sink, slateInterval: TimeSpan.FromMilliseconds(25));
        controller.Start();

        Assert.True(controller.IsActive);
        Assert.Equal(VirtualCameraMode.Standby, controller.Mode);
        Assert.True(controller.FramesWritten >= 1);

        using var liveFrame = CreateSolidFrame(160, 90, r: 0, g: 180, b: 255);
        controller.PushLiveFrame(liveFrame);
        Assert.Equal(VirtualCameraMode.Live, controller.Mode);
        var afterLive = controller.FramesWritten;

        controller.SetMode(VirtualCameraMode.Reconnecting);
        Assert.Equal(VirtualCameraMode.Reconnecting, controller.Mode);
        await Task.Delay(70);

        Assert.True(controller.FramesWritten > afterLive);
    }

    [Fact]
    public void SharedMemoryVirtualCameraSink_PushNv12FastPath_WritesDirectNv12ExactAndDownscaled()
    {
        var mappingName = "AndroidVidStreamFastNv12_" + Guid.NewGuid().ToString("N");
        using var sink = new SharedMemoryVirtualCameraSink(outputWidth: 64, outputHeight: 36, targetFps: 30, mappingName: mappingName);
        sink.Open();

        // 1) Exact 64x36 NV12 direct copy (Y=220, UV=128)
        var exactNv12 = new byte[64 * 36 * 3 / 2];
        exactNv12.AsSpan(0, 64 * 36).Fill(220);
        exactNv12.AsSpan(64 * 36).Fill(128);
        sink.PushNv12Frame(exactNv12, width: 64, height: 36, yStride: 64, uvOffset: 64 * 36);

        // 2) Downscale 128x72 NV12 -> 64x36 directly in YUV space (Y=180, UV=140)
        var hdNv12 = new byte[128 * 72 * 3 / 2];
        hdNv12.AsSpan(0, 128 * 72).Fill(180);
        hdNv12.AsSpan(128 * 72).Fill(140);
        sink.PushNv12Frame(hdNv12, width: 128, height: 72, yStride: 128, uvOffset: 128 * 72);

        using var consumerMmf = MemoryMappedFile.OpenExisting(mappingName, MemoryMappedFileRights.Read);
        using var reader = consumerMmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        reader.Read(0, out SharedMemoryVirtualCameraSink.ObsQueueHeader header);

        Assert.Equal(2u, header.WriteIdx);
        var slot1Y = reader.ReadByte(header.Offset1 + SharedMemoryVirtualCameraSink.FrameHeaderSize);
        var slot2Y = reader.ReadByte(header.Offset2 + SharedMemoryVirtualCameraSink.FrameHeaderSize);
        var slot2U = reader.ReadByte(header.Offset2 + SharedMemoryVirtualCameraSink.FrameHeaderSize + (64 * 36));
        Assert.Equal(220, slot1Y);
        Assert.Equal(180, slot2Y);
        Assert.Equal(140, slot2U);
    }

    private static PooledVideoFrame CreateSolidFrame(int width, int height, byte r, byte g, byte b)
    {
        var frame = PooledVideoFrame.Rent(width, height, timestampMs: 1);
        var span = frame.WritableBgraSpan;
        for (var i = 0; i < span.Length; i += 4)
        {
            span[i] = b;
            span[i + 1] = g;
            span[i + 2] = r;
            span[i + 3] = 255;
        }

        return frame;
    }
}
