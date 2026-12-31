using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using WinPilot.Core.Ipc;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

/// <summary>
/// Dual-cursor independent Windows input engine:
/// - Tier 1 (Background Independent): UIA Patterns + Child-HWND PostMessage without moving user's physical cursor or stealing focus.
/// - Tier 2 (Atomic Micro-Takeover): Saves physical cursor, executes hardware SendInput, and restores physical cursor immediately.
/// Always drives the HUD Virtual AI Cursor so AI pointer stays visually independent from the user's pointer.
/// </summary>
public sealed class InputEngine
{
    private readonly WindowManager _windows;
    private readonly HudClient _hud;

    private static readonly HashSet<string> BlockedSystemShortcuts = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+f4", "win+l", "ctrl+alt+del", "ctrl+alt+delete", "win+r"
    };

    // Apps whose Chromium/DirectX/custom compositors typically ignore background PostMessage clicks/typing
    private static readonly HashSet<string> NeedsForegroundForRawClicks = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "code", "electron", "wechat", "weixin", "qq",
        "discord", "slack", "feishu", "lark", "dingtalk", "lceda-pro", "cursor", "obsidian", "notion"
    };

    /// <summary>
    /// Detects Chromium/Electron/CEF/WebView2, Qt, UWP/WinUI, Firefox, and GPU/Game windows whose
    /// raw mouse/keyboard handlers frequently swallow synthetic background PostMessage calls.
    /// (UIA semantic patterns still execute in pure background Tier 1A first.)
    /// </summary>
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

    public InputEngine(WindowManager windows, HudClient hud)
    {
        _windows = windows;
        _hud = hud;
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

        // Single non-blocking async HUD packet (updates status + virtual cursor + click ripple together!)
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
                    TargetScreenX = screenX,
                    TargetScreenY = screenY,
                    HighlightRectScreen = highlightRect,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
        }

        // Tier 1B: Direct background Child-HWND PostMessage (zero physical cursor movement, zero focus steal!)
        // Electron/Chromium (Chrome_WidgetWin_*), Qt5/Qt6, UWP, and WebView2 frequently swallow raw PostMessage clicks,
        // so in 'auto' mode let them go straight to Tier 2 atomic micro-takeover (~40ms, restores cursor immediately)
        // instead of returning a silent false-positive that wastes AI retry turns!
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
                    Message = "Sent click directly to background window handle without moving your mouse.",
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
                TargetScreenX = screenX,
                TargetScreenY = screenY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 2: Atomic Micro-Takeover (save user cursor -> brief hardware SendInput -> instant restore user cursor)
        bool restored = ExecuteAtomicMousePulse(targetHwnd, screenX, screenY, btn, forceFg);
        return new ActionResult
        {
            Success = true,
            Action = "click",
            Delivery = restored ? "foreground_micro_takeover" : "foreground_direct",
            Message = restored
                ? "Executed atomic click and immediately restored your physical cursor."
                : "Executed foreground hardware click.",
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
                    HighlightRectScreen = targetRect,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
        }

        // Tier 1B: Background WM_CHAR directly to child HWND (works great for Notepad, Win32, WinForms;
        // skipped in 'auto' mode for Chrome_WidgetWin_*/Qt/UWP where WM_CHAR is silently dropped)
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
                    Message = "Typed Unicode text directly to background control via WM_CHAR.",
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
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 2: Foreground Unicode-safe typing (bypasses Chinese/English IME state cleanly!)
        Win32.GetCursorPos(out var savedCursor);
        if (targetHwnd != IntPtr.Zero)
        {
            _windows.FocusWindow(targetHwnd);
            Thread.Sleep(25);
        }

        if (targetRect.HasValue && !targetRect.Value.IsEmpty)
        {
            SendHardwareMouseClick(targetRect.Value.CenterX, targetRect.Value.CenterY, "left");
            Thread.Sleep(30);
        }

        if (clearFirst)
        {
            SendHardwareHotkey("ctrl+a");
            Thread.Sleep(20);
            SendHardwareHotkey("backspace");
            Thread.Sleep(20);
        }

        // Use clipboard-preserving paste for multi-line or long text; KEYEVENTF_UNICODE for short strings
        if (text.Length > 32 || text.Contains('\n') || text.Contains('\r'))
        {
            PasteTextPreservingClipboard(text);
        }
        else
        {
            SendUnicodeString(text);
        }

        if (pressEnter)
        {
            Thread.Sleep(25);
            SendHardwareHotkey("enter");
        }

        if (!forceFg)
        {
            Win32.SetCursorPos(savedCursor.X, savedCursor.Y);
        }

        return new ActionResult
        {
            Success = true,
            Action = "type",
            Delivery = forceFg ? "foreground_direct" : "foreground_micro_takeover",
            Message = "Injected Unicode text cleanly (IME-safe) and restored cursor.",
            HighlightRectScreen = targetRect,
            ElapsedMs = sw.ElapsedMilliseconds
        };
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
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        bool strictBg = backgroundOnlyLock || string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase);
        var mon = targetHwnd != IntPtr.Zero ? DpiHelper.GetMonitorForWindow(targetHwnd) : DpiHelper.GetMonitorForPoint(0, 0);
        _hud.NotifyAction(WinPilotStrings.Current.FormatHotkey(keys), strictBg ? "background" : mode, mon.Bounds, mon.DpiScale);

        // Single non-modifier key in background mode -> PostMessage WM_KEYDOWN/WM_KEYUP
        if (strictBg)
        {
            if (targetHwnd != IntPtr.Zero && !normalized.Contains('+') && TryParseVirtualKey(normalized, out ushort vk))
            {
                Win32.PostMessage(targetHwnd, Win32.WM_KEYDOWN, new IntPtr(vk), IntPtr.Zero);
                Win32.PostMessage(targetHwnd, Win32.WM_KEYUP, new IntPtr(vk), IntPtr.Zero);
                return new ActionResult
                {
                    Success = true,
                    Action = "hotkey",
                    Delivery = "background_postmessage",
                    Message = $"Posted key '{keys}' to background window.",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            return new ActionResult
            {
                Success = false,
                Action = "hotkey",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                Message = $"Modifier chord '{keys}' requires foreground focus, but background-only lock is active.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        if (targetHwnd != IntPtr.Zero)
        {
            _windows.FocusWindow(targetHwnd);
            Thread.Sleep(25);
        }

        bool ok = SendHardwareHotkey(normalized);
        return new ActionResult
        {
            Success = ok,
            Action = "hotkey",
            Delivery = "foreground_direct",
            ErrorCode = ok ? null : "invalid_key",
            Message = ok ? $"Pressed '{keys}'." : $"Unrecognized key combination '{keys}'.",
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
                TargetScreenX = screenX,
                TargetScreenY = screenY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 1B: Direct background WM_MOUSEWHEEL / WM_MOUSEHWHEEL to child HWND!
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
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // Tier 2: Atomic save-and-restore hardware scroll
        Win32.GetCursorPos(out var saved);
        var (dx, dy) = DpiHelper.ToSendInputVirtualCoords(screenX, screenY);
        bool isHoriz = dir is "left" or "right";
        int wheelDelta = (dir is "up" or "right" ? 120 : -120) * steps;

        var inputs = new[]
        {
            MakeMouseInput(dx, dy, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK),
            MakeMouseInput(0, 0, isHoriz ? Win32.MOUSEEVENTF_HWHEEL : Win32.MOUSEEVENTF_WHEEL, unchecked((uint)wheelDelta))
        };
        Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
        Thread.Sleep(15);
        Win32.SetCursorPos(saved.X, saved.Y);

        return new ActionResult
        {
            Success = true,
            Action = "scroll",
            Delivery = "foreground_micro_takeover",
            Message = $"Scrolled {dir} and restored physical cursor.",
            TargetScreenX = screenX,
            TargetScreenY = screenY,
            ElapsedMs = sw.ElapsedMilliseconds
        };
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
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        var mon = DpiHelper.GetMonitorForPoint(fromX, fromY);
        _hud.NotifyCursorVisual(WinPilotStrings.Current.FormatDrag(fromX, fromY, toX, toY), mode, fromX, fromY, null, mon.Bounds, mon.DpiScale);

        Win32.GetCursorPos(out var saved);
        if (targetHwnd != IntPtr.Zero)
        {
            _windows.FocusWindow(targetHwnd);
            Thread.Sleep(30);
        }

        var (fx, fy) = DpiHelper.ToSendInputVirtualCoords(fromX, fromY);
        SendSingleMouse(fx, fy, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK);
        Thread.Sleep(15);
        SendSingleMouse(fx, fy, Win32.MOUSEEVENTF_LEFTDOWN | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK);

        const int steps = 12;
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            int ix = (int)Math.Round(fromX + (toX - fromX) * t);
            int iy = (int)Math.Round(fromY + (toY - fromY) * t);
            var (mx, my) = DpiHelper.ToSendInputVirtualCoords(ix, iy);
            SendSingleMouse(mx, my, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK);
            if (i % 3 == 0) _hud.AnimateVirtualCursor(ix, iy);
            Thread.Sleep(12);
        }

        var (tx, ty) = DpiHelper.ToSendInputVirtualCoords(toX, toY);
        SendSingleMouse(tx, ty, Win32.MOUSEEVENTF_LEFTUP | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK);
        _hud.AnimateVirtualCursor(toX, toY);
        Thread.Sleep(15);
        Win32.SetCursorPos(saved.X, saved.Y);

        return new ActionResult
        {
            Success = true,
            Action = "drag",
            Delivery = "foreground_micro_takeover",
            Message = $"Dragged from ({fromX},{fromY}) to ({toX},{toY}) and restored physical cursor.",
            TargetScreenX = toX,
            TargetScreenY = toY,
            ElapsedMs = sw.ElapsedMilliseconds
        };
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
        catch
        {
            // Fall through to lower tier
        }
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
        catch
        {
            // Fall through
        }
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
        catch
        {
            // Fall through
        }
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
                Win32.PostMessage(child, Win32.WM_RBUTTONDOWN, new IntPtr(Win32.MK_RBUTTON), lParam);
                Thread.Sleep(15);
                Win32.PostMessage(child, Win32.WM_RBUTTONUP, IntPtr.Zero, lParam);
                return true;
            case "middle":
                Win32.PostMessage(child, Win32.WM_MBUTTONDOWN, new IntPtr(Win32.MK_MBUTTON), lParam);
                Thread.Sleep(15);
                Win32.PostMessage(child, Win32.WM_MBUTTONUP, IntPtr.Zero, lParam);
                return true;
            case "double":
                Win32.PostMessage(child, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), lParam);
                Win32.PostMessage(child, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                Thread.Sleep(20);
                Win32.PostMessage(child, Win32.WM_LBUTTONDBLCLK, new IntPtr(Win32.MK_LBUTTON), lParam);
                Win32.PostMessage(child, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                return true;
            default:
                Win32.PostMessage(child, Win32.WM_LBUTTONDOWN, new IntPtr(Win32.MK_LBUTTON), lParam);
                Thread.Sleep(15);
                Win32.PostMessage(child, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
                return true;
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
                Win32.PostMessage(childHwnd, Win32.WM_KEYDOWN, new IntPtr(0x0D), IntPtr.Zero);
                Win32.PostMessage(childHwnd, Win32.WM_KEYUP, new IntPtr(0x0D), IntPtr.Zero);
            }
            else
            {
                Win32.PostMessage(childHwnd, Win32.WM_CHAR, new IntPtr(c), IntPtr.Zero);
            }
        }
        if (pressEnter)
        {
            Win32.PostMessage(childHwnd, Win32.WM_KEYDOWN, new IntPtr(0x0D), IntPtr.Zero);
            Win32.PostMessage(childHwnd, Win32.WM_KEYUP, new IntPtr(0x0D), IntPtr.Zero);
        }
        return true;
    }

    // --- Tier 2 Atomic Micro-Takeover Helpers ---

    private bool ExecuteAtomicMousePulse(IntPtr targetHwnd, int screenX, int screenY, string button, bool keepForeground)
    {
        Win32.GetCursorPos(out var savedCursor);
        if (targetHwnd != IntPtr.Zero)
        {
            _windows.FocusWindow(targetHwnd);
            Thread.Sleep(25);
        }

        SendHardwareMouseClick(screenX, screenY, button);
        Thread.Sleep(15);

        if (!keepForeground)
        {
            Win32.SetCursorPos(savedCursor.X, savedCursor.Y);
            return true;
        }
        return false;
    }

    private static void SendHardwareMouseClick(int screenX, int screenY, string button)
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
        SendSingleMouse(dx, dy, moveAbs);
        Thread.Sleep(8);

        for (int i = 0; i < clicks; i++)
        {
            var inputs = new[]
            {
                MakeMouseInput(dx, dy, downFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK),
                MakeMouseInput(dx, dy, upFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)
            };
            Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
            if (i + 1 < clicks) Thread.Sleep(40);
        }
    }

    private static void SendSingleMouse(int dx, int dy, uint flags, uint mouseData = 0)
    {
        var inputs = new[] { MakeMouseInput(dx, dy, flags, mouseData) };
        Win32.SendInput(1, inputs, Marshal.SizeOf<Win32.INPUT>());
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

    private static void SendUnicodeString(string text)
    {
        var list = new List<Win32.INPUT>(text.Length * 2);
        foreach (char c in text)
        {
            if (c == '\r') continue;
            if (c == '\n')
            {
                list.Add(MakeKeyInput(0x0D, false));
                list.Add(MakeKeyInput(0x0D, true));
                continue;
            }
            list.Add(new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                u = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32.KEYEVENTF_UNICODE }
                }
            });
            list.Add(new Win32.INPUT
            {
                type = Win32.INPUT_KEYBOARD,
                u = new Win32.InputUnion
                {
                    ki = new Win32.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP }
                }
            });
        }
        if (list.Count > 0)
        {
            Win32.SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<Win32.INPUT>());
        }
    }

    private static void PasteTextPreservingClipboard(string text)
    {
        string? previous = null;
        bool hadText = false;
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
            }
            catch { }
        });

        Thread.Sleep(20);
        SendHardwareHotkey("ctrl+v");
        Thread.Sleep(60);

        if (hadText && previous != null)
        {
            StaRunner.Run(() =>
            {
                try { Clipboard.SetText(previous); } catch { }
            });
        }
    }

    private static bool SendHardwareHotkey(string normalized)
    {
        string[] parts = normalized.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        var vks = new List<ushort>();
        foreach (string p in parts)
        {
            if (!TryParseVirtualKey(p, out ushort vk)) return false;
            vks.Add(vk);
        }

        var inputs = new List<Win32.INPUT>(vks.Count * 2);
        foreach (ushort vk in vks) inputs.Add(MakeKeyInput(vk, false));
        for (int i = vks.Count - 1; i >= 0; i--) inputs.Add(MakeKeyInput(vks[i], true));

        Win32.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Win32.INPUT>());
        return true;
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

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
