# DefinetlyNotUsageMonitor

A fast, lightweight native Windows 11 desktop monitor for tracking AI usage quotas — built with **WinUI 3 (.NET 9)** for everyday desktop users, with an optional **Flipper Zero** companion output and local network sharing.

---

## Overview

**DefinetlyNotUsageMonitor** reads your active local CLI quota windows without running extra prompts or touching your passwords, and presents your remaining allowance and reset timers in a clean, customizable Windows app.

### Supported Usage Providers (`IUsageProvider`)
- **OpenAI Codex CLI** (`codex.exe` via local JSON-RPC `app-server`)
- **Antigravity CLI** (`agy.exe` via hidden ConPTY — tracks both **Gemini** and **Claude & GPT** quota groups)
- Pluggable `IUsageProvider` design for adding more services over time

---

## Features & Roadmap

### Desktop Experience (WinUI 3 / .NET 9)
- [ ] **Main Window**: Clean dark-first Windows 11 interface with live remaining/used percentages and reset countdowns
- [ ] **Display Styles** (independent settings for Main Window and Overlay):
  - Clean text-only view *(default)*
  - Progress bars
  - Radial / tachometer gauges
- [ ] **Always-on-Top & Overlay HUD**: Topmost click-through overlay with lock/unlock drag positioning and a toggle to either inherit Main Window styling or use independent Overlay settings
- [ ] **Appearance Customization**: Configurable backdrop (`Mica`, `Mica Alt`, `Acrylic`, `Solid`, `Transparent`), opacity, accent/colors, font family, and sizing per surface
- [ ] **System Tray Modes**:
  - Disabled (not in system tray)
  - Tray icon only
  - Tray icon with live usage shown on hover tooltip
  - Live usage percentage rendered directly as the tray icon

### Modular Sharing & Outputs (`IUsageOutput`)
All sharing outputs are controlled by a master toggle and independent per-output modules:
- [ ] **Flipper Zero (Bluetooth LE & USB Serial)**: Clean `DNU 1` protocol with live quota sync, provider switching (`Up`/`Down`), remaining/used toggle (`Left`/`Right`), and manual refresh (`OK`)
- [ ] **Localhost JSON API**: Fetchable local endpoint (`http://127.0.0.1:<port>/api/usage`) for scripts and widgets
- [ ] **Local Network (Wi-Fi) Web Dashboard**: Mobile-friendly web page (`http://<lan-ip>:<port>`) to check PC usage from a phone or another device on the same network

---

## Planned Repository Structure

```text
DefinetlyNotUsageMonitor/
├── README.md
├── LICENSE
├── .gitignore
├── DefinetlyNotUsageMonitor.sln
├── src/
│   ├── DefinetlyNotUsageMonitor.Core/       # Usage models, IUsageProvider, Codex & Antigravity readers, coordinator, settings
│   ├── DefinetlyNotUsageMonitor.Outputs/    # IUsageOutput, Flipper BLE/USB (DNU 1), Localhost JSON & LAN Web UI
│   └── DefinetlyNotUsageMonitor.App/        # WinUI 3 desktop window, overlay HUD, system tray, customization UI
├── flipper/                                 # Clean-room Flipper Zero .fap source (DNU 1 protocol)
└── tests/
    └── DefinetlyNotUsageMonitor.Tests/      # Unit tests for parsers, protocol framing, and coordinator
```

---

## Phased Development Status

- [x] **Phase 1 — Architecture & Documentation**: Standalone repository setup, project structure, and roadmap *(current)*
- [ ] **Phase 2 — Working Skeleton**: Core Codex & Antigravity readers, minimal WinUI 3 desktop window, Flipper Zero BLE (`DNU 1`) output, and freshly built Flipper `.fap`
- [ ] **Phase 3 — Full Desktop & Sharing Features**: Display styles (text/bar/gauge), Overlay HUD, System Tray modes, deep WinUI customization, Localhost JSON, and LAN Web Dashboard

---

## Privacy & Local-First Design

- Runs **100% locally** on your PC using your existing signed-in CLI sessions (`codex.exe` / `agy.exe`).
- Never prompts for, stores, or transmits passwords, cookies, or authentication tokens.
- Outputs (Flipper Zero, Localhost JSON, LAN dashboard) expose only quota percentages, window durations, and reset countdowns.

---

## License & Disclaimer

Licensed under the [MIT License](LICENSE).

DefinetlyNotUsageMonitor is an independent open-source project and is not affiliated with, sponsored by, or endorsed by OpenAI, Google, or Flipper Devices.
