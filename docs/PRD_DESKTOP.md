# PRD_DESKTOP: AndroidVidStream (Master Host & Virtual Webcam)

* **Parent Spec:** `docs/PRD_SYSTEM.md`
* **Wire Contract:** `docs/PROTOCOL.md`
* **Target Directory:** `/desktop-app`

## 1. Role & Scope
Build a Windows desktop receiver and controller application that discovers/connects to the Android camera node, decrypts and decodes incoming H.264 frames in real time, previews the feed, and outputs it as a standard **Virtual Webcam** selectable in Zoom, Microsoft Teams, Google Meet, and OBS.

## 2. Platform & Technical Constraints
* **Primary OS:** Windows 10 / Windows 11 (x64).
* **Media Pipeline:** Hardware-accelerated H.264 decoding (`FFmpeg` / `MediaFoundation` / `GStreamer`) feeding a virtual camera sink (`pyvirtualcam` / DirectShow / MediaFoundation virtual camera driver).
* **USB Bridge:** Bundles or invokes `adb.exe` (`adb devices`, `adb forward tcp:<port> tcp:<port>`) automatically when USB mode is selected so users never open a terminal.
* **Latency Target:** End-to-end glass-to-virtual-cam latency under **100ms** on USB and **150ms** on 5GHz Wi-Fi.

## 3. MVP Features (P0 — Must Have)
1. **Connection Manager (USB & Persistent Trusted Wireless):**
   * Mode toggle: **Wireless (Wi-Fi)** vs. **USB Cable**.
   * *Wireless:* Broadcasts mDNS service on LAN, generates a one-time 6-digit pairing PIN on first connection, and enforces encrypted transport per `docs/PROTOCOL.md`. Once paired, the Android device is persisted as a **Trusted Device** across app lifecycles and auto-authenticates via `HELLO` with zero PIN re-entry (with an option to forget/unpair).
   * *USB:* Polls connected ADB devices automatically, configures port forwarding on click, and connects over `127.0.0.1`.
2. **Master Remote Camera Controls (Desktop-Exclusive Activation):**
   * **Start / Stop Camera:** Exclusively controls when the always-ready Android node activates or releases its camera hardware.
   * **Lens Switcher:** Toggle between Android `Back Camera` (higher quality) and `Front Camera`.
   * **Resolution & FPS Selector:** `720p @ 30fps` (default), `1080p @ 30fps`, `1080p @ 60fps`.
   * **Orientation / Flip:** Rotate (0°/90°/180°/270°) and Horizontal Mirror toggle (for natural self-view in meetings).
3. **Live Preview Viewport, Virtual Webcam Bridge & Desktop Recording:**
   * Real-time video preview canvas with live telemetry overlay (Resolution, FPS, Bitrate, Latency ms, Decode ms, Encryption badge, `REC 00:00` timer).
   * Automatic output to Virtual Camera (`OBS Virtual Camera` shared-memory sink) whenever streaming is active; displays a clean branded standby slate when stream is paused/stopped so conferencing apps do not crash.
   * **Desktop Local Recording (Phase 4.3):** Start/Stop local `.mp4` footage recording on Windows (`IMFSinkWriter`) with configurable output folder while Android remains strictly zero-storage.
4. **Computer Vision Graphics & Face Swap (Phase 5):**
   * **CV Overlay Toggle:** Enable/disable real-time computer vision graphics directly in the Desktop sidebar.
   * **Face & Hand Detection:** Detect faces and hands with live bounding boxes, labels, and confidence/probability scores composited onto the Preview, Virtual Webcam, and Desktop recordings.
   * **Real-Time Face Swap:** Select a reference face image and swap detected faces in real time with landmark alignment and blended compositing.
5. **System Tray & Window Behavior:**
   * Minimizing or closing the window while streaming prompts/defaults to minimizing to the **Windows System Tray** so users don't accidentally kill their webcam mid-meeting.

## 4. Desktop-Specific User Flows
* **Flow 1 (One-Time Wireless Pairing & Persistent Auto-Reconnect):** Open Desktop App -> Select `Wireless` -> First-time Android device pairs with 6-digit PIN -> Persisted as Trusted Device -> On future app restarts, Android auto-connects with no PIN prompt -> User clicks `Start Camera` on Desktop -> Live feed renders in preview and Virtual Camera.
* **Flow 2 (Plug-and-Play USB):** User plugs phone in via USB -> Selects `USB` mode -> Desktop auto-detects device model name via ADB -> User clicks `Connect` & `Start Camera` -> Stream begins immediately.
* **Flow 3 (Mid-Meeting Adjustment, Recording & CV):** User is on a call -> Switches lens, toggles Horizontal Mirror, starts local Desktop `.mp4` recording, or toggles CV Face/Hand bounding boxes / Face Swap -> Virtual webcam updates seamlessly without dropping the video device handle in the meeting app.

## 5. Non-Goals (Desktop)
* **NO** video storage on the Android device (recording is strictly Desktop-side).
* **NO** audio routing or microphone streaming in v1 (conferencing apps use desktop/headset mics).
* **NO** macOS or Linux packaging in v1.
* **NO** manual CLI setup required from the end user (`adb` forwarding must be handled programmatically).

## 6. Done Criteria (Desktop)
* [ ] `AndroidVidStream Virtual Camera` is recognized and displays live video inside browser-based Google Meet / Zoom / OBS without green frames or aspect-ratio stretching.
* [ ] Switching between USB and Wireless modes works cleanly without leaving zombie `adb` processes or bound ports.
* [ ] Closing the main window while streaming minimizes to the System Tray cleanly; quitting from Tray sends `CMD_STOP_STREAM` before exit.
* [ ] If the Android connection drops unexpectedly, the Virtual Camera outputs a fallback "Reconnecting..." frame instead of crashing the host conferencing app.