# PROTOCOL: AndroidVidStream Wire Specification (v1.0)

* **Scope:** Single source of truth for all network communication between `/android-app` (Client/Producer) and `/desktop-app` (Server/Consumer).
* **Byte Order:** **Big-Endian (Network Byte Order)** for all multi-byte integer fields in packet headers.
* **Encoding:** UTF-8 (no BOM) for all `CONTROL_JSON` payloads.

---

## 1. Transport & Discovery

| Parameter | Wireless Mode (LAN Wi-Fi) | USB Mode (ADB Tunnel) |
| :--- | :--- | :--- |
| **Role** | Desktop = TLS Server (`0.0.0.0`), Android = TLS Client | Desktop = TCP Client (`127.0.0.1`), Android = TCP Server (`127.0.0.1`) |
| **Default Port** | `TCP 27183` | `TCP 27184` (`adb forward tcp:27184 tcp:27184`) |
| **Discovery** | mDNS service type: `_androidvidstream._tcp.local.` | `adb devices` polling on Desktop |
| **Encryption** | **TLS 1.3** preferred, **TLS 1.2 (AEAD)** fallback on Windows 10 (`SslStream` / `SSLSocket`) + PIN-derived HMAC pairing | Plaintext loopback (`127.0.0.1` over physical USB cable) |

* **mDNS TXT Records (Broadcast by Desktop):**
  * `host`: Desktop machine name (UTF-8)
  * `ver`: `"1"` (Protocol version)
  * `fp`: First 16 hex chars of Desktop's SHA-256 TLS certificate fingerprint

---

## 2. TLS 1.3 & Persistent Trusted-Device Handshake (Wireless & USB)

1. **First-Time Pairing (TOFU + 6-Digit PIN — One-Time Only):**
   * Desktop generates a self-signed ECDSA P-256 certificate and a random 6-digit numeric `pairing_pin` (TTL: 300s).
   * Android connects via TLS 1.3 (or TLS 1.2 fallback on Windows 10), extracts the server certificate's full 64-char SHA-256 hex fingerprint, generates a 16-byte random `client_nonce` (hex), and sends `PAIR_REQUEST` with `hmac = HMAC-SHA256(key = UTF8(pairing_pin), msg = UTF8(client_nonce + server_cert_fingerprint))` (lowercase hex).
   * Desktop verifies the HMAC. On success, Desktop persists the device as a **Trusted Device** (`deviceId`, `deviceName`, `authToken`, `pairedAtUtc`) and replies with `PAIR_OK` containing a persistent 32-byte `auth_token` (64-char hex). On failure, Desktop replies with `PAIR_ERROR` and closes the socket.
   * Android persists the paired Desktop's `hostName`, `lastIp`, `port`, `server_cert_fingerprint`, and `auth_token` in `EncryptedSharedPreferences`.
2. **Lifecycle-Persistent Trusted Auto-Reconnect (Zero PIN Re-Entry):**
   * Once paired, a device remains trusted across both Desktop and Android app restarts/lifecycles until explicitly forgotten/unpaired by the user.
   * On launch, Android automatically enters an always-ready background standby (`ARMED_IDLE`), discovers the trusted Desktop via mDNS (matching `fp` prefix, with fallback to stored `lastIp`), verifies the pinned `server_cert_fingerprint`, and automatically sends `HELLO` with `auth_token` — **no new PIN entry required**.
   * Desktop accepts `HELLO` against its persisted trusted-device store, replies `HELLO_ACK("READY")`, and marks the device immediately available for remote camera control.
3. **USB Mode Handshake & Always-Ready Listener:**
   * Skips TLS and PIN pairing; Android automatically keeps its loopback listener (`127.0.0.1:27184`) armed on launch/service start, and Desktop connects via `adb forward` and immediately sends `HELLO` with `"transport": "USB"`.
4. **Desktop-Exclusive Camera Activation:**
   * Android assumes camera/notification permissions are already granted after initial setup and remains passively armed in `ARMED_IDLE` (camera hardware closed, zero capture) until Desktop sends `CMD_START_STREAM`.
   * Only Desktop initiates `CMD_START_STREAM` and `CMD_STOP_STREAM`; Android never starts streaming autonomously.

---

## 3. Binary Packet Framing (16-Byte Fixed Header)

All packets share a fixed **16-byte header** followed by `payload_length` bytes:

```text
 0                   1                   2                   3
 0 1 2 3 4 5 6 7 8 9 0 1 2 3 4 5 6 7 8 9 0 1 2 3 4 5 6 7 8 9 0 1
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|          Magic (0x4156)       |  Version (1)  |  Packet Type  |  Bytes 0–3
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|     Flags     |  Orientation  |           Reserved            |  Bytes 4–7
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|                        Payload Length                         |  Bytes 8–11
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|                    Timestamp (ms, lower 32)                   |  Bytes 12–15
+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+-+
|                        Payload Bytes...                       |  Bytes 16..N
```

