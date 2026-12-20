# DroidCast — Architectural Design Specification

**Date:** 2026-12-20  
**Target Platform:** Windows 10/11 (x64)  
**Primary Stack:** C# / .NET 8 (or .NET 10) + Direct3D 11 (`Vortice.Direct3D11` / `DXGI`) + FFmpeg (`FFmpeg.AutoGen` D3D11VA hardware decode) + `adb.exe` (`scrcpy-server` protocol)  
**License:** MIT / Apache-2.0 (Open Source on `github.com/IsmeetPandey`)

---

## 1. Purpose & Non-Goals

DroidCast is an ultra-lightweight Windows desktop companion for mobile gaming and ADB device management:
1. **Plug-and-Play 60 FPS Mirroring:** Connect an Android phone via USB (or wireless ADB) and immediately see the phone screen on your laptop at **60 FPS** with hardware-accelerated decoding (~15–30 ms wired, ~25–50 ms 5 GHz Wi-Fi).
2. **Play on Phone, Watch on Laptop:** Optimized for holding the phone to play while viewing on the laptop screen, with an option to turn off the phone's physical display while streaming (cutting heat, battery drain, and ghost touches).
3. **Minimal ADB & Safe Debloat Drawer:** Collapsible side panel (`Ctrl+D`) for running ADB commands and safely debloating/restoring User-0 packages with bootloop guardrails.
4. **Zero Bloat:** Native desktop binary (~30–50 MB RAM idle), no Electron/Chromium, no telemetry, no background updater services.

**Honest Constraint Notes:**
- **Physical Latency:** True `0 ms` latency is physically impossible over USB/Wi-Fi + H.264 encode/decode; hardware-accelerated zero-copy D3D11VA + `scrcpy-server` achieves **~15–30 ms** wired (sub-2-frame at 60 FPS), which feels near-instant for mobile gaming.
- **`anthropics/rattle` Constraint:** Anthropic's `rattle` (`github.com/anthropics/rattle`) is an unmaintained research-preview language targeting **x86-64 Linux** only (`x86-model` models Linux processes). It has no Windows Win32, Direct3D 11, MediaFoundation, or USB/ADB support. To honor your strict verification requirement on Windows, DroidCast isolates all state transitions, protocol framing, and ADB safety rules inside a pure `DroidCast.Core` library enforced by explicit **precondition/postcondition contracts** and **property-based state-machine tests (`xUnit` + `FsCheck`)**.

---

## 2. Architecture Overview

DroidCast uses a **3-layer modular architecture** so UI, native GPU rendering, and core logic never tangle:

```text
+-------------------------------------------------------------------+
|  DroidCast.App (Thin WPF Shell + Native Win32 D3D11 Video HWND)   |
|  - Top Micro-Bar (auto-hides in fullscreen / Alt+H)               |
|  - Collapsible ADB & Debloat Drawer (Ctrl+D)                      |
|  - Diagnostics HUD (FPS, decode ms, socket jitter)                |
+---------------------------------+---------------------------------+
                                  |
+---------------------------------v---------------------------------+
|  DroidCast.Engine (Windows Media, Socket & ADB I/O)               |
|  - AdbDeviceWatcher (event-driven `adb track-devices`, 0 polling) |
|  - WirelessHandoff (USB -> tcpip 5555 -> Wi-Fi auto-reconnect)    |
|  - ScrcpySessionHost (pushes scrcpy-server, manages adb forward)  |
|  - D3D11VideoPipeline (FFmpeg H.264/H.265 D3D11VA -> DXGI Flip)   |
+---------------------------------+---------------------------------+
                                  |
+---------------------------------v---------------------------------+
|  DroidCast.Core (Pure, Side-Effect-Free, Contract-Verified)       |
|  - DeviceLifecycleStateMachine (USB / Wi-Fi / Pairing / Offline)  |
|  - StreamSessionStateMachine (Idle / Starting / Live / Reconnect) |
|  - StreamFrameParser (scrcpy header + PTS/packet validation)      |
|  - DebloatSafetyGuard (bootloop-critical package blocklist)       |
+-------------------------------------------------------------------+
```

### Why This Stack Wins (Approaches Considered)
1. **Recommended — C# / .NET + Native D3D11 SwapChain + `scrcpy-server` Protocol:**
   - **Pros:** `.NET 10` Windows Desktop Runtime is already on your PC; zero Electron bloat; hardware D3D11VA decode (`FFmpeg.AutoGen`) renders directly to a `DXGI_SWAP_EFFECT_FLIP_DISCARD` swap chain for lowest latency; clean UI for the ADB/Debloat drawer.
   - **Cons:** Needs `.NET SDK` installed once (`choco install dotnet-sdk`) and bundled `adb.exe` + `scrcpy-server` + FFmpeg DLLs.
2. **Rust + `wgpu` + `scrcpy-server`:**
   - **Pros:** Tiny binary, memory-safe.
   - **Cons:** Requires installing Rust + MSVC Build Tools (~4–6 GB), slower UI iteration for the ADB/Debloat drawer.
3. **Electron / WebView2 + WebCodecs:**
   - **Rejected:** Heavy RAM/CPU overhead (150–300 MB+), extra IPC hops adding frame latency.

---

## 3. Core Subsystems & Data Flow

### 3.1 Plug-and-Play Device Discovery & Wireless Handoff
- **Event-Driven USB Detection:** Opens a persistent TCP stream to ADB server (`127.0.0.1:5037`) using `host:track-devices`. Zero polling loops.
- **Auto-Connect Policy:**
  - When a single authorized device appears (`device`), DroidCast automatically starts a 60 FPS stream.
  - If `unauthorized`, displays a 1-line prompt: *"Tap Allow USB Debugging on your phone"*.
