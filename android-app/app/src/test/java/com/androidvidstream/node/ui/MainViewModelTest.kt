package com.androidvidstream.node.ui

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class MainViewModelTest {

    @Test
    fun pinInput_sanitizesNonDigitsAndEnforcesSixDigits() {
        val vm = MainViewModel()

        vm.updatePinInput("12a3-456789")
        assertEquals("123456", vm.uiState.value.pinInput)
        assertTrue(vm.uiState.value.isPinValid)

        vm.updatePinInput("42")
        assertEquals("42", vm.uiState.value.pinInput)
        assertFalse(vm.uiState.value.isPinValid)
    }

    @Test
    fun transportSelectionAndBlackout_updateStateCleanly() {
        val vm = MainViewModel()

        vm.selectTransportMode(TransportMode.USB)
        assertEquals(TransportMode.USB, vm.uiState.value.transportMode)
        assertEquals("USB", vm.uiState.value.transportMode.badgeLabel)

        assertFalse(vm.uiState.value.isBlackoutEnabled)
        vm.toggleBlackout()
        assertTrue(vm.uiState.value.isBlackoutEnabled)
        vm.toggleBlackout(false)
        assertFalse(vm.uiState.value.isBlackoutEnabled)
    }

    @Test
    fun permissionsAndTelemetry_updateOnboardingAndStats() {
        val vm = MainViewModel()
        assertTrue(vm.uiState.value.needsOnboarding)

        vm.updatePermissions(
            cameraGranted = true,
            notificationGranted = true,
            batteryOptimizationIgnored = true,
        )
        assertFalse(vm.uiState.value.needsOnboarding)
        assertTrue(vm.uiState.value.canArmUsb)

        vm.setDiscoveredHosts(
            listOf(DiscoveredDesktopHost("STUDIO-PC", "192.168.1.50", 27183, "0123456789abcdef")),
        )
        assertTrue(vm.uiState.value.canArmWireless)
        assertEquals("STUDIO-PC", vm.uiState.value.selectedHost?.hostName)

        vm.updateBatteryTelemetry(percent = 87, tempC = 33.5)
        vm.setConnectionState(ConnectionState.STREAMING)
        vm.updateStreamTelemetry(fps = 30.0, bitrateMbps = 3.2)

        assertEquals(87, vm.uiState.value.batteryPercent)
        assertEquals(33.5, vm.uiState.value.batteryTempC, 0.001)
        assertEquals(30.0, vm.uiState.value.fps, 0.001)
        assertEquals(3.2, vm.uiState.value.bitrateMbps, 0.001)

        // Returning to DISCONNECTED zeroes live FPS and bitrate
        vm.setConnectionState(ConnectionState.DISCONNECTED)
        assertEquals(0.0, vm.uiState.value.fps, 0.001)
        assertEquals(0.0, vm.uiState.value.bitrateMbps, 0.001)
    }
}
