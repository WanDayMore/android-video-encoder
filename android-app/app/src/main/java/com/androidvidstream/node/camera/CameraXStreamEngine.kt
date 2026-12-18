package com.androidvidstream.node.camera

import android.annotation.SuppressLint
import android.content.Context
import android.hardware.camera2.CaptureRequest
import android.util.Range
import android.util.Size
import androidx.annotation.OptIn
import androidx.camera.camera2.interop.Camera2Interop
import androidx.camera.camera2.interop.ExperimentalCamera2Interop
import androidx.camera.core.CameraSelector
import androidx.camera.core.Preview
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.core.content.ContextCompat
import androidx.lifecycle.LifecycleOwner
import com.androidvidstream.node.protocol.SensorOrientation
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicReference

/**
 * Binds CameraX directly to H264SurfaceEncoder's input Surface (zero-copy hardware path,
 * zero disk writes) on the provided LifecycleOwner (typically ForegroundService LifecycleService)
 * so streaming survives screen-off/lock events seamlessly.
 */
@OptIn(markerClass = [ExperimentalCamera2Interop::class])
class CameraXStreamEngine(
    context: Context,
    private val lifecycleOwner: LifecycleOwner,
) : CameraStreamEngine {

    private val appContext = context.applicationContext
    private val mainExecutor = ContextCompat.getMainExecutor(appContext)
    private val surfaceExecutor = Executors.newSingleThreadExecutor()

    private val activeOrientation = AtomicReference(SensorOrientation.DEG_0)
    private val lock = Any()

    private var cameraProvider: ProcessCameraProvider? = null
    private var encoder: H264SurfaceEncoder? = null
    private var onChunkCallback: ((EncodedVideoChunk) -> Unit)? = null
    private var onErrorCallback: ((Throwable) -> Unit)? = null

    @Volatile
    override var isStreaming: Boolean = false
        private set

    @Volatile
    override var currentConfig: StreamEngineConfig? = null
        private set

    override fun start(
        config: StreamEngineConfig,
        onEncodedChunk: (EncodedVideoChunk) -> Unit,
        onError: (Throwable) -> Unit,
    ) {
        val normalized = config.normalized()
        synchronized(lock) {
            stopInternal()
            currentConfig = normalized
            onChunkCallback = onEncodedChunk
            onErrorCallback = onError
        }

        val providerFuture = ProcessCameraProvider.getInstance(appContext)
        providerFuture.addListener(
            {
                try {
                    val provider = providerFuture.get()
                    synchronized(lock) {
                        cameraProvider = provider
                        bindCameraToEncoder(provider, normalized, onEncodedChunk, onError)
                    }
                } catch (ex: Throwable) {
                    onError(ex)
                }
            },
            mainExecutor,
        )
    }

    @SuppressLint("RestrictedApi")
    private fun bindCameraToEncoder(
        provider: ProcessCameraProvider,
        config: StreamEngineConfig,
        onEncodedChunk: (EncodedVideoChunk) -> Unit,
        onError: (Throwable) -> Unit,
    ) {
        provider.unbindAll()

        val newEncoder = H264SurfaceEncoder(
            config = config,
            orientationProvider = { activeOrientation.get() },
            onEncodedChunk = onEncodedChunk,
            onError = onError,
        )

        val encoderSurface = newEncoder.start()
        encoder = newEncoder

        val resolutionSelector = ResolutionSelector.Builder()
            .setResolutionStrategy(
                ResolutionStrategy(
                    Size(config.width, config.height),
                    ResolutionStrategy.FALLBACK_RULE_CLOSEST_HIGHER_THEN_LOWER,
                ),
            )
            .build()

        val previewBuilder = Preview.Builder()
            .setResolutionSelector(resolutionSelector)

        Camera2Interop.Extender(previewBuilder)
            .setCaptureRequestOption(
                CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE,
                Range(config.fps, config.fps),
            )

        val preview = previewBuilder.build()
        preview.setSurfaceProvider(surfaceExecutor) { request ->
            request.provideSurface(encoderSurface, surfaceExecutor) {
                // Surface released when CameraX unbinds.
            }
        }

        val selector = if (config.lens == CameraLens.FRONT) {
            CameraSelector.DEFAULT_FRONT_CAMERA
        } else {
            CameraSelector.DEFAULT_BACK_CAMERA
        }

        val camera = provider.bindToLifecycle(lifecycleOwner, selector, preview)
        activeOrientation.set(SensorOrientation.fromDegrees(camera.cameraInfo.sensorRotationDegrees))
        isStreaming = true
    }

    override fun switchLens(lens: CameraLens) {
        val existing = currentConfig ?: return
        val onChunk = onChunkCallback ?: return
        val onError = onErrorCallback ?: return
        if (existing.lens == lens && isStreaming) return
        start(existing.copy(lens = lens), onChunk, onError)
    }

    override fun updateConfig(width: Int, height: Int, fps: Int, bitrateBps: Int) {
        val existing = currentConfig ?: return
        val onChunk = onChunkCallback ?: return
        val onError = onErrorCallback ?: return
        start(
            existing.copy(width = width, height = height, fps = fps, bitrateBps = bitrateBps),
            onChunk,
            onError,
        )
    }

    override fun requestSyncFrame() {
        synchronized(lock) {
            encoder?.requestSyncFrame()
        }
    }

    override fun stop() {
        synchronized(lock) {
            stopInternal()
        }
    }

    private fun stopInternal() {
        isStreaming = false
        val provider = cameraProvider
        if (provider != null) {
            mainExecutor.execute {
                runCatching { provider.unbindAll() }
            }
        }
        encoder?.stop()
        encoder = null
    }

    override fun release() {
        stop()
        surfaceExecutor.shutdownNow()
    }
}
