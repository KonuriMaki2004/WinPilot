# WinPilot Antigravity Plugin

For an MCP session that protects foreground work, see [Window-bound background operation](BACKGROUND.md). The bundled default configuration starts an ordinary session with access to foreground input.

This plugin equips Antigravity with **WinPilot** — a Windows-native Computer Use engine with:

- Live smoked-glass HUD capsule (**20 languages**, automatically following Antigravity's display language with live hot-reload) & calm flowing screen aura (`WDA_EXCLUDEFROMCAPTURE`, invisible to AI screenshots)
- Independent **Virtual AI Cursor** (decoupled from your physical mouse)
- Native **Windows.Graphics.Capture (WGC)** GPU capture for 3D / DirectX / OpenGL / Unity / occluded Electron windows
- Hybrid **UIA + Windows OCR Set-of-Mark** snapshots with coordinate rulers, 1:1 region zoom, and 6-slot multi-window `snapshotId` cache
- Dual-tier background-first input engine + batch action execution
- Global Emergency Stop hotkey (**`Ctrl+Alt+Esc`**) and one-click **BG Only / 仅后台** lock on the floating pill
