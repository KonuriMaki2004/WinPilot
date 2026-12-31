using System.Collections.Concurrent;

namespace WinPilot.Core.Automation;

public enum ValueReadbackVerdict
{
    Matched,
    Unchanged,
    PartiallyChanged,
    Unreadable
}

public enum MultilineDeliveryStrategy
{
    SingleLine,
    ShiftEnter,
    RawEnter,
    Unsupported
}

public readonly record struct MultilinePlan(
    MultilineDeliveryStrategy Strategy,
    string? ErrorCode = null,
    string? Message = null);

public readonly record struct StagedProbeResult(
    ValueReadbackVerdict Verdict,
    string? LastObservedValue,
    int ProbesRun,
    int TotalWaitMs);

/// <summary>
/// Pure, deterministic verification & recovery logic for TypeText:
/// - Exact expected-value semantics for replace / append / insert (A02: never fooled by Contains or double-insert AXXB/AXC!)
/// - Staged async readback probing at 15ms, 50ms, 110ms, 180ms (A01: catches 130ms delayed commits & returns Unreadable on null!)
/// - Safe multiline strategy planning (A03: never emits bare VK_RETURN on chat/Electron/unclassified editors unless allowSubmit=true)
/// - Per-session control capability cache for controls proven to ignore UIA ValuePattern.
/// </summary>
public static class TypeVerification
{
    // Incremental sleeps summing to 15ms, 50ms, 110ms, 180ms (fast Win32/Qt controls exit immediately at 15ms!)
    public static readonly int[] DefaultProbeIncrementsMs = [15, 35, 60, 70];

