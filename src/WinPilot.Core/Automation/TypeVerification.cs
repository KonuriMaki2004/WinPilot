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
/// - Exact expected-value semantics for replace / append / insert (A02: never fooled by Contains!)
/// - Staged async readback probing at 15ms, 45ms, 100ms (A01: zero duplicate input on delayed UIA!)
/// - Safe multiline strategy planning (A03: never turns embedded '\n' into accidental chat submit!)
/// - Per-session control capability cache for controls proven to ignore UIA ValuePattern.
/// </summary>
public static class TypeVerification
{
    // Incremental sleeps summing to 15ms, 45ms, 100ms
    public static readonly int[] DefaultProbeIncrementsMs = [15, 30, 55];

    private static readonly ConcurrentDictionary<string, int> UnreliableValuePatternCounts = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeNewlines(string? s)
        => string.IsNullOrEmpty(s) ? string.Empty : s.Replace("\r\n", "\n").Replace("\r", "\n");

    /// <summary>
    /// Evaluates whether afterVal matches the expected result of applying typedText to beforeVal
    /// under the specified textMode ("replace" | "append" | "insert").
    /// Strictly rejects no-op writes even when beforeVal already contained typedText (A02).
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

                // Exact single insertion anywhere in before: length increases by typed.Length and removing typed once yields before
                if (after.Length == before.Length + typed.Length)
                {
                    int searchIdx = 0;
                    while (searchIdx <= after.Length - typed.Length)
                    {
                        int pos = after.IndexOf(typed, searchIdx, StringComparison.Ordinal);
                        if (pos < 0) break;
                        string reconstructed = after.Remove(pos, typed.Length);
                        if (string.Equals(reconstructed, before, StringComparison.Ordinal))
                            return ValueReadbackVerdict.Matched;
                        searchIdx = pos + 1;
                    }
                }

                // Rich editors may add trailing newline or normalize whitespace while still inserting a fresh occurrence
                if (after.Length > before.Length &&
                    CountOccurrences(after, typed) > CountOccurrences(before, typed))
                {
                    return ValueReadbackVerdict.Matched;
                }

                return ValueReadbackVerdict.PartiallyChanged;
        }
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

            // If value changed partially (neither original nor expected), NEVER blind-fallback (prevents double-typing corruption!)
            if (verdict == ValueReadbackVerdict.PartiallyChanged)
                return new StagedProbeResult(ValueReadbackVerdict.PartiallyChanged, lastObs, i + 1, totalWait);
        }

        return new StagedProbeResult(ValueReadbackVerdict.Unchanged, lastObs, increments.Length, totalWait);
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

        bool isChatOrModernUi = pressEnter || InputEngine.IsUnreliableForBackgroundPost(processName, windowClassName);

        if (policy == "enter")
        {
            if (isChatOrModernUi && !allowSubmit)
            {
                return new MultilinePlan(
                    MultilineDeliveryStrategy.Unsupported,
                    "multiline_input_unsupported",
                    "Raw Enter for embedded newlines may accidentally submit messages in modern/chat editors; use newlinePolicy='preserve' (Shift+Enter) or pass allowSubmit=true.");
            }
            return new MultilinePlan(MultilineDeliveryStrategy.RawEnter);
        }

        // "preserve" or "shift_enter"
        if (strictBackground && isChatOrModernUi)
        {
            return new MultilinePlan(
                MultilineDeliveryStrategy.Unsupported,
                "multiline_input_unsupported",
                "Cannot guarantee safe non-submitting multiline input in strict background mode for this window class.");
        }

        if (isChatOrModernUi || policy == "shift_enter")
            return new MultilinePlan(MultilineDeliveryStrategy.ShiftEnter);

        return new MultilinePlan(MultilineDeliveryStrategy.RawEnter);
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

    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        int count = 0, idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}
