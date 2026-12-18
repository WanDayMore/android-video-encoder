# PRD_SYSTEM: AndroidVidStream

## 1. System Overview & Core Goal
* **Problem:** Users without a dedicated webcam need a reliable way to use their smartphone camera for desktop video conferencing and meetings.
* **Goal:** Build a low-latency, local peer-to-peer streaming system that captures live video from an Android device over **USB** or **encrypted Wireless (LAN)** and exposes it to a Desktop host as a virtual webcam feed without storing video files on the phone.

## 2. Division of Responsibility (Strict Boundaries)
* **Android App (`/android-app` — Camera Node / Producer):**
  * Owns camera capture (`Camera2` / `CameraX`), hardware video encoding (`MediaCodec` H.264, zero B-frames, CBR), and `PARTIAL_WAKE_LOCK` management.
  * Runs camera capture inside an Android `ForegroundService` (`foregroundServiceType="camera"`) so streaming continues seamlessly when the screen is turned off/locked.
  * Displays a low-priority, silent/subtle persistent notification during active streams (required by Android OS for background camera access).
  * Streams raw encoded frames directly from memory buffers over the socket—**zero disk writes** (no local `.mp4` recording or temp frame caching).
* **Desktop App (`/desktop-app` — Master Host / Consumer):**
  * Acts as the master controller: initiates `START_STREAM`, `STOP_STREAM`, and camera switch (`FRONT` / `BACK`) commands remotely.
  * Discovers Android devices over LAN (mDNS) or establishes a local tunnel over USB (`adb forward`).
  * Decrypts (if Wireless), decodes H.264 frames, renders a local preview window, and pipes the decoded frames into a Virtual Webcam driver/sink for Zoom/Teams/OBS.

## 3. Connection & Security Topology
* **Connection Modes (User-Selectable):**
  1. **USB Mode:** Connects via `adb forward` over `127.0.0.1` using the exact same wire protocol as Wireless.
  2. **Wireless Mode (LAN Wi-Fi):** Peer-to-peer local network stream encrypted on the wire (TLS 1.3 / DTLS or AES-256-GCM session key derived during pairing) so packets cannot be sniffed in plaintext over Wi-Fi.
* **Auth & Pairing Scope:** Single-user local trust-on-first-use. First-time Wireless connection requires scanning a QR code or entering a one-time pairing PIN shown on Desktop to exchange the encryption key; subsequent sessions auto-authenticate locally.

## 4. End-to-End Cross-App User Flows
1. **Connection Setup:**
   * User selects `USB` or `Wireless` on Desktop and Android.
   * *If Wireless:* Desktop displays IP + Pairing PIN/QR -> Android pairs and establishes an encrypted channel -> Both enter `READY`.
   * *If USB:* Desktop detects connected Android device via ADB, forwards port, and connects -> Both enter `READY`.
2. **Remote Wake & Background Stream:**
   * User clicks `Start Camera` on Desktop (or taps `Start` on Android) -> Desktop sends `CMD_START_STREAM` -> Android starts `ForegroundService` with a subtle silent notification, acquires wake-lock, and begins streaming H.264 frames.
   * User locks the phone screen (`Screen Off`) -> Android continues capturing and streaming uninterrupted; Desktop virtual webcam feed stays live.
3. **Zero-Storage Teardown:**
   * User clicks `Stop` on Desktop or closes the meeting -> Desktop sends `CMD_STOP_STREAM` -> Android releases camera hardware, drops memory buffers, stops `ForegroundService`, and returns to `IDLE` with 0 bytes written to storage.

## 5. System-Wide Non-Goals (Strict Out-of-Scope for MVP)
* **NO** local video recording or saving snapshots to the Android gallery/storage.
* **NO** cloud relay servers, user accounts, or internet-based streaming outside the local subnet.
* **NO** audio/microphone streaming in v1 (video feed only; users use desktop/headset mic).
* **NO** simultaneous multi-phone switching in v1 (1 Android device to 1 Desktop host).

## 6. System-Level Done Criteria
* [ ] Both USB (`127.0.0.1`) and encrypted Wireless modes connect and stream using the shared wire schema in `docs/PROTOCOL.md`.
* [ ] Locking the Android screen (`Screen Off`) does not freeze, drop, or throttle the video stream on Desktop.
* [ ] Desktop remotely triggers camera start/stop without requiring manual screen interaction on the phone once the service is armed.
* [ ] App storage footprint on Android does not grow during a 30-minute continuous stream.