---

## 4. Packet Types, Flags & Framing Limits

### 4.1 Packet Type (Byte 3)

| Code | Name | Direction | Payload |
| :--- | :--- | :--- | :--- |
| `0x01` | `VIDEO_FRAME` | Android → Desktop | Raw H.264 Annex-B NAL unit(s) (IDR or P-frame) |
| `0x02` | `VIDEO_CONFIG` | Android → Desktop | H.264 Annex-B codec configuration (SPS / PPS) |
| `0x10` | `CONTROL_JSON` | Bidirectional | UTF-8 encoded JSON control/pairing/telemetry message |
| `0x20` | `HEARTBEAT_PING` | Bidirectional | Empty (`PayloadLength = 0`); `TimestampMs` set by sender |
| `0x21` | `HEARTBEAT_PONG` | Bidirectional | Empty (`PayloadLength = 0`); echoes sender's `TimestampMs` for RTT |

### 4.2 Flags Bitmask (Byte 4)

| Bit(s) | Mask | Name | Meaning |
| :--- | :--- | :--- | :--- |
| Bit 0 | `0x01` | `FLAG_KEYFRAME` | Video frame is an H.264 IDR keyframe |
| Bit 1 | `0x02` | `FLAG_CONFIG` | Payload contains H.264 SPS/PPS codec config |
| Bits 2–3 | `0x0C` | `ORIENTATION` | Camera sensor rotation: `00` = 0°, `01` = 90°, `10` = 180°, `11` = 270° |
| Bits 4–7 | `0xF0` | `RESERVED` | Must be `0` |

* **Bytes 5–7 (`Reserved`):** Must be `0x00, 0x00, 0x00`.

### 4.3 Payload Limits & Heartbeat Cadence

* **Max Video Payload (`VIDEO_FRAME`, `VIDEO_CONFIG`):** `4,194,304` bytes (`4 MiB`).
* **Max Control Payload (`CONTROL_JSON`):** `65,536` bytes (`64 KiB`).
* **Heartbeat Payload (`HEARTBEAT_PING`, `HEARTBEAT_PONG`):** `0` bytes.
* **Heartbeat Interval:** Send `HEARTBEAT_PING` every `2,000 ms`; declare connection lost if no packet is received for `6,000 ms`.

---

## 5. JSON Control Messages (`PacketType = 0x10`)

All JSON payloads are UTF-8 objects using `camelCase` keys and a required `"type"` string discriminator.

### 5.1 Pairing & Handshake

* **`PAIR_REQUEST`** *(Android → Desktop, Wireless only)*
  ```json
  { "type": "PAIR_REQUEST", "clientNonce": "<hex>", "hmac": "<hex>", "deviceName": "Pixel 8" }
  ```
* **`PAIR_OK`** *(Desktop → Android)*
  ```json
  { "type": "PAIR_OK", "authToken": "<64-hex-chars>" }
  ```
* **`PAIR_ERROR`** *(Desktop → Android)*
  ```json
  { "type": "PAIR_ERROR", "reason": "INVALID_PIN" }
  ```
  *(Allowed `reason` values: `INVALID_PIN`, `PIN_EXPIRED`, `UNAUTHORIZED`.)*
* **`HELLO`** *(Android → Desktop on Wireless auto-auth; Desktop → Android on USB)*
  ```json
  { "type": "HELLO", "transport": "WIRELESS", "authToken": "<64-hex-chars-or-null>", "deviceName": "Pixel 8" }
  ```
* **`HELLO_ACK`** *(Peer response to `HELLO`)*
  ```json
  { "type": "HELLO_ACK", "status": "READY" }
  ```
  *(Allowed `status` values: `READY`, `UNAUTHORIZED`.)*

### 5.2 Remote Camera Commands *(Desktop → Android)*

* **`CMD_START_STREAM`**
  ```json
  { "type": "CMD_START_STREAM", "lens": "BACK", "width": 1280, "height": 720, "fps": 30, "bitrateBps": 3000000 }
  ```
* **`CMD_STOP_STREAM`**
  ```json
  { "type": "CMD_STOP_STREAM" }
  ```
* **`CMD_SWITCH_CAMERA`**
  ```json
  { "type": "CMD_SWITCH_CAMERA", "lens": "FRONT" }
  ```
* **`CMD_SET_RESOLUTION`**
  ```json
  { "type": "CMD_SET_RESOLUTION", "width": 1920, "height": 1080, "fps": 30, "bitrateBps": 4000000 }
  ```

### 5.3 Telemetry *(Android → Desktop)*

* **`TELEMETRY`**
  ```json
  { "type": "TELEMETRY", "fps": 29.9, "bitrateBps": 2980000, "batteryPercent": 84, "batteryTempC": 34.5 }
  ```
