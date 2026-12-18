package com.androidvidstream.node.camera

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.view.Surface
import com.androidvidstream.node.protocol.SensorOrientation
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Hardware H.264 (video/avc) surface encoder tuned for livestream-grade low latency:
 * COLOR_FormatSurface, BITRATE_MODE_CBR, AVCProfileBaseline (zero DPB reorder frames),
 * KEY_MAX_B_FRAMES = 0, KEY_PRIORITY = 0 (realtime), high operating rate, 1s IDR interval,
 * on-demand IDR sync frames, and strictly zero disk writes.
 */
class H264SurfaceEncoder(
    private val config: StreamEngineConfig,
    private val orientationProvider: () -> SensorOrientation,
    private val onEncodedChunk: (EncodedVideoChunk) -> Unit,
    private val onError: (Throwable) -> Unit,
) {
    private val normalized = config.normalized()
    private val stopped = AtomicBoolean(false)
    private val startElapsedMs = SystemClock.elapsedRealtime()

    private var handlerThread: HandlerThread? = null
    private var codec: MediaCodec? = null

    var inputSurface: Surface? = null
        private set

    fun start(): Surface {
        val thread = HandlerThread("AndroidVidStream-H264Encoder").apply { start() }
        handlerThread = thread
        val handler = Handler(thread.looper)

        val encoder = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        codec = encoder

        encoder.setCallback(
            object : MediaCodec.Callback() {
                override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {
                    // Surface input mode does not use queued ByteBuffers.
                }

                override fun onOutputBufferAvailable(
                    codec: MediaCodec,
                    index: Int,
                    info: MediaCodec.BufferInfo,
                ) {
                    if (stopped.get()) {
                        runCatching { codec.releaseOutputBuffer(index, false) }
                        return
                    }

                    try {
                        val outBuf = codec.getOutputBuffer(index)
                        if (outBuf != null && info.size > 0) {
                            val frameBytes = ByteArray(info.size)
                            outBuf.position(info.offset)
                            outBuf.limit(info.offset + info.size)
                            outBuf.get(frameBytes, 0, info.size)

                            val isConfig = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                            val isKeyframe = (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0
                            val tsMs = (SystemClock.elapsedRealtime() - startElapsedMs).coerceAtLeast(0L)

                            onEncodedChunk(
                                EncodedVideoChunk(
                                    buffer = frameBytes,
                                    length = info.size,
                                    timestampMs = tsMs,
                                    isConfig = isConfig,
                                    isKeyframe = isKeyframe,
                                    orientation = orientationProvider(),
                                ),
                            )
                        }
                    } catch (ex: Throwable) {
                        if (!stopped.get()) {
                            onError(ex)
                        }
                    } finally {
                        runCatching { codec.releaseOutputBuffer(index, false) }
                    }
                }

                override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
                    if (!stopped.get()) {
                        onError(e)
                    }
                }

                override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) = Unit
            },
            handler,
        )

        configureEncoder(encoder)
        val surface = encoder.createInputSurface()
        inputSurface = surface
        encoder.start()
        return surface
    }

    /**
     * Requests an immediate IDR keyframe from the hardware encoder (used after Wi-Fi congestion drops).
     */
    fun requestSyncFrame() {
        if (stopped.get()) return
        val params = Bundle().apply {
            putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)
        }
        runCatching { codec?.setParameters(params) }
    }

    private fun configureEncoder(encoder: MediaCodec) {
        val candidates = listOf(
            // Tier 1: Full realtime low-latency Baseline profile (0 DPB reorder frames on Desktop)
            buildMediaFormat(includeBaselineProfile = true, includeRealtimeHints = true),
            // Tier 2: Baseline profile without optional operating-rate/latency vendor hints
            buildMediaFormat(includeBaselineProfile = true, includeRealtimeHints = false),
            // Tier 3: Safe universal CBR + zero B-frames fallback
            buildMediaFormat(includeBaselineProfile = false, includeRealtimeHints = false),
        )

        var lastError: Exception? = null
        for (format in candidates) {
            try {
                encoder.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                return
            } catch (ex: Exception) {
                lastError = ex
            }
        }

        throw lastError ?: IllegalStateException("Failed to configure H.264 MediaCodec encoder.")
    }

    private fun buildMediaFormat(
        includeBaselineProfile: Boolean,
        includeRealtimeHints: Boolean,
    ): MediaFormat =
        MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, normalized.width, normalized.height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, normalized.bitrateBps)
            setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
            setInteger(MediaFormat.KEY_FRAME_RATE, normalized.fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
            setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
            setInteger(MediaFormat.KEY_PRIORITY, 0) // 0 = realtime priority

            if (includeBaselineProfile) {
                setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileBaseline)
                val level = if (normalized.width > 1280 || normalized.fps > 30) {
                    MediaCodecInfo.CodecProfileLevel.AVCLevel42
                } else {
                    MediaCodecInfo.CodecProfileLevel.AVCLevel31
                }
                setInteger(MediaFormat.KEY_LEVEL, level)
            }

            if (includeRealtimeHints) {
                setInteger(MediaFormat.KEY_OPERATING_RATE, Short.MAX_VALUE.toInt())
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    setInteger(MediaFormat.KEY_LATENCY, 1)
                }
            }
        }

    fun stop() {
        if (!stopped.compareAndSet(false, true)) return

        try {
            codec?.let { mc ->
                runCatching { mc.stop() }
                runCatching { mc.release() }
            }
        } finally {
            codec = null
            runCatching { inputSurface?.release() }
            inputSurface = null
            handlerThread?.quitSafely()
            handlerThread = null
        }
    }
}
