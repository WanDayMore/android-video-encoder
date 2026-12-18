package com.androidvidstream.node.camera

import com.androidvidstream.node.protocol.SensorOrientation

enum class CameraLens(val wireName: String) {
    BACK("BACK"),
    FRONT("FRONT");

    companion object {
        fun fromWire(value: String): CameraLens =
            if (value.equals("FRONT", ignoreCase = true)) FRONT else BACK
    }
}

data class StreamEngineConfig(
    val lens: CameraLens = CameraLens.BACK,
    val width: Int = 1280,
    val height: Int = 720,
    val fps: Int = 30,
    val bitrateBps: Int = 3_000_000,
) {
    fun normalized(): StreamEngineConfig {
        val safeW = (width.coerceIn(320, 1920)) and 1.inv()
        val safeH = (height.coerceIn(180, 1080)) and 1.inv()
        val safeFps = fps.coerceIn(15, 60)
        val safeBitrate = bitrateBps.coerceIn(500_000, 12_000_000)
        return copy(width = safeW, height = safeH, fps = safeFps, bitrateBps = safeBitrate)
    }
}

data class EncodedVideoChunk(
    val buffer: ByteArray,
    val length: Int,
    val timestampMs: Long,
    val isConfig: Boolean,
    val isKeyframe: Boolean,
    val orientation: SensorOrientation,
)

interface CameraStreamEngine {
    val isStreaming: Boolean
    val currentConfig: StreamEngineConfig?

    fun start(
        config: StreamEngineConfig,
        onEncodedChunk: (EncodedVideoChunk) -> Unit,
        onError: (Throwable) -> Unit,
    )

    fun stop()
    fun switchLens(lens: CameraLens)
    fun updateConfig(width: Int, height: Int, fps: Int, bitrateBps: Int)
    fun requestSyncFrame() = Unit
    fun release()
}
