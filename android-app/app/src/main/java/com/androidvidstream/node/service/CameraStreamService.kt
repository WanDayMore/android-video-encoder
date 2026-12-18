package com.androidvidstream.node.service

import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.ServiceInfo
import android.os.BatteryManager
import android.os.Build
import androidx.core.app.ServiceCompat
import androidx.lifecycle.LifecycleService
import com.androidvidstream.node.camera.CameraXStreamEngine
import com.androidvidstream.node.network.BatterySnapshot
import com.androidvidstream.node.network.RemoteSessionController
import com.androidvidstream.node.network.TransportSession
import com.androidvidstream.node.network.UsbLoopbackServer
import com.androidvidstream.node.network.WirelessTlsClient
import com.androidvidstream.node.protocol.ProtocolConstants
import com.androidvidstream.node.security.EncryptedPairingStore
import com.androidvidstream.node.ui.ConnectionState
import com.androidvidstream.node.ui.TransportMode
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Camera ForegroundService (`foregroundServiceType="camera"`) running in always-ready passive standby:
 * - Keeps USB loopback (127.0.0.1:27184) armed AND auto-reconnects to trusted Wireless Desktop
 *   via zero-PIN `HELLO` across app lifecycles.
 * - Keeps camera hardware completely closed until Desktop sends `CMD_START_STREAM`.
 * - Holds PARTIAL_WAKE_LOCK + WifiLock while active and releases deterministically on stop/destroy.
 */
class CameraStreamService : LifecycleService() {

    private lateinit var wakeLockManager: WakeLockManager
    private lateinit var cameraEngine: CameraXStreamEngine
    private lateinit var pairingStore: EncryptedPairingStore
    private lateinit var wirelessExecutor: ExecutorService
    private lateinit var usbExecutor: ExecutorService

    private val stopping = AtomicBoolean(false)
    private val usbLoopRunning = AtomicBoolean(false)
    private val wirelessLoopRunning = AtomicBoolean(false)
    private val sessionLock = Any()

    @Volatile
    private var activeUsbServer: UsbLoopbackServer? = null

    @Volatile
    private var activeController: RemoteSessionController? = null

    @Volatile
    private var activeTransportLabel: String = "Standby"

    @Volatile
    private var preferredWirelessIp: String? = null

    @Volatile
    private var preferredWirelessPort: Int = ProtocolConstants.WIRELESS_PORT

    @Volatile
    private var preferredWirelessHostName: String? = null

    @Volatile
    private var preferredWirelessFpPrefix: String? = null

    @Volatile
    private var pendingOneTimePin: String? = null

    override fun onCreate() {
        super.onCreate()
        wakeLockManager = WakeLockManager(this)
        cameraEngine = CameraXStreamEngine(this, this)
        pairingStore = EncryptedPairingStore(this)
        wirelessExecutor = Executors.newSingleThreadExecutor { r -> Thread(r, "AVS-WirelessLoop") }
        usbExecutor = Executors.newSingleThreadExecutor { r -> Thread(r, "AVS-UsbLoop") }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        super.onStartCommand(intent, flags, startId)
        val action = intent?.action ?: ACTION_START_ALWAYS_READY

        when (action) {
            ACTION_DISCONNECT -> {
                teardownAndStopSelf("Disconnected by user.")
            }

            ACTION_START_ALWAYS_READY -> {
                val hintIp = intent?.getStringExtra(EXTRA_HOST_IP)
                val hintPort = intent?.getIntExtra(EXTRA_PORT, ProtocolConstants.WIRELESS_PORT)
                    ?: ProtocolConstants.WIRELESS_PORT
                val hintName = intent?.getStringExtra(EXTRA_HOST_NAME)
                val hintFp = intent?.getStringExtra(EXTRA_FP_PREFIX)
                startAlwaysReadyStandby(hintIp, hintPort, hintName, hintFp)
            }

            ACTION_START_WIRELESS -> {
                val hostIp = intent?.getStringExtra(EXTRA_HOST_IP).orEmpty()
                val port = intent?.getIntExtra(EXTRA_PORT, ProtocolConstants.WIRELESS_PORT)
                    ?: ProtocolConstants.WIRELESS_PORT
                val pin = intent?.getStringExtra(EXTRA_PIN)
                val fpPrefix = intent?.getStringExtra(EXTRA_FP_PREFIX)
                val hostName = intent?.getStringExtra(EXTRA_HOST_NAME) ?: hostIp
                if (hostIp.isBlank()) {
                    StreamServiceState.reportError("Desktop IP address is required for Wireless pairing.")
                    return START_STICKY
                }
                pairAndArmWireless(hostIp, port, hostName, pin, fpPrefix)
            }

            ACTION_START_USB -> {
                val port = intent?.getIntExtra(EXTRA_PORT, ProtocolConstants.USB_PORT)
                    ?: ProtocolConstants.USB_PORT
                startAlwaysReadyStandby(null, port, null, null)
            }
        }

        return START_STICKY
    }

