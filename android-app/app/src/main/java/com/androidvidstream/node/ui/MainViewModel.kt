package com.androidvidstream.node.ui

import androidx.lifecycle.ViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

enum class ConnectionState(val label: String) {
    DISCONNECTED("Disconnected"),
    ARMED("Armed"),
    STREAMING("Streaming"),
}

enum class TransportMode(val badgeLabel: String) {
    WIRELESS("TLS Wi-Fi"),
    USB("USB"),
}

data class DiscoveredDesktopHost(
    val hostName: String,
    val ipAddress: String,
    val port: Int = 27183,
    val fingerprintPrefix: String = "",
)

data class MainUiState(
    val connectionState: ConnectionState = ConnectionState.DISCONNECTED,
    val transportMode: TransportMode = TransportMode.WIRELESS,
    val discoveredHosts: List<DiscoveredDesktopHost> = emptyList(),
    val selectedHost: DiscoveredDesktopHost? = null,
    val manualHostIp: String = "",
    val pinInput: String = "",
    val trustedDesktopName: String? = null,
    val trustedDesktopIp: String? = null,
    val isBlackoutEnabled: Boolean = false,
    val hasCameraPermission: Boolean = false,
    val hasNotificationPermission: Boolean = false,
    val isBatteryOptimizationIgnored: Boolean = false,
    val fps: Double = 0.0,
    val bitrateMbps: Double = 0.0,
    val batteryPercent: Int = 100,
    val batteryTempC: Double = 0.0,
    val statusDetail: String = "Select Wireless or USB to arm camera service.",
    val errorMessage: String? = null,
) {
    val isPinValid: Boolean get() = pinInput.length == 6 && pinInput.all { it.isDigit() }
    val hasTrustedDesktop: Boolean get() = !trustedDesktopName.isNullOrBlank()
    val needsOnboarding: Boolean get() = !hasCameraPermission || !hasNotificationPermission || !isBatteryOptimizationIgnored
    val canArmWireless: Boolean get() = hasCameraPermission && (selectedHost != null || manualHostIp.isNotBlank())
    val canArmUsb: Boolean get() = hasCameraPermission
}

class MainViewModel : ViewModel() {
    private val _uiState = MutableStateFlow(MainUiState())
    val uiState: StateFlow<MainUiState> = _uiState.asStateFlow()

    fun selectTransportMode(mode: TransportMode) {
        _uiState.update { state ->
            state.copy(
                transportMode = mode,
                errorMessage = null,
                statusDetail = when (mode) {
                    TransportMode.WIRELESS -> "Searching LAN for Desktop host (_androidvidstream._tcp)..."
                    TransportMode.USB -> "Ready to listen on 127.0.0.1:27184 for Desktop ADB tunnel."
                },
            )
        }
    }

    fun updatePinInput(raw: String) {
        val sanitized = raw.filter { it.isDigit() }.take(6)
        _uiState.update { it.copy(pinInput = sanitized, errorMessage = null) }
    }

    fun updateManualHostIp(ip: String) {
        _uiState.update { it.copy(manualHostIp = ip.trim(), errorMessage = null) }
    }

    fun setDiscoveredHosts(hosts: List<DiscoveredDesktopHost>) {
        _uiState.update { state ->
            val currentSelection = state.selectedHost
            val nextSelection = when {
                currentSelection != null && hosts.any { it.ipAddress == currentSelection.ipAddress } -> currentSelection
                else -> hosts.firstOrNull()
            }
            state.copy(discoveredHosts = hosts, selectedHost = nextSelection)
        }
    }

    fun selectHost(host: DiscoveredDesktopHost) {
        _uiState.update { it.copy(selectedHost = host, errorMessage = null) }
    }

    fun updateTrustedDesktop(hostName: String?, ipAddress: String?) {
        _uiState.update {
            it.copy(
                trustedDesktopName = hostName,
                trustedDesktopIp = ipAddress,
            )
        }
    }

    fun toggleBlackout(enabled: Boolean? = null) {
        _uiState.update { it.copy(isBlackoutEnabled = enabled ?: !it.isBlackoutEnabled) }
    }

    fun updatePermissions(
        cameraGranted: Boolean,
        notificationGranted: Boolean,
        batteryOptimizationIgnored: Boolean,
    ) {
        _uiState.update {
            it.copy(
                hasCameraPermission = cameraGranted,
                hasNotificationPermission = notificationGranted,
                isBatteryOptimizationIgnored = batteryOptimizationIgnored,
            )
        }
    }

    fun updateBatteryTelemetry(percent: Int, tempC: Double) {
        _uiState.update {
            it.copy(
                batteryPercent = percent.coerceIn(0, 100),
                batteryTempC = tempC,
            )
        }
    }

    fun updateStreamTelemetry(fps: Double, bitrateMbps: Double) {
        _uiState.update { it.copy(fps = fps, bitrateMbps = bitrateMbps) }
    }

    fun setConnectionState(state: ConnectionState, detail: String? = null) {
        _uiState.update { current ->
            current.copy(
                connectionState = state,
                statusDetail = detail ?: current.statusDetail,
                fps = if (state == ConnectionState.STREAMING) current.fps else 0.0,
                bitrateMbps = if (state == ConnectionState.STREAMING) current.bitrateMbps else 0.0,
            )
        }
    }

    fun reportError(message: String) {
        _uiState.update { it.copy(errorMessage = message) }
    }

    fun dismissError() {
        _uiState.update { it.copy(errorMessage = null) }
    }
}
