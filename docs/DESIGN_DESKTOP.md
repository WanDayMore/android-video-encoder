# DESIGN_DESKTOP: AndroidVidStream (Windows WPF)

## 1. Aesthetic Direction & Vibe
* **Vibe:** Crisp, high-density pro-utility studio tool (inspired by *OBS Studio* meets *Linear* / *Windows 11 Fluent*).
* **Theme:** Single **Neutral Slate Dark Mode** (reduces glare during video calls and keeps focus on the live camera preview).

## 2. Color Tokens (WPF `ResourceDictionary`)
* **Window Background (`BgPrimary`):** `#0F1115`
* **Control Sidebar / Panels (`BgSurface`):** `#16191F`
* **Preview Canvas Backdrop (`BgCanvas`):** `#08090B` (Letterbox area around 16:9 video feed)
* **Hairline Borders (`BorderSubtle`):** `#272B33` (`1px` solid borders; zero drop shadows)
* **Primary Text (`TextPrimary`):** `#F3F4F6`
* **Muted Text (`TextMuted`):** `#8B929E`
* **Primary Accent (`AccentPrimary`):** `#2563EB` (Hover: `#1D4ED8`)
* **Semantic Status:**
  * `Live / Streaming`: `#EF4444` (Live indicator badge)
  * `Ready / Connected`: `#10B981`
  * `Reconnecting / Warning`: `#F59E0B`

## 3. Typography & Spacing
* **Font Family:** `Segoe UI Variable` (fallback `Segoe UI`) for UI controls; `Cascadia Mono` (fallback `Consolas`) for IP, pairing PIN, latency (`ms`), and FPS counters.
* **Scale:**
  * Pairing PIN Display: `28px`, `Bold`, Monospace, letter-spacing `4px`
  * Panel Headers: `13px`, `SemiBold`, uppercase tracking `0.5px` (`TextMuted`)
  * Body & Dropdowns: `13px`, `Regular`
  * Telemetry Readout: `12px`, Monospace
* **Window & Layout Grid:**
  * Default window size: `1040 x 640` (`MinWidth = 860`, `MinHeight = 540`).
  * **Two-Pane Split:** Left/Center fluid **Video Preview Stage** (`*` width) + Right fixed **Control Inspector Sidebar** (`300px` width, `16px` padding, `12px` vertical gaps).
  * Corner radius: `6px` on buttons/inputs, `8px` on cards.

## 4. Core Components & Strict Anti-Patterns
* **Video Preview Stage (Left Pane):**
  * 16:9 aspect-locked viewport rendering decoded frames (or a clean centered standby slate showing Pairing PIN / QR code when disconnected).
  * Top-left floating pill: `LIVE • 1080p 30fps • 42ms` + lock icon (`TLS 1.3` or `USB`).
  * Bottom quick-bar: **Rotate 90°**, **Horizontal Mirror**, and **Virtual Cam Status** (`Active in Apps`).
* **Control Inspector Sidebar (Right Pane):**
  * **Connection Section:** Segmented toggle (`Wireless` | `USB`), detected device dropdown, and primary `Start Camera` / `Stop Camera` full-width button.
  * **Camera Settings Section:** Lens selector (`Back` | `Front`), Resolution (`720p` | `1080p`), Framerate (`30` | `60`), and Bitrate slider (`1.5 – 6 Mbps`).
* **Strict Anti-Patterns:**
  * **NO** pop-up modal dialogs for pairing or errors—render pairing PINs and error banners inline inside the Preview Stage or Sidebar.
  * **NO** cluttered menu bars (`File / Edit / View`); keep all controls visible in the `300px` sidebar.
  * **NO** custom window chrome hacks that break native Windows 11 snap layouts.