    private fun promoteForeground(isStreaming: Boolean, transportLabel: String) {
        activeTransportLabel = transportLabel
        val notification = StreamNotificationFactory.build(this, isStreaming, transportLabel)
        ServiceCompat.startForeground(
            this,
            StreamNotificationFactory.NOTIFICATION_ID,
            notification,
            ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA,
        )
    }

    private fun refreshNotification(isStreaming: Boolean, transportLabel: String = activeTransportLabel) {
        activeTransportLabel = transportLabel
        val manager = getSystemService(NotificationManager::class.java) ?: return
        manager.notify(
            StreamNotificationFactory.NOTIFICATION_ID,
            StreamNotificationFactory.build(this, isStreaming, transportLabel),
        )
    }

    private fun startAlwaysReadyStandby(
        hintIp: String?,
        hintPort: Int,
        hintName: String?,
        hintFp: String?,
    ) {
        stopping.set(false)
        val trusted = pairingStore.getPrimaryTrustedDesktop()
        if (!hintIp.isNullOrBlank()) {
            preferredWirelessIp = hintIp
            preferredWirelessPort = hintPort
            preferredWirelessHostName = hintName ?: trusted?.hostName ?: hintIp
            preferredWirelessFpPrefix = hintFp ?: trusted?.serverCertFingerprintHex?.take(16)
        } else if (trusted != null && trusted.lastIp.isNotBlank()) {
            preferredWirelessIp = trusted.lastIp
            preferredWirelessPort = trusted.port
            preferredWirelessHostName = trusted.hostName
            preferredWirelessFpPrefix = trusted.serverCertFingerprintHex.take(16)
        }

        val hasTrusted = trusted != null
        promoteForeground(isStreaming = false, transportLabel = if (hasTrusted) "Auto-Ready" else "USB Ready")
        wakeLockManager.acquire(includeWifiLock = hasTrusted)

        if (activeController == null) {
            StreamServiceState.updateState(
                connectionState = ConnectionState.ARMED,
                transportMode = if (hasTrusted) TransportMode.WIRELESS else TransportMode.USB,
                detail = if (hasTrusted) {
                    "Always-ready standby — auto-connecting to ${trusted!!.hostName} (USB also armed)."
                } else {
                    "USB listener armed (127.0.0.1:27184). Pair once on Wireless to enable zero-PIN Wi-Fi."
                },
                clearError = true,
            )
        }

        ensureUsbListenerLoop(ProtocolConstants.USB_PORT)
        if (hasTrusted && !preferredWirelessIp.isNullOrBlank()) {
            ensureWirelessAutoConnectLoop()
        }
    }

    private fun pairAndArmWireless(
        hostIp: String,
        port: Int,
        hostName: String,
        pin: String?,
        fpPrefix: String?,
    ) {
        stopping.set(false)
        preferredWirelessIp = hostIp
        preferredWirelessPort = port
        preferredWirelessHostName = hostName
        preferredWirelessFpPrefix = fpPrefix
        pendingOneTimePin = pin

        promoteForeground(isStreaming = false, transportLabel = "TLS Wi-Fi")
        wakeLockManager.acquire(includeWifiLock = true)

        StreamServiceState.updateState(
            connectionState = ConnectionState.ARMED,
            transportMode = TransportMode.WIRELESS,
            detail = "Pairing with $hostName ($hostIp:$port)...",
            clearError = true,
        )

        ensureUsbListenerLoop(ProtocolConstants.USB_PORT)
        ensureWirelessAutoConnectLoop()
    }

