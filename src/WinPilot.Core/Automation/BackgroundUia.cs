using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Automation;
using WinPilot.Core.Models;
using WinPilot.Core.Native;
using static WinPilot.Core.Native.UiaInterop;

namespace WinPilot.Core.Automation;

/// <summary>
/// Resolve and execute on the *same* non-focusing UIA client. A managed
/// AutomationElement is an identity hint, never the provider used to mutate.
/// A null result means no pattern was issued and the ordinary router may continue.
/// </summary>
internal sealed class BackgroundUia(nint hwnd, string action, BackgroundUia.WriteGuard check)
{
    // Called on the same MTA. Only re-read provider state if a foreground
    // transition caused the guard to wait after resolving the UIA pattern.
    internal delegate string? WriteGuard(Func<bool>? stillCurrent);
    [ThreadStatic] private static IAutomation2? _client;
    private sealed record Origin(nint Hwnd);
    private static readonly ConditionalWeakTable<AutomationElement, Origin> NativeFirst = new();
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private string? _attempted;

    private static IAutomation2 NonFocusingClient()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
            throw new InvalidOperationException("UI Automation requires a worker MTA.");
        var client = _client ??= (IAutomation2)new Client();
        client.AutoSetFocus = 0;
        client.ConnectionTimeout = 1000;
        client.TransactionTimeout = 1500;
        if (client.AutoSetFocus != 0) throw new InvalidOperationException("UIA focus policy unavailable.");
        return client;
    }

    // Establish the non-focusing root BEFORE the first managed FromHandle.
    // On Windows 11, doing a managed lookup first can leave a WPF target
    // activating on Invoke/Toggle/etc. even when a later client reads 0.
    internal static IElement OpenRoot(nint target)
    {
        var root = NonFocusingClient().ElementFromHandle(target);
        if (target == 0 || Win32.GetWindowThreadProcessId(target, out uint pid) == 0 || root.CurrentProcessId != pid)
            throw new ElementNotAvailableException();
        return root;
    }

    internal static void MarkObserved(AutomationElement element, nint target)
        => NativeFirst.AddOrUpdate(element, new Origin(target));

    // AutoSetFocus controls the client only. The Win32 Button proxy can
    // activate its window even in a clean process using only native UIA.
    // Fail before the first mutation. Expand this list only with live evidence.
    internal static string? ProviderError(AutomationElement reference, string operation, bool protect)
    {
        try
        {
            var current = reference.Current;
            string framework = current.FrameworkId ?? "";
            string cls = current.ClassName ?? "";
            bool edit = current.ControlType == ControlType.Edit;
            bool button = current.ControlType == ControlType.Button;
            if (operation == "click" && button && framework == "Win32")
                return "provider_may_focus";
            if (!protect) return null;
            if (current.IsPassword) return "provider_unverified";
            // WPF elements are windowless. The action resolves the RuntimeId
            // again below the bound native root, including after retemplating.
            if (framework == "WPF" && current.NativeWindowHandle == 0 &&
                ((operation == "click" && button && cls == "Button") ||
                 (operation == "type" && edit && cls == "TextBox")))
                return null;
            if (current.NativeWindowHandle == 0 ||
                !string.Equals(Win32.GetWindowClass((nint)current.NativeWindowHandle), cls, StringComparison.OrdinalIgnoreCase))
                return "provider_unverified";

            // A single .NET 9 WinForms TextBox ValuePattern setter raised
            // two raw TextChanged notifications in both the UIA and legacy
            // provider probes. Re-reading the final value cannot detect
            // duplicate application callbacks. Do not send even the first one.
            if (framework == "WinForm" && operation == "type" && edit &&
                cls.StartsWith("WindowsForms10.Edit.app.", StringComparison.OrdinalIgnoreCase))
                return "provider_may_repeat";
            if (framework == "WinForm" && operation == "click" && button &&
                cls.StartsWith("WindowsForms10.Button.app.", StringComparison.OrdinalIgnoreCase))
                return null;
            if (framework == "Win32" && operation == "type" && edit && cls.Equals("Edit", StringComparison.OrdinalIgnoreCase))
                return null;
            return "provider_unverified";
        }
        catch { return "stale_element"; }
    }

    internal static ActionResult? Activate(nint hwnd, AutomationElement reference, WriteGuard check, bool buttonOnly = false)
        => new BackgroundUia(hwnd, "click", check).Run(reference, (call, element) =>
        {
            if (ProviderError(reference, "click", buttonOnly) is string error) return call.Block(error);
            if (buttonOnly && element.CurrentControlType != ControlType.Button.Id)
                return call.Block("pattern_not_allowed");

            if (element.GetCurrentPattern(InvokePattern.Pattern.Id) is IInvoke button)
                return call.Send("InvokePattern", button.Invoke, () => element.CurrentIsEnabled != 0);
            if (buttonOnly) return call.Block("pattern_not_allowed");
            if (element.GetCurrentPattern(TogglePattern.Pattern.Id) is IToggle toggle)
                return call.Send("TogglePattern", toggle.Toggle);
            if (element.GetCurrentPattern(SelectionItemPattern.Pattern.Id) is ISelectionItem item)
                return call.Send("SelectionItemPattern", item.Select);
            if (element.GetCurrentPattern(ExpandCollapsePattern.Pattern.Id) is IExpandCollapse group)
                return call.Send("ExpandCollapsePattern",
                    group.CurrentExpandCollapseState == ExpandCollapseState.Collapsed ? group.Expand : group.Collapse);
            return null;
        });

    internal static ActionResult? SetValue(nint hwnd, AutomationElement reference, string text, string mode,
        WriteGuard check, bool editOnly = false)
        => new BackgroundUia(hwnd, "type", check).Run(reference, (call, element) =>
        {
            if (ProviderError(reference, "type", editOnly) is string error) return call.Block(error);
            if (editOnly && (element.CurrentControlType != ControlType.Edit.Id || reference.Current.IsPassword))
                return call.Block("pattern_not_allowed");
            if (element.GetCurrentPattern(ValuePattern.Pattern.Id) is not IValue value || value.CurrentIsReadOnly != 0)
                return editOnly ? call.Block("pattern_not_allowed") : null;

            string before = value.CurrentValue;
            if (before == null) return call.Block("uia_read_unavailable");
            string next = mode == "replace" ? text : before + text;
            var result = call.Send("ValuePattern", () => value.SetValue(next),
                () => element.CurrentIsEnabled != 0 && value.CurrentIsReadOnly == 0 && value.CurrentValue == before);
            if (!result.Success) return result;

            var probe = TypeVerification.ProbeUiaValueStaged(() => value.CurrentValue, before, text, mode);
            bool matched = probe.Verdict == ValueReadbackVerdict.Matched;
            bool unchanged = probe.Verdict == ValueReadbackVerdict.Unchanged;
            result.Verification = new VerificationResult
            {
                Status = matched ? "verified" : unchanged && !editOnly ? "failed" : "unknown",
                Method = "uia_readback_staged",
                Detail = $"{probe.Verdict} after {probe.ProbesRun} probe(s).",
                ElapsedMs = probe.TotalWaitMs
            };
            result.Message = matched ? "ValuePattern readback matched."
                : "No exact readback. The write may still complete. Inspect before retrying.";
            if (!matched)
            {
                result.Retryable = false;
                result.Success = false;
                result.ErrorCode = unchanged && !editOnly ? "uia_value_rejected" : "uia_delivery_unknown";
            }
            result.ElapsedMs = call._timer.ElapsedMilliseconds;
            return result;
        });

    internal static ActionResult? Scroll(nint hwnd, AutomationElement reference, string direction, int steps,
        Func<string?>? check)
        => new BackgroundUia(hwnd, "scroll", _ => check?.Invoke()).Run(reference, (call, element) =>
        {
            if (element.GetCurrentPattern(ScrollPattern.Pattern.Id) is not IScroll scroll) return null;
            var horizontal = direction switch
            {
                "left" => ScrollAmount.SmallDecrement, "right" => ScrollAmount.SmallIncrement, _ => ScrollAmount.NoAmount
            };
            var vertical = direction switch
            {
                "up" => ScrollAmount.SmallDecrement, "down" => ScrollAmount.SmallIncrement, _ => ScrollAmount.NoAmount
            };
            ActionResult? result = null;
            for (int i = 0; i < Math.Min(steps, 5); i++)
            {
                result = call.Send("ScrollPattern", () => scroll.Scroll(horizontal, vertical));
                if (!result.Success) break;
            }
            return result;
        });

    private ActionResult? Run(AutomationElement reference, Func<BackgroundUia, IElement, ActionResult?> execute)
    {
        // UIA clients must run off the window thread. Keep COM proxies inside this MTA work item.
        return Task.Run(() =>
        {
            try
            {
                var client = NonFocusingClient();
                if (reference.Current.FrameworkId == "WPF" &&
                    (!NativeFirst.TryGetValue(reference, out var origin) || origin.Hwnd != hwnd))
                    return Block("provider_may_focus");

                var id = reference.GetRuntimeId();
                var type = reference.Current.ControlType;
                if (hwnd == 0 || id is not { Length: > 0 } || type == null ||
                    Win32.GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid != reference.Current.ProcessId)
                    return Block("stale_element");
                var child = new IntPtr(reference.Current.NativeWindowHandle);
                IElement? element;
                if (child != 0 && Win32.GetAncestor(child, Win32.GA_ROOT) == hwnd)
                    element = client.ElementFromHandle(child);
                else
                {
                    var root = client.ElementFromHandle(hwnd);
                    var condition = client.CreatePropertyCondition(AutomationElement.RuntimeIdProperty.Id, id);
                    element = root.FindFirst(TreeScope.Subtree, condition);
                }
                if (element == null || pid != element.CurrentProcessId || type.Id != element.CurrentControlType ||
                    !id.AsSpan().SequenceEqual(element.GetRuntimeId()))
                    return Block("stale_element");
                if (element.CurrentIsEnabled == 0) return Block("element_disabled");
                return execute(this, element);
            }
            catch (ElementNotAvailableException) when (_attempted == null)
            {
                return Block("stale_element");
            }
            catch (Exception)
            {
                // A provider may throw *after* committing a write. Never hand that to Tier 1B/2.
                _client = null;
                return Block(_attempted == null ? "uia_client_unavailable" : "uia_delivery_unknown");
            }
        }).GetAwaiter().GetResult();
    }

    private ActionResult Send(string pattern, Action send, Func<bool>? stillCurrent = null)
    {
        if (check(stillCurrent) is string reason) return Block(reason);
        _attempted = pattern;
        send();
        return new ActionResult
        {
            Success = true, Action = action, Delivery = $"background_uia:{pattern}",
            TargetHwndHex = WindowManager.FormatHwnd(hwnd), Message = $"Dispatched via UIA {pattern}.",
            ElapsedMs = _timer.ElapsedMilliseconds
        };
    }

    private ActionResult Block(string reason) => new()
    {
        Success = false, Action = action, ErrorCode = reason, Retryable = false,
        Delivery = _attempted == null ? "blocked" : $"background_uia:{_attempted}",
        Verification = _attempted == null ? null : new VerificationResult { Status = "unknown", Method = "uia" },
        Message = _attempted == null ? $"No UIA operation issued ({reason})."
            : "UIA action may have taken effect. Inspect before retrying.",
        TargetHwndHex = WindowManager.FormatHwnd(hwnd), ElapsedMs = _timer.ElapsedMilliseconds
    };
}
