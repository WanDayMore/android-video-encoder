package com.androidvidstream.node.network

import com.androidvidstream.node.camera.CameraLens
import com.androidvidstream.node.camera.CameraStreamEngine
import com.androidvidstream.node.camera.EncodedVideoChunk
import com.androidvidstream.node.camera.StreamEngineConfig
import com.androidvidstream.node.protocol.ControlMessage
import com.androidvidstream.node.protocol.ControlMessageCodec
import com.androidvidstream.node.protocol.PacketFlags
import com.androidvidstream.node.protocol.PacketFramer
import com.androidvidstream.node.protocol.PacketType
import java.io.IOException
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

data class BatterySnapshot(
    val percent: Int = 100,
    val tempC: Double = 30.0,
)

/**
 * Runs the remote-control receive loop on an established [TransportSession] (Wireless TLS or USB),
 * dispatching Desktop camera commands to [CameraStreamEngine], echoing heartbeats, and streaming
 * encoded H.264 packets via a bounded anti-bufferbloat send queue so Wi-Fi jitter drops stale
 * non-keyframes instead of accumulating multi-frame lag.
 */
class RemoteSessionController(
    private val session: TransportSession,
    private val engine: CameraStreamEngine,
    private val batteryProvider: () -> BatterySnapshot = { BatterySnapshot() },
    private val onStreamingChanged: (Boolean) -> Unit = {},
    private val onTelemetryUpdated: (fps: Double, bitrateMbps: Double) -> Unit = { _, _ -> },
    private val onError: (String) -> Unit = {},
) {
    private val writeLock = Any()
    private val closed = AtomicBoolean(false)

    // Bounded low-latency video send queue (capacity 8, drop threshold 6) decoupled from MediaCodec.Callback:
    // absorbs normal SPS/PPS + IDR micro-bursts cleanly while still shedding stale P-frames on true Wi-Fi stalls.
    private val videoSendQueue = ArrayBlockingQueue<EncodedVideoChunk>(8)
    private val awaitingKeyframeAfterDrop = AtomicBoolean(false)
    private val videoSenderExecutor: ExecutorService = Executors.newSingleThreadExecutor { r ->
        Thread(r, "AndroidVidStream-VideoSender").apply { isDaemon = true }
    }

    private val framesInWindow = AtomicInteger(0)
    private val bytesInWindow = AtomicLong(0L)
    private val lastTelemetryMs = AtomicLong(System.currentTimeMillis())

    fun runLoop() {
        val senderFuture = videoSenderExecutor.submit(::videoSendLoop)
        try {
            while (!closed.get()) {
                val packet = PacketFramer.readPacket(session.input) ?: break
                when (packet.header.type) {
                    PacketType.HEARTBEAT_PING -> {
                        synchronized(writeLock) {
                            PacketFramer.writePacket(
                                output = session.output,
                                type = PacketType.HEARTBEAT_PONG,
                                payload = ByteArray(0),
                                timestampMs = packet.header.timestampMs,
                                flags = 0,
                            )
                            session.output.flush()
                        }
                    }

                    PacketType.CONTROL_JSON -> {
                        val msg = ControlMessageCodec.deserialize(packet.payload)
                        handleControlMessage(msg)
                    }

                    else -> Unit
                }
            }
        } catch (ex: Exception) {
            if (!closed.get()) {
                onError(ex.message ?: "Session closed unexpectedly.")
            }
        } finally {
            stopStreamingAndCleanup()
            senderFuture.cancel(true)
            videoSenderExecutor.shutdownNow()
        }
    }

    private fun handleControlMessage(message: ControlMessage) {
        when (message) {
            is ControlMessage.CmdStartStream -> {
                val cfg = StreamEngineConfig(
                    lens = CameraLens.fromWire(message.lens),
                    width = message.width,
                    height = message.height,
                    fps = message.fps,
                    bitrateBps = message.bitrateBps,
                )
                videoSendQueue.clear()
                awaitingKeyframeAfterDrop.set(false)
                framesInWindow.set(0)
                bytesInWindow.set(0L)
                lastTelemetryMs.set(System.currentTimeMillis())

                engine.start(
                    config = cfg,
                    onEncodedChunk = ::enqueueEncodedVideoChunk,
                    onError = { err -> onError("Camera/Encoder error: ${err.message}") },
                )
                onStreamingChanged(true)
            }

            ControlMessage.CmdStopStream -> {
                videoSendQueue.clear()
                engine.stop()
                onStreamingChanged(false)
                onTelemetryUpdated(0.0, 0.0)
            }

            is ControlMessage.CmdSwitchCamera -> {
                videoSendQueue.clear()
                awaitingKeyframeAfterDrop.set(false)
                engine.switchLens(CameraLens.fromWire(message.lens))
            }

            is ControlMessage.CmdSetResolution -> {
                videoSendQueue.clear()
                awaitingKeyframeAfterDrop.set(false)
                engine.updateConfig(
                    width = message.width,
                    height = message.height,
                    fps = message.fps,
                    bitrateBps = message.bitrateBps,
                )
            }

            else -> Unit
        }
    }

    /**
     * Non-blocking enqueue called from MediaCodec.Callback.
     * Drops stale P-frames under Wi-Fi backpressure and requests an immediate IDR sync frame
     * while always preserving SPS/PPS config and IDR keyframes.
     */
    internal fun enqueueEncodedVideoChunk(chunk: EncodedVideoChunk): Boolean {
        if (closed.get()) return false

        if (chunk.isConfig) {
            while (!videoSendQueue.offer(chunk)) {
                videoSendQueue.poll() ?: break
            }
            return true
        }

        if (chunk.isKeyframe) {
            awaitingKeyframeAfterDrop.set(false)
            // Evict all stale non-config video frames so the fresh IDR goes out immediately.
            while (true) {
                val head = videoSendQueue.peek()
                if (head != null && !head.isConfig) {
                    videoSendQueue.poll()
                } else {
                    break
                }
            }
            return videoSendQueue.offer(chunk)
        }

        // Non-keyframe P-frame: skip while waiting for clean IDR recovery or when queue has backlog.
        if (awaitingKeyframeAfterDrop.get()) {
            return false
        }

        if (videoSendQueue.size >= 6 || !videoSendQueue.offer(chunk)) {
            awaitingKeyframeAfterDrop.set(true)
            engine.requestSyncFrame()
            return false
        }

        return true
    }

    private fun videoSendLoop() {
        while (!closed.get() && !Thread.currentThread().isInterrupted) {
            val chunk = try {
                videoSendQueue.poll(100, TimeUnit.MILLISECONDS)
            } catch (_: InterruptedException) {
                break
            } ?: continue

            sendEncodedVideoChunk(chunk)
        }
    }

    private fun sendEncodedVideoChunk(chunk: EncodedVideoChunk) {
        if (closed.get()) return
        try {
            val packetType = if (chunk.isConfig) PacketType.VIDEO_CONFIG else PacketType.VIDEO_FRAME
            val rawFlags = when {
                chunk.isConfig -> PacketFlags.CONFIG
                chunk.isKeyframe -> PacketFlags.KEYFRAME
                else -> PacketFlags.NONE
            }
            val flags = PacketFlags.combine(rawFlags, chunk.orientation)

            synchronized(writeLock) {
                PacketFramer.writePacket(
                    output = session.output,
                    type = packetType,
                    payload = chunk.buffer,
                    timestampMs = chunk.timestampMs,
                    flags = flags,
                    offset = 0,
                    length = chunk.length,
                )
                session.output.flush()
            }

            if (!chunk.isConfig) {
                framesInWindow.incrementAndGet()
                bytesInWindow.addAndGet(chunk.length.toLong())
                maybeEmitTelemetry(chunk.timestampMs)
            }
        } catch (ex: IOException) {
            if (!closed.get()) {
                onError("Video write failed: ${ex.message}")
                close()
            }
        }
    }

    private fun maybeEmitTelemetry(timestampMs: Long) {
        val now = System.currentTimeMillis()
        val prev = lastTelemetryMs.get()
        val elapsedMs = now - prev
        if (elapsedMs < 1000L) return
        if (!lastTelemetryMs.compareAndSet(prev, now)) return

        val frames = framesInWindow.getAndSet(0)
        val bytes = bytesInWindow.getAndSet(0L)
        val fps = frames * 1000.0 / elapsedMs
        val bitrateBps = ((bytes * 8L * 1000L) / elapsedMs).toInt()
        val battery = batteryProvider()

        onTelemetryUpdated(fps, bitrateBps / 1_000_000.0)

        runCatching {
            synchronized(writeLock) {
                ControlMessageCodec.writeControl(
                    output = session.output,
                    message = ControlMessage.Telemetry(
                        fps = fps,
                        bitrateBps = bitrateBps,
                        batteryPercent = battery.percent,
                        batteryTempC = battery.tempC,
                    ),
                    timestampMs = timestampMs,
                )
                session.output.flush()
            }
        }
    }

    fun close() {
        if (closed.compareAndSet(false, true)) {
            videoSendQueue.clear()
            runCatching { session.close() }
        }
    }

    private fun stopStreamingAndCleanup() {
        closed.set(true)
        videoSendQueue.clear()
        runCatching { engine.stop() }
        onStreamingChanged(false)
        onTelemetryUpdated(0.0, 0.0)
        runCatching { session.close() }
    }
}
