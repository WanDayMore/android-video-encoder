package com.androidvidstream.node.service

import com.androidvidstream.node.ui.ConnectionState
import com.androidvidstream.node.ui.TransportMode
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

data class ServiceStatusSnapshot(
    val connectionState: ConnectionState = ConnectionState.DISCONNECTED,
    val transportMode: TransportMode = TransportMode.WIRELESS,
    val fps: Double = 0.0,
    val bitrateMbps: Double = 0.0,
    val statusDetail: String = "Select Wireless or USB to arm camera service.",
    val errorMessage: String? = null,
)

/**
 * Process-wide observable state bridge between [CameraStreamService] and Compose UI.
 */
object StreamServiceState {
    private val _status = MutableStateFlow(ServiceStatusSnapshot())
    val status: StateFlow<ServiceStatusSnapshot> = _status.asStateFlow()

    fun updateState(
        connectionState: ConnectionState,
        transportMode: TransportMode? = null,
        detail: String? = null,
        clearError: Boolean = false,
    ) {
        _status.update { current ->
            current.copy(
                connectionState = connectionState,
                transportMode = transportMode ?: current.transportMode,
                statusDetail = detail ?: current.statusDetail,
                fps = if (connectionState == ConnectionState.STREAMING) current.fps else 0.0,
                bitrateMbps = if (connectionState == ConnectionState.STREAMING) current.bitrateMbps else 0.0,
                errorMessage = if (clearError) null else current.errorMessage,
            )
        }
    }

    fun updateTelemetry(fps: Double, bitrateMbps: Double) {
        _status.update { current ->
            if (current.connectionState == ConnectionState.STREAMING) {
                current.copy(fps = fps, bitrateMbps = bitrateMbps)
            } else {
                current
            }
        }
    }

    fun reportError(message: String) {
        _status.update { it.copy(errorMessage = message) }
    }

    fun clearError() {
        _status.update { it.copy(errorMessage = null) }
    }

    fun reset() {
        _status.value = ServiceStatusSnapshot()
    }
}
