package com.androidvidstream.node.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.systemBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.androidvidstream.node.ui.theme.OledColors
import java.util.Locale

@Composable
fun MainScreen(
    state: MainUiState,
    onSelectTransport: (TransportMode) -> Unit,
    onSelectHost: (DiscoveredDesktopHost) -> Unit,
    onManualHostIpChange: (String) -> Unit,
    onPinChange: (String) -> Unit,
    onArmOrDisconnect: () -> Unit,
    onForgetTrustedDesktop: () -> Unit = {},
    onToggleBlackout: () -> Unit,
    onRequestPermissions: () -> Unit,
    onRequestBatteryExemption: () -> Unit,
    onDismissError: () -> Unit,
) {
    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(OledColors.Background)
            .systemBarsPadding(),
    ) {
        Column(
            modifier = Modifier
                .fillMaxSize()
                .verticalScroll(rememberScrollState())
                .padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            // 1. Top Status Bar
            TopStatusBar(state = state)

            // Inline Error Banner (No modal dialogs)
            if (state.errorMessage != null) {
                InlineBannerCard(
                    accentColor = OledColors.StatusStreaming,
                    title = "Notice",
                    body = state.errorMessage,
                    actionLabel = "Dismiss",
                    onAction = onDismissError,
                )
            }

            // Inline Onboarding Permissions Card (No modal dialogs)
            if (state.needsOnboarding) {
                PermissionsOnboardingCard(
                    state = state,
                    onRequestPermissions = onRequestPermissions,
                    onRequestBatteryExemption = onRequestBatteryExemption,
                )
            }

            // 2. Transport & Pairing Card
            TransportAndPairingCard(
                state = state,
                onSelectTransport = onSelectTransport,
                onSelectHost = onSelectHost,
                onManualHostIpChange = onManualHostIpChange,
                onPinChange = onPinChange,
                onArmOrDisconnect = onArmOrDisconnect,
                onForgetTrustedDesktop = onForgetTrustedDesktop,
            )

            // 3. Compact 16:9 Viewfinder Preview Card + OLED Blackout toggle
            ViewfinderCard(
                state = state,
                onToggleBlackout = onToggleBlackout,
            )

            // 4. Bottom Telemetry Strip
            TelemetryStrip(state = state)
        }

        // Pure #000000 OLED Blackout Screen Saver Overlay (tap anywhere to wake UI)
        if (state.isBlackoutEnabled) {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .background(OledColors.Background)
                    .clickable(onClick = onToggleBlackout),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    text = "OLED Blackout Active\nTap anywhere to wake controls",
                    color = Color(0xFF262A30),
                    fontSize = 12.sp,
                    fontFamily = FontFamily.Monospace,
                    textAlign = TextAlign.Center,
                )
            }
        }
    }
}

@Composable
private fun TopStatusBar(state: MainUiState) {
    val dotColor = when (state.connectionState) {
        ConnectionState.STREAMING -> OledColors.StatusStreaming
        ConnectionState.ARMED -> OledColors.StatusArmed
        ConnectionState.DISCONNECTED -> OledColors.StatusDisconnected
    }

    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(
            text = "AndroidVidStream",
            style = MaterialTheme.typography.titleLarge,
        )

        Row(
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            // Connection status pill
            Row(
                modifier = Modifier
                    .clip(RoundedCornerShape(16.dp))
                    .background(OledColors.Surface)
                    .border(1.dp, OledColors.OutlineVariant, RoundedCornerShape(16.dp))
                    .padding(horizontal = 10.dp, vertical = 6.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Box(
                    modifier = Modifier
                        .size(8.dp)
                        .clip(CircleShape)
                        .background(dotColor),
                )
                Spacer(modifier = Modifier.width(6.dp))
                Text(
                    text = state.connectionState.label,
                    fontSize = 12.sp,
                    fontWeight = FontWeight.Medium,
                    color = OledColors.OnSurface,
                )
            }

            // Active transport badge
            Box(
                modifier = Modifier
                    .clip(RoundedCornerShape(16.dp))
                    .background(OledColors.Surface)
                    .border(1.dp, OledColors.OutlineVariant, RoundedCornerShape(16.dp))
                    .padding(horizontal = 10.dp, vertical = 6.dp),
            ) {
                Text(
                    text = state.transportMode.badgeLabel,
                    fontFamily = FontFamily.Monospace,
                    fontSize = 12.sp,
                    color = OledColors.StatusArmed,
                )
            }
        }
    }
}

