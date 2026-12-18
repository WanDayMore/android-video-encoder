package com.androidvidstream.node.service

import com.androidvidstream.node.ui.ConnectionState
import com.androidvidstream.node.ui.TransportMode
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Before
import org.junit.Test

class StreamServiceStateTest {

    @Before
    fun setUp() {
        StreamServiceState.reset()
    }

    @Test
    fun stateTransitions_updateTelemetryAndResetOnDisconnect() {
        StreamServiceState.updateState(
            connectionState = ConnectionState.ARMED,
            transportMode = TransportMode.USB,
            detail = "USB armed",
            clearError = true,
        )
        assertEquals(ConnectionState.ARMED, StreamServiceState.status.value.connectionState)
        assertEquals(TransportMode.USB, StreamServiceState.status.value.transportMode)

        // Telemetry ignored while not streaming
        StreamServiceState.updateTelemetry(fps = 30.0, bitrateMbps = 3.0)
        assertEquals(0.0, StreamServiceState.status.value.fps, 0.001)

        StreamServiceState.updateState(ConnectionState.STREAMING, detail = "Streaming")
        StreamServiceState.updateTelemetry(fps = 29.8, bitrateMbps = 3.1)
        assertEquals(29.8, StreamServiceState.status.value.fps, 0.001)
        assertEquals(3.1, StreamServiceState.status.value.bitrateMbps, 0.001)

        StreamServiceState.reportError("Transient error")
        assertEquals("Transient error", StreamServiceState.status.value.errorMessage)
        StreamServiceState.clearError()
        assertNull(StreamServiceState.status.value.errorMessage)

        StreamServiceState.updateState(ConnectionState.DISCONNECTED, detail = "Stopped")
        assertEquals(ConnectionState.DISCONNECTED, StreamServiceState.status.value.connectionState)
        assertEquals(0.0, StreamServiceState.status.value.fps, 0.001)
        assertEquals(0.0, StreamServiceState.status.value.bitrateMbps, 0.001)
    }
}
