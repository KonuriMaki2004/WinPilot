<div align="center">

# WinPilot

**Windows-native Computer Use engine for AI Agents** — translucent 20-language Glass HUD (auto-following Antigravity's display language), calm flowing screen aura, **independent Virtual AI Cursor**, **Windows.Graphics.Capture (WGC)** GPU capture, hybrid **UIA + Windows OCR Set-of-Mark** vision, **1:1 region zoom**, and a zero-dependency **MCP Server + CLI + Antigravity Plugin**.

[![CI & Release](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml/badge.svg)](https://github.com/KonuriMaki2004/WinPilot/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/KonuriMaki2004/WinPilot?color=6366f1)](https://github.com/KonuriMaki2004/WinPilot/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20(x64)-38bdf8)](#requirements)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-8b5cf6)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License](https://img.shields.io/badge/license-MITNC--1.0-ec4899)](LICENSE)

**English** | [简体中文](README.zh-CN.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md)

<br />

<img src="docs/media/winpilot-demo.gif" alt="WinPilot Live Glass HUD, Virtual AI Cursor & Multi-Language Auto-Sync Demo" width="880" />

</div>

## Visual Previews

<table>
  <tr>
    <td width="58%" align="center">
      <img src="docs/media/winpilot-hud-en.png" alt="WinPilot Translucent Glass HUD (English)" /><br />
      <sub><b>Live Translucent Glass HUD & Independent Virtual AI Cursor</b> — invisible to AI captures via <code>WDA_EXCLUDEFROMCAPTURE</code></sub>
    </td>
    <td width="42%" align="center">
      <img src="docs/media/winpilot-som-snapshot.png" alt="WinPilot WGC Set-of-Mark Annotated Snapshot" /><br />
      <sub><b>Real WGC + UIA Set-of-Mark Snapshot</b> — edge coordinate ruler & clean <code>e*</code> control badges</sub>
    </td>
  </tr>
</table>

## Why WinPilot?

Most desktop automation tools on Windows either refuse non-UIA controls, struggle with occluded/3D/Electron windows, or hijack your physical mouse with slow screenshot loops. **WinPilot** is engineered natively in **.NET 9 / WPF / Win32** for Windows 10 & 11:

- **Live Translucent Glass HUD (Invisible to AI Capture & 20-Language Auto-Sync)**:
  - Sleek smoked-glass top capsule (customizable via `--agent-name`) with live action ticker, **BG Only** lock toggle, **Pause**, and global **Emergency Stop (`Ctrl+Alt+Esc`)**.
  - Ships with **20 built-in display languages** (`en`, `zh-Hans`, `zh-Hant`, `ja`, `ko`, `es`, `fr`, `de`, `pt`, `ru`, `it`, `vi`, `th`, `id`, `tr`, `pl`, `nl`, `uk`, `ar` with RTL, `hi`) and **automatically follows Google Antigravity's configured display language** with live config file watching (no restart needed).
  - Surrounds the active monitor with a calm flowing iridescent aura border, target control highlights, and click ripples.
  - Uses Win32 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` so **you see every visual cue in real time, while AI screenshots stay 100% pure and unobstructed**.
- **Dual-Cursor Independent Input Engine**:
  - Drives a dedicated **Virtual AI Cursor** gliding smoothly to targets, visually decoupled from your physical mouse.
  - **Tier 1 (Zero Mouse Hijack)**: Uses Windows UI Automation Patterns (`Invoke`, `Toggle`, `Select`, `Expand`, `Value`, `Scroll`) and direct child-`HWND` `PostMessage` routing (`WM_LBUTTONDOWN`, `WM_MOUSEWHEEL`, `WM_CHAR`) without moving your hardware cursor or stealing focus.
  - **Tier 2 (Atomic Micro-Takeover)**: When Chromium/Electron/Qt/DirectX/custom UI ignores background messages (and `BG Only` lock is off), WinPilot saves your exact physical cursor position, performs a sub-50ms hardware `SendInput` (IME-safe `KEYEVENTF_UNICODE` / clipboard-preserving paste), and restores your cursor immediately.
- **Hybrid Perception (WGC GPU Capture + UIA Denoising + Native Windows OCR + 1:1 Zoom)**:
  - Automatically upgrades blank/DirectX/OpenGL/3D/Unity/occluded `PrintWindow` frames to native **`Windows.Graphics.Capture` (WGC)** with zero yellow capture border on Windows 11.
  - Fast `CacheRequest`-accelerated UIA tree walk (`e1`, `e2`...) with Qt5/Qt6 & Electron denoising + automatic offline `Windows.Media.Ocr` fallback (`o1`, `o2`...).
  - Token-lean native UTF-8 summaries (~70% smaller payloads on dense Unicode/CJK forms), Set-of-Mark annotations, edge coordinate rulers, and **1:1 cropped region zoom** (`cropX/Y/Width/Height`).
  - **6-slot `snapshotId` multi-window cache** with automatic window-drag coordinate compensation and resize drift guards.
- **MCP Native Images + Multi-Agent Broker + Batch Focus Lease + Audit Log (v0.3.0)**:
  - Returns screenshots directly as native MCP `image` content blocks (with a single-owner WGC **`CaptureSessionPool`** delivering ~3ms warm hits and guaranteed `freshness: "after_action"` post-action frames), plus ultra-fast UIA-only snapshots (`includeScreenshot: false`).
  - Resident **`WinPilot.Broker.v2`** persistent-pipe coordinator with OS-verified client PIDs, monotonic `LeaseEpoch` desktop-exclusive leases (3s hard cap), instant orphan revocation on pipe EOF / process exit, dedicated low-level input ownership monitor (`WH_KEYBOARD_LL`/`WH_MOUSE_LL` + `dwExtraInfo` tag) that immediately yields to the user (`user_interrupted`), dual-theme virtual cursors (`gemini` & `dragon`), `focusPolicy` batch focus leases, staged `ValuePattern` readback recovery with `Shift+Enter` multiline safety, and strictly whitelist-redacted JSONL audit logging (`%LOCALAPPDATA%\WinPilot\audit.jsonl`).

## Quick Start

### Option A: Download Prebuilt Release Zip (No .NET SDK Required)

1. Download **`WinPilot-vX.Y.Z-win-x64-self-contained.zip`** (standalone, includes .NET 9 runtime) or **`WinPilot-vX.Y.Z-win-x64.zip`** (lightweight, requires [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)) from [GitHub Releases](https://github.com/KonuriMaki2004/WinPilot/releases/latest).
2. Extract the archive and run the one-click Antigravity plugin installer:

```powershell
.\install-plugin.ps1 -AgentName Gemini
```

3. Preview the floating Glass HUD & Virtual AI Cursor:

```powershell
.\bin\winpilot.exe hud demo --agent-name Gemini
```

### Option B: Build from Source

#### Requirements

- Windows 10 (Build 19041+) or Windows 11
- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

```powershell
# Build & run automated test suite
dotnet build WinPilot.sln -c Release
dotnet run --project tests\WinPilot.Tests\WinPilot.Tests.csproj -c Release --no-build

# Build and install directly into Antigravity plugins
.\install-plugin.ps1 -AgentName Gemini
```

Press **`Ctrl+Alt+Esc`** at any time (or click **Stop** on the top glass capsule) to trigger the global emergency stop. Switch display languages live via `--lang en`, `--lang zh-CN`, `--lang ja`, or reset to Antigravity auto-follow via `--lang auto`.

### CLI Examples

```powershell
# List all visible windows, owned dialogs, and monitors (with WGC support & DPI)
winpilot windows

# Take a Set-of-Mark annotated snapshot (UIA + auto OCR + coordinate ruler + WGC fallback)
winpilot snapshot --window Notepad --out snap.jpg

# Ultra-fast UIA-only read (no screenshot)
winpilot snapshot --window Notepad --no-screenshot

# Click by Set-of-Mark ref or snapshot pixel coordinates (auto DPI & window-move mapped)
winpilot click --ref e4
winpilot click --x 320 --y 180 --button right

# Type Unicode / CJK text safely regardless of active IME state
winpilot type --text "Hello WinPilot!" --enter

# Batch multiple actions in one round-trip
winpilot batch --window Notepad --json '[{"action":"click","refId":"e3"},{"action":"type","text":"Hello from WinPilot!","pressEnter":true},{"action":"wait"}]'
```

### MCP Server Configuration (Antigravity / Codex / Cursor / Any MCP Client)

```json
{
  "mcpServers": {
    "winpilot": {
      "command": "C:\\path\\to\\winpilot.exe",
      "args": ["mcp", "--agent-name", "Gemini"]
    }
  }
}
```

## Architecture

```text
WinPilot/
├── src/
│   ├── WinPilot.Core/   # Win32 P/Invoke, Per-Monitor V2 DPI, Windows.Graphics.Capture (WGC),
│   │                    # PrintWindow Capture, UIA CacheRequest & Qt6/Electron Filter, WinRT OCR,
│   │                    # Set-of-Mark Annotator, Dual-Cursor InputEngine, Antigravity i18n Resolver, IPC
│   ├── WinPilot.Hud/    # Single-instance WPF Glass HUD + Flowing Aura Border + Virtual AI Cursor
│   │                    # (WDA_EXCLUDEFROMCAPTURE + Global Ctrl+Alt+Esc + Live Locale Watcher)
│   └── WinPilot/        # Unified CLI + Zero-dependency JSON-RPC 2.0 stdio MCP Server (11 tools)
├── tests/
│   └── WinPilot.Tests/  # Automated core, WGC, Qt6 denoising, snapshot cache & 20-language i18n tests
├── plugin/              # Ready-to-install Antigravity Plugin (plugin.json, mcp_config.json, SKILL.md, rules)
├── docs/media/          # Demo GIF & screenshots
├── .github/workflows/   # Automated CI build/test & GitHub Release Zip packaging
└── install-plugin.ps1   # One-command build or prebuilt Release Zip Antigravity installer
```

## License

Licensed under the **MIT + NO CLAUDE License (MITNC-1.0)** (`LicenseRef-MITNC-1.0`). See [LICENSE](LICENSE) for full terms.