    private static readonly HashSet<string> KnownSafePlainMultilineClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Notepad", "Edit", "RichEdit20W", "RichEditD2DPT", "RICHEDIT50W", "Scintilla", "WordPadClass", "ConsoleWindowClass"
    };

    private static readonly HashSet<string> KnownSafePlainMultilineProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "notepad", "notepad++", "wordpad"
    };

    private static readonly ConcurrentDictionary<string, int> UnreliableValuePatternCounts = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeNewlines(string? s)
        => string.IsNullOrEmpty(s) ? string.Empty : s.Replace("\r\n", "\n").Replace("\r", "\n");

    /// <summary>
    /// Evaluates whether afterVal matches the expected result of applying typedText to beforeVal
    /// under the specified textMode ("replace" | "append" | "insert").
    /// Strictly rejects no-op writes (A02), partial overwrites (AXC), extra suffix (AXY), and duplicate writes (AXXB).
    /// </summary>
    public static ValueReadbackVerdict EvaluateValueReadback(
        string? beforeVal,
        string? afterVal,
        string typedText,
        string textMode)
    {
        if (afterVal == null) return ValueReadbackVerdict.Unreadable;

        string before = NormalizeNewlines(beforeVal);
        string after = NormalizeNewlines(afterVal);
        string typed = NormalizeNewlines(typedText);
        string mode = string.IsNullOrWhiteSpace(textMode) ? "insert" : textMode.Trim().ToLowerInvariant();

        if (typed.Length == 0)
            return mode == "replace" ? (after.Length == 0 ? ValueReadbackVerdict.Matched : ValueReadbackVerdict.PartiallyChanged) : ValueReadbackVerdict.Matched;

        switch (mode)
        {
            case "replace":
                if (string.Equals(after, typed, StringComparison.Ordinal))
                    return ValueReadbackVerdict.Matched;
                if (string.Equals(after, before, StringComparison.Ordinal))
                    return ValueReadbackVerdict.Unchanged;
                return ValueReadbackVerdict.PartiallyChanged;

            case "append":
                if (string.Equals(after, before + typed, StringComparison.Ordinal))
                    return ValueReadbackVerdict.Matched;
                if (string.Equals(after, before, StringComparison.Ordinal))
                    return ValueReadbackVerdict.Unchanged;
                return ValueReadbackVerdict.PartiallyChanged;

            default: // "insert"
                if (string.Equals(after, before, StringComparison.Ordinal))
                    return ValueReadbackVerdict.Unchanged;

                // STRICT exact single-insertion proof: removing ONE occurrence of typed MUST reconstruct before exactly!
                // Rejects AXC (deleted B), AXXB (duplicate X), AXY (corrupted suffix) cleanly as PartiallyChanged.
                if (MatchesSingleInsertionExact(before, after, typed))
                    return ValueReadbackVerdict.Matched;

                // Allow at most a single trailing '\n' normalization from rich editors, STILL requiring exact reconstruction!
                string beforeTrimmed = before.TrimEnd('\n');
                string afterTrimmed = after.TrimEnd('\n');
                if ((after.Length - afterTrimmed.Length) <= 1 &&
                    MatchesSingleInsertionExact(beforeTrimmed, afterTrimmed, typed))
                {
                    return ValueReadbackVerdict.Matched;
                }

                return ValueReadbackVerdict.PartiallyChanged;
        }
    }

    private static bool MatchesSingleInsertionExact(string before, string after, string typed)
    {
        if (after.Length != before.Length + typed.Length)
            return false;

        int searchIdx = 0;
        while (searchIdx <= after.Length - typed.Length)
        {
            int pos = after.IndexOf(typed, searchIdx, StringComparison.Ordinal);
            if (pos < 0) break;
            string reconstructed = after.Remove(pos, typed.Length);
            if (string.Equals(reconstructed, before, StringComparison.Ordinal))
                return true;
            searchIdx = pos + 1;
        }
        return false;
    }

    public static StagedProbeResult ProbeUiaValueStaged(
        Func<string?> readValue,
        string? beforeVal,
        string typedText,
        string textMode,
        int[]? probeIncrementsMs = null,
        Action<int>? sleep = null)
    {
        int[] increments = probeIncrementsMs ?? DefaultProbeIncrementsMs;
        Action<int> waiter = sleep ?? Thread.Sleep;
        int totalWait = 0;
        string? lastObs = null;
        bool sawAnyReadableValue = false;

        for (int i = 0; i < increments.Length; i++)
        {
            int delay = Math.Max(0, increments[i]);
            if (delay > 0)
            {
                waiter(delay);
                totalWait += delay;
            }

            try
            {
                lastObs = readValue();
            }
            catch
            {
                return new StagedProbeResult(ValueReadbackVerdict.Unreadable, lastObs, i + 1, totalWait);
            }

            var verdict = EvaluateValueReadback(beforeVal, lastObs, typedText, textMode);
            if (verdict == ValueReadbackVerdict.Matched)
                return new StagedProbeResult(ValueReadbackVerdict.Matched, lastObs, i + 1, totalWait);

            // Partially changed value: stop immediately so we NEVER trigger duplicate fallback!
            if (verdict == ValueReadbackVerdict.PartiallyChanged)
                return new StagedProbeResult(ValueReadbackVerdict.PartiallyChanged, lastObs, i + 1, totalWait);

            if (verdict != ValueReadbackVerdict.Unreadable)
                sawAnyReadableValue = true;
        }

        // CRITICAL (A01.null): If every probe returned null/Unreadable, NEVER classify as Unchanged (no blind replay)!
        return new StagedProbeResult(
            sawAnyReadableValue ? ValueReadbackVerdict.Unchanged : ValueReadbackVerdict.Unreadable,
            lastObs,
            increments.Length,
            totalWait);
    }

    public static bool IsKnownSafePlainMultilineControl(string? processName, string? windowClassName)
    {
        if (!string.IsNullOrWhiteSpace(processName) && KnownSafePlainMultilineProcesses.Contains(processName))
            return true;
        if (!string.IsNullOrWhiteSpace(windowClassName) && KnownSafePlainMultilineClasses.Contains(windowClassName))
            return true;
        return false;
    }

    public static MultilinePlan PlanMultilineStrategy(
        string text,
        string? processName,
        string? windowClassName,
        string? newlinePolicy,
        bool pressEnter,
        bool allowSubmit,
        bool strictBackground)
    {
        string normalized = NormalizeNewlines(text);
        if (!normalized.Contains('\n'))
            return new MultilinePlan(MultilineDeliveryStrategy.SingleLine);

        string policy = string.IsNullOrWhiteSpace(newlinePolicy) ? "preserve" : newlinePolicy.Trim().ToLowerInvariant();
        if (policy == "reject")
        {
            return new MultilinePlan(
                MultilineDeliveryStrategy.Unsupported,
                "multiline_input_unsupported",
                "Multiline text rejected by newlinePolicy='reject'.");
        }

        bool isKnownModernChat = pressEnter || InputEngine.IsUnreliableForBackgroundPost(processName, windowClassName);
        bool isKnownPlainEditor = !pressEnter && IsKnownSafePlainMultilineControl(processName, windowClassName);

        if (policy == "enter")
        {
            if (!isKnownPlainEditor && !allowSubmit)
            {
                return new MultilinePlan(
                    MultilineDeliveryStrategy.Unsupported,
                    "multiline_input_unsupported",
                    "Raw Enter for embedded newlines may accidentally submit messages; pass newlinePolicy='shift_enter' or allowSubmit=true.");
            }
            return new MultilinePlan(MultilineDeliveryStrategy.RawEnter);
        }

        if (policy == "shift_enter")
        {
            if (strictBackground)
            {
                return new MultilinePlan(
                    MultilineDeliveryStrategy.Unsupported,
                    "multiline_input_unsupported",
                    "Shift+Enter multiline input requires foreground keyboard injection and cannot run in strict background mode.");
            }
            return new MultilinePlan(MultilineDeliveryStrategy.ShiftEnter);
        }

        // policy == "preserve" (default):
        // - Known plain editors (Notepad/Edit/Scintilla): safe RawEnter
        // - Known Electron/Chromium/Qt/chat editors: safe Shift+Enter (unless strictBackground)
        // - Unclassified/unknown custom editors with allowSubmit=false (A03.unknown): refuse bare Enter!
        if (isKnownPlainEditor)
            return new MultilinePlan(MultilineDeliveryStrategy.RawEnter);

        if (isKnownModernChat)
        {
            if (strictBackground)
            {
                return new MultilinePlan(
                    MultilineDeliveryStrategy.Unsupported,
                    "multiline_input_unsupported",
                    "Cannot guarantee safe non-submitting multiline input in strict background mode for this window class.");
            }
            return new MultilinePlan(MultilineDeliveryStrategy.ShiftEnter);
        }

        if (allowSubmit)
            return new MultilinePlan(MultilineDeliveryStrategy.RawEnter);

        return new MultilinePlan(
            MultilineDeliveryStrategy.Unsupported,
            "multiline_input_unsupported",
            "Target editor class is unclassified for multiline newline safety; pass newlinePolicy='shift_enter' or allowSubmit=true explicitly.");
    }

    public static string BuildControlCapabilityKey(string? processName, string? windowClass, string? controlType, string? automationId)
        => $"{processName ?? ""}|{windowClass ?? ""}|{controlType ?? ""}|{automationId ?? ""}";

    public static bool IsKnownValuePatternUnreliable(string? controlKey, string? windowClass)
    {
        if (string.IsNullOrWhiteSpace(controlKey)) return false;
        if (!UnreliableValuePatternCounts.TryGetValue(controlKey, out int count)) return false;
        bool isChromium = !string.IsNullOrEmpty(windowClass) &&
                          windowClass.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase);
        return isChromium ? count >= 1 : count >= 2;
    }

    public static void RecordValuePatternRejected(string? controlKey)
    {
        if (string.IsNullOrWhiteSpace(controlKey)) return;
        UnreliableValuePatternCounts.AddOrUpdate(controlKey, 1, (_, c) => c + 1);
    }

    public static void ClearCapabilityCacheForTest() => UnreliableValuePatternCounts.Clear();
}
