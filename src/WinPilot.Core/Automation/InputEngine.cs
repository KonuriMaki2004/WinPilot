using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

/// <summary>
/// Dual-cursor independent Windows input engine (v0.3.0):
/// - Tier 1 (Background Independent): UIA Patterns (with staged ValuePattern readback verification &
///   capability cache) + Child-HWND PostMessage without moving user's physical cursor or stealing focus.
/// - Tier 2 (Atomic Micro-Takeover): Delegates to authoritative WinPilotBroker when connected (ensuring
///   serialized multi-agent execution, lease-epoch checks, and single hook ownership), enforces exact
///   owner-chain focus verification (A06), tags all SendInput events with Broker InputTag, checks
///   UserInputEpoch between move->down and every Unicode chunk (A04/A05), protects chat drafts from
///   accidental Enter submits via Shift+Enter (A03), and restores cursor via tagged SendInput ONLY when
///   user has not intervened.
/// </summary>
public sealed class InputEngine : IInputBackend
{
    private readonly IWindowBackend _windows;
    private readonly IHudBackend _hud;
    private readonly IInputOwnershipSource? _ownership;
    private readonly bool _isBrokerExecutor;

    private static readonly HashSet<string> BlockedSystemShortcuts = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+f4", "win+l", "ctrl+alt+del", "ctrl+alt+delete", "win+r"
    };

    private static readonly HashSet<string> NeedsForegroundForRawClicks = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "code", "electron", "wechat", "weixin", "qq",
        "discord", "slack", "feishu", "lark", "dingtalk", "lceda-pro", "cursor", "obsidian", "notion",
        "chatgpt", "codex", "antigravity"
    };

    public InputEngine(
        IWindowBackend windows,
        IHudBackend hud,
        IInputOwnershipSource? ownership = null,
        bool isBrokerExecutor = false)
    {
        _windows = windows;
        _hud = hud;
        _ownership = ownership;
        _isBrokerExecutor = isBrokerExecutor;
    }

    public IntPtr CurrentInputTag => _ownership?.InputTag ?? IntPtr.Zero;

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
        string? label = null,
        ForegroundExecutionContext? fgCtx = null)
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

        // Tier 2: Delegate foreground click through authoritative Broker when connected
        if (!_isBrokerExecutor && TryDispatchForegroundViaBroker(
            targetHwnd,
            "click",
            fgCtx,
            req =>
            {
                req.X = screenX;
                req.Y = screenY;
                req.Button = btn;
                req.HighlightRect = highlightRect;
                req.Mode = mode;
                req.Label = label;
            },
            out var brokerClickRes))
        {
            return brokerClickRes;
        }

        // Tier 2 local execution (Broker in-process executor or headless/offline mode)
        return ExecuteForegroundClick(targetHwnd, screenX, screenY, btn, forceFg, highlightRect, fgCtx, sw);
    }

    public ActionResult ExecuteForegroundClick(
        IntPtr targetHwnd,
        int screenX,
        int screenY,
        string button,
        bool forceFg,
        RectBox? highlightRect,
        ForegroundExecutionContext? fgCtx,
        Stopwatch? existingSw = null)
    {
        var sw = existingSw ?? Stopwatch.StartNew();
        string btn = (button ?? "left").ToLowerInvariant();
        bool abortOnUser = fgCtx?.AbortOnUserInput ?? true;
        bool restoreCursor = (fgCtx?.RestoreCursor ?? true) && !forceFg;
        long? baselineEpoch = ResolveBaselineEpoch(fgCtx?.BaselineUserInputEpoch, abortOnUser);
        var abortCheck = fgCtx?.MidActionAbortCheck;

        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) is string preAbort)
            return AbortedActionResult("click", preAbort, targetHwnd, screenX, screenY, sw.ElapsedMilliseconds);

        Win32.GetCursorPos(out var savedCursor);
        if (!EnsureForegroundFocus(targetHwnd, fgCtx?.SkipFocusIfAlreadyTarget ?? false, out string? focusCause))
        {
            return new ActionResult
            {
                Success = false,
                Action = "click",
                Delivery = "error",
                ErrorCode = "focus_failed",
                SuspectedCause = focusCause,
                Message = "Failed to focus exact target window before click; aborted to avoid clicking wrong window.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                TargetScreenX = screenX,
                TargetScreenY = screenY,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string postFocusAbort)
            return AbortedActionResult("click", postFocusAbort, targetHwnd, screenX, screenY, sw.ElapsedMilliseconds);

        bool cursorRestored = false;
        bool aborted = false;
        try
        {
            var res = SendHardwareMouseClickChecked(targetHwnd, screenX, screenY, btn, baselineEpoch, abortOnUser, abortCheck);
            if (!res.ok)
            {
                if (IsRevocationOrInterruptCode(res.errorCode))
                {
                    aborted = true;
                    return AbortedActionResult("click", res.errorCode!, targetHwnd, screenX, screenY, sw.ElapsedMilliseconds);
                }

                return new ActionResult
                {
                    Success = false,
                    Action = "click",
                    Delivery = "error",
                    ErrorCode = res.errorCode,
                    SuspectedCause = res.suspectedCause,
                    Message = res.message ?? "Atomic mouse click failed.",
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    TargetScreenX = screenX,
                    TargetScreenY = screenY,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            Thread.Sleep(15);
        }
        finally
        {
            if (restoreCursor && !aborted && GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) == null)
            {
                cursorRestored = RestoreCursorTagged(savedCursor.X, savedCursor.Y, targetHwnd);
            }
        }

        return new ActionResult
        {
            Success = true,
            Action = "click",
            Delivery = cursorRestored ? "foreground_micro_takeover" : "foreground_direct",
            CursorRestored = cursorRestored,
            Message = cursorRestored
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
        bool backgroundOnlyLock = false,
        TypeInputOptions? typeOptions = null)
    {
        var sw = Stopwatch.StartNew();
        bool effectiveClear = typeOptions?.ClearFirst ?? clearFirst;
        bool effectivePressEnter = typeOptions?.PressEnter ?? pressEnter;
        string effectiveMode = typeOptions?.Mode ?? mode;
        bool effectiveBgLock = typeOptions?.BackgroundOnlyLock ?? backgroundOnlyLock;
        string textMode = effectiveClear
            ? "replace"
            : (string.IsNullOrWhiteSpace(typeOptions?.TextMode) ? "insert" : typeOptions!.TextMode);
        string newlinePolicy = typeOptions?.NewlinePolicy ?? "preserve";
        bool allowSubmit = typeOptions?.AllowSubmit ?? false;
        bool abortOnUser = typeOptions?.AbortOnUserInput ?? true;
        bool strictBg = effectiveBgLock || string.Equals(effectiveMode, "background", StringComparison.OrdinalIgnoreCase);
        bool forceFg = !effectiveBgLock && string.Equals(effectiveMode, "foreground", StringComparison.OrdinalIgnoreCase);

        string procName = targetHwnd != IntPtr.Zero ? (_windows.BuildWindowInfo(targetHwnd)?.ProcessName ?? "") : "";
        string winClass = targetHwnd != IntPtr.Zero ? Win32.GetWindowClass(targetHwnd) : "";

        // Plan safe multiline delivery upfront (A03: never accidentally submit chat drafts!)
        var mlPlan = TypeVerification.PlanMultilineStrategy(
            text, procName, winClass, newlinePolicy, effectivePressEnter, allowSubmit, strictBg);
        if (mlPlan.Strategy == MultilineDeliveryStrategy.Unsupported)
        {
            return new ActionResult
            {
                Success = false,
                Action = "type",
                Delivery = "blocked",
                ErrorCode = mlPlan.ErrorCode ?? "multiline_input_unsupported",
                Retryable = false,
                Message = mlPlan.Message ?? "Multiline input could trigger unintended submission.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        var mon = targetHwnd != IntPtr.Zero ? DpiHelper.GetMonitorForWindow(targetHwnd) : DpiHelper.GetMonitorForPoint(0, 0);
        if (targetRect.HasValue && !targetRect.Value.IsEmpty)
        {
            _hud.NotifyCursorVisual(
                WinPilotStrings.Current.FormatTypeText(Truncate(text, 20)),
                strictBg ? "background" : effectiveMode,
                targetRect.Value.CenterX,
                targetRect.Value.CenterY,
                targetRect,
                mon.Bounds,
                mon.DpiScale);
        }
        else
        {
            _hud.NotifyAction(WinPilotStrings.Current.FormatTypeText(Truncate(text, 20)), strictBg ? "background" : effectiveMode, mon.Bounds, mon.DpiScale);
        }

        // Tier 1A: Pure background UIA ValuePattern with staged readback verification (A01, A02) + capability cache
        string? controlCapKey = null;
        if (uiaElement != null)
        {
            try
            {
                string ct = uiaElement.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                string aid = uiaElement.Current.AutomationId ?? "";
                controlCapKey = TypeVerification.BuildControlCapabilityKey(procName, winClass, ct, aid);
            }
            catch { }
        }

        bool skipUnreliableUiaValue = !strictBg && TypeVerification.IsKnownValuePatternUnreliable(controlCapKey, winClass);

        if (!forceFg && uiaElement != null && !effectivePressEnter && !skipUnreliableUiaValue)
        {
            string uiaWriteMode = effectiveClear ? "replace" : (textMode == "replace" ? "replace" : "append");
            if (TryUiaSetValueWithBefore(uiaElement, text, uiaWriteMode == "replace", out string? beforeVal, out ValuePattern? vp))
            {
                if (vp != null)
                {
                    // Staged readback at 15ms, 45ms, 100ms (A01: avoids double-typing on slow React/Electron commit!)
                    var probe = TypeVerification.ProbeUiaValueStaged(
                        () => vp.Current.Value,
                        beforeVal,
                        text,
                        uiaWriteMode);

                    if (probe.Verdict == ValueReadbackVerdict.Matched)
                    {
                        return new ActionResult
                        {
                            Success = true,
                            Action = "type",
                            Delivery = "background_uia:ValuePattern",
                            Message = "Set field text via UIA ValuePattern and verified readback.",
                            TargetHwndHex = FormatHwndOrNull(targetHwnd),
                            HighlightRectScreen = targetRect,
                            Verification = new VerificationResult
                            {
                                Status = "verified",
                                Method = "uia_readback_staged",
                                Detail = $"Matched after {probe.ProbesRun} probe(s) ({probe.TotalWaitMs}ms).",
                                ElapsedMs = probe.TotalWaitMs
                            },
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }

                    if (probe.Verdict == ValueReadbackVerdict.PartiallyChanged || probe.Verdict == ValueReadbackVerdict.Unreadable)
                    {
                        // Do NOT blind-fallback when value changed partially or became unreadable (prevents duplicate text!)
                        return new ActionResult
                        {
                            Success = true,
                            Action = "type",
                            Delivery = "background_uia:ValuePattern",
                            Message = "UIA ValuePattern wrote text, but readback was partial/unreadable; skipped fallback to prevent duplicate input.",
                            TargetHwndHex = FormatHwndOrNull(targetHwnd),
                            HighlightRectScreen = targetRect,
                            Verification = new VerificationResult
                            {
                                Status = "unknown",
                                Method = "uia_readback_staged",
                                Detail = $"Verdict={probe.Verdict} after {probe.ProbesRun} probe(s).",
                                ElapsedMs = probe.TotalWaitMs
                            },
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }

                    // Confirmed Unchanged after 100ms -> control silently rejected ValuePattern!
                    TypeVerification.RecordValuePatternRejected(controlCapKey);
                    if (strictBg)
                    {
                        return new ActionResult
                        {
                            Success = false,
                            Action = "type",
                            Delivery = "blocked",
                            ErrorCode = "uia_value_rejected",
                            Retryable = false,
                            Message = "Target control silently ignored UIA ValuePattern.SetValue (value unchanged after staged readback) and background-only lock is active.",
                            TargetHwndHex = FormatHwndOrNull(targetHwnd),
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }
                    // Otherwise (auto mode): cleanly fall through to Tier 2 Unicode typing in this same call!
                }
            }
        }

        // Tier 1B: Background WM_CHAR directly to classic Win32 child HWND
        if (!forceFg && targetHwnd != IntPtr.Zero && !effectiveClear &&
            mlPlan.Strategy != MultilineDeliveryStrategy.ShiftEnter &&
            (strictBg || !IsUnreliableForBackgroundPost(procName, winClass)))
        {
            IntPtr child = targetRect.HasValue && !targetRect.Value.IsEmpty
                ? Win32.FindDeepestChildAtScreenPoint(targetHwnd, targetRect.Value.CenterX, targetRect.Value.CenterY)
                : targetHwnd;

            if (TryBackgroundPostText(child, text, effectivePressEnter))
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

        // Tier 2: Foreground Unicode-safe typing with revocable authority checks (P0-1) + safe Shift+Enter newlines (A03)
        var fgCtx = new ForegroundExecutionContext(
            BaselineUserInputEpoch: typeOptions?.BaselineUserInputEpoch,
            AbortOnUserInput: abortOnUser,
            RestoreCursor: typeOptions?.RestoreCursor ?? !forceFg,
            BrokerToken: typeOptions?.BrokerToken,
            MidActionAbortCheck: typeOptions?.MidActionAbortCheck);

        int brokerTypeTimeout = Math.Clamp(10000 + text.Length * 18, 10000, 45000);
        if (!_isBrokerExecutor && TryDispatchForegroundViaBroker(
            targetHwnd,
            "type",
            fgCtx,
            req =>
            {
                req.Text = text;
                req.HighlightRect = targetRect;
                req.ClearFirst = effectiveClear;
                req.PressEnter = effectivePressEnter;
                req.TextMode = textMode;
                req.NewlinePolicy = newlinePolicy;
                req.AllowSubmit = allowSubmit;
                req.Mode = effectiveMode;
            },
            out var brokerTypeRes,
            timeoutMs: brokerTypeTimeout))
        {
            return brokerTypeRes;
        }

        return ExecuteForegroundType(
            targetHwnd, text, targetRect, effectiveClear, effectivePressEnter,
            mlPlan.Strategy == MultilineDeliveryStrategy.ShiftEnter,
            forceFg, fgCtx, sw);
    }

    public ActionResult ExecuteForegroundType(
        IntPtr targetHwnd,
        string text,
        RectBox? targetRect,
        bool clearFirst,
        bool pressEnter,
        bool useShiftEnterForNewlines,
        bool forceFg,
        ForegroundExecutionContext? fgCtx,
        Stopwatch? existingSw = null)
    {
        var sw = existingSw ?? Stopwatch.StartNew();
        bool abortOnUser = fgCtx?.AbortOnUserInput ?? true;
        bool restoreCursor = (fgCtx?.RestoreCursor ?? true) && !forceFg;
        long? baselineEpoch = ResolveBaselineEpoch(fgCtx?.BaselineUserInputEpoch, abortOnUser);
        var abortCheck = fgCtx?.MidActionAbortCheck;

        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) is string preAbort)
            return AbortedActionResult("type", preAbort, targetHwnd, null, null, sw.ElapsedMilliseconds);

        Win32.GetCursorPos(out var savedCursor);
        if (!EnsureForegroundFocus(targetHwnd, fgCtx?.SkipFocusIfAlreadyTarget ?? false, out string? focusCause))
        {
            return new ActionResult
            {
                Success = false,
                Action = "type",
                Delivery = "error",
                ErrorCode = "focus_failed",
                SuspectedCause = focusCause,
                Message = "Failed to focus exact target window before typing; aborted to prevent injecting text into another window.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string postFocusAbort)
            return AbortedActionResult("type", postFocusAbort, targetHwnd, null, null, sw.ElapsedMilliseconds);

        bool aborted = false;
        bool cursorRestored = false;
        try
        {
            if (targetRect.HasValue && !targetRect.Value.IsEmpty)
            {
                var clickRes = SendHardwareMouseClickChecked(targetHwnd, targetRect.Value.CenterX, targetRect.Value.CenterY, "left", baselineEpoch, abortOnUser, abortCheck);
                if (!clickRes.ok)
                {
                    if (IsRevocationOrInterruptCode(clickRes.errorCode))
                    {
                        aborted = true;
                        return AbortedActionResult("type", clickRes.errorCode!, targetHwnd, targetRect.Value.CenterX, targetRect.Value.CenterY, sw.ElapsedMilliseconds);
                    }
                    return FailInput("type", targetHwnd, clickRes.errorCode!, clickRes.suspectedCause, clickRes.message!, sw.ElapsedMilliseconds);
                }
                Thread.Sleep(30);
            }

            if (clearFirst)
            {
                if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string caAbort)
                {
                    aborted = true;
                    return AbortedActionResult("type", caAbort, targetHwnd, null, null, sw.ElapsedMilliseconds);
                }
                var selAll = SendHardwareHotkeyChecked(targetHwnd, "ctrl+a");
                if (!selAll.ok) return FailInput("type", targetHwnd, selAll.errorCode!, selAll.suspectedCause, selAll.message!, sw.ElapsedMilliseconds);
                Thread.Sleep(20);
                if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string bsAbort)
                {
                    aborted = true;
                    return AbortedActionResult("type", bsAbort, targetHwnd, null, null, sw.ElapsedMilliseconds);
                }
                var bs = SendHardwareHotkeyChecked(targetHwnd, "backspace");
                if (!bs.ok) return FailInput("type", targetHwnd, bs.errorCode!, bs.suspectedCause, bs.message!, sw.ElapsedMilliseconds);
                Thread.Sleep(20);
            }

            // Prefer clipboard-free chunked KEYEVENTF_UNICODE up to 512 chars or whenever clipboard has non-text data (images/files)
            bool preferClipboard = text.Length > 512 && !ClipboardHasNonTextData();
            InputSendOutcome typeOutcome;
            if (preferClipboard)
            {
                if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string clipAbort)
                {
                    aborted = true;
                    return AbortedActionResult("type", clipAbort, targetHwnd, null, null, sw.ElapsedMilliseconds);
                }
                typeOutcome = PasteTextPreservingClipboard(targetHwnd, text, () => GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true));
                if (!typeOutcome.ok && typeOutcome.errorCode == "clipboard_write_failed")
                {
                    typeOutcome = SendUnicodeStringChunked(targetHwnd, text, useShiftEnterForNewlines, baselineEpoch, abortOnUser, abortCheck);
                }
            }
            else
            {
                typeOutcome = SendUnicodeStringChunked(targetHwnd, text, useShiftEnterForNewlines, baselineEpoch, abortOnUser, abortCheck);
            }

            if (!typeOutcome.ok)
            {
                if (IsRevocationOrInterruptCode(typeOutcome.errorCode))
                {
                    aborted = true;
                    return AbortedActionResult("type", typeOutcome.errorCode!, targetHwnd, null, null, sw.ElapsedMilliseconds);
                }
                return FailInput("type", targetHwnd, typeOutcome.errorCode!, typeOutcome.suspectedCause, typeOutcome.message!, sw.ElapsedMilliseconds);
            }

            if (pressEnter)
            {
                Thread.Sleep(25);
                if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string entAbort)
                {
                    aborted = true;
                    return AbortedActionResult("type", entAbort, targetHwnd, null, null, sw.ElapsedMilliseconds);
                }
                var enterRes = SendHardwareHotkeyChecked(targetHwnd, "enter");
                if (!enterRes.ok)
                    return FailInput("type", targetHwnd, enterRes.errorCode!, enterRes.suspectedCause, enterRes.message!, sw.ElapsedMilliseconds);
            }

            return new ActionResult
            {
                Success = true,
                Action = "type",
                Delivery = forceFg ? "foreground_unicode" : "foreground_micro_takeover",
                Message = "Injected Unicode text cleanly (IME-safe) and verified delivery.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                HighlightRectScreen = targetRect,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            if (restoreCursor && !aborted && GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) == null)
            {
                cursorRestored = RestoreCursorTagged(savedCursor.X, savedCursor.Y, targetHwnd);
            }
            _ = cursorRestored;
        }
    }

    public ActionResult Hotkey(
        IntPtr targetHwnd,
        string keys,
        string mode = "auto",
        bool backgroundOnlyLock = false,
        bool allowSystemShortcut = false,
        ForegroundExecutionContext? fgCtx = null)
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

        if (!_isBrokerExecutor && TryDispatchForegroundViaBroker(
            targetHwnd,
            "hotkey",
            fgCtx,
            req =>
            {
                req.Keys = keys;
                req.Mode = mode;
                req.AllowSystemShortcut = allowSystemShortcut;
            },
            out var brokerHotkeyRes))
        {
            return brokerHotkeyRes;
        }

        bool abortOnUser = fgCtx?.AbortOnUserInput ?? true;
        long? baselineEpoch = ResolveBaselineEpoch(fgCtx?.BaselineUserInputEpoch, abortOnUser);
        var abortCheck = fgCtx?.MidActionAbortCheck;
        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) is string hkPre)
            return AbortedActionResult("hotkey", hkPre, targetHwnd, null, null, sw.ElapsedMilliseconds);

        if (!EnsureForegroundFocus(targetHwnd, fgCtx?.SkipFocusIfAlreadyTarget ?? false, out string? focusCause))
        {
            return new ActionResult
            {
                Success = false,
                Action = "hotkey",
                Delivery = "error",
                ErrorCode = "focus_failed",
                SuspectedCause = focusCause,
                Message = $"Failed to focus exact target window before sending '{keys}'; aborted to prevent sending shortcut to wrong window.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string hkPost)
            return AbortedActionResult("hotkey", hkPost, targetHwnd, null, null, sw.ElapsedMilliseconds);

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
        bool backgroundOnlyLock = false,
        ForegroundExecutionContext? fgCtx = null)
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

        if (!_isBrokerExecutor && TryDispatchForegroundViaBroker(
            targetHwnd,
            "scroll",
            fgCtx,
            req =>
            {
                req.X = screenX;
                req.Y = screenY;
                req.Direction = dir;
                req.Amount = steps;
                req.Mode = mode;
            },
            out var brokerScrollRes))
        {
            return brokerScrollRes;
        }

        // Tier 2: Atomic save-and-restore hardware scroll with revocable authority check
        bool abortOnUser = fgCtx?.AbortOnUserInput ?? true;
        bool restoreCursor = fgCtx?.RestoreCursor ?? true;
        long? baselineEpoch = ResolveBaselineEpoch(fgCtx?.BaselineUserInputEpoch, abortOnUser);
        var abortCheck = fgCtx?.MidActionAbortCheck;
        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) is string scPre)
            return AbortedActionResult("scroll", scPre, targetHwnd, screenX, screenY, sw.ElapsedMilliseconds);

        Win32.GetCursorPos(out var saved);
        bool cursorRestored = false;
        bool aborted = false;
        try
        {
            var (dx, dy) = DpiHelper.ToSendInputVirtualCoords(screenX, screenY);
            bool isHoriz = dir is "left" or "right";
            int wheelDelta = (dir is "up" or "right" ? 120 : -120) * steps;

            var moveOutcome = SendInputsChecked([MakeMouseInput(dx, dy, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)], targetHwnd, null);
            if (!moveOutcome.ok) return FailInput("scroll", targetHwnd, moveOutcome.errorCode!, moveOutcome.suspectedCause, moveOutcome.message!, sw.ElapsedMilliseconds);

            if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) is string scMid)
            {
                aborted = true;
                return AbortedActionResult("scroll", scMid, targetHwnd, screenX, screenY, sw.ElapsedMilliseconds);
            }

            var wheelOutcome = SendInputsChecked([MakeMouseInput(0, 0, isHoriz ? Win32.MOUSEEVENTF_HWHEEL : Win32.MOUSEEVENTF_WHEEL, unchecked((uint)wheelDelta))], targetHwnd, null);
            if (!wheelOutcome.ok) return FailInput("scroll", targetHwnd, wheelOutcome.errorCode!, wheelOutcome.suspectedCause, wheelOutcome.message!, sw.ElapsedMilliseconds);
            Thread.Sleep(15);
        }
        finally
        {
            if (restoreCursor && !aborted && GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) == null)
            {
                cursorRestored = RestoreCursorTagged(saved.X, saved.Y, targetHwnd);
            }
        }

        return new ActionResult
        {
            Success = true,
            Action = "scroll",
            Delivery = "foreground_micro_takeover",
            CursorRestored = cursorRestored,
            Message = $"Scrolled {dir} and restored physical cursor.",
            TargetHwndHex = FormatHwndOrNull(targetHwnd),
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
        bool backgroundOnlyLock = false,
        ForegroundExecutionContext? fgCtx = null)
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

        if (!_isBrokerExecutor && TryDispatchForegroundViaBroker(
            targetHwnd,
            "drag",
            fgCtx,
            req =>
            {
                req.X = fromX;
                req.Y = fromY;
                req.ToX = toX;
                req.ToY = toY;
                req.Mode = mode;
            },
            out var brokerDragRes))
        {
            return brokerDragRes;
        }

        bool abortOnUser = fgCtx?.AbortOnUserInput ?? true;
        bool restoreCursor = fgCtx?.RestoreCursor ?? true;
        long? baselineEpoch = ResolveBaselineEpoch(fgCtx?.BaselineUserInputEpoch, abortOnUser);
        var abortCheck = fgCtx?.MidActionAbortCheck;
        if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) is string dgPre)
            return AbortedActionResult("drag", dgPre, targetHwnd, fromX, fromY, sw.ElapsedMilliseconds);

        Win32.GetCursorPos(out var saved);
        if (!EnsureForegroundFocus(targetHwnd, fgCtx?.SkipFocusIfAlreadyTarget ?? false, out string? focusCause))
        {
            return new ActionResult
            {
                Success = false,
                Action = "drag",
                Delivery = "error",
                ErrorCode = "focus_failed",
                SuspectedCause = focusCause,
                Message = "Failed to focus exact target window before drag.",
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        bool leftDownSent = false;
        bool aborted = false;
        bool cursorRestored = false;
        try
        {
            var (fx, fy) = DpiHelper.ToSendInputVirtualCoords(fromX, fromY);
            var moveStart = SendInputsChecked([MakeMouseInput(fx, fy, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)], targetHwnd, null);
            if (!moveStart.ok) return FailInput("drag", targetHwnd, moveStart.errorCode!, moveStart.suspectedCause, moveStart.message!, sw.ElapsedMilliseconds);
            Thread.Sleep(15);

            if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string dgMid)
            {
                aborted = true;
                return AbortedActionResult("drag", dgMid, targetHwnd, fromX, fromY, sw.ElapsedMilliseconds);
            }

            var down = SendInputsChecked([MakeMouseInput(fx, fy, Win32.MOUSEEVENTF_LEFTDOWN | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)], targetHwnd, null);
            if (!down.ok) return FailInput("drag", targetHwnd, down.errorCode!, down.suspectedCause, down.message!, sw.ElapsedMilliseconds);
            leftDownSent = true;

            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                if (GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true) is string dgStep)
                {
                    aborted = true;
                    return AbortedActionResult("drag", dgStep, targetHwnd, fromX, fromY, sw.ElapsedMilliseconds);
                }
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
        }
        finally
        {
            if (leftDownSent)
            {
                var rel = new[] { MakeMouseInput(0, 0, Win32.MOUSEEVENTF_LEFTUP) };
                Win32.SendInput(1, rel, Marshal.SizeOf<Win32.INPUT>());
            }
            if (restoreCursor && !aborted && GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: false) == null)
            {
                cursorRestored = RestoreCursorTagged(saved.X, saved.Y, targetHwnd);
            }
        }

        return new ActionResult
        {
            Success = true,
            Action = "drag",
            Delivery = "foreground_micro_takeover",
            CursorRestored = cursorRestored,
            Message = $"Dragged from ({fromX},{fromY}) to ({toX},{toY}) and restored physical cursor.",
            TargetHwndHex = FormatHwndOrNull(targetHwnd),
            TargetScreenX = toX,
            TargetScreenY = toY,
            ElapsedMs = sw.ElapsedMilliseconds
        };
    }

    // --- Checked SendInput Evaluation & Testable Interruption Sequences (A04, A05) ---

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

    /// <summary>
    /// Deterministic testable click pipeline (A04 / P0-1 / P0-3):
    /// checks revocable authority, user takeover, AND foreground ownership between move and down,
    /// and between double-click pulses, aborting immediately on any revocation.
    /// </summary>
    public static InputSendOutcome RunCheckedClickPipeline(
        int clicks,
        Func<bool> isUserInterrupted,
        Func<InputSendOutcome> sendMove,
        Func<InputSendOutcome> sendClickPair,
        Action<int> sleep)
        => RunCheckedClickPipeline(
            clicks,
            () => isUserInterrupted() ? "user_interrupted" : null,
            sendMove,
            sendClickPair,
            sleep);

    public static InputSendOutcome RunCheckedClickPipeline(
        int clicks,
        Func<string?> getAbortCode,
        Func<InputSendOutcome> sendMove,
        Func<InputSendOutcome> sendClickPair,
        Action<int> sleep)
    {
        if (getAbortCode() is string preCode)
            return new InputSendOutcome(false, preCode, null, $"Click aborted before move ({preCode}).");

        var moveRes = sendMove();
        if (!moveRes.ok) return moveRes;
        sleep(8);

        for (int i = 0; i < clicks; i++)
        {
            if (getAbortCode() is string midCode)
                return new InputSendOutcome(false, midCode, null, $"Click aborted after mouse move ({midCode}).");

            var clickRes = sendClickPair();
            if (!clickRes.ok) return clickRes;

            if (i + 1 < clicks)
            {
                sleep(40);
                if (getAbortCode() is string dblCode)
                    return new InputSendOutcome(false, dblCode, null, $"Double-click aborted between pulses ({dblCode}).");
            }
        }
        return new InputSendOutcome(true);
    }

    /// <summary>
    /// Deterministic testable Unicode chunking pipeline (A03 / A05 / P0-1):
    /// - Encodes '\n' as Shift+Enter when useShiftEnterForNewlines=true (never accidental submit!)
    /// - Checks revocable authority & user takeover before EVERY chunk and aborts cleanly.
    /// </summary>
    public static InputSendOutcome RunCheckedUnicodePipeline(
        string text,
        bool useShiftEnterForNewlines,
        int chunkChars,
        IntPtr inputTag,
        Func<bool> isUserInterrupted,
        Func<Win32.INPUT[], InputSendOutcome> sendChunk,
        Action<int> sleep)
        => RunCheckedUnicodePipeline(
            text,
            useShiftEnterForNewlines,
            chunkChars,
            inputTag,
            () => isUserInterrupted() ? "user_interrupted" : null,
            sendChunk,
            sleep);

    public static InputSendOutcome RunCheckedUnicodePipeline(
        string text,
        bool useShiftEnterForNewlines,
        int chunkChars,
        IntPtr inputTag,
        Func<string?> getAbortCode,
        Func<Win32.INPUT[], InputSendOutcome> sendChunk,
        Action<int> sleep)
    {
        int limit = Math.Max(1, chunkChars);
        var batch = new List<Win32.INPUT>(limit * 2 + 8);
        int charsInChunk = 0;

        for (int idx = 0; idx < text.Length; idx++)
        {
            char c = text[idx];
            if (c == '\r') continue;

            if (c == '\n')
            {
                if (useShiftEnterForNewlines)
                {
                    batch.Add(MakeKeyInputStatic(0x10, false, inputTag)); // Shift down
                    batch.Add(MakeKeyInputStatic(0x0D, false, inputTag)); // Enter down
                    batch.Add(MakeKeyInputStatic(0x0D, true, inputTag));  // Enter up
                    batch.Add(MakeKeyInputStatic(0x10, true, inputTag));  // Shift up
                }
                else
                {
                    batch.Add(MakeKeyInputStatic(0x0D, false, inputTag));
                    batch.Add(MakeKeyInputStatic(0x0D, true, inputTag));
                }
            }
            else
            {
                batch.Add(new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.InputUnion
                    {
                        ki = new Win32.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32.KEYEVENTF_UNICODE, dwExtraInfo = inputTag }
                    }
                });
                batch.Add(new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.InputUnion
                    {
                        ki = new Win32.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP, dwExtraInfo = inputTag }
                    }
                });
            }

            charsInChunk++;
            if (charsInChunk >= limit)
            {
                if (getAbortCode() is string chunkAbort)
                    return new InputSendOutcome(false, chunkAbort, null, $"Unicode typing aborted before chunk ({chunkAbort}).");

                var res = sendChunk(batch.ToArray());
                if (!res.ok) return res;
                batch.Clear();
                charsInChunk = 0;
                sleep(8);
            }
        }

        if (batch.Count > 0)
        {
            if (getAbortCode() is string finalAbort)
                return new InputSendOutcome(false, finalAbort, null, $"Unicode typing aborted before final chunk ({finalAbort}).");

            return sendChunk(batch.ToArray());
        }

        return new InputSendOutcome(true);
    }

    private long? ResolveBaselineEpoch(long? explicitBaseline, bool abortOnUser)
    {
        if (!abortOnUser || _ownership == null) return null;
        return explicitBaseline ?? _ownership.UserInputEpoch;
    }

    private bool CheckUserInterrupted(long? baselineEpoch, bool abortOnUser)
    {
        if (!abortOnUser || _ownership == null || !baselineEpoch.HasValue) return false;
        return !_ownership.IsHealthy || _ownership.HasUserIntervenedSince(baselineEpoch.Value);
    }

    /// <summary>
    /// Unified mid-action revocation & focus guard (P0-1 + P0-3 + A06.gap):
    /// checks Broker revocable authority (Emergency Stop, agent pause, disconnect, TTL expiry),
    /// external user input epoch, AND live foreground window ownership before every sub-step.
    /// </summary>
    public string? GetMidActionAbortCode(
        long? baselineEpoch,
        bool abortOnUser,
        Func<string?>? midActionAbortCheck,
        IntPtr targetHwnd,
        bool checkForeground)
    {
        if (midActionAbortCheck != null)
        {
            string? brokerErr = midActionAbortCheck();
            if (!string.IsNullOrEmpty(brokerErr)) return brokerErr;
        }

        if (CheckUserInterrupted(baselineEpoch, abortOnUser))
            return "user_interrupted";

        if (checkForeground && targetHwnd != IntPtr.Zero)
        {
            var fgInfo = _windows.GetForegroundWindowInfo();
            IntPtr fgHwnd = fgInfo?.Hwnd ?? Win32.GetForegroundWindow();
            if (fgHwnd != IntPtr.Zero && !WindowOwnership.IsApprovedForegroundTarget(targetHwnd, fgHwnd))
                return "focus_lost";
        }

        return null;
    }

    private static bool IsRevocationOrInterruptCode(string? code) => code is
        "user_interrupted" or "stopped_by_user" or "paused_by_user" or "lease_revoked" or
        "lease_expired" or "session_expired" or "broker_restarted" or "target_conflict" or
        "window_closed" or "focus_lost" or "background_only_locked" or "input_monitor_unhealthy";

    private bool RestoreCursorTagged(int screenX, int screenY, IntPtr targetHwnd)
    {
        var (dx, dy) = DpiHelper.ToSendInputVirtualCoords(screenX, screenY);
        var res = SendInputsChecked(
            [MakeMouseInput(dx, dy, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)],
            targetHwnd,
            null);
        return res.ok;
    }

    private InputSendOutcome SendInputsChecked(Win32.INPUT[] inputs, IntPtr targetHwnd, ushort[]? modifiersToReleaseOnPartial)
    {
        if (inputs.Length == 0) return new InputSendOutcome(true);
        uint sent = Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
        if (sent == (uint)inputs.Length)
            return new InputSendOutcome(true);

        if (sent > 0 && modifiersToReleaseOnPartial is { Length: > 0 })
        {
            var cleanup = modifiersToReleaseOnPartial.Select(vk => MakeKeyInput(vk, keyUp: true)).ToArray();
            Win32.SendInput((uint)cleanup.Length, cleanup, Marshal.SizeOf<Win32.INPUT>());
        }

        bool higherIntegrity = Win32.IsTargetHigherIntegrity(targetHwnd);
        return EvaluateSendInputResult(sent, inputs.Length, higherIntegrity);
    }

    private bool EnsureForegroundFocus(IntPtr targetHwnd, bool skipIfAlreadyTarget, out string? suspectedCause)
    {
        suspectedCause = null;
        if (targetHwnd == IntPtr.Zero) return true;

        IntPtr curFg = Win32.GetForegroundWindow();
        if (skipIfAlreadyTarget && WindowOwnership.IsApprovedForegroundTarget(targetHwnd, curFg))
            return true;

        bool focused = _windows.FocusWindow(targetHwnd);
        if (!focused)
        {
            Thread.Sleep(25);
            IntPtr fg = Win32.GetForegroundWindow();
            // STRICT A06 check: only exact target HWND or verified owned popup/child in owner chain!
            focused = WindowOwnership.IsApprovedForegroundTarget(targetHwnd, fg);
        }
        else
        {
            Thread.Sleep(20);
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg != IntPtr.Zero && !WindowOwnership.IsApprovedForegroundTarget(targetHwnd, fg))
                focused = false;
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

    private static bool TryUiaSetValueWithBefore(AutomationElement el, string text, bool clearFirst, out string? beforeValue, out ValuePattern? pattern)
    {
        beforeValue = null;
        pattern = null;
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object? valObj) && valObj is ValuePattern vp)
            {
                if (vp.Current.IsReadOnly) return false;
                beforeValue = vp.Current.Value ?? string.Empty;
                string newValue = clearFirst ? text : beforeValue + text;
                vp.SetValue(newValue);
                pattern = vp;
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

    private InputSendOutcome SendHardwareMouseClickChecked(
        IntPtr targetHwnd,
        int screenX,
        int screenY,
        string button,
        long? baselineEpoch,
        bool abortOnUser,
        Func<string?>? abortCheck)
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
        return RunCheckedClickPipeline(
            clicks,
            () => GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true),
            () => SendInputsChecked([MakeMouseInput(dx, dy, moveAbs)], targetHwnd, null),
            () =>
            {
                var inputs = new[]
                {
                    MakeMouseInput(dx, dy, downFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK),
                    MakeMouseInput(dx, dy, upFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK)
                };
                var clickRes = SendInputsChecked(inputs, targetHwnd, null);
                if (!clickRes.ok && clickRes.errorCode == "input_partial")
                {
                    var rel = new[] { MakeMouseInput(dx, dy, upFlag | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK) };
                    Win32.SendInput(1, rel, Marshal.SizeOf<Win32.INPUT>());
                }
                return clickRes;
            },
            Thread.Sleep);
    }

    private Win32.INPUT MakeMouseInput(int dx, int dy, uint flags, uint mouseData = 0) => new()
    {
        type = Win32.INPUT_MOUSE,
        u = new Win32.InputUnion
        {
            mi = new Win32.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = mouseData,
                dwFlags = flags,
                dwExtraInfo = CurrentInputTag
            }
        }
    };

    private InputSendOutcome SendUnicodeStringChunked(
        IntPtr targetHwnd,
        string text,
        bool useShiftEnterForNewlines,
        long? baselineEpoch,
        bool abortOnUser,
        Func<string?>? abortCheck)
    {
        return RunCheckedUnicodePipeline(
            text,
            useShiftEnterForNewlines,
            chunkChars: 96,
            inputTag: CurrentInputTag,
            getAbortCode: () => GetMidActionAbortCode(baselineEpoch, abortOnUser, abortCheck, targetHwnd, checkForeground: true),
            sendChunk: chunk => SendInputsChecked(chunk, targetHwnd, useShiftEnterForNewlines ? [0x10] : null),
            sleep: Thread.Sleep);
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

    private InputSendOutcome PasteTextPreservingClipboard(IntPtr targetHwnd, string text, Func<string?>? getAbortCode = null)
    {
        string? previous = null;
        bool hadText = false;
        bool writeOk = false;
        uint seqAfterWrite = 0;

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
                seqAfterWrite = Win32.GetClipboardSequenceNumber();
                writeOk = true;
            }
            catch
            {
                writeOk = false;
            }
        });

        if (!writeOk)
        {
            return new InputSendOutcome(false, "clipboard_write_failed", null, "Failed to write text to clipboard; cancelled Ctrl+V.");
        }

        Thread.Sleep(20);
        if (getAbortCode?.Invoke() is string prePasteAbort)
        {
            // Restore only if user hasn't concurrently copied something else (clipboard sequence unchanged)
            if (hadText && previous != null && Win32.GetClipboardSequenceNumber() == seqAfterWrite)
            {
                StaRunner.Run(() => { try { Clipboard.SetText(previous); } catch { } });
            }
            return new InputSendOutcome(false, prePasteAbort, null, $"Paste aborted before Ctrl+V ({prePasteAbort}).");
        }

        var pasteOutcome = SendHardwareHotkeyChecked(targetHwnd, "ctrl+v");
        Thread.Sleep(60);

        // Protect concurrent user copy: restore previous text ONLY if clipboard sequence is still ours!
        if (hadText && previous != null && Win32.GetClipboardSequenceNumber() == seqAfterWrite)
        {
            StaRunner.Run(() =>
            {
                try { Clipboard.SetText(previous); } catch { }
            });
        }

        return pasteOutcome;
    }

    private InputSendOutcome SendHardwareHotkeyChecked(IntPtr targetHwnd, string normalized)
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

    private Win32.INPUT MakeKeyInput(ushort vk, bool keyUp)
        => MakeKeyInputStatic(vk, keyUp, CurrentInputTag);

    private static Win32.INPUT MakeKeyInputStatic(ushort vk, bool keyUp, IntPtr inputTag)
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
                ki = new Win32.KEYBDINPUT { wVk = vk, wScan = (ushort)scan, dwFlags = flags, dwExtraInfo = inputTag }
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

    private bool TryDispatchForegroundViaBroker(
        IntPtr targetHwnd,
        string inputAction,
        ForegroundExecutionContext? fgCtx,
        Action<BrokerRequest> populate,
        out ActionResult result,
        int timeoutMs = 10000)
    {
        result = default!;
        if (_isBrokerExecutor || !_hud.Enabled) return false;

        string? acquiredLeaseId = null;
        string? brokerInstanceId;
        string? sessionId;
        string? leaseId;
        long leaseEpoch;
        long userEpoch;

        if (fgCtx?.BrokerToken != null)
        {
            brokerInstanceId = fgCtx.BrokerToken.BrokerInstanceId;
            sessionId = fgCtx.BrokerToken.SessionId;
            leaseId = fgCtx.BrokerToken.LeaseId;
            leaseEpoch = fgCtx.BrokerToken.LeaseEpoch;
            userEpoch = fgCtx.BrokerToken.CapturedUserInputEpoch;
        }
        else
        {
            var winInfo = targetHwnd != IntPtr.Zero ? _windows.BuildWindowInfo(targetHwnd) : null;
            var leaseResp = _hud.AcquireDesktopLease(targetHwnd, winInfo?.ProcessId ?? 0, winInfo?.ProcessName, BrokerIpcConstants.HardMaxDesktopLeaseMs);
            if (leaseResp == null)
            {
                // CRITICAL P0-2 (C03.engine): When HUD/Broker is enabled, NEVER silently bypass Broker to local SendInput!
                result = new ActionResult
                {
                    Success = false,
                    Action = inputAction,
                    Delivery = "blocked",
                    ErrorCode = "broker_unavailable",
                    Retryable = false,
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    Message = "WinPilot Broker v2 did not grant a desktop lease; refusing to bypass Broker to local foreground input."
                };
                return true;
            }

            if (!leaseResp.Ok || string.IsNullOrWhiteSpace(leaseResp.LeaseId))
            {
                result = new ActionResult
                {
                    Success = false,
                    Action = inputAction,
                    Delivery = leaseResp.ErrorCode is "stopped_by_user" or "paused_by_user" ? "paused" : "blocked",
                    ErrorCode = leaseResp.ErrorCode ?? "lease_busy",
                    Retryable = leaseResp.Retryable,
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    Message = leaseResp.Message ?? "Desktop exclusive lease rejected by Broker."
                };
                return true;
            }

            acquiredLeaseId = leaseResp.LeaseId;
            brokerInstanceId = leaseResp.BrokerInstanceId;
            sessionId = leaseResp.SessionId;
            leaseId = leaseResp.LeaseId;
            leaseEpoch = leaseResp.LeaseEpoch;
            userEpoch = fgCtx?.BaselineUserInputEpoch ?? leaseResp.UserInputEpoch;
        }

        try
        {
            var req = new BrokerRequest
            {
                Type = "exec_input",
                BrokerInstanceId = brokerInstanceId,
                SessionId = sessionId,
                LeaseId = leaseId,
                LeaseEpoch = leaseEpoch,
                CapturedUserInputEpoch = userEpoch,
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                TargetPid = targetHwnd != IntPtr.Zero ? (_windows.BuildWindowInfo(targetHwnd)?.ProcessId ?? 0) : 0,
                AbortOnUserInput = fgCtx?.AbortOnUserInput ?? true,
                InputAction = inputAction
            };
            populate(req);

            var resp = _hud.ExecuteForegroundThroughBroker(req, timeoutMs);
            if (resp == null)
            {
                result = new ActionResult
                {
                    Success = false,
                    Action = inputAction,
                    Delivery = "blocked",
                    ErrorCode = "broker_unavailable",
                    TargetHwndHex = FormatHwndOrNull(targetHwnd),
                    Message = "Lost connection to WinPilot Broker while dispatching foreground input; aborted fail-closed."
                };
                return true;
            }

            result = resp.ActionResult ?? new ActionResult
            {
                Success = resp.Ok,
                Action = inputAction,
                Delivery = resp.Ok ? "broker_foreground" : "blocked",
                ErrorCode = resp.ErrorCode,
                Retryable = resp.Retryable,
                TargetHwndHex = FormatHwndOrNull(targetHwnd),
                Message = resp.Message ?? (resp.Ok ? "Executed via Broker." : "Rejected by Broker.")
            };
            return true;
        }
        finally
        {
            if (acquiredLeaseId != null)
            {
                _hud.ReleaseDesktopLease(acquiredLeaseId);
            }
        }
    }

    private static ActionResult AbortedActionResult(string action, string errorCode, IntPtr hwnd, int? x, int? y, long ms) => new()
    {
        Success = false,
        Action = action,
        Delivery = errorCode is "stopped_by_user" or "paused_by_user" ? "paused" : "interrupted",
        ErrorCode = errorCode,
        Retryable = false,
        FocusRestored = false,
        CursorRestored = false,
        TargetHwndHex = FormatHwndOrNull(hwnd),
        TargetScreenX = x,
        TargetScreenY = y,
        Message = errorCode == "user_interrupted"
            ? "User or external input took over; foreground action aborted immediately without restoring focus or cursor."
            : $"Foreground action aborted mid-flight ({errorCode}) without restoring focus or cursor.",
        ElapsedMs = ms
    };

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
