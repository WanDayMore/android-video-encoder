# AndroidVidStream — Phased Implementation Plan & Progress

> **Living Document:** Update checkboxes (`[x]`) at the end of every completed milestone per `AGENTS.md`, and record architectural decisions in `docs/ARCHITECTURE.md`.
> **Protocol Lock:** All wire framing, ports, mDNS records, TLS/PIN handshakes, and JSON control payloads must conform strictly to `docs/PROTOCOL.md`.

---

## Phase 1: Shared Wire Protocol & C#/.NET 8 Desktop Host (`/desktop-app`)

### Milestone 1.1 — Protocol Spec Completion & 16-Byte Binary Packet Framing
- [x] Complete `docs/PROTOCOL.md` with exact `Packet Type` enum byte values, `Flags` bitmask (keyframe, codec config SPS/PPS, orientation), heartbeat intervals, and JSON schemas for `PAIR_REQUEST`, `PAIR_OK`, `HELLO`, `CMD_START_STREAM`, `CMD_STOP_STREAM`, `CMD_SWITCH_CAMERA`, and `CMD_SET_RESOLUTION`. *(Requires user approval before code edits per Protocol Lock.)*
- [x] Implement big-endian 16-byte packet header serializer/deserializer (`Magic = 0x4156`, `Version = 1`, `PacketType`, `Flags`, `Reserved`, `PayloadLength`, `TimestampMs`) using `Span<byte>` / `BinaryPrimitives` and `ArrayPool<byte>` with zero disk buffering.
- [x] Implement stream framer/reassembler handling partial TCP reads, oversized payload guards, and JSON control message serialization.
- [x] Add unit tests covering round-trip framing, partial/fragmented reads, invalid magic/version rejection, and big-endian byte order.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln --filter "FullyQualifiedName~Protocol"
  ```

### Milestone 1.2 — TLS 1.3 Server, ECDSA P-256 Cert & 6-Digit PIN HMAC Pairing
- [x] Implement self-signed ECDSA P-256 certificate generator (persisted locally for Desktop identity) and SHA-256 fingerprint computation.
- [x] Implement random 6-digit numeric `pairing_pin` generator (5-minute TTL) and `HMAC-SHA256(key = pairing_pin, msg = client_nonce + server_cert_fingerprint)` verification.
- [x] Implement `TcpListener` on `0.0.0.0:27183` wrapped in `SslStream` enforcing TLS 1.3, issuing persistent 32-byte `auth_token` on `PAIR_OK` and supporting subsequent auto-auth `HELLO` connections.
- [x] Add unit/integration tests for valid PIN pairing, expired/wrong PIN rejection, and repeat `auth_token` auto-authentication over loopback TLS 1.3.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln --filter "FullyQualifiedName~Security|FullyQualifiedName~Pairing"
  ```

### Milestone 1.3 — ADB USB Bridge & mDNS LAN Broadcaster
- [x] Implement ADB bridge wrapper invoking `adb.exe` via `System.Diagnostics.Process` (`adb devices` polling, device model lookup, `adb forward tcp:27184 tcp:27184`, and `TcpClient` connection to `127.0.0.1:27184` with immediate USB `HELLO`).
- [x] Ensure deterministic cleanup of `adb` child processes and port forwards when switching modes or shutting down.
- [x] Implement mDNS service broadcaster (`_androidvidstream._tcp.local.` on port `27183`) publishing TXT records `host`, `ver="1"`, and `fp` (first 16 hex chars of SHA-256 cert fingerprint).
- [x] Add unit tests for `adb devices` parser, state transitions, and mDNS TXT record construction.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  ```

### Milestone 1.4 — WPF UI Shell, MVVM State & System Tray
- [x] Configure Neutral Slate Dark Mode `ResourceDictionary` tokens (`#0F1115`, `#16191F`, `#08090B`, `#272B33`, `#2563EB`, semantic badges) and typography (`Segoe UI Variable`, `Cascadia Mono`) per `docs/DESIGN_DESKTOP.md`.
- [x] Build the `1040 x 640` (`MinWidth = 860`, `MinHeight = 540`) two-pane split layout: fluid 16:9 Preview Stage (with inline Pairing PIN / QR standby slate, floating telemetry pill, and bottom quick-bar) + fixed `300px` Control Inspector Sidebar (Wireless/USB toggle, device dropdown, `Start/Stop Camera`, Lens, Resolution, FPS, Bitrate slider).
- [x] Wire `CommunityToolkit.Mvvm` ViewModels to transport/session state machines with inline error banners (no modal dialogs).
- [x] Implement Windows System Tray minimization on window close while streaming, and clean `CMD_STOP_STREAM` teardown on Tray Exit.
- **Verification:**
  ```powershell
  dotnet build desktop-app\AndroidVidStream.Desktop.sln
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  ```

