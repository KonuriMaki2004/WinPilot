---
name: winpilot
description: >-
  Native Windows Computer Use engine with live translucent Glass HUD ("Gemini 正在使用你的电脑"),
  glowing monitor aura, independent Virtual AI Cursor, UIA + Windows OCR Set-of-Mark snapshots,
  and batch actions via MCP (`winpilot_*`) or CLI (`winpilot.exe`). Use whenever you need to
  observe or control native Windows desktop apps, Electron apps, dialogs, or custom GUI windows.
---

# WinPilot — Windows Computer Use Skill

Use **WinPilot** to inspect and operate Windows desktop applications reliably without fighting the user's physical mouse. Prefer programmatic paths (shell, filesystem, git, APIs, browser subagent for web pages) when sufficient; use WinPilot whenever real Windows GUI control is needed.

## Protected sessions take priority

When initialization names a protected window, or `winpilot_hud(command="status")` returns `protectedWindow`, stay on that exact binding. Only the user selects a window by launching `winpilot mcp --background-window 0xHWND`. Read the [protocol and recovery guide](../../BACKGROUND.md).

1. Use `winpilot_snapshot(includeScreenshot=false, includeOcr="never")` for a UIA-only read. Omit `window`. Only use the returned `snapshotId` and `e*` refs from this session.
2. For an approved Edit, supply literal `text` and `textMode="replace"` or `"append"`. For an approved Button, use `winpilot_click` with an observable `expect`. Without one, an Invoke only confirms dispatch. Observe again before writing.
3. Keep a batch under three seconds. Only type, click and wait are available. For text-only workflows pass `snapshotAfter=false` and issue a separate UIA-only snapshot. Respect `provider_may_repeat` on WinForms TextBox and `provider_may_focus` on native Win32 BUTTON.
4. Stop on interference, a pause, an invalid session or an unknown result. Report possible effects when `mayHaveApplied` is true. Never replay a batch or switch to the ordinary tools, CLI, a different target or real input to bypass a refusal. The protected HUD accepts status, pause and stop only.

The following workflow and CLI examples apply to ordinary sessions. All sessions must respect user controls and authorization.

## Ordinary session loop

1. **Discover windows** (when target HWND/process is unknown):
   - MCP: `winpilot_list_windows`
   - CLI: `winpilot windows`
2. **Observe with Set-of-Mark + Coordinate Ruler + WGC GPU Capture**:
   - MCP: `winpilot_snapshot(window="Notepad")` — returns native image + token-lean UTF-8 element list (`e*` UIA controls; `o*` Windows OCR text).
   - For ultra-fast UIA-only reads (~70ms, 0 image tokens), pass `includeScreenshot: false`.
   - For occluded 3D / DirectX / OpenGL / Unity / VRChat windows, `captureMethod: "auto"` automatically upgrades blank `PrintWindow` frames to native **`Windows.Graphics.Capture` (WGC)** (or pass `captureMethod: "wgc"` explicitly).
   - For dense toolbars or tiny icons, pass `cropX`, `cropY`, `cropWidth`, `cropHeight` (+ optional `sourceSnapshotId`) to get a crisp **1:1 zoomed region snapshot** with exact coordinate auto-mapping.
   - Multi-window workflows: pass `snapshotId` into `winpilot_click` / `winpilot_type` / `winpilot_batch` (last 6 snapshots cached; window drags are auto-compensated and resizes are safely caught).
3. **Act with minimal round-trips**:
   - Prefer `refId` (`"e4"`, `"o2"`) over raw coordinates.
   - When clicking unlabeled icons or canvas elements, read `(x, y)` directly from the screenshot's edge coordinate ruler — `coordSpace: "snapshot"` (the default) automatically maps snapshot pixels to physical multi-monitor DPI coordinates.
   - Chain predictable steps (`click` -> `type` -> `hotkey` -> `wait`) using **`winpilot_batch`** so 4–5 UI actions execute in one tool turn.
4. **Wait smartly, never blind-sleep**:
   - Use `winpilot_wait(waitForText="Saved")` or `winpilot_wait()` (visual frame stability diff).
5. **Wrap up cleanly**:
   - Call `winpilot_hud(command="hide")` when the desktop workflow is fully done (or let the 45s idle timer hide the HUD automatically).

## Virtual cursor and ordinary input modes

WinPilot keeps an **independent Virtual AI Cursor** on the overlay while minimizing disruption to the user's physical mouse:

- **`mode: "auto"` (default)**:
  1. Tries UIA patterns with automatic focusing disabled.
  2. Can use direct child-window messages for classic controls.
  3. Can request foreground input when permitted. Restoration is skipped when the user takes over.
- **`mode: "background"`** avoids real pointer movement and automatic foreground fallback. A target application may still activate itself. Only a user-bound protected session restricts the available actions and the observation scope.
- **`mode: "foreground"`**: Explicit foreground control when requested (e.g., complex drag-and-drop or multi-key global chords).

## Typing & Chinese / Unicode Safety