@Composable
private fun PermissionsOnboardingCard(
    state: MainUiState,
    onRequestPermissions: () -> Unit,
    onRequestBatteryExemption: () -> Unit,
) {
    OledCard {
        Text(
            text = "Setup Required",
            style = MaterialTheme.typography.titleMedium,
            color = OledColors.StatusWarning,
        )
        Spacer(modifier = Modifier.height(6.dp))
        Text(
            text = "Camera and silent Foreground Service notification permissions are required for screen-off streaming. Audio and storage permissions are never requested.",
            fontSize = 13.sp,
            color = OledColors.OnSurfaceVariant,
        )
        Spacer(modifier = Modifier.height(10.dp))

        if (!state.hasCameraPermission || !state.hasNotificationPermission) {
            Button(
                onClick = onRequestPermissions,
                modifier = Modifier
                    .fillMaxWidth()
                    .heightIn(min = 48.dp),
                shape = RoundedCornerShape(10.dp),
                colors = ButtonDefaults.buttonColors(containerColor = OledColors.Primary),
            ) {
                Text("Grant Camera & Notification Permissions")
            }
            Spacer(modifier = Modifier.height(8.dp))
        }

        if (!state.isBatteryOptimizationIgnored) {
            OutlinedButton(
                onClick = onRequestBatteryExemption,
                modifier = Modifier
                    .fillMaxWidth()
                    .heightIn(min = 48.dp),
                shape = RoundedCornerShape(10.dp),
                border = BorderStroke(1.dp, OledColors.OutlineVariant),
            ) {
                Text("Allow Unrestricted Background Battery", color = OledColors.OnSurface)
            }
        }
    }
}