---

## Phase 2: Desktop H.264 Decoder, Virtual Webcam Sink & Mock Sender (`/desktop-app`)

### Milestone 2.1 — Hardware-Accelerated H.264 Decoder & Frame Transform Pipeline
- [x] Implement in-memory H.264 Annex-B NAL unit decoder (`FFmpeg.AutoGen` or MediaFoundation) consuming SPS/PPS config packets and IDR/P-frame payloads into pooled `NV12`/`RGB24` buffers (`IDisposable` cleanup, zero disk writes).
- [x] Implement frame transforms for Rotation (`0°` / `90°` / `180°` / `270°`) and Horizontal Mirror toggle.
- [x] Connect decoded RGB frames to the WPF Preview Stage (`WriteableBitmap` / D3D surface) and live telemetry readout (Resolution, FPS, Bitrate, Latency ms, Encryption badge).
- [x] Add unit tests for NAL assembly, buffer pooling/disposal, and rotation/mirror transforms.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  ```

### Milestone 2.2 — Virtual Webcam Sink & Standby/Reconnecting Slates
- [x] Integrate Virtual Webcam sink (`AndroidVidStream Virtual Camera` via DirectShow / MediaFoundation virtual camera interop) receiving decoded frames alongside the local preview.
- [x] Render branded standby slate when idle/stopped and "Reconnecting..." fallback frame when the connection drops unexpectedly so Zoom, Teams, Google Meet, and OBS never lose the video device handle or crash.
- [x] Verify mid-stream lens switch / mirror toggle / resolution change updates the virtual webcam without dropping the device handle.
- **Verification:**
  ```powershell
  dotnet build desktop-app\AndroidVidStream.Desktop.sln
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  ```

### Milestone 2.3 — Standalone Mock Packet Sender & Desktop End-to-End Verification
- [x] Create a standalone mock packet sender script/tool (under `desktop-app/tools/` or test harness) that encodes/streams valid synthetic H.264 Annex-B frames (e.g., animated color bars + frame counter) wrapped in the exact 16-byte big-endian `PROTOCOL.md` framing.
- [x] Support both **USB mode** (TCP server on `127.0.0.1:27184`) and **Wireless mode** (TLS 1.3 client to `127.0.0.1:27183` performing full 6-digit PIN `PAIR_REQUEST`/`PAIR_OK` and `HELLO` handshake).
- [x] Verify Desktop end-to-end before touching Android: pairing, `CMD_START_STREAM` / `CMD_STOP_STREAM`, live preview, telemetry overlay, and live output in `AndroidVidStream Virtual Camera` (tested in OBS / browser camera test).
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  dotnet run --project desktop-app\src\AndroidVidStream.Desktop
  ```

---

## Phase 3: Kotlin/Jetpack Compose Android Camera Node (`/android-app`)

### Milestone 3.1 — Android Project Scaffold, OLED Compose UI & Permissions Gate
- [x] Initialize Gradle/Kotlin 2.0+ Android project (`minSdk = 29`, `targetSdk = 35`) with Jetpack Compose Material 3 True-Black OLED theme (`#000000` background, `#121417` surface, `#262A30` hairline borders, `#3B82F6` primary accent) per `docs/DESIGN_ANDROID.md`.
- [x] Build the single-screen layout: Top Status Bar (status pill + transport badge), Transport & Pairing Card (`Wireless` | `USB`, discovered host list, inline 6-digit PIN entry), Compact 16:9 Viewfinder Preview with **OLED Blackout / Dim Screen** overlay, and Bottom Telemetry Strip (FPS, Bitrate, Battery % / Temp).
- [x] Implement inline onboarding permission cards for `CAMERA`, `POST_NOTIFICATIONS` (API 33+), and `REQUEST_IGNORE_BATTERY_OPTIMIZATIONS` (strictly NO `RECORD_AUDIO` or storage write permissions).
- **Verification:**
  ```powershell
  cd android-app; .\gradlew assembleDebug; .\gradlew testDebugUnitTest
  ```

