# DESIGN_ANDROID: AndroidVidStream (Jetpack Compose)

## 1. Aesthetic Direction & Vibe
* **Vibe:** Utilitarian, clean, OLED-friendly hardware controller (inspired by *Blackmagic Camera* & *Pixel Camera* controls).
* **Theme:** Single **True-Black OLED Dark Theme** (conserves battery while acting as a passive webcam). No light/dark theme switcher.

## 2. Color Tokens (Material 3 `darkColorScheme`)
* **Background (`background`):** `#000000` (Pure OLED black to turn off pixels during standby/streaming)
* **Surface / Cards (`surface`):** `#121417` (Subtle elevated slate for control cards)
* **Card Border (`outlineVariant`):** `#262A30` (1dp hairline borders; zero drop shadows)
* **Primary Text (`onSurface`):** `#F3F4F6`
* **Muted Text (`onSurfaceVariant`):** `#9CA3AF`
* **Primary Accent (`primary`):** `#3B82F6` (Crisp Cobalt Blue for active toggles & primary CTAs)
* **Semantic Status:**
  * `Streaming / Live`: `#EF4444` (Recording Red dot)
  * `Armed / Connected`: `#10B981` (Emerald Green)
  * `Disconnected / Error`: `#6B7280` (Neutral Slate) / `#F59E0B` (Amber warning)

## 3. Typography & Spacing
* **Font Family:** System `FontFamily.SansSerif` for labels; `FontFamily.Monospace` (`tabular-nums`) for IP addresses, 6-digit pairing PINs, FPS, and bitrate readouts.
* **Scale:**
  * Screen Title: `18.sp`, `FontWeight.SemiBold`
  * Section / Card Header: `14.sp`, `FontWeight.Medium`
  * Telemetry / PIN Digits: `24.sp` (PIN) / `12.sp` (Stats), `FontFamily.Monospace`
* **Layout Grid:** Single-column `Column` (`padding = 16.dp`, `spacedBy(12.dp)`), `RoundedCornerShape(12.dp)` on cards, `48.dp` minimum touch targets.

## 4. Core Screens & Strict Anti-Patterns
* **Main Single-Screen Layout (Top to Bottom):**
  1. **Top Status Bar:** Connection status pill (`Disconnected` / `Armed` / `Streaming`) + active transport badge (`USB` / `TLS Wi-Fi`).
  2. **Transport & Pairing Card:** Segmented button (`Wireless` | `USB`), discovered Desktop host selector, or 6-digit PIN entry row.
  3. **Compact Viewfinder Preview:** 16:9 rounded preview box with an **"OLED Blackout / Dim Screen"** toggle button that overlays a pure `#000000` screen saver during active streams (tap anywhere to wake UI).
  4. **Bottom Telemetry Strip:** Live FPS, Bitrate (Mbps), and Battery % / Temp readout.
* **Strict Anti-Patterns:**
  * **NO** multi-tab bottom navigation bars—keep everything on one single scrollable screen.
  * **NO** nested dialogs/modals; use inline expandable cards for PIN entry and permission prompts.
  * **NO** glowing neon borders, gradients, or heavy elevation shadows.