    private fun ensureUsbListenerLoop(port: Int) {
        if (!usbLoopRunning.compareAndSet(false, true)) return

        usbExecutor.execute {
            val server = UsbLoopbackServer(port)
            activeUsbServer = server
            try {
                server.start()
                while (!stopping.get()) {
                    val session = server.acceptNextClient()
                    runExclusiveSession(session, TransportMode.USB, "USB")
                }
            } catch (_: Exception) {
                // Socket closed during teardown.
            } finally {
                server.close()
                if (activeUsbServer === server) activeUsbServer = null
                usbLoopRunning.set(false)
            }
        }
    }

    private fun ensureWirelessAutoConnectLoop() {
        if (!wirelessLoopRunning.compareAndSet(false, true)) return

        wirelessExecutor.execute {
            try {
                while (!stopping.get()) {
                    val hostIp = preferredWirelessIp
                    val port = preferredWirelessPort
                    val hostName = preferredWirelessHostName ?: hostIp.orEmpty()
                    val fpPrefix = preferredWirelessFpPrefix
                    val oneTimePin = pendingOneTimePin

                    val hasTrusted = pairingStore.getPrimaryTrustedDesktop() != null
                    if (hostIp.isNullOrBlank() || (!hasTrusted && oneTimePin.isNullOrBlank())) {
                        Thread.sleep(1500)
                        continue
                    }

                    // If USB is currently streaming, pause wireless reconnect attempts until USB finishes
                    if (activeController != null) {
                        Thread.sleep(1000)
                        continue
                    }

                    try {
                        val client = WirelessTlsClient(
                            credentialStore = pairingStore,
                            deviceName = Build.MODEL ?: "Android",
                        )
                        val session = client.connect(
                            hostIp = hostIp,
                            port = port,
                            pairingPin = oneTimePin,
                            expectedFingerprintPrefix = fpPrefix,
                            hostName = hostName,
                        )
                        // One-time PIN consumed; all future reconnects use zero-PIN HELLO auto-auth
                        pendingOneTimePin = null
                        runExclusiveSession(session, TransportMode.WIRELESS, session.transportLabel)
                    } catch (ex: Exception) {
                        if (!stopping.get()) {
                            // If a one-time PIN attempt failed (wrong/expired PIN), clear it and surface error once
                            if (!oneTimePin.isNullOrBlank()) {
                                pendingOneTimePin = null
                                StreamServiceState.reportError(ex.message ?: "Wireless pairing failed.")
                            } else {
                                StreamServiceState.updateState(
                                    connectionState = ConnectionState.ARMED,
                                    transportMode = TransportMode.WIRELESS,
                                    detail = "Trusted Desktop ($hostName) offline — auto-reconnecting...",
                                )
                            }
                            Thread.sleep(2500)
                        }
                    }
                }
            } catch (_: InterruptedException) {
                // Clean exit
            } finally {
                wirelessLoopRunning.set(false)
            }
        }
    }

    private fun runExclusiveSession(
        session: TransportSession,
        mode: TransportMode,
        transportLabel: String,
    ) {
        val controller: RemoteSessionController
        synchronized(sessionLock) {
            activeController?.close()
            controller = RemoteSessionController(
                session = session,
                engine = cameraEngine,
                batteryProvider = ::readBatterySnapshot,
                onStreamingChanged = { streaming ->
                    refreshNotification(isStreaming = streaming, transportLabel = transportLabel)
                    StreamServiceState.updateState(
                        connectionState = if (streaming) ConnectionState.STREAMING else ConnectionState.ARMED,
                        transportMode = mode,
                        detail = if (streaming) {
                            "Streaming H.264 to Desktop ($transportLabel). Controlled by Desktop."
                        } else {
                            "Connected ($transportLabel) — Ready for Desktop Start Camera."
                        },
                        clearError = true,
                    )
                },
                onTelemetryUpdated = { fps, bitrateMbps ->
                    StreamServiceState.updateTelemetry(fps, bitrateMbps)
                },
                onError = { err ->
                    if (!stopping.get()) {
                        StreamServiceState.reportError(err)
                    }
                },
            )
            activeController = controller
        }

        refreshNotification(isStreaming = false, transportLabel = transportLabel)
        StreamServiceState.updateState(
            connectionState = ConnectionState.ARMED,
            transportMode = mode,
            detail = "Connected ($transportLabel) — Ready for Desktop Start Camera.",
            clearError = true,
        )

        try {
            controller.runLoop()
        } finally {
            synchronized(sessionLock) {
                if (activeController === controller) {
                    activeController = null
                }
            }
            controller.close()
            if (!stopping.get()) {
                refreshNotification(isStreaming = false, transportLabel = "Auto-Ready")
                StreamServiceState.updateState(
                    connectionState = ConnectionState.ARMED,
                    transportMode = mode,
                    detail = "Awaiting Desktop connection (auto-ready standby).",
                )
            }
        }
    }