### Milestone 3.2 — Wire Protocol Client, mDNS Discovery, TLS 1.3 Pinning & USB Server
- [x] Implement 16-byte big-endian packet framing and JSON control message codec in Kotlin matching `docs/PROTOCOL.md`, with unit tests verifying byte-for-byte parity with Desktop.
- [x] Implement `NsdManager` discovery for `_androidvidstream._tcp.` parsing `host`, `ver`, and `fp` TXT records.
- [x] Implement Wireless `SSLSocket` (TLS 1.3) client with server cert SHA-256 fingerprint extraction, 6-digit PIN `HMAC-SHA256` pairing (`PAIR_REQUEST`/`PAIR_OK`), and secure persistence of `server_cert_fingerprint` + `auth_token` in `EncryptedSharedPreferences`.
- [x] Implement USB loopback `ServerSocket` on `127.0.0.1:27184` accepting Desktop's ADB-forwarded connection and entering `ARMED_IDLE`.
- **Verification:**
  ```powershell
  cd android-app; .\gradlew testDebugUnitTest; .\gradlew assembleDebug
  ```

### Milestone 3.3 — CameraX + MediaCodec H.264 Surface Encoding (Zero Disk Writes)
- [x] Implement CameraX (`camera-camera2`, `camera-lifecycle`) bound to a `MediaCodec` (`video/avc`) input `Surface` configured with `COLOR_FormatSurface`, `BITRATE_MODE_CBR`, `KEY_MAX_B_FRAMES = 0`, and configurable resolution (`720p`/`1080p`), FPS (`30`/`60`), and bitrate.
- [x] Pipe encoded `ByteBuffer` output (SPS/PPS config + IDR/P-frames) directly to the active socket with zero disk writes and deterministic `MediaCodec`/`Camera` release in `try/finally`.
- [x] Handle remote Desktop control commands (`CMD_START_STREAM`, `CMD_STOP_STREAM`, `CMD_SWITCH_CAMERA` Front/Back, `CMD_SET_RESOLUTION`) dynamically without touching the phone screen.
- **Verification:**
  ```powershell
  cd android-app; .\gradlew assembleDebug; .\gradlew testDebugUnitTest
  ```

### Milestone 3.4 — ForegroundService, Subtle Notification & Wake-Locks
- [x] Implement `CameraStreamService` (`ForegroundService` with `android:foregroundServiceType="camera"` declared in `AndroidManifest.xml`) hosting the socket listener, CameraX lifecycle, and encoder.
- [x] Configure `NotificationManager.IMPORTANCE_LOW` notification channel (silent, no vibration, collapsed, hidden from lock screen) with minimal status text and a `Disconnect` action button.
- [x] Acquire `PowerManager.PARTIAL_WAKE_LOCK` and `WifiManager.WifiLock` during active/armed sessions and guarantee immediate release on `CMD_STOP_STREAM`, `Disconnect`, or socket drop.
- **Verification:**
  ```powershell
  cd android-app; .\gradlew assembleDebug; .\gradlew testDebugUnitTest
  ```

---

## Phase 4: End-to-End Integration, Screen-Off Stability & Telemetry Polish

