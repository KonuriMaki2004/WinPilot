# WinPilot Desktop Automation Rules

- When operating native Windows desktop applications (GUIs without a direct CLI/API/browser tool), prefer **WinPilot** (`winpilot_*` MCP tools or `winpilot.exe` CLI) over generic screenshot-loop desktop tools.
- Always observe first with `winpilot_snapshot` and prefer Set-of-Mark `refId` (`e1` for UIA controls, `o1` for OCR text) or snapshot image coordinates over blind screen coordinates.
- Combine predictable multi-step sequences (e.g., click -> type -> enter -> wait) into a single `winpilot_batch` call to minimize round-trips.
- Respect the user's HUD state immediately: if any WinPilot call returns `paused_by_user` or `stopped_by_user`, halt all desktop actions and wait for explicit user confirmation.
- Never submit irreversible destructive actions (deleting files, sending messages/emails, purchasing, changing account security settings, or invoking blocked shortcuts like `Alt+F4`) unless the user explicitly requested that exact action.
