package com.androidvidstream.node.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp

object OledColors {
    val Background = Color(0xFF000000)
    val Surface = Color(0xFF121417)
    val OutlineVariant = Color(0xFF262A30)
    val OnSurface = Color(0xFFF3F4F6)
    val OnSurfaceVariant = Color(0xFF9CA3AF)
    val Primary = Color(0xFF3B82F6)
    val StatusStreaming = Color(0xFFEF4444)
    val StatusArmed = Color(0xFF10B981)
    val StatusDisconnected = Color(0xFF6B7280)
    val StatusWarning = Color(0xFFF59E0B)
}

private val OledDarkColorScheme = darkColorScheme(
    primary = OledColors.Primary,
    onPrimary = OledColors.OnSurface,
    background = OledColors.Background,
    onBackground = OledColors.OnSurface,
    surface = OledColors.Surface,
    onSurface = OledColors.OnSurface,
    surfaceVariant = OledColors.Surface,
    onSurfaceVariant = OledColors.OnSurfaceVariant,
    outlineVariant = OledColors.OutlineVariant,
    error = OledColors.StatusStreaming,
    onError = OledColors.OnSurface,
)

private val OledTypography = Typography(
    titleLarge = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.SemiBold,
        fontSize = 18.sp,
        color = OledColors.OnSurface,
    ),
    titleMedium = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.Medium,
        fontSize = 14.sp,
        color = OledColors.OnSurface,
    ),
    bodyMedium = TextStyle(
        fontFamily = FontFamily.SansSerif,
        fontWeight = FontWeight.Normal,
        fontSize = 14.sp,
        color = OledColors.OnSurface,
    ),
    labelMedium = TextStyle(
        fontFamily = FontFamily.Monospace,
        fontWeight = FontWeight.Medium,
        fontSize = 12.sp,
        color = OledColors.OnSurfaceVariant,
    ),
)

@Composable
fun AndroidVidStreamTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = OledDarkColorScheme,
        typography = OledTypography,
        content = content,
    )
}