### Milestone 4.1 — Real-Device USB & Encrypted Wireless E2E Integration
- [ ] Verify plug-and-play USB flow: plug in Android device -> Desktop auto-detects via ADB -> `adb forward tcp:27184 tcp:27184` -> remote `Start Camera`, lens switch, resolution/FPS change, rotation/mirror, and live feed in Google Meet / Zoom / OBS.
- [ ] Verify Wireless TLS 1.3 flow: mDNS discovery -> first-time 6-digit PIN pairing -> disconnect & reconnect with auto-auth (`auth_token`, no PIN re-entry).
- [ ] Confirm switching between USB and Wireless leaves zero zombie `adb` processes or bound ports.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  cd android-app; .\gradlew assembleDebug
  ```

### Milestone 4.2 — Ultra-Low-Latency Wireless & Real-Time Pipeline Optimization
- [x] **Desktop Receive & Render Decoupling (`/desktop-app`):** Remove synchronous `Dispatcher.Invoke` from the socket receive loop (`MainWindow.xaml.cs`), decouple decoding and WPF `WriteableBitmap` rendering via a bounded conflating latest-frame queue (`Dispatcher.BeginInvoke` + stale-frame drop), and bypass redundant `NV12 → BGRA32 → NV12` double conversion for `SharedMemoryVirtualCameraSink` on the fast path (`Rotation == 0 && !Mirror`).
- [x] **Desktop Socket & MediaFoundation Zero-Reorder Tuning (`/desktop-app`):** Cap TCP socket receive buffers (`ReceiveBufferSize = 64 KiB`) to eliminate TCP bufferbloat queueing, verify `CODECAPI_AVLowLatencyMode` / `MF_LOW_LATENCY` zero-frame-reordering output on `CMSH264DecoderMFT`, and add per-stage decode/render timing telemetry (ms) to the Desktop HUD pill.
- [x] **Android Hardware Encoder Real-Time Tuning (`/android-app`):** Configure `H264SurfaceEncoder` for zero-DPB-delay decoding (`KEY_PROFILE = AVCProfileBaseline`, `KEY_PRIORITY = 0` realtime, `KEY_OPERATING_RATE = Short.MAX_VALUE`, `KEY_MAX_B_FRAMES = 0`, `KEY_LATENCY = 1`), plus on-demand IDR sync-frame request (`PARAMETER_KEY_REQUEST_SYNC_FRAME`) after congestion drops.
- [x] **Android Wireless Anti-Bufferbloat Send Queue (`/android-app`):** Cap TCP send buffer (`SO_SNDBUF = 64 KiB`), set low-latency DSCP/ToS (`trafficClass = 0xB8` EF), and decouple `MediaCodec.Callback` from blocking TLS socket writes using a bounded 2-frame queue that drops stale non-keyframes on Wi-Fi jitter instead of accumulating multi-frame lag.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  cd android-app; .\gradlew assembleDebug; .\gradlew testDebugUnitTest
  ```

