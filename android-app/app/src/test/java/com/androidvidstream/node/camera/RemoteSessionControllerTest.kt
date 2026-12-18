package com.androidvidstream.node.camera

import com.androidvidstream.node.network.RemoteSessionController
import com.androidvidstream.node.network.TransportSession
import com.androidvidstream.node.protocol.ControlMessage
import com.androidvidstream.node.protocol.ControlMessageCodec
import com.androidvidstream.node.protocol.PacketFramer
import com.androidvidstream.node.protocol.PacketType
import com.androidvidstream.node.protocol.SensorOrientation
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.Executors

class RemoteSessionControllerTest {

    @Test
    fun remoteCommandsAndHeartbeat_dispatchToEngineAndStreamFramedVideo() {
        val executor = Executors.newSingleThreadExecutor()
        val fakeEngine = FakeCameraStreamEngine()

        ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { server ->
            val desktopFuture = executor.submit<Socket> { server.accept() }
            val androidSocket = Socket("127.0.0.1", server.localPort)
            val desktopSocket = desktopFuture.get()

            val session = TransportSession(androidSocket, "USB", wasNewlyPaired = false)
            val controller = RemoteSessionController(session, fakeEngine)
            val loopFuture = executor.submit { controller.runLoop() }

            desktopSocket.use { desktop ->
                val dOut = desktop.getOutputStream()
                val dIn = desktop.getInputStream()

                // 1. Heartbeat ping -> pong echoes exact timestamp
                PacketFramer.writePacket(dOut, PacketType.HEARTBEAT_PING, ByteArray(0), timestampMs = 777L)
                dOut.flush()
                val pong = PacketFramer.readPacket(dIn)
                assertNotNull(pong)
                assertEquals(PacketType.HEARTBEAT_PONG, pong!!.header.type)
                assertEquals(777L, pong.header.timestampMs)

                // 2. CMD_START_STREAM -> engine starts and emits SPS/PPS + IDR frame
                ControlMessageCodec.writeControl(
                    dOut,
                    ControlMessage.CmdStartStream("BACK", 1280, 720, 30, 3_000_000),
                )
                dOut.flush()

                val cfgPkt = PacketFramer.readPacket(dIn)
                assertNotNull(cfgPkt)
                assertEquals(PacketType.VIDEO_CONFIG, cfgPkt!!.header.type)
                assertArrayEquals(byteArrayOf(0, 0, 0, 1, 0x67), cfgPkt.payload)

                val idrPkt = PacketFramer.readPacket(dIn)
                assertNotNull(idrPkt)
                assertEquals(PacketType.VIDEO_FRAME, idrPkt!!.header.type)
                assertTrue(idrPkt.header.isKeyframe)
                assertEquals(SensorOrientation.DEG_90, idrPkt.header.orientation)
                assertArrayEquals(byteArrayOf(0, 0, 0, 1, 0x65), idrPkt.payload)

                // 3. CMD_SWITCH_CAMERA & CMD_SET_RESOLUTION
                ControlMessageCodec.writeControl(dOut, ControlMessage.CmdSwitchCamera("FRONT"))
                ControlMessageCodec.writeControl(dOut, ControlMessage.CmdSetResolution(1920, 1080, 60, 5_000_000))
                ControlMessageCodec.writeControl(dOut, ControlMessage.CmdStopStream)
                dOut.flush()
            }

            loopFuture.get()
            assertEquals(CameraLens.FRONT, fakeEngine.lastSwitchedLens)
            assertEquals(1920, fakeEngine.lastUpdatedWidth)
            assertEquals(60, fakeEngine.lastUpdatedFps)
            assertFalse(fakeEngine.isStreaming)
        }

        executor.shutdownNow()
    }

    @Test
    fun antiBufferbloatQueue_dropsStalePFramesAndRequestsSyncFrameWhilePreservingIdr() {
        val fakeEngine = FakeCameraStreamEngine()
        ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { server ->
            val androidSocket = Socket("127.0.0.1", server.localPort)
            val peer = server.accept()
            val session = TransportSession(androidSocket, "TLSv1.3", wasNewlyPaired = false)
            val controller = RemoteSessionController(session, fakeEngine)

            try {
                val pFrame = EncodedVideoChunk(byteArrayOf(0, 0, 0, 1, 0x41), 5, 10L, isConfig = false, isKeyframe = false, SensorOrientation.DEG_0)
                val idr = EncodedVideoChunk(byteArrayOf(0, 0, 0, 1, 0x65), 5, 20L, isConfig = false, isKeyframe = true, SensorOrientation.DEG_0)

                // Queue has no consumer running yet -> absorbs up to 6 frames, 7th drops and requests IDR sync frame
                repeat(6) { assertTrue(controller.enqueueEncodedVideoChunk(pFrame)) }
                assertFalse(controller.enqueueEncodedVideoChunk(pFrame))
                assertEquals(1, fakeEngine.syncFrameRequests)

                // Subsequent P-frames skipped while awaiting IDR recovery
                assertFalse(controller.enqueueEncodedVideoChunk(pFrame))

                // Fresh IDR clears drop gate and evicts stale P-frames cleanly
                assertTrue(controller.enqueueEncodedVideoChunk(idr))
                assertTrue(controller.enqueueEncodedVideoChunk(pFrame))
            } finally {
                controller.close()
                peer.close()
            }
        }
    }

    private class FakeCameraStreamEngine : CameraStreamEngine {
        override var isStreaming: Boolean = false
        override var currentConfig: StreamEngineConfig? = null
        var lastSwitchedLens: CameraLens? = null
        var lastUpdatedWidth: Int = 0
        var lastUpdatedFps: Int = 0
        var syncFrameRequests: Int = 0

        override fun start(
            config: StreamEngineConfig,
            onEncodedChunk: (EncodedVideoChunk) -> Unit,
            onError: (Throwable) -> Unit,
        ) {
            currentConfig = config
            isStreaming = true
            onEncodedChunk(
                EncodedVideoChunk(
                    buffer = byteArrayOf(0, 0, 0, 1, 0x67),
                    length = 5,
                    timestampMs = 10L,
                    isConfig = true,
                    isKeyframe = false,
                    orientation = SensorOrientation.DEG_90,
                ),
            )
            onEncodedChunk(
                EncodedVideoChunk(
                    buffer = byteArrayOf(0, 0, 0, 1, 0x65),
                    length = 5,
                    timestampMs = 43L,
                    isConfig = false,
                    isKeyframe = true,
                    orientation = SensorOrientation.DEG_90,
                ),
            )
        }

        override fun stop() {
            isStreaming = false
        }

        override fun switchLens(lens: CameraLens) {
            lastSwitchedLens = lens
        }

        override fun updateConfig(width: Int, height: Int, fps: Int, bitrateBps: Int) {
            lastUpdatedWidth = width
            lastUpdatedFps = fps
        }

        override fun requestSyncFrame() {
            syncFrameRequests++
        }

        override fun release() {
            isStreaming = false
        }
    }
}