- Ordinary `winpilot_type` can use UIA `ValuePattern` (staged readback at roughly 15, 50, 110 and 180 ms), background `WM_CHAR`, tagged Unicode input or clipboard paste. Check the resulting text before submitting.
- For multi-line text in chat/Electron editors, `newlinePolicy: "preserve"` (default) safely emits **`Shift+Enter`** for embedded `\n` so drafts are never accidentally submitted (use `pressEnter: true` to submit explicitly).
- Use `textMode` (`"insert"` | `"replace"` | `"append"`) for exact delta readback verification.

## Multi-Agent Broker, Batch Focus Lease & Dual-Theme Cursors (v0.3.0)

- The resident HUD process hosts an authoritative **`WinPilot.Broker.v2`** persistent pipe coordinator with OS-verified client PIDs, monotonic `LeaseEpoch` desktop-exclusive leases (hard max 3000ms), automatic orphan revocation on pipe EOF / client exit, and a dedicated low-level input ownership monitor (`WH_KEYBOARD_LL` + `WH_MOUSE_LL` + `dwExtraInfo` tag) that immediately aborts foreground actions (`user_interrupted`, `retryable: false`, without restoring cursor/focus) the moment the user or another tool touches input.
- Pass `focusPolicy: { scope: "batch", restore: "if_safe", maxLeaseMs: 3000, abortOnUserInput: true }` to `winpilot_batch` to hold focus across multi-step menu/dialog sequences and conditionally restore the user's original window only when safe.
- Pass `freshness: "latest" | "fresh" | "after_action"` to `winpilot_snapshot` to leverage the single-owner WGC **`CaptureSessionPool`** (~3ms warm hits, guaranteed fresh post-action frames on `snapshotAfter`).
- Dual-theme cursors: `gemini` (blue-violet-pink star-wing) and `dragon` (moon-white `#F4F7FF` & ice-blue `#8DDEFF` petite dragon-wing, auto-selected for `白序`/`BaiXu`/`Codex` or via `cursorTheme: "dragon"` / `--cursor-theme dragon`).
- Whitelist-redacted audit events are written to `%LOCALAPPDATA%\WinPilot\audit.jsonl` (metadata only — never logs typed text, window titles, clipboard data, or screenshots).

## Multi-Language HUD (Auto-Follows Antigravity)

- The Glass HUD and live action ticker ship with **20 built-in languages** (`en`, `zh-Hans`, `zh-Hant`, `ja`, `ko`, `es`, `fr`, `de`, `pt`, `ru`, `it`, `vi`, `th`, `id`, `tr`, `pl`, `nl`, `uk`, `ar`, `hi`).
- By default, WinPilot automatically follows **Antigravity's configured display language** (reading `%APPDATA%\Antigravity\app_storage.json`, `%USERPROFILE%\.gemini\config\config.json`, Antigravity IDE `argv.json`, and falling back to Windows UI culture when Antigravity is set to **System default**), and live-watches those config files so changing Antigravity's language updates the HUD immediately without restart.
- To temporarily override or reset to auto-follow, call `winpilot_hud(command="set_language", language="en")` (or `language="auto"`), or pass `--lang <tag|auto>` / `WINPILOT_LANG` on the CLI.

## Safety & User Control Guardrails

- The user can toggle **`仅后台` / BG Only**, click **`暂停` / Pause**, click **`停止` / Stop**, or press global hotkey **`Ctrl+Alt+Esc`** at any moment.
- User-triggered locks (`userPaused`, `userStopped`, `userBackgroundOnlyLock`) are authoritative and **cannot be cleared by MCP/IPC commands** — only the user can resume or unlock on the HUD.
- All mutating paths (including `winpilot_window_control`, `focus`, and `winpilot_batch`) pass through a unified **fail-closed** guard: if the HUD safety channel is unavailable (`hud_unavailable`) or restarted mid-batch (`hud_restarted`), or if an explicit `window` selector is missing (`window_not_found`) or conflicts with `snapshotId` (`target_conflict`), WinPilot aborts cleanly instead of falling back to another window or full screen.
- If a tool returns `paused_by_user` or `stopped_by_user`, **stop immediately** and inform the user — never retry in a loop.
- If a tool returns `verification.status == "unknown"`, **re-observe first** instead of blindly re-clicking.
- Never submit forms, send messages, delete data, purchase items, or pass `allowSystemShortcut: true` for `Alt+F4` / `Win+L` unless explicitly instructed by the user.

## CLI Fallback Reference

If MCP tools are not loaded in the current session, invoke `winpilot.exe` directly:

```powershell
$WP = "$env:USERPROFILE\.gemini\config\plugins\winpilot\bin\winpilot.exe"
& $WP windows
& $WP snapshot --window Notepad --out "$env:TEMP\wp.jpg"
& $WP click --ref e4
& $WP type --text "你好 WinPilot" --enter
& $WP batch --window Notepad --json '[{"action":"click","refId":"e3"},{"action":"type","text":"hello","pressEnter":true},{"action":"wait"}]'
& $WP hud demo --agent-name Gemini
```
