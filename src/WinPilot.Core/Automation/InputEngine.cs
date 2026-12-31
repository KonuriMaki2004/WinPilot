using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

/// <summary>
/// Dual-cursor independent Windows input engine:
/// - Tier 1 (Background Independent): UIA Patterns + Child-HWND PostMessage without moving user's physical cursor or stealing focus.
/// - Tier 2 (Atomic Micro-Takeover): Verifies focus, checks SendInput counts (cleaning up modifiers on partial injection),
///   preserves non-text clipboard contents, and restores physical cursor immediately.
/// </summary>
public sealed class InputEngine : IInputBackend
{
    private readonly IWindowBackend _windows;
    private readonly IHudBackend _hud;

    private static readonly HashSet<string> BlockedSystemShortcuts = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+f4", "win+l", "ctrl+alt+del", "ctrl+alt+delete", "win+r"
    };

    private static readonly HashSet<string> NeedsForegroundForRawClicks = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "code", "electron", "wechat", "weixin", "qq",
        "discord", "slack", "feishu", "lark", "dingtalk", "lceda-pro", "cursor", "obsidian", "notion"
    };

    public InputEngine(IWindowBackend windows, IHudBackend hud)
    {
        _windows = windows;
        _hud = hud;
    }

    public static bool IsUnreliableForBackgroundPost(string? processName, string? windowClassName)
    {
        if (!string.IsNullOrWhiteSpace(processName) && NeedsForegroundForRawClicks.Contains(processName))
            return true;

        if (string.IsNullOrWhiteSpace(windowClassName))
            return false;

        return windowClassName.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase)
            || windowClassName.StartsWith("Qt", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Equals("MozillaWindowClass", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Contains("CefBrowserWindow", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Contains("WebView", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Contains("Tauri", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Equals("UnityWndClass", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Equals("UnrealWindow", StringComparison.OrdinalIgnoreCase)
            || windowClassName.Equals("SDL_app", StringComparison.OrdinalIgnoreCase);
    }

    public ActionResult Click(
        IntPtr targetHwnd,
        int screenX,
        int screenY,
        string button = "left",
        AutomationElement? uiaElement = null,
        RectBox? highlightRect = null,
        string mode = "auto",
        bool backgroundOnlyLock = false,
        string? label = null)
    {
        var sw = Stopwatch.StartNew();
        string btn = (button ?? "left").ToLowerInvariant();
        bool strictBg = backgroundOnlyLock || string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase);
        bool forceFg = !backgroundOnlyLock && string.Equals(mode, "foreground", StringComparison.OrdinalIgnoreCase);

        var ui = WinPilotStrings.Current;
        var mon = DpiHelper.GetMonitorForPoint(screenX, screenY);
        string desc = string.IsNullOrWhiteSpace(label)
            ? ui.FormatClickCoords(screenX, screenY)
            : ui.FormatClickLabel(Truncate(label, 24));

        _hud.NotifyClickVisual(desc, strictBg ? "background" : mode, screenX, screenY, btn, highlightRect, mon.Bounds, mon.DpiScale);

        // Tier 1A: Pure background UIA semantic pattern (left click only, zero physical cursor movement)
        if (!forceFg && btn == "left" && uiaElement != null)
        {
            if (TryUiaActivate(uiaElement, out string patternUsed))
            {
                return new ActionResult
                {
                    Success = true,
                    Action = "click",
                    Delivery = $"background_uia:{patternUsed}",
                    Message = $"Activated element via UIA {patternUsed} without moving your mouse.",
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    TargetScreenX = screenX,
                    TargetScreenY = screenY,
                    HighlightRectScreen = highlightRect,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
        }

        // Tier 1B: Direct background Child-HWND PostMessage
        string procName = targetHwnd != IntPtr.Zero ? (_windows.BuildWindowInfo(targetHwnd)?.ProcessName ?? "") : "";
        string winClass = targetHwnd != IntPtr.Zero ? Win32.GetWindowClass(targetHwnd) : "";
        bool appSupportsPostClick = targetHwnd != IntPtr.Zero && !IsUnreliableForBackgroundPost(procName, winClass);

        if (!forceFg && targetHwnd != IntPtr.Zero && (strictBg || appSupportsPostClick))
        {
            if (TryBackgroundPostClick(targetHwnd, screenX, screenY, btn))
            {
                return new ActionResult
                {
                    Success = true,
                    Action = "click",
                    Delivery = "background_postmessage",
                    Message = "Queued click message to background window handle without moving your mouse.",
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    TargetScreenX = screenX,
                    TargetScreenY = screenY,
                    HighlightRectScreen = highlightRect,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
        }

        if (strictBg)
        {
            return new ActionResult
            {
                Success = false,
                Action = "click",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                Message = "Target control does not support pure background activation and background-only lock is active.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                TargetScreenX = screenX,
                TargetScreenY = screenY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 2: Atomic Micro-Takeover with strict focus + SendInput return verification
        var pulse = ExecuteAtomicMousePulse(targetHwnd, screenX, screenY, btn, forceFg);
        if (!pulse.ok)
        {
            return new ActionResult
            {
                Success = false,
                Action = "click",
                Delivery = "error",
                ErrorCode = pulse.errorCode,
                SuspectedCause = pulse.suspectedCause,
                Message = pulse.message ?? "Atomic mouse click failed.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                TargetScreenX = screenX,
                TargetScreenY = screenY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        return new ActionResult
        {
            Success = true,
            Action = "click",
            Delivery = pulse.restored ? "foreground_micro_takeover" : "foreground_direct",
            Message = pulse.restored
                ? "Executed atomic click and immediately restored your physical cursor."
                : "Executed foreground hardware click.",
            TargetHwndHex = FormatHwndOrNull(targetHwnd),
            TargetScreenX = screenX,
            TargetScreenY = screenY,
            HighlightRectScreen = highlightRect,
            ElapsedMs = sw.ElapsedMilliseconds
        };
    }

    public ActionResult TypeText(
        IntPtr targetHwnd,
        string text,
        AutomationElement? uiaElement = null,
        RectBox? targetRect = null,
        bool clearFirst = false,
        bool pressEnter = false,
        string mode = "auto",
        bool backgroundOnlyLock = false)
    {
        var sw = Stopwatch.StartNew();
        bool strictBg = backgroundOnlyLock || string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase);
        bool forceFg = !backgroundOnlyLock && string.Equals(mode, "foreground", StringComparison.OrdinalIgnoreCase);

        var mon = targetHwnd != IntPtr.Zero ? DpiHelper.GetMonitorForWindow(targetHwnd) : DpiHelper.GetMonitorForPoint(0, 0);
        if (targetRect.HasValue && !targetRect.Value.IsEmpty)
        {
            _hud.NotifyCursorVisual(
                WinPilotStrings.Current.FormatTypeText(Truncate(text, 20)),
                strictBg ? "background" : mode,
                targetRect.Value.CenterX,
                targetRect.Value.CenterY,
                targetRect,
                mon.Bounds,
                mon.DpiScale);
        }
        else
        {
            _hud.NotifyAction(WinPilotStrings.Current.FormatTypeText(Truncate(text, 20)), strictBg ? "background" : mode, mon.Bounds, mon.DpiScale);
        }

        // Tier 1A: Pure background UIA ValuePattern (no cursor move, no IME interference!)
        if (!forceFg && uiaElement != null && !pressEnter)
        {
            if (TryUiaSetValue(uiaElement, text, clearFirst))
            {
                return new ActionResult
                {
                    Success = true,
                    Action = "type",
                    Delivery = "background_uia:ValuePattern",
                    Message = "Set field text directly via UIA ValuePattern without touching focus or IME.",
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    HighlightRectScreen = targetRect,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
        }

        // Tier 1B: Background WM_CHAR directly to child HWND
        string procName = targetHwnd != IntPtr.Zero ? (_windows.BuildWindowInfo(targetHwnd)?.ProcessName ?? "") : "";
        string winClass = targetHwnd != IntPtr.Zero ? Win32.GetWindowClass(targetHwnd) : "";
        if (!forceFg && targetHwnd != IntPtr.Zero && !clearFirst && (strictBg || !IsUnreliableForBackgroundPost(procName, winClass)))
        {
            IntPtr child = targetRect.HasValue && !targetRect.Value.IsEmpty
                ? Win32.FindDeepestChildAtScreenPoint(targetHwnd, targetRect.Value.CenterX, targetRect.Value.CenterY)
                : targetHwnd;

            if (TryBackgroundPostText(child, text, pressEnter))
            {
                return new ActionResult
                {
                    Success = true,
                    Action = "type",
                    Delivery = "background_postmessage",
                    Message = "Queued Unicode text directly to background control via WM_CHAR.",
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    HighlightRectScreen = targetRect,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
        }

        if (strictBg)
        {
            return new ActionResult
            {
                Success = false,
                Action = "type",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                Message = "Control does not support background text insertion while background-only lock is active.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 2: Foreground Unicode-safe typing with strict focus & SendInput verification
        Win32.GetCursorPos(out var savedCursor);
        if (!EnsureForegroundFocus(targetHwnd, out string? focusCause))
        {
            return new ActionResult
            {
                Success = false,
                Action = "type",
                Delivery = "error",
                ErrorCode = "focus_failed",
                SuspectedCause = focusCause,
                Message = "Failed to focus target window before typing; aborted to prevent injecting text into another window.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        try
        {
            if (targetRect.HasValue && !targetRect.Value.IsEmpty)
            {
                var clickRes = SendHardwareMouseClickChecked(targetHwnd, targetRect.Value.CenterX, targetRect.Value.CenterY, "left");
                if (!clickRes.ok)
                {
                    return FailInput("type", targetHwnd, clickRes.errorCode!, clickRes.suspectedCause, clickRes.message!, sw.ElapsedMilliseconds);
                }
                Thread.Sleep(30);
            }

            if (clearFirst)
            {
                var selAll = SendHardwareHotkeyChecked(targetHwnd, "ctrl+a");
                if (!selAll.ok) return FailInput("type", targetHwnd, selAll.errorCode!, selAll.suspectedCause, selAll.message!, sw.ElapsedMilliseconds);
                Thread.Sleep(20);
                var bs = SendHardwareHotkeyChecked(targetHwnd, "backspace");
                if (!bs.ok) return FailInput("type", targetHwnd, bs.errorCode!, bs.suspectedCause, bs.message!, sw.ElapsedMilliseconds);
                Thread.Sleep(20);
            }

            // Prefer clipboard-free chunked KEYEVENTF_UNICODE (up to 512 chars, or whenever clipboard holds non-text like images/files!)
            bool preferClipboard = text.Length > 512 && !ClipboardHasNonTextData();
            InputSendOutcome typeOutcome;
            if (preferClipboard)
            {
                typeOutcome = PasteTextPreservingClipboard(targetHwnd, text);
                if (!typeOutcome.ok && typeOutcome.errorCode == "clipboard_write_failed")
                {
                    // Fallback safely to chunked Unicode typing without sending Ctrl+V
                    typeOutcome = SendUnicodeStringChunked(targetHwnd, text);
                }
            }
            else
            {
                typeOutcome = SendUnicodeStringChunked(targetHwnd, text);
            }

            if (!typeOutcome.ok)
            {
                return FailInput("type", targetHwnd, typeOutcome.errorCode!, typeOutcome.suspectedCause, typeOutcome.message!, sw.ElapsedMilliseconds);
            }

            if (pressEnter)
            {
                Thread.Sleep(25);
                var enterRes = SendHardwareHotkeyChecked(targetHwnd, "enter");
                if (!enterRes.ok)
                    return FailInput("type", targetHwnd, enterRes.errorCode!, enterRes.suspectedCause, enterRes.message!, sw.ElapsedMilliseconds);
            }

            return new ActionResult
            {
                Success = true,
                Action = "type",
                Delivery = forceFg ? "foreground_direct" : "foreground_micro_takeover",
                Message = "Injected Unicode text cleanly (IME-safe) and verified delivery.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                HighlightRectScreen = targetRect,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            if (!forceFg)
            {
                Win32.SetCursorPos(savedCursor.X, savedCursor.Y);
            }
        }
    }

    public ActionResult Hotkey(
        IntPtr targetHwnd,
        string keys,
        string mode = "auto",
        bool backgroundOnlyLock = false,
        bool allowSystemShortcut = false)
    {
        var sw = Stopwatch.StartNew();
        string normalized = NormalizeShortcut(keys);

        if (!allowSystemShortcut && BlockedSystemShortcuts.Contains(normalized))
        {
            return new ActionResult
            {
                Success = false,
                Action = "hotkey",
                Delivery = "blocked",
                ErrorCode = "system_shortcut_blocked",
                Message = $"Blocked sensitive system shortcut '{keys}'. Pass allow_system_shortcut=true only when explicitly requested by user.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        bool strictBg = backgroundOnlyLock || string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase);
        var mon = targetHwnd != IntPtr.Zero ? DpiHelper.GetMonitorForWindow(targetHwnd) : DpiHelper.GetMonitorForPoint(0, 0);
        _hud.NotifyAction(WinPilotStrings.Current.FormatHotkey(keys), strictBg ? "background" : mode, mon.Bounds, mon.DpiScale);

        if (strictBg)
        {
            if (targetHwnd != IntPtr.Zero && !normalized.Contains('+') && TryParseVirtualKey(normalized, out ushort vk))
            {
                bool okDown = Win32.PostMessage(targetHwnd, Win32.WM_KEYDOWN, new IntPtr(vk), IntPtr.Zero);
                bool okUp = Win32.PostMessage(targetHwnd, Win32.WM_KEYUP, new IntPtr(vk), IntPtr.Zero);
                if (okDown && okUp)
                {
                    return new ActionResult
                    {
                        Success = true,
                        Action = "hotkey",
                        Delivery = "background_postmessage",
                        Message = $"Posted key '{keys}' to background window.",
                        TargetHwndHex = FormatHwndOrNull(targetHwnd),
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }
            }

            return new ActionResult
            {
                Success = false,
                Action = "hotkey",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                Message = $"Shortcut '{keys}' requires foreground focus, but background-only lock is active.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        if (!EnsureForegroundFocus(targetHwnd, out string? focusCause))
        {
            return new ActionResult
            {
                Success = false,
                Action = "hotkey",
                Delivery = "error",
                ErrorCode = "focus_failed",
                SuspectedCause = focusCause,
                Message = $"Failed to focus target window before sending '{keys}'; aborted to prevent sending shortcut to wrong window.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        var outcome = SendHardwareHotkeyChecked(targetHwnd, normalized);
        if (!outcome.ok)
        {
            return FailInput("hotkey", targetHwnd, outcome.errorCode!, outcome.suspectedCause, outcome.message!, sw.ElapsedMilliseconds);
        }

        return new ActionResult
        {
            Success = true,
            Action = "hotkey",
            Delivery = "foreground_direct",
            Message = $"Pressed '{keys}'.",
            TargetHwndHex = FormatHwndOrNull(targetHwnd),
            ElapsedMs = sw.ElapsedMilliseconds
        };
    }

    public ActionResult Scroll(
        IntPtr targetHwnd,
        int screenX,
        int screenY,
        string direction = "down",
        int amount = 3,
        AutomationElement? uiaElement = null,
        string mode = "auto",
        bool backgroundOnlyLock = false)
    {
        var sw = Stopwatch.StartNew();
        string dir = (direction ?? "down").ToLowerInvariant();
        int steps = Math.Clamp(amount, 1, 20);
        bool strictBg = backgroundOnlyLock || string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase);

        var mon = DpiHelper.GetMonitorForPoint(screenX, screenY);
        _hud.NotifyCursorVisual(WinPilotStrings.Current.FormatScroll(dir), strictBg ? "background" : mode, screenX, screenY, null, mon.Bounds, mon.DpiScale);

        // Tier 1A: UIA ScrollPattern
        if (uiaElement != null && TryUiaScroll(uiaElement, dir, steps))
        {
            return new ActionResult
            {
                Success = true,
                Action = "scroll",
                Delivery = "background_uia:ScrollPattern",
                Message = $"Scrolled {dir} via UIA ScrollPattern without moving your mouse.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                TargetScreenX = screenX,
                TargetScreenY = screenY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 1B: Direct background WM_MOUSEWHEEL / WM_MOUSEHWHEEL to child HWND
        if (targetHwnd != IntPtr.Zero)
        {
            IntPtr child = Win32.FindDeepestChildAtScreenPoint(targetHwnd, screenX, screenY);
            bool horiz = dir is "left" or "right";
            int delta = (dir is "up" or "right" ? 120 : -120) * steps;
            IntPtr wParam = new((delta << 16) & unchecked((int)0xFFFF0000));
            IntPtr lParam = Win32.MakeLParam(screenX, screenY);
            uint msg = horiz ? Win32.WM_MOUSEHWHEEL : Win32.WM_MOUSEWHEEL;
            if (Win32.PostMessage(child, msg, wParam, lParam))
            {
                return new ActionResult
                {
                    Success = true,
                    Action = "scroll",
                    Delivery = "background_postmessage",
                    Message = $"Posted {dir} wheel scroll directly to background window without moving your mouse.",
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    TargetScreenX = screenX,
                    TargetScreenY = screenY,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
        }

        if (strictBg)
        {
            return new ActionResult
            {
                Success = false,
                Action = "scroll",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                Message = "Could not scroll in strict background mode.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 2: Atomic save-and-restore hardware scroll
        Win32.GetCursorPos(out var saved);
        try
        {
            var (dx, dy) = DpiHelper.ToSendInputVirtualCoords(screenX, screenY);
            bool isHoriz = dir is "left" or "right";
            int wheelDelta = (dir is "up" or "right" ? 120 : -120) * steps;

            var inputs = new[]
            {
                MakeMouseInput(dx, dy, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK),
                MakeMouseInput(0, 0, isHoriz ? Win32.MOUSEEVENTF_HWHEEL : Win32.MOUSEEVENTF_WHEEL, unchecked((uint)wheelDelta))
            };
            var outcome = SendInputsChecked(inputs, targetHwnd, null);
            if (!outcome.ok)
            {
                return FailInput("scroll", targetHwnd, outcome.errorCode!, outcome.suspectedCause, outcome.message!, sw.ElapsedMilliseconds);
            }
            Thread.Sleep(15);

            return new ActionResult
            {
                Success = true,
                Action = "scroll",
                Delivery = "foreground_micro_takeover",
                Message = $"Scrolled {dir} and restored physical cursor.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                TargetScreenX = screenX,
                TargetScreenY = screenY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            Win32.SetCursorPos(saved.X, saved.Y);
        }
    }

    public ActionResult Drag(
        IntPtr targetHwnd,
        int fromX,
        int fromY,
        int toX,
        int toY,
        string mode = "auto",
        bool backgroundOnlyLock = false)
    {
        var sw = Stopwatch.StartNew();
        if (backgroundOnlyLock || string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase))
        {
            return new ActionResult
            {
                Success = false,
                Action = "drag",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                Message = "Drag operations require hardware pointer input, which is disabled while background-only lock is active.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        var mon = DpiHelper.GetMonitorForPoint(fromX, fromY);
        _hud.NotifyCursorVisual(WinPilotStrings.Current.FormatDrag(fromX, fromY, toX, toY), mode, fromX, fromY, null, mon.Bounds, mon.DpiScale);

        Win32.GetCursorPos(out var saved);
        if (!EnsureForegroundFocus(targetHwnd, out string? focusCause))
        {
            return new ActionResult
            {
                Success = false,
                Action = "drag",
                Delivery = "error",
                ErrorCode = "focus_failed",
                SuspectedCause = focusCause,
                Message = "Failed to focus target window before drag.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        bool leftDownSent = false;
        try
        {
            var (fx, fy) = DpiHelper.ToSendInputVirtualCoords(fromX, fromY);
            var moveStart = SendInputsChecked([MakeMouseInput(fx, fy, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)], targetHwnd, null);
            if (!moveStart.ok) return FailInput("drag", targetHwnd, moveStart.errorCode!, moveStart.suspectedCause, moveStart.message!, sw.ElapsedMilliseconds);
            Thread.Sleep(15);

            var down = SendInputsChecked([MakeMouseInput(fx, fy, Win32.MOUSEEVENTF_LEFTDOWN | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)], targetHwnd, null);
            if (!down.ok) return FailInput("drag", targetHwnd, down.errorCode!, down.suspectedCause, down.message!, sw.ElapsedMilliseconds);
            leftDownSent = true;

            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                double t = (double)i / steps;
                int ix = (int)Math.Round(fromX + (toX - fromX) * t);
                int iy = (int)Math.Round(fromY + (toY - fromY) * t);
                var (mx, my) = DpiHelper.ToSendInputVirtualCoords(ix, iy);
                SendInputsChecked([MakeMouseInput(mx, my, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)], targetHwnd, null);
                if (i % 3 == 0) _hud.AnimateVirtualCursor(ix, iy);
                Thread.Sleep(12);
            }

            var (tx, ty) = DpiHelper.ToSendInputVirtualCoords(toX, toY);
            var up = SendInputsChecked([MakeMouseInput(tx, ty, Win32.MOUSEEVENTF_LEFTUP | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)], targetHwnd, null);
            leftDownSent = false;
            if (!up.ok) return FailInput("drag", targetHwnd, up.errorCode!, up.suspectedCause, up.message!, sw.ElapsedMilliseconds);

            _hud.AnimateVirtualCursor(toX, toY);
            Thread.Sleep(15);

            return new ActionResult
            {
                Success = true,
                Action = "drag",
                Delivery = "foreground_micro_takeover",
                Message = $"Dragged from ({fromX},{fromY}) to ({toX},{toY}) and restored physical cursor.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                TargetScreenX = toX,
                TargetScreenY = toY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            if (leftDownSent)
            {
                // Release mouse button if drag aborted midway
                var (tx, ty) = DpiHelper.ToSendInputVirtualCoords(toX, toY);
                var rel = new[] { MakeMouseInput(tx, ty, Win32.MOUSEEVENTF_LEFTUP | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK) };
                Win32.SendInput(1, rel, Marshal.SizeOf<Win32.INPUT>());
            }
            Win32.SetCursorPos(saved.X, saved.Y);
        }
    }

    // --- Checked SendInput Evaluation (Testable Static Core) ---

    public readonly record struct InputSendOutcome(bool ok, string? errorCode = null, string? suspectedCause = null, string? message = null);

    public static InputSendOutcome EvaluateSendInputResult(uint sent, int expected, bool targetHigherIntegrity)
    {
        if (sent == (uint)expected)
            return new InputSendOutcome(true);

        string? cause = targetHigherIntegrity ? "uipi" : null;
        if (sent == 0)
        {
            return new InputSendOutcome(
                false,
                "input_injection_failed",
                cause,
                targetHigherIntegrity
                    ? "SendInput accepted 0 events (suspected UIPI: target window may run at a higher integrity/admin level)."
                    : "SendInput accepted 0 events.");
        }

        return new InputSendOutcome(
            false,
            "input_partial",
            cause,
            $"SendInput partially delivered {sent}/{expected} events; modifier cleanup executed.");
    }

    private static InputSendOutcome SendInputsChecked(Win32.INPUT[] inputs, IntPtr targetHwnd, ushort[]? modifiersToReleaseOnPartial)
    {
        if (inputs.Length == 0) return new InputSendOutcome(true);
        uint sent = Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
        if (sent == (uint)inputs.Length)
            return new InputSendOutcome(true);

        // If partial input occurred during a modifier chord, immediately emit KEYUP for all modifiers so keys never stick!
        if (sent > 0 && modifiersToReleaseOnPartial is { Length: > 0 })
        {
            var cleanup = modifiersToReleaseOnPartial.Select(vk => MakeKeyInput(vk, keyUp: true)).ToArray();
            Win32.SendInput((uint)cleanup.Length, cleanup, Marshal.SizeOf<Win32.INPUT>());
        }

        bool higherIntegrity = Win32.IsTargetHigherIntegrity(targetHwnd);
        return EvaluateSendInputResult(sent, inputs.Length, higherIntegrity);
    }

    private bool EnsureForegroundFocus(IntPtr targetHwnd, out string? suspectedCause)
    {
        suspectedCause = null;
        if (targetHwnd == IntPtr.Zero) return true;

        bool focused = _windows.FocusWindow(targetHwnd);
        if (!focused)
        {
            Thread.Sleep(25);
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == targetHwnd)
            {
                focused = true;
            }
            else if (fg != IntPtr.Zero)
            {
                // Allow owned child/popup dialogs belonging to the exact same process
                Win32.GetWindowThreadProcessId(targetHwnd, out uint targetPid);
                Win32.GetWindowThreadProcessId(fg, out uint fgPid);
                if (targetPid != 0 && fgPid == targetPid)
                    focused = true;
            }
        }
        else
        {
            Thread.Sleep(20);
        }

        if (!focused && Win32.IsTargetHigherIntegrity(targetHwnd))
            suspectedCause = "uipi";

        return focused;
    }

    // --- Tier 1 Helpers ---

    private static bool TryUiaActivate(AutomationElement el, out string patternUsed)
    {
        patternUsed = string.Empty;
        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object? inv) && inv is InvokePattern ip)
            {
                ip.Invoke();
                patternUsed = "InvokePattern";
                return true;
            }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object? tog) && tog is TogglePattern tp)
            {
                tp.Toggle();
                patternUsed = "TogglePattern";
                return true;
            }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? sel) && sel is SelectionItemPattern sp)
            {
                sp.Select();
                patternUsed = "SelectionItemPattern";
                return true;
            }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? exp) && exp is ExpandCollapsePattern ep)
            {
                if (ep.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                    ep.Expand();
                else
                    ep.Collapse();
                patternUsed = "ExpandCollapsePattern";
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryUiaSetValue(AutomationElement el, string text, bool clearFirst)
    {
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object? valObj) && valObj is ValuePattern vp)
            {
                if (vp.Current.IsReadOnly) return false;
                string newValue = clearFirst ? text : (vp.Current.Value ?? string.Empty) + text;
                vp.SetValue(newValue);
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryUiaScroll(AutomationElement el, string dir, int steps)
    {
        try
        {
            if (el.TryGetCurrentPattern(ScrollPattern.Pattern, out object? obj) && obj is ScrollPattern sp)
            {
                var hAmt = dir switch
                {
                    "left" => ScrollAmount.SmallDecrement,
                    "right" => ScrollAmount.SmallIncrement,
                    _ => ScrollAmount.NoAmount
                };
                var vAmt = dir switch
                {
                    "up" => ScrollAmount.SmallDecrement,
                    "down" => ScrollAmount.SmallIncrement,
                    _ => ScrollAmount.NoAmount
                };
                for (int i = 0; i < Math.Min(steps, 5); i++)
                {
                    sp.Scroll(hAmt, vAmt);
                }
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryBackgroundPostClick(IntPtr rootHwnd, int screenX, int screenY, string button)
    {
        IntPtr child = Win32.FindDeepestChildAtScreenPoint(rootHwnd, screenX, screenY);
        var pt = new Win32.POINT { X = screenX, Y = screenY };
        if (!Win32.ScreenToClient(child, ref pt)) return false;

        IntPtr lParam = Win32.MakeLParam(pt.X, pt.Y);
        Win32.PostMessage(child, Win32.WM_MOUSEMOVE, IntPtr.Zero, lParam);

        switch (button)
        {
            case "right":
                bool rd = Win32.PostMessage(child, Win32.WM_RBUTTONDOWN, new IntPtr(Win32.MK_RBUTTON), lParam);
                Thread.Sleep(15);
                bool ru = Win32.PostMessage(child, Win32.WM_RBUTTONUP, IntPtr.Zero, lParam);
                return rd && ru;
            case "middle":
                bool md = Win32.PostMessage(child, Win32.WM_MBUTTONDOWN, new IntPtr(Win32.MK_MBUTTON), lParam);
                Thread.Sleep(15);
                bool mu = Win32.PostMessage(child, Win32.WM_MBUTTONUP, IntPtr.Zero, lParam);
                return md && mu;
            case "double":
                bool d1 = Win32.PostMessage(child, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), lParam);
                bool u1 = Win32.PostMessage(child, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                Thread.Sleep(20);
                bool d2 = Win32.PostMessage(child, Win32.WM_LBUTTONDBLCLK, new IntPtr(Win32.MK_LBUTTON), lParam);
                bool u2 = Win32.PostMessage(child, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                return d1 && u1 && d2 && u2;
            default:
                bool ld = Win32.PostMessage(child, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), lParam);
                Thread.Sleep(15);
                bool lu = Win32.PostMessage(child, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                return ld && lu;
        }
    }

    private static bool TryBackgroundPostText(IntPtr childHwnd, string text, bool pressEnter)
    {
        if (childHwnd == IntPtr.Zero) return false;
        foreach (char c in text)
        {
            if (c == '\r') continue;
            if (c == '\n')
            {
                if (!Win32.PostMessage(childHwnd, Win32.WM_KEYDOWN, new IntPtr(0x0D), IntPtr.Zero)) return false;
                if (!Win32.PostMessage(childHwnd, Win32.WM_KEYUP, new IntPtr(0x0D), IntPtr.Zero)) return false;
            }
            else
            {
                if (!Win32.PostMessage(childHwnd, Win32.WM_CHAR, new IntPtr(c), IntPtr.Zero)) return false;
            }
        }
        if (pressEnter)
        {
            if (!Win32.PostMessage(childHwnd, Win32.WM_KEYDOWN, new IntPtr(0x0D), IntPtr.Zero)) return false;
            if (!Win32.PostMessage(childHwnd, Win32.WM_KEYUP, new IntPtr(0x0D), IntPtr.Zero)) return false;
        }
        return true;
    }

    // --- Tier 2 Atomic Micro-Takeover Helpers ---

    private (bool ok, bool restored, string? errorCode, string? suspectedCause, string? message) ExecuteAtomicMousePulse(
        IntPtr targetHwnd, int screenX, int screenY, string button, bool keepForeground)
    {
        Win32.GetCursorPos(out var savedCursor);
        if (!EnsureForegroundFocus(targetHwnd, out string? focusCause))
        {
            return (false, false, "focus_failed", focusCause, "Failed to focus target window before click; aborted to avoid clicking wrong window.");
        }

        try
        {
            var res = SendHardwareMouseClickChecked(targetHwnd, screenX, screenY, button);
            if (!res.ok)
            {
                return (false, false, res.errorCode, res.suspectedCause, res.message);
            }
            Thread.Sleep(15);
            return (true, !keepForeground, null, null, null);
        }
        finally
        {
            if (!keepForeground)
            {
                Win32.SetCursorPos(savedCursor.X, savedCursor.Y);
            }
        }
    }

    private static InputSendOutcome SendHardwareMouseClickChecked(IntPtr targetHwnd, int screenX, int screenY, string button)
    {
        var (dx, dy) = DpiHelper.ToSendInputVirtualCoords(screenX, screenY);
        const uint moveAbs = Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK;

        uint downFlag, upFlag;
        switch (button)
        {
            case "right":
                downFlag = Win32.MOUSEEVENTF_RIGHTDOWN;
                upFlag = Win32.MOUSEEVENTF_RIGHTUP;
                break;
            case "middle":
                downFlag = Win32.MOUSEEVENTF_MIDDLEDOWN;
                upFlag = Win32.MOUSEEVENTF_MIDDLEUP;
                break;
            default:
                downFlag = Win32.MOUSEEVENTF_LEFTDOWN;
                upFlag = Win32.MOUSEEVENTF_LEFTUP;
                break;
        }

        int clicks = button == "double" ? 2 : 1;
        var moveRes = SendInputsChecked([MakeMouseInput(dx, dy, moveAbs)], targetHwnd, null);
        if (!moveRes.ok) return moveRes;
        Thread.Sleep(8);

        for (int i = 0; i < clicks; i++)
        {
            var inputs = new[]
            {
                MakeMouseInput(dx, dy, downFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK),
                MakeMouseInput(dx, dy, upFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)
            };
            var clickRes = SendInputsChecked(inputs, targetHwnd, null);
            if (!clickRes.ok)
            {
                // Release button if partial (down delivered, up missed)
                if (clickRes.errorCode == "input_partial")
                {
                    var rel = new[] { MakeMouseInput(dx, dy, upFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK) };
                    Win32.SendInput(1, rel, Marshal.SizeOf<Win32.INPUT>());
                }
                return clickRes;
            }
            if (i + 1 < clicks) Thread.Sleep(40);
        }
        return new InputSendOutcome(true);
    }

    private static Win32.INPUT MakeMouseInput(int dx, int dy, uint flags, uint mouseData = 0) => new()
    {
        type = Win32.INPUT_MOUSE,
        u = new Win32.InputUnion
        {
            mi = new Win32.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = mouseData,
                dwFlags = flags
            }
        }
    };

    private static InputSendOutcome SendUnicodeStringChunked(IntPtr targetHwnd, string text)
    {
        const int chunkChars = 128;
        var batch = new List<Win32.INPUT>(chunkChars * 2);

        for (int idx = 0; idx < text.Length; idx++)
        {
            char c = text[idx];
            if (c == '\r') continue;
            if (c == '\n')
            {
                // Use Shift+Enter? No, raw Enter key for plain multiline fields; keep standard VK_RETURN
                batch.Add(MakeKeyInput(0x0D, false));
                batch.Add(MakeKeyInput(0x0D, true));
            }
            else
            {
                batch.Add(new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.InputUnion
                    {
                        ki = new Win32.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32.KEYEVENTF_UNICODE }
                    }
                });
                batch.Add(new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.InputUnion
                    {
                        ki = new Win32.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP }
                    }
                });
            }

            if (batch.Count >= chunkChars * 2)
            {
                var res = SendInputsChecked(batch.ToArray(), targetHwnd, null);
                if (!res.ok) return res;
                batch.Clear();
                Thread.Sleep(8);
            }
        }

        if (batch.Count > 0)
        {
            return SendInputsChecked(batch.ToArray(), targetHwnd, null);
        }
        return new InputSendOutcome(true);
    }

    private static bool ClipboardHasNonTextData()
    {
        try
        {
            return StaRunner.Run(() =>
            {
                try
                {
                    return Clipboard.ContainsImage() || Clipboard.ContainsFileDropList() || Clipboard.ContainsAudio();
                }
                catch { return false; }
            });
        }
        catch { return false; }
    }

    private static InputSendOutcome PasteTextPreservingClipboard(IntPtr targetHwnd, string text)
    {
        string? previous = null;
        bool hadText = false;
        bool writeOk = false;

        StaRunner.Run(() =>
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    previous = Clipboard.GetText();
                    hadText = true;
                }
                Clipboard.SetText(text);
                writeOk = true;
            }
            catch
            {
                writeOk = false;
            }
        });

        // CRITICAL: Never send Ctrl+V if writing to clipboard failed (prevents pasting stale/wrong user clipboard!)
        if (!writeOk)
        {
            return new InputSendOutcome(false, "clipboard_write_failed", null, "Failed to write text to clipboard; cancelled Ctrl+V.");
        }

        Thread.Sleep(20);
        var pasteOutcome = SendHardwareHotkeyChecked(targetHwnd, "ctrl+v");
        Thread.Sleep(60);

        if (hadText && previous != null)
        {
            StaRunner.Run(() =>
            {
                try { Clipboard.SetText(previous); } catch { }
            });
        }

        return pasteOutcome;
    }

    private static InputSendOutcome SendHardwareHotkeyChecked(IntPtr targetHwnd, string normalized)
    {
        string[] parts = normalized.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return new InputSendOutcome(false, "invalid_key", null, $"Empty key combination '{normalized}'.");

        var vks = new List<ushort>();
        foreach (string p in parts)
        {
            if (!TryParseVirtualKey(p, out ushort vk))
                return new InputSendOutcome(false, "invalid_key", null, $"Unrecognized key token '{p}' in '{normalized}'.");
            vks.Add(vk);
        }

        var inputs = new List<Win32.INPUT>(vks.Count * 2);
        foreach (ushort vk in vks) inputs.Add(MakeKeyInput(vk, false));
        for (int i = vks.Count - 1; i >= 0; i--) inputs.Add(MakeKeyInput(vks[i], true));

        ushort[] modifiers = vks.Where(vk => vk is 0x10 or 0x11 or 0x12 or 0x5B).ToArray();
        return SendInputsChecked(inputs.ToArray(), targetHwnd, modifiers);
    }

    private static Win32.INPUT MakeKeyInput(ushort vk, bool keyUp)
    {
        uint scan = Win32.MapVirtualKey(vk, Win32.MAPVK_VK_TO_VSC);
        uint flags = keyUp ? Win32.KEYEVENTF_KEYUP : 0;
        if (vk is >= 0x21 and <= 0x2E or 0x5B or 0x5C)
        {
            flags |= Win32.KEYEVENTF_EXTENDEDKEY;
        }
        return new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            u = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT { wVk = vk, wScan = (ushort)scan, dwFlags = flags }
            }
        };
    }

    private static string NormalizeShortcut(string keys)
    {
        var tokens = keys.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant() switch
            {
                "control" or "cmdorctrl" or "cmd" => "ctrl",
                "return" => "enter",
                "esc" => "escape",
                "del" => "delete",
                "windows" or "meta" or "super" => "win",
                var x => x
            });
        return string.Join("+", tokens);
    }

    private static bool TryParseVirtualKey(string token, out ushort vk)
    {
        vk = 0;
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
            vk = c switch
            {
                '-' => 0xBD, '=' => 0xBB, '[' => 0xDB, ']' => 0xDD,
                ';' => 0xBA, '\'' => 0xDE, ',' => 0xBC, '.' => 0xBE,
                '/' => 0xBF, '\\' => 0xDC, '`' => 0xC0,
                _ => 0
            };
            return vk != 0;
        }

        vk = token.ToLowerInvariant() switch
        {
            "ctrl" => 0x11,
            "shift" => 0x10,
            "alt" => 0x12,
            "win" => 0x5B,
            "enter" => 0x0D,
            "tab" => 0x09,
            "escape" => 0x1B,
            "space" => 0x20,
            "backspace" => 0x08,
            "delete" => 0x2E,
            "insert" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
            "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
            "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            _ => 0
        };
        return vk != 0;
    }

    private static ActionResult FailInput(string action, IntPtr hwnd, string code, string? cause, string msg, long ms) => new()
    {
        Success = false,
        Action = action,
        Delivery = "error",
        ErrorCode = code,
        SuspectedCause = cause,
        TargetHwndHex = FormatHwndOrNull(hwnd),
        Message = msg,
        ElapsedMs = ms
    };

    private static string? FormatHwndOrNull(IntPtr hWnd) => hWnd == IntPtr.Zero ? null : WindowManager.FormatHwnd(hWnd);
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
