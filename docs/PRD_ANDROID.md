# PRD_ANDROID: AndroidVidStream (Camera Node)

* **Parent Spec:** `docs/PRD_SYSTEM.md`
* **Wire Contract:** `docs/PROTOCOL.md`
* **Target Directory:** `/android-app`

## 1. Role & Scope
Build a lightweight, battery- and storage-efficient Android application (Kotlin + Jetpack Compose) that turns an Android smartphone into an armed, remotely controllable camera source for the Desktop host over USB or encrypted Wi-Fi.

## 2. Platform & Technical Constraints
* **Min SDK / Target SDK:** Android 10 (API 29) minimum; Android 14+ (API 34) target.
* **Capture & Encoding:** `CameraX` (`ImageAnalysis` or `Surface` binding) piped directly into hardware `MediaCodec` (`video/avc` H.264, `COLOR_FormatSurface`, `BITRATE_MODE_CBR`, zero B-frames (`KEY_MAX_B_FRAMES = 0`) for ultra-low latency).
* **Storage Constraint:** Strictly **0 bytes written to disk** for video frames. All encoded `ByteBuffer` output is encrypted in-memory (if Wireless) and flushed immediately to the network socket.
* **Background Execution:** Must use a `ForegroundService` (`android:foregroundServiceType="camera"`) paired with `PowerManager.PARTIAL_WAKE_LOCK` and `WifiManager.WifiLock` so streaming survives screen-off/lock events.

## 3. MVP Features (P0 — Must Have)
1. **Connection Mode & Persistent Trusted Pairing:**
   * Segmented selector for **Wireless (Wi-Fi)** vs. **USB (ADB)** (with optional *Forget Trusted Desktop* action).
   * *Wireless:* Auto-discovers Desktop host via `NsdManager` (mDNS). First-time connection uses the 6-digit PIN HMAC exchange defined in `docs/PROTOCOL.md` and saves `hostName`, `lastIp`, `server_cert_fingerprint`, and `auth_token` in `EncryptedSharedPreferences`. Across all future app lifecycles, Android automatically reconnects and auto-authenticates via `HELLO` with **no new PIN entry**.
   * *USB:* Automatically keeps localhost port `127.0.0.1:27184` armed so Desktop can connect immediately once `adb forward` is active.
2. **Always-Ready Standby & Desktop-Only Camera Activation:**
   * Once initial runtime permissions are granted, Android assumes permissions remain available and automatically starts `CameraStreamService` into passive `ARMED_IDLE` standby (camera hardware closed, zero capture).
   * Camera capture is triggered **exclusively by Desktop commands** (`CMD_START_STREAM`, `CMD_STOP_STREAM`, `CMD_SWITCH_CAMERA`, `CMD_SET_RESOLUTION`) without requiring manual arming or screen interaction on the phone.
3. **Subtle Foreground Service Notification:**
   * Notification channel configured with `NotificationManager.IMPORTANCE_LOW` (no sound, no vibration, collapsed in shade, hidden from lock screen).
   * Displays minimal status text (e.g., *"Camera service ready"* / *"Streaming to Desktop"*) with a single `Disconnect` action button.
4. **Minimalist Status & Battery-Saving Viewfinder:**
   * Displays connection status pill (`Disconnected`, `Armed`, `Streaming`), active transport (`USB` / `TLS Wi-Fi`), current FPS/bitrate, and a toggle to **blank/dim the local preview** while streaming to save OLED screen battery.
5. **One-Time Runtime Permissions & Battery Optimization Setup:**
   * Clean inline onboarding gate requesting `CAMERA`, `POST_NOTIFICATIONS` (Android 13+), and `REQUEST_IGNORE_BATTERY_OPTIMIZATIONS` on first setup; once granted, the node stays passively ready for Desktop signals.

## 4. Android-Specific User Flows
* **Flow 1 (One-Time Wireless Pairing & Persistent Auto-Reconnect):** Launch app -> Grant Camera/Notification permissions once -> Select detected Desktop host -> Enter 6-digit PIN once -> Trusted credentials saved in `EncryptedSharedPreferences` -> On every subsequent app launch, Android automatically reconnects to the trusted Desktop in `ARMED_IDLE` with zero PIN re-entry.
* **Flow 2 (Desktop-Triggered Screen-Off Streaming):** Android is sitting passively armed -> User clicks `Start Camera` on Desktop -> Desktop sends `CMD_START_STREAM` -> `CameraStreamService` opens CameraX + hardware H.264 encoder -> User locks the phone screen (`Screen Off`) -> `PARTIAL_WAKE_LOCK` + `WifiLock` keep CPU/camera active and stream uninterrupted.
* **Flow 3 (Clean Release):** Desktop sends `CMD_STOP_STREAM` (or user taps `Disconnect` in notification) -> `MediaCodec` and `CameraX` close immediately (camera LED off within 1s) -> Node returns to passive `ARMED_IDLE` (or stops on explicit Disconnect).

## 5. Non-Goals (Android)
* **NO** `MediaRecorder` usage or saving `.mp4`/`.jpg` files to `MediaStore` or app cache (recording is strictly Desktop-side).
* **NO** audio/microphone capture (`RECORD_AUDIO` permission must NOT be requested).
* **NO** on-device CV inference, beauty filters, AR stickers, or heavy GPU shaders (all CV graphics & Face Swap run strictly on Desktop in Phase 5).
* **NO** landscape-locked UI (keep UI simple portrait, while camera sensor orientation metadata is sent cleanly in `PROTOCOL.md` headers).

## 6. Done Criteria (Android)
* [ ] App builds cleanly (`./gradlew assembleDebug`) with zero warnings on foreground service declarations.
* [ ] Streaming continues uninterrupted for 15+ minutes with the device screen turned completely off.
* [ ] App cache/data size remains static before, during, and after streaming.
* [ ] Disconnecting from either Android or Desktop cleanly releases the camera LED/indicator within 1 second.