@Composable
private fun TransportAndPairingCard(
    state: MainUiState,
    onSelectTransport: (TransportMode) -> Unit,
    onSelectHost: (DiscoveredDesktopHost) -> Unit,
    onManualHostIpChange: (String) -> Unit,
    onPinChange: (String) -> Unit,
    onArmOrDisconnect: () -> Unit,
    onForgetTrustedDesktop: () -> Unit,
) {
    OledCard {
        Text(text = "Trusted Desktop & Standby", style = MaterialTheme.typography.titleMedium)
        Spacer(modifier = Modifier.height(6.dp))
        Text(
            text = "Camera is controlled exclusively from Desktop. Once paired, this phone stays auto-ready with no new PIN.",
            fontSize = 12.sp,
            color = OledColors.OnSurfaceVariant,
        )
        Spacer(modifier = Modifier.height(10.dp))

        if (state.hasTrustedDesktop) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(8.dp))
                    .background(Color(0xFF0E1F1A))
                    .border(1.dp, OledColors.StatusArmed, RoundedCornerShape(8.dp))
                    .padding(horizontal = 12.dp, vertical = 10.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = "Trusted: ${state.trustedDesktopName}",
                        fontSize = 13.sp,
                        fontWeight = FontWeight.SemiBold,
                        color = OledColors.StatusArmed,
                    )
                    if (!state.trustedDesktopIp.isNullOrBlank()) {
                        Text(
                            text = "${state.trustedDesktopIp} · Auto-connect enabled",
                            fontFamily = FontFamily.Monospace,
                            fontSize = 11.sp,
                            color = OledColors.OnSurfaceVariant,
                        )
                    }
                }
                OutlinedButton(
                    onClick = onForgetTrustedDesktop,
                    border = BorderStroke(1.dp, OledColors.OutlineVariant),
                ) {
                    Text("Forget", fontSize = 12.sp, color = OledColors.OnSurface)
                }
            }
            Spacer(modifier = Modifier.height(10.dp))
        }

        // Segmented Wireless | USB selector
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            TransportSegmentButton(
                label = "Wireless (TLS)",
                selected = state.transportMode == TransportMode.WIRELESS,
                onClick = { onSelectTransport(TransportMode.WIRELESS) },
                modifier = Modifier.weight(1f),
            )
            TransportSegmentButton(
                label = "USB (ADB)",
                selected = state.transportMode == TransportMode.USB,
                onClick = { onSelectTransport(TransportMode.USB) },
                modifier = Modifier.weight(1f),
            )
        }

        Spacer(modifier = Modifier.height(12.dp))

        if (state.transportMode == TransportMode.WIRELESS && !state.hasTrustedDesktop) {
            if (state.discoveredHosts.isNotEmpty()) {
                Text(
                    text = "Detected Desktop Hosts",
                    fontSize = 12.sp,
                    color = OledColors.OnSurfaceVariant,
                )
                Spacer(modifier = Modifier.height(6.dp))
                state.discoveredHosts.forEach { host ->
                    val isSelected = state.selectedHost?.ipAddress == host.ipAddress
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(8.dp))
                            .background(if (isSelected) Color(0xFF1A2233) else OledColors.Background)
                            .border(
                                width = 1.dp,
                                color = if (isSelected) OledColors.Primary else OledColors.OutlineVariant,
                                shape = RoundedCornerShape(8.dp),
                            )
                            .clickable { onSelectHost(host) }
                            .padding(horizontal = 12.dp, vertical = 10.dp),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(text = host.hostName, fontSize = 14.sp, color = OledColors.OnSurface)
                        Text(
                            text = host.ipAddress,
                            fontFamily = FontFamily.Monospace,
                            fontSize = 12.sp,
                            color = OledColors.OnSurfaceVariant,
                        )
                    }
                    Spacer(modifier = Modifier.height(6.dp))
                }
            } else {
                OutlinedTextField(
                    value = state.manualHostIp,
                    onValueChange = onManualHostIpChange,
                    label = { Text("Desktop IP Address (e.g. 192.168.1.50)") },
                    singleLine = true,
                    textStyle = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 14.sp, color = OledColors.OnSurface),
                    modifier = Modifier.fillMaxWidth(),
                    colors = oledTextFieldColors(),
                )
                Spacer(modifier = Modifier.height(8.dp))
            }

            OutlinedTextField(
                value = state.pinInput,
                onValueChange = onPinChange,
                label = { Text("One-Time 6-Digit Desktop Pairing PIN") },
                singleLine = true,
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword),
                textStyle = TextStyle(
                    fontFamily = FontFamily.Monospace,
                    fontSize = 24.sp,
                    fontWeight = FontWeight.Bold,
                    letterSpacing = 6.sp,
                    color = OledColors.OnSurface,
                    textAlign = TextAlign.Center,
                ),
                modifier = Modifier.fillMaxWidth(),
                colors = oledTextFieldColors(),
            )
        } else if (state.transportMode == TransportMode.USB) {
            Text(
                text = "USB standby is always armed on port 27184. Plug in via USB and click Start Camera on Desktop.",
                fontSize = 13.sp,
                color = OledColors.OnSurfaceVariant,
            )
        }

        Spacer(modifier = Modifier.height(12.dp))

        val isActive = state.connectionState != ConnectionState.DISCONNECTED
        val canAction = isActive || if (state.transportMode == TransportMode.WIRELESS && !state.hasTrustedDesktop) {
            state.canArmWireless
        } else {
            state.canArmUsb
        }

        Button(
            onClick = onArmOrDisconnect,
            enabled = canAction,
            modifier = Modifier
                .fillMaxWidth()
                .heightIn(min = 48.dp),
            shape = RoundedCornerShape(10.dp),
            colors = ButtonDefaults.buttonColors(
                containerColor = if (isActive) OledColors.StatusStreaming else OledColors.Primary,
            ),
        ) {
            Text(
                text = when {
                    isActive -> "Pause Standby Service"
                    state.transportMode == TransportMode.WIRELESS && !state.hasTrustedDesktop -> "Pair Desktop (One-Time PIN)"
                    else -> "Resume Always-Ready Standby"
                },
                fontWeight = FontWeight.SemiBold,
            )
        }

        Spacer(modifier = Modifier.height(6.dp))
        Text(
            text = state.statusDetail,
            fontSize = 12.sp,
            color = OledColors.OnSurfaceVariant,
        )
    }
}

@Composable
private fun ViewfinderCard(
    state: MainUiState,
    onToggleBlackout: () -> Unit,
) {
    OledCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(text = "Viewfinder", style = MaterialTheme.typography.titleMedium)
            Text(
                text = "Zero-Storage Stream",
                fontFamily = FontFamily.Monospace,
                fontSize = 11.sp,
                color = OledColors.OnSurfaceVariant,
            )
        }
        Spacer(modifier = Modifier.height(10.dp))

        // 16:9 Rounded Viewfinder Container (CameraX PreviewView binds here in Milestone 3.3)
        Box(
            modifier = Modifier
                .fillMaxWidth()
                .aspectRatio(16f / 9f)
                .clip(RoundedCornerShape(10.dp))
                .background(OledColors.Background)
                .border(1.dp, OledColors.OutlineVariant, RoundedCornerShape(10.dp)),
            contentAlignment = Alignment.Center,
        ) {
            Text(
                text = when (state.connectionState) {
                    ConnectionState.STREAMING -> "Camera Live (Hardware H.264)"
                    ConnectionState.ARMED -> "Armed — Waiting for Desktop Start"
                    ConnectionState.DISCONNECTED -> "Preview Standby"
                },
                fontFamily = FontFamily.Monospace,
                fontSize = 12.sp,
                color = OledColors.OnSurfaceVariant,
            )
        }

        Spacer(modifier = Modifier.height(10.dp))

        OutlinedButton(
            onClick = onToggleBlackout,
            modifier = Modifier
                .fillMaxWidth()
                .heightIn(min = 48.dp),
            shape = RoundedCornerShape(10.dp),
            border = BorderStroke(1.dp, OledColors.OutlineVariant),
        ) {
            Text(
                text = "OLED Blackout / Dim Screen",
                color = OledColors.OnSurface,
            )
        }
    }
}

@Composable
private fun TelemetryStrip(state: MainUiState) {
    OledCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            TelemetryStat(label = "FPS", value = String.format(Locale.US, "%.1f", state.fps))
            TelemetryStat(label = "BITRATE", value = String.format(Locale.US, "%.1f Mbps", state.bitrateMbps))
            TelemetryStat(
                label = "BATTERY",
                value = String.format(Locale.US, "%d%% · %.1f°C", state.batteryPercent, state.batteryTempC),
            )
        }
    }
}

@Composable
private fun TelemetryStat(label: String, value: String) {
    Column {
        Text(
            text = label,
            fontSize = 10.sp,
            fontWeight = FontWeight.SemiBold,
            color = OledColors.OnSurfaceVariant,
        )
        Spacer(modifier = Modifier.height(2.dp))
        Text(
            text = value,
            fontFamily = FontFamily.Monospace,
            fontSize = 12.sp,
            fontWeight = FontWeight.Medium,
            color = OledColors.OnSurface,
        )
    }
}

@Composable
private fun TransportSegmentButton(
    label: String,
    selected: Boolean,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    OutlinedButton(
        onClick = onClick,
        modifier = modifier.heightIn(min = 48.dp),
        shape = RoundedCornerShape(10.dp),
        border = BorderStroke(1.dp, if (selected) OledColors.Primary else OledColors.OutlineVariant),
        colors = ButtonDefaults.outlinedButtonColors(
            containerColor = if (selected) Color(0xFF1A2233) else OledColors.Background,
            contentColor = OledColors.OnSurface,
        ),
    ) {
        Text(text = label, fontSize = 13.sp, fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal)
    }
}

@Composable
private fun InlineBannerCard(
    accentColor: Color,
    title: String,
    body: String,
    actionLabel: String,
    onAction: () -> Unit,
) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        color = OledColors.Surface,
        border = BorderStroke(1.dp, accentColor),
    ) {
        Row(
            modifier = Modifier.padding(12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(text = title, fontSize = 13.sp, fontWeight = FontWeight.SemiBold, color = accentColor)
                Spacer(modifier = Modifier.height(2.dp))
                Text(text = body, fontSize = 12.sp, color = OledColors.OnSurface)
            }
            Spacer(modifier = Modifier.width(8.dp))
            OutlinedButton(
                onClick = onAction,
                border = BorderStroke(1.dp, OledColors.OutlineVariant),
            ) {
                Text(text = actionLabel, fontSize = 12.sp, color = OledColors.OnSurface)
            }
        }
    }
}

@Composable
private fun OledCard(content: @Composable () -> Unit) {
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        color = OledColors.Surface,
        border = BorderStroke(1.dp, OledColors.OutlineVariant),
    ) {
        Column(modifier = Modifier.padding(14.dp)) {
            content()
        }
    }
}

@Composable
private fun oledTextFieldColors() = OutlinedTextFieldDefaults.colors(
    focusedBorderColor = OledColors.Primary,
    unfocusedBorderColor = OledColors.OutlineVariant,
    focusedLabelColor = OledColors.Primary,
    unfocusedLabelColor = OledColors.OnSurfaceVariant,
    cursorColor = OledColors.Primary,
    focusedContainerColor = OledColors.Background,
    unfocusedContainerColor = OledColors.Background,
)