    private fun readBatterySnapshot(): BatterySnapshot {
        val intent = registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
            ?: return BatterySnapshot()
        val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 100)
        val tempTenths = intent.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, 300)
        val pct = if (level >= 0 && scale > 0) (level * 100) / scale else 100
        return BatterySnapshot(percent = pct, tempC = tempTenths / 10.0)
    }

    private fun stopCurrentTransportOnly() {
        synchronized(sessionLock) {
            activeController?.close()
            activeController = null
        }
        activeUsbServer?.close()
        activeUsbServer = null
        cameraEngine.stop()
    }

    private fun teardownAndStopSelf(detail: String) {
        if (!stopping.compareAndSet(false, true)) {
            stopSelf()
            return
        }
        try {
            stopCurrentTransportOnly()
        } finally {
            wakeLockManager.release()
            StreamServiceState.updateState(
                connectionState = ConnectionState.DISCONNECTED,
                detail = detail,
            )
            ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
            stopSelf()
        }
    }

    override fun onDestroy() {
        stopping.set(true)
        try {
            stopCurrentTransportOnly()
            cameraEngine.release()
            wirelessExecutor.shutdownNow()
            usbExecutor.shutdownNow()
        } finally {
            wakeLockManager.release()
            StreamServiceState.updateState(
                connectionState = ConnectionState.DISCONNECTED,
                detail = "Camera service stopped.",
            )
        }
        super.onDestroy()
    }

    companion object {
        const val ACTION_START_ALWAYS_READY = "com.androidvidstream.node.action.START_ALWAYS_READY"
        const val ACTION_START_WIRELESS = "com.androidvidstream.node.action.START_WIRELESS"
        const val ACTION_START_USB = "com.androidvidstream.node.action.START_USB"
        const val ACTION_DISCONNECT = "com.androidvidstream.node.action.DISCONNECT"

        const val EXTRA_HOST_IP = "extra_host_ip"
        const val EXTRA_HOST_NAME = "extra_host_name"
        const val EXTRA_PORT = "extra_port"
        const val EXTRA_PIN = "extra_pin"
        const val EXTRA_FP_PREFIX = "extra_fp_prefix"

        fun createAlwaysReadyIntent(
            context: Context,
            hostIp: String? = null,
            port: Int = ProtocolConstants.WIRELESS_PORT,
            hostName: String? = null,
            fpPrefix: String? = null,
        ): Intent = Intent(context, CameraStreamService::class.java).apply {
            action = ACTION_START_ALWAYS_READY
            if (!hostIp.isNullOrBlank()) putExtra(EXTRA_HOST_IP, hostIp)
            putExtra(EXTRA_PORT, port)
            if (!hostName.isNullOrBlank()) putExtra(EXTRA_HOST_NAME, hostName)
            if (!fpPrefix.isNullOrBlank()) putExtra(EXTRA_FP_PREFIX, fpPrefix)
        }

        fun createWirelessStartIntent(
            context: Context,
            hostIp: String,
            port: Int,
            pin: String?,
            fpPrefix: String?,
            hostName: String? = null,
        ): Intent = Intent(context, CameraStreamService::class.java).apply {
            action = ACTION_START_WIRELESS
            putExtra(EXTRA_HOST_IP, hostIp)
            putExtra(EXTRA_PORT, port)
            if (!hostName.isNullOrBlank()) putExtra(EXTRA_HOST_NAME, hostName)
            if (!pin.isNullOrBlank()) putExtra(EXTRA_PIN, pin)
            if (!fpPrefix.isNullOrBlank()) putExtra(EXTRA_FP_PREFIX, fpPrefix)
        }

        fun createUsbStartIntent(
            context: Context,
            port: Int = ProtocolConstants.USB_PORT,
        ): Intent = Intent(context, CameraStreamService::class.java).apply {
            action = ACTION_START_USB
            putExtra(EXTRA_PORT, port)
        }

        fun createDisconnectIntent(context: Context): Intent =
            Intent(context, CameraStreamService::class.java).apply {
                action = ACTION_DISCONNECT
            }
    }
}
