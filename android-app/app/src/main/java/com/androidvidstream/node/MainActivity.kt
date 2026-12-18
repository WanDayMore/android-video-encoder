package com.androidvidstream.node

import android.Manifest
import android.annotation.SuppressLint
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.net.Uri
import android.os.BatteryManager
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.core.content.ContextCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import com.androidvidstream.node.network.MdnsDesktopDiscovery
import com.androidvidstream.node.protocol.ProtocolConstants
import com.androidvidstream.node.security.EncryptedPairingStore
import com.androidvidstream.node.service.CameraStreamService
import com.androidvidstream.node.service.StreamServiceState
import com.androidvidstream.node.ui.ConnectionState
import com.androidvidstream.node.ui.DiscoveredDesktopHost
import com.androidvidstream.node.ui.MainScreen
import com.androidvidstream.node.ui.MainViewModel
import com.androidvidstream.node.ui.TransportMode
import com.androidvidstream.node.ui.theme.AndroidVidStreamTheme
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {

    private val viewModel: MainViewModel by viewModels()
    private lateinit var mdnsDiscovery: MdnsDesktopDiscovery
    private lateinit var pairingStore: EncryptedPairingStore
    private var userExplicitlyPaused = false

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions(),
    ) {
        refreshPermissionState()
        ensureAlwaysReadyIfPermitted()
    }

    private val batteryReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent == null) return
            val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
            val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 100)
            val tempTenths = intent.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, 0)
            if (level >= 0 && scale > 0) {
                viewModel.updateBatteryTelemetry(
                    percent = (level * 100) / scale,
                    tempC = tempTenths / 10.0,
                )
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        pairingStore = EncryptedPairingStore(this)
        mdnsDiscovery = MdnsDesktopDiscovery(this) { hosts ->
            runOnUiThread { onMdnsHostsDiscovered(hosts) }
        }

        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                StreamServiceState.status.collect { snapshot ->
                    viewModel.setConnectionState(snapshot.connectionState, snapshot.statusDetail)
                    viewModel.updateStreamTelemetry(snapshot.fps, snapshot.bitrateMbps)
                    refreshTrustedDesktopSummary()
                    if (snapshot.errorMessage != null) {
                        viewModel.reportError(snapshot.errorMessage)
                    }
                }
            }
        }

        setContent {
            AndroidVidStreamTheme {
                val state by viewModel.uiState.collectAsState()
                MainScreen(
                    state = state,
                    onSelectTransport = ::handleSelectTransport,
                    onSelectHost = viewModel::selectHost,
                    onManualHostIpChange = viewModel::updateManualHostIp,
                    onPinChange = viewModel::updatePinInput,
                    onArmOrDisconnect = ::handleArmOrDisconnect,
                    onForgetTrustedDesktop = ::handleForgetTrustedDesktop,
                    onToggleBlackout = { viewModel.toggleBlackout() },
                    onRequestPermissions = ::requestRuntimePermissions,
                    onRequestBatteryExemption = ::requestIgnoreBatteryOptimizations,
                    onDismissError = {
                        StreamServiceState.clearError()
                        viewModel.dismissError()
                    },
                )
            }
        }
    }

    override fun onResume() {
        super.onResume()
        refreshPermissionState()
        refreshTrustedDesktopSummary()
        registerReceiver(batteryReceiver, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
        mdnsDiscovery.start()
        ensureAlwaysReadyIfPermitted()
    }

    override fun onPause() {
        super.onPause()
        runCatching { unregisterReceiver(batteryReceiver) }
        mdnsDiscovery.stop()
    }

    private fun onMdnsHostsDiscovered(hosts: List<DiscoveredDesktopHost>) {
        viewModel.setDiscoveredHosts(hosts)
        if (userExplicitlyPaused || !viewModel.uiState.value.hasCameraPermission) return

        // If our trusted Desktop appears on LAN (even at a new DHCP IP), notify the always-ready service immediately.
        val matchedTrustedHost = hosts.firstOrNull { host ->
            host.fingerprintPrefix.isNotBlank() &&
                pairingStore.findByFingerprintPrefix(host.fingerprintPrefix) != null
        } ?: return

        val intent = CameraStreamService.createAlwaysReadyIntent(
            context = this,
            hostIp = matchedTrustedHost.ipAddress,
            port = matchedTrustedHost.port,
            hostName = matchedTrustedHost.hostName,
            fpPrefix = matchedTrustedHost.fingerprintPrefix,
        )
        ContextCompat.startForegroundService(this, intent)
    }

    private fun ensureAlwaysReadyIfPermitted() {
        if (userExplicitlyPaused) return
        val current = viewModel.uiState.value
        if (!current.hasCameraPermission) return
        if (StreamServiceState.status.value.connectionState != ConnectionState.DISCONNECTED) return

        val trusted = pairingStore.getPrimaryTrustedDesktop()
        val intent = CameraStreamService.createAlwaysReadyIntent(
            context = this,
            hostIp = trusted?.lastIp?.ifBlank { null },
            port = trusted?.port ?: ProtocolConstants.WIRELESS_PORT,
            hostName = trusted?.hostName,
            fpPrefix = trusted?.serverCertFingerprintHex?.take(16),
        )
        ContextCompat.startForegroundService(this, intent)
    }

    private fun handleSelectTransport(mode: TransportMode) {
        viewModel.selectTransportMode(mode)
    }

    private fun handleForgetTrustedDesktop() {
        pairingStore.clearAll()
        refreshTrustedDesktopSummary()
        viewModel.updatePinInput("")
        startService(CameraStreamService.createDisconnectIntent(this))
        userExplicitlyPaused = false
        ensureAlwaysReadyIfPermitted()
    }

    private fun handleArmOrDisconnect() {
        val current = viewModel.uiState.value
        if (current.connectionState != ConnectionState.DISCONNECTED) {
            userExplicitlyPaused = true
            startService(CameraStreamService.createDisconnectIntent(this))
            return
        }

        userExplicitlyPaused = false
        if (!current.hasCameraPermission) {
            viewModel.reportError("Grant Camera permission before starting standby.")
            return
        }

        if (current.transportMode == TransportMode.USB || current.hasTrustedDesktop) {
            ensureAlwaysReadyIfPermitted()
            return
        }

        val targetHost = current.selectedHost
        val hostIp = targetHost?.ipAddress ?: current.manualHostIp
        val hostName = targetHost?.hostName ?: hostIp
        val port = targetHost?.port ?: ProtocolConstants.WIRELESS_PORT
        val fpPrefix = targetHost?.fingerprintPrefix?.ifBlank { null }

        if (hostIp.isBlank()) {
            viewModel.reportError("Select a discovered Desktop host or enter its LAN IP address.")
            return
        }

        if (!current.isPinValid) {
            viewModel.reportError("Enter the one-time 6-digit Desktop PIN to establish persistent trust.")
            return
        }

        val intent = CameraStreamService.createWirelessStartIntent(
            context = this,
            hostIp = hostIp,
            port = port,
            pin = current.pinInput,
            fpPrefix = fpPrefix,
            hostName = hostName,
        )
        ContextCompat.startForegroundService(this, intent)
    }

    private fun refreshTrustedDesktopSummary() {
        val trusted = pairingStore.getPrimaryTrustedDesktop()
        viewModel.updateTrustedDesktop(trusted?.hostName, trusted?.lastIp?.ifBlank { null })
    }

    private fun refreshPermissionState() {
        val cameraGranted = ContextCompat.checkSelfPermission(
            this,
            Manifest.permission.CAMERA,
        ) == PackageManager.PERMISSION_GRANTED

        val notificationGranted = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            ContextCompat.checkSelfPermission(
                this,
                Manifest.permission.POST_NOTIFICATIONS,
            ) == PackageManager.PERMISSION_GRANTED
        } else {
            true
        }

        val powerManager = getSystemService(PowerManager::class.java)
        val batteryIgnored = powerManager?.isIgnoringBatteryOptimizations(packageName) ?: true

        viewModel.updatePermissions(
            cameraGranted = cameraGranted,
            notificationGranted = notificationGranted,
            batteryOptimizationIgnored = batteryIgnored,
        )
    }

    private fun requestRuntimePermissions() {
        val required = buildList {
            add(Manifest.permission.CAMERA)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                add(Manifest.permission.POST_NOTIFICATIONS)
            }
        }
        permissionLauncher.launch(required.toTypedArray())
    }

    @SuppressLint("BatteryLife")
    private fun requestIgnoreBatteryOptimizations() {
        val intent = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS).apply {
            data = Uri.parse("package:$packageName")
        }
        runCatching { startActivity(intent) }
    }
}
