# WinPilot

**Windows-native Computer Use engine for AI Agents** — featuring a translucent Glass HUD (*"Gemini is using your PC"* / *"Gemini 正在使用你的电脑"* in **20 languages**, auto-following Antigravity's display language), calm flowing screen aura, **independent Virtual AI Cursor**, **Windows.Graphics.Capture (WGC)** GPU capture, hybrid **UIA + Windows OCR Set-of-Mark** vision, **1:1 region zoom**, and a zero-dependency **MCP Server + CLI + Antigravity Plugin**.

## Why WinPilot?

Most desktop automation tools on Windows either refuse non-UIA controls, struggle with occluded/3D/Electron windows, or hijack your hardware mouse with slow screenshot loops. **WinPilot** is built natively in **.NET 9 / WPF / Win32** specifically for Windows 10 & 11:

- **Live Translucent Glass HUD (Invisible to AI Capture & 20-Language Auto-Sync)**:
  - Sleek smoked-glass top capsule (customizable via `--agent-name`) with live action ticker, **BG Only (仅后台)** lock toggle, **Pause**, and global **Emergency Stop (`Ctrl+Alt+Esc`)**.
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
  - Token-lean native UTF-8 summaries (~70% smaller payloads on dense Chinese/Unicode forms), Set-of-Mark annotations, edge coordinate rulers, and **1:1 cropped region zoom** (`cropX/Y/Width/Height`).
  - **6-slot `snapshotId` multi-window cache** with automatic window-drag coordinate compensation and resize drift guards.
- **MCP Native Images + Batch Actions**:
  - Returns screenshots directly as native MCP `image` content blocks (zero temp-file round-trip), plus optional ~70ms UIA-only snapshots (`includeScreenshot: false`).
  - Executes multi-step `winpilot_batch` sequences (`click -> type -> hotkey -> wait -> snapshot`) in a single tool call.

## Requirements

- Windows 10 (Build 19041+) or Windows 11
- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

## Quick Start

### 1. Build & Test

```powershell
dotnet build WinPilot.sln -c Release
dotnet run --project tests\WinPilot.Tests\WinPilot.Tests.csproj -c Release --no-build
```

The unified binary `winpilot.exe` (and sidecar `WinPilot.Hud.exe`) are emitted to:
`src\WinPilot\bin\Release\net9.0-windows10.0.19041.0\`

### 2. Install as an Antigravity Plugin (One Command)

```powershell
.\install-plugin.ps1 -AgentName Gemini
```

This builds `Release`, installs the self-contained plugin into `%USERPROFILE%\.gemini\config\plugins\winpilot\`, isolates runtime binaries under `bin\`, and wires `mcp_config.json` automatically.

### 3. Preview the Floating HUD & Independent Virtual Cursor

```powershell
.\src\WinPilot\bin\Release\net9.0-windows10.0.19041.0\winpilot.exe hud demo --agent-name Gemini
```

Press **`Ctrl+Alt+Esc`** at any time (or click **Stop / 停止** on the top glass capsule) to trigger the global emergency stop. You can also test languages explicitly via `--lang en`, `--lang ja`, `--lang zh-CN`, or reset to Antigravity auto-follow with `--lang auto`.

### 4. CLI Examples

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
winpilot type --text "你好 WinPilot！" --enter

# Batch multiple actions in one round-trip
winpilot batch --window Notepad --json '[{"action":"click","refId":"e3"},{"action":"type","text":"Hello from WinPilot!","pressEnter":true},{"action":"wait"}]'
```

### 5. MCP Server Configuration (Antigravity / Codex / Cursor / Any MCP Client)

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
└── install-plugin.ps1   # One-command build & Antigravity plugin installer
```

## License

Licensed under the **MIT + NO CLAUDE License (MITNC-1.0)** (`LicenseRef-MITNC-1.0`). See [LICENSE](LICENSE) for full terms.