### Milestone 4.3 — Desktop Recording, Persistent Trusted Pairing & Always-Ready Android
- [x] **Desktop Local Footage Recording (`/desktop-app`):** Add Start/Stop Recording toggle & output folder selector in the Desktop Control Inspector Sidebar (saving H.264/MP4 footage locally on Windows via MediaFoundation `IMFSinkWriter` while keeping Android strictly 0-byte storage), with live recording timer badge (`REC 00:00`) and clean file finalization on stop/disconnect.
- [x] **Lifecycle-Persistent Trusted Device Pairing (`/desktop-app` & `/android-app`):** Persist trusted device records across app restarts on both sides (`trusted-devices.json` on Desktop with device name/token/unpair option; `EncryptedSharedPreferences` storing last paired Desktop `hostName`, `ip`, `fp`, and `authToken` on Android) so once paired, neither app ever prompts for a new PIN and auto-reconnects seamlessly across lifecycles.
- [x] **Desktop-Only Camera Activation & Always-Ready Android (`/android-app` & `/desktop-app`):** Remove manual Android arming steps—assume permissions are granted after initial setup, auto-start `CameraStreamService` into passive `ARMED_IDLE` on launch (listening on USB `127.0.0.1:27184` + auto-connecting to trusted Wireless Desktop via mDNS/stored IP), and trigger camera hardware exclusively from Desktop's `Start Camera` / `Stop Camera` controls.
- [ ] **Screen-Off Stability, Latency & Zero-Storage Soak Test:** Run a 15–30 minute continuous stream with the Android screen locked (`Screen Off`), verify `<100ms` USB / `<150ms` Wi-Fi latency, confirm Android app storage stays static (0 bytes written), and verify camera LED releases within 1 second on Desktop Stop.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  cd android-app; .\gradlew assembleDebug; .\gradlew testDebugUnitTest
  ```

### Milestone 4.4 — Reconnection Resilience, Telemetry Polish & Architecture Docs
- [ ] Verify unexpected Wi-Fi drop / USB unplug triggers Desktop's "Reconnecting..." virtual camera fallback slate without crashing host conferencing apps, and recovers cleanly on reconnect.
- [ ] Polish live telemetry readouts on both apps (Desktop: Resolution, FPS, Bitrate, Latency ms, Encryption badge, Recording status; Android: FPS, Bitrate, Battery %, Temp) and System Tray quit teardown.
- [ ] Update `docs/ARCHITECTURE.md` with final component diagrams, threading/buffer pipeline notes, and protocol implementation details, and mark all done criteria in `docs/PRD_SYSTEM.md`, `docs/PRD_DESKTOP.md`, and `docs/PRD_ANDROID.md`.
- **Verification:**
  ```powershell
  dotnet build desktop-app\AndroidVidStream.Desktop.sln
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  cd android-app; .\gradlew assembleDebug; .\gradlew testDebugUnitTest
  ```

---

## Phase 5: Computer Vision Graphics & Real-Time Face Swap (`/desktop-app`)

### Milestone 5.1 — CV Graphics Toggle, Face & Hand Detection & Bounding-Box Overlay
- [x] **CV Graphics Toggle & Pipeline Hook (`/desktop-app`):** Add a **Computer Vision** toggle & controls card in the Desktop Control Inspector Sidebar (`Enable CV Overlay`, `Detect Faces`, `Detect Hands`, confidence threshold slider) wired into an asynchronous non-blocking CV inference worker so video latency stays low even when CV is enabled.
- [x] **Face & Hand Object Detection (ONNX Runtime):** Integrate lightweight real-time ONNX face detector (e.g., UltraFace / YuNet) and hand detector (e.g., MediaPipe Palm/Hand ONNX) running in memory on decoded frames (`Microsoft.ML.OnnxRuntime` / DirectML GPU acceleration with CPU fallback). *(Requires package permission before adding NuGet dependencies.)*
- [x] **Bounding Boxes, Labels & Confidence Scores:** Draw crisp anti-aliased bounding boxes, class labels (`Face`, `Hand`), and live probability scores (e.g., `Face 98%`, `Hand 94%`) directly onto the composited output frame so overlays appear in the WPF Preview Stage, Virtual Webcam (`OBS Virtual Camera`), and recorded Desktop footage.
- [x] Add unit tests covering detection NMS/threshold filtering, coordinate scaling across resolutions/rotations, and bounding-box overlay rendering without leaking pooled frames.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln --filter "FullyQualifiedName~Vision|FullyQualifiedName~Cv"
  dotnet build desktop-app\AndroidVidStream.Desktop.sln
  ```

### Milestone 5.2 — Real-Time Face Swap Feature
- [ ] **Source Face Selector & Embedding Extraction:** Add a Desktop UI control inside the CV section to enable **Face Swap** and pick a local reference face image (PNG/JPG), extracting its facial landmarks & identity embedding once on selection.
- [ ] **Landmark Alignment & Face Swap Inference:** Detect 5-point/68-point facial landmarks on each live detected face, run affine alignment + face-swap ONNX model (e.g., `inswapper_128` or lightweight landmark-warping swapper), and composite back onto the live frame using seamless color-matched feathering / Poisson-style mask blending.
- [ ] **Performance Guardrails & Clean Toggle:** Ensure toggling Face Swap on/off mid-stream never drops the Virtual Camera handle or crashes recording, and gracefully falls back to pass-through video if no face is detected or inference is disabled.
- [ ] Add unit tests covering 5-point affine alignment math, mask feathering/blending bounds, and clean resource disposal of ONNX sessions.
- **Verification:**
  ```powershell
  dotnet test desktop-app\AndroidVidStream.Desktop.sln
  dotnet build desktop-app\AndroidVidStream.Desktop.sln
  ```