- **One-Click Wireless Handoff:**
  1. While wired, user clicks **Go Wireless**.
  2. Engine runs `adb -s <serial> tcpip 5555`, reads phone Wi-Fi IP (`ip -f inet addr show wlan0`), runs `adb connect <ip>:5555`, and saves `{serial, model, lastIp, port}` to `%LocalAppData%\DroidCast\devices.json`.
  3. On future launches without USB, DroidCast attempts a non-blocking `adb connect <lastIp>:5555` (1.5s timeout) and falls back cleanly if offline.
  4. **Android 11+ Wireless Pairing:** Built-in `IP:Port + 6-digit code` modal (`adb pair`) for cable-free first-time setup.

### 3.2 Zero-Latency 60 FPS Video & Audio Pipeline
- **Device Side (`scrcpy-server`):** Pushed to `/data/local/tmp/droidcast-server.jar` via `adb push` only if hash differs, launched via `app_process` with:
  - `max_fps=60` (configurable `60 / 90 / 120`)
  - `video_bit_rate=12000000` (12 Mbps wired, adaptive 8 Mbps Wi-Fi)
  - `video_codec=h264` (default for widest hardware decode; optional `h265`)
  - `tunnel_forward=true`, `send_frame_meta=true`, `power_off_on_close=false`
- **Host Side (`D3D11VideoPipeline`):**
  1. Dedicated high-priority reader thread reads raw NAL packets from `127.0.0.1:<port>` into a **1-frame latest-wins mailbox** (never builds a multi-frame buffer queue — if the GPU stalls, old frames drop instead of adding input lag).
  2. `FFmpeg` (`AV_HWDEVICE_TYPE_D3D11VA`) decodes frames directly on the GPU.
  3. `IDXGISwapChain1` (`DXGI_SWAP_EFFECT_FLIP_DISCARD`, `AllowTearing` when VSync is off) presents the decoded texture directly to the native HWND.
- **Phone Screen-Off Mode:** Toggleable button (`Ctrl+O`) sends `scrcpy` `SET_DISPLAY_POWER(off)` so the phone's physical screen turns off while the laptop displays 60 FPS gameplay (reduces phone heat and aftermarket-display ghost touches).

### 3.3 Minimal ADB & Safe Debloat Drawer (`Ctrl+D`)
- **Quick ADB Shell:** Single-line command input + scrollable output + one-click presets (*Clear App Caches*, *Show Battery Drain Top 5*, *Dump Top Activity*).
- **Debloat Manager:**
  - Lists User-0 packages (`pm list packages -3` / `-s`) with live search.
  - **Bootloop Guardrail (`DebloatSafetyGuard`):** Blocks `pm uninstall --user 0` on critical system packages (`android`, `com.android.systemui`, `com.android.settings`, `com.oplus.deepthinker`, `com.android.carrierconfig`, IMS/telephony stack, etc.) with a clear explanation.
  - **Automatic Snapshot & Restore:** Before any uninstall/disable, writes a timestamped entry to `%LocalAppData%\DroidCast\debloat_history.json` so any package can be restored in one click (`cmd package install-existing --user 0 <pkg>` / `pm enable`).

### 3.4 Diagnostics & Reverse-Engineering Bottleneck Tracer (`--diag` / `F12`)
- Real-time micro-HUD showing:
  - **Capture FPS / Render FPS**
  - **Socket Read -> Decode -> Present latency (ms)**
  - **Dropped Frames** (mailbox overwrites vs decode errors)
- If frame time exceeds `16.6 ms` at 60 FPS, pinpoints the exact stage (`ADB Socket`, `Phone Encoder`, or `Windows D3D11 Decode/Present`) so bottlenecks are diagnosed empirically without guessing.

---

## 4. Contract-Verified Core (`DroidCast.Core`) & Testing Plan

Every state transition and parser invariant is verified in `DroidCast.Core` before touching UI or hardware:
1. **Explicit Contracts:** Pre/postconditions on `DeviceLifecycleStateMachine`, `StreamSessionStateMachine`, `StreamFrameParser`, and `DebloatSafetyGuard`.
2. **Unit & Property Tests (`DroidCast.Tests`):**
   - Arbitrary sequences of USB attach/detach, wireless timeouts, and malformed stream packets tested with `FsCheck` to prove **zero unhandled states, zero deadlocks, and zero buffer overruns**.
   - Guardrail tests proving no bootloop-critical package can ever pass `DebloatSafetyGuard.CanUninstall(...)`.
3. **Live Hardware Verification:**
   - Verified end-to-end against your connected **OPPO F17 (`CPH2095` / `8310cce2`)** over both USB and Wi-Fi ADB, measuring actual FPS (`>= 59.5 FPS` target) and decode+present latency (`< 16 ms` host overhead).

---

## 5. Repository Structure (Open Source Ready)

```text
droidcast/
├── .github/workflows/ci.yml      # Build + xUnit/FsCheck tests + Release zip
├── docs/superpowers/specs/       # Design specification
├── docs/superpowers/plans/       # Implementation plan
├── src/
│   ├── DroidCast.Core/           # Pure state machines, protocol parser, safety guards
│   ├── DroidCast.Engine/         # ADB client, wireless handoff, FFmpeg+D3D11 pipeline
│   └── DroidCast.App/            # Minimal WPF shell + native D3D11 video HWND
├── tests/
│   └── DroidCast.Tests/          # xUnit + FsCheck contract & state-machine tests
├── LICENSE                       # MIT
└── README.md                     # Plug-and-play setup + architecture + benchmarks
```
