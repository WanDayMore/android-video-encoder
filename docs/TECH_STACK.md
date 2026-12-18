# TECH_STACK: AndroidVidStream

## 1. Monorepo & Environment Constraints
* **OS / Build Environment:** Windows 11 x64 (`PowerShell`), Android Studio / Gradle CLI, Visual Studio 2022 / `dotnet` CLI.
* **Wire Contract:** Both applications must strictly conform to `docs/PROTOCOL.md`.

---

## 2. Android Camera Node (`/android-app`)
* **Language & UI:** Kotlin 2.0+, Jetpack Compose (Material 3), Coroutines + `StateFlow`.
* **Min / Target SDK:** `minSdk = 29` (Android 10), `targetSdk = 35` (Android 15).
* **Camera & Encoding:**
  * `androidx.camera:camera-camera2` & `camera-lifecycle` (CameraX).
  * `android.media.MediaCodec` (`video/avc` H.264, `COLOR_FormatSurface`, `BITRATE_MODE_CBR`, `KEY_MAX_B_FRAMES = 0`).
* **Networking & Discovery:**
  * `android.net.nsd.NsdManager` for local mDNS discovery (`_androidvidstream._tcp.`).
  * `javax.net.ssl.SSLSocket` (TLS 1.3) for encrypted Wireless; raw `java.net.Socket` (`127.0.0.1`) for ADB USB tunnel.
* **Security & Lifecycle:**
  * `androidx.security:security-crypto` (`EncryptedSharedPreferences`) for storing paired Desktop certificates/PIN keys.
  * `ForegroundService` (`foregroundServiceType="camera"`) + `PowerManager.PARTIAL_WAKE_LOCK` + `WifiManager.WifiLock`.
* **CLI Commands:**
  * Build: `./gradlew assembleDebug`
  * Unit Tests: `./gradlew testDebugUnitTest`

---

## 3. Windows Desktop Master Host (`/desktop-app`)
* **Language & UI:** C# 12, **.NET 8.0 (`net8.0-windows`)**, **WPF** with `CommunityToolkit.Mvvm` (MVVM pattern).
* **System Tray:** `Hardcodet.NotifyIcon.Wpf` (or WinForms `NotifyIcon` interop) for background tray minimization.
* **Networking & Discovery:**
  * `Makaretu.Dns.Multicast` (or `Zeroconf`) for broadcasting mDNS service on LAN.
  * `System.Net.Sockets.TcpListener` wrapped in `System.Net.Security.SslStream` (TLS 1.3) for Wireless; `TcpListener` on `127.0.0.1` for USB.
* **USB Bridge (ADB):**
  * Bundled `platform-tools/adb.exe` invoked via `System.Diagnostics.Process` (`adb devices` polling + `adb forward tcp:<port> tcp:<port>`).
* **Video Decoding & Virtual Webcam Sink:**
  * **Decoder:** `FFmpeg.AutoGen` (or `MediaFoundation` hardware H.264 decoder) converting incoming NAL units to raw `NV12` / `RGB24` frames in memory.
  * **Virtual Webcam:** DirectShow / MediaFoundation Virtual Camera sink (e.g., `UnityCapture` / `obs-virtualcam` DirectShow filter interop or custom `IMFVirtualCamera` on Windows 11) outputting to `AndroidVidStream Virtual Camera`.
* **CLI Commands:**
  * Build: `dotnet build`
  * Run: `dotnet run --project src/AndroidVidStream.Desktop`
  * Test: `dotnet test`

---

## 4. Strict Coding Constraints (Both Apps)
* **Zero Disk Buffering:** Never write video frames, temporary `.h264`/`.mp4` files, or raw image dumps to disk. Keep frame pipelines in pooled memory buffers (`ByteBuffer` on Android, `ArrayPool<byte>` / `Span<byte>` in C#).
* **No Unapproved Dependencies:** Do not add third-party NuGet or Gradle packages outside this list without explicit user approval.
* **Resource Disposal:** All sockets, `MediaCodec` instances, `CameraDevice` handles, and unmanaged FFmpeg/COM pointers must implement deterministic cleanup (`try/finally` or `IDisposable`).