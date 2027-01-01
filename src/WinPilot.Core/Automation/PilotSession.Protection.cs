using WinPilot.Core.Broker;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed partial class PilotSession : IDisposable
{
    private sealed record Protection(WindowIdentity Target, IWindowActivity Observer, string BrokerId, string SessionId);

    private Protection? _protection;
    private readonly record struct Observation(long Revision, long Visits, long LocalEpoch);
    private long _observationEpoch;
    public string? ProtectedWindow => _protection?.Target.HwndHex;

    public WindowInfoModel? GetProtectedWindowInfo(out string? error)
    {
        error = _protection == null ? "target_unbound" : CheckProtection(null, out _);
        if (_protection == null || error != null) return null;
        var win = Windows.BuildWindowInfo(_protection.Target.Hwnd);
        if (win?.ProcessId == _protection.Target.ProcessId && Windows.ReadIdentity(win.Hwnd) == _protection.Target)
            return win;
        error = "window_identity_changed";
        return null;
    }

    /// <summary>Called by the host before serving MCP requests. No tool can change this binding.</summary>
    public string? ProtectForeground(string selector)
    {
        if (_protection != null) return "target_conflict";
        if (!WindowManager.TryParseHwnd(selector, out var hwnd) || hwnd == 0) return "exact_window_required";
        if (!Hud.Enabled) return "hud_required";
        if (TryGetGuardFailure("bind_background", out var error, out _, out var brokerId)) return error.ErrorCode;
        if (brokerId == null || Hud.BrokerInstanceId != brokerId || Hud.SessionId is not string sessionId)
            return "broker_unavailable";
        var target = Windows.ReadIdentity(hwnd);
        if (target == null || !Windows.IsWindowAlive(hwnd, target.ProcessId)) return "window_identity_changed";
        var observer = Windows.ObserveWindow(target);
        if (observer == null) return "observer_unavailable";
        var bound = new Protection(target, observer, brokerId, sessionId);
        try
        {
            var response = Hud.SendBackground(new BrokerRequest
            {
                Type = "bind_background", BackgroundTarget = target, BrokerInstanceId = brokerId, SessionId = sessionId
            });
            if (response?.Ok != true || response.SessionId != sessionId || response.BrokerInstanceId != brokerId)
                return response?.ErrorCode == "unknown_command" ? "broker_upgrade_required"
                    : response?.ErrorCode ?? "broker_unavailable";
            _protection = bound;
            _defaultMode = "background";
            _snapshotRing.Clear();
            _snapshotOrder.Clear();
            _latestEntry = null;
            _activeTargetBinding = null;
            return null;
        }
        finally
        {
            if (_protection == null) observer.Dispose();
        }
    }

    private bool BoundSelector(string? selector)
        => string.IsNullOrWhiteSpace(selector) ||
           (WindowManager.TryParseHwnd(selector, out var hwnd) && hwnd == _protection!.Target.Hwnd);

    private BrokerResponse BackgroundRpc(string type, BrokerResponse? lease = null, string? state = null, string? action = null)
    {
        var bound = _protection!;
        static BrokerResponse Unavailable() => new() { ErrorCode = "broker_unavailable" };
        if (!Hud.Enabled || Hud.SessionId != bound.SessionId || Hud.BrokerInstanceId != bound.BrokerId)
            return Unavailable();
        var response = Hud.SendBackground(new BrokerRequest
        {
            Type = type, BrokerInstanceId = bound.BrokerId, SessionId = bound.SessionId, BackgroundTarget = bound.Target,
            LeaseId = lease?.LeaseId, BackgroundEpoch = lease?.BackgroundEpoch, ModeLabel = state, InputAction = action
        });
        if (response == null || response.BrokerInstanceId != bound.BrokerId) return Unavailable();
        if (!response.Ok) return response;
        if (response.SessionId != bound.SessionId) return Unavailable();
        if (type is "begin_background_write" or "check_background" or "finish_background_write" &&
            (lease == null || response.LeaseId != lease.LeaseId || response.BackgroundEpoch != lease.BackgroundEpoch))
            return Unavailable();
        return response;
    }

    private string? CheckProtection(string? selector, out WindowActivity activity, bool checkHud = true)
    {
        activity = default;
        var bound = _protection!;
        var id = bound.Target;
        if (!BoundSelector(selector)) return "target_conflict";
        if (checkHud && TryGetGuardFailure("background", out var failure, out _, out _, bound.BrokerId))
            return failure.ErrorCode ?? "hud_unavailable";
        if (!Hud.Enabled || Hud.SessionId != bound.SessionId || Hud.BrokerInstanceId != bound.BrokerId)
            return "broker_unavailable";
        if (!Windows.IsWindowAlive(id.Hwnd, id.ProcessId) || Windows.ReadIdentity(id.Hwnd) != id)
            return "window_identity_changed";
        var win = Windows.BuildWindowInfo(id.Hwnd);
        if (win == null || win.ProcessId != id.ProcessId) return "window_identity_changed";
        if (win.IsMinimized) return "window_minimized";
        activity = bound.Observer.Read();
        return activity.Block;
    }

    private string? Observe(string? selector, out Observation stamp)
    {
        stamp = default;
        if (CheckProtection(selector, out var state) is { } blocked) return blocked;
        var result = BackgroundRpc("background_status", state: "observing");
        if (!result.Ok) return result.ErrorCode ?? "broker_unavailable";
        stamp = new Observation(result.BackgroundRevision, state.Visits, Interlocked.Read(ref _observationEpoch));
        return null;
    }

    private ActionResult ProtectedDenied(string action, string code = "protected_background")
    {
        if (code is not ("broker_unavailable" or "hud_unavailable" or "stopped_by_user" or "paused_by_user"))
        {
            string state = code switch
            {
                "window_identity_changed" or "window_closed" => "target_closed",
                "target_busy" or "target_in_use" or "target_dialog" or "window_minimized" or "needs_observation" => code,
                _ => "denied"
            };
            BackgroundRpc("background_status", state: state);
        }
        var result = new ActionResult
        {
            Action = action, ErrorCode = code, Delivery = "blocked", Retryable = false,
            TargetHwndHex = ProtectedWindow, ForegroundImpact = "not_attempted", MayHaveApplied = false,
            Message = code switch
            {
                "provider_may_repeat" => "WinForms TextBox can raise duplicate change notifications for one edit. No input issued.",
                "provider_may_focus" => "The control may activate its window. No input issued.",
                _ => $"Protected background action blocked ({code}). No input issued."
            }
        };
        RecordActionAudit(result, null);
        return result;
    }

    private CaptureFrame CaptureBound(nint hwnd, CaptureRequestOptions options)
    {
        if (_protection == null) return Capture.CaptureWindow(hwnd, options);
        if (hwnd != _protection.Target.Hwnd || _protection.Observer.Read().Block != null)
            throw new InvalidOperationException("Target is no longer available.");
        var frame = Capture.CaptureWindow(hwnd, options with { WindowOnly = true });
        if (frame.Method is not ("printwindow" or "wgc")) throw new InvalidOperationException("Unscoped frame.");
        return frame;
    }

    public void Dispose()
    {
        _protection?.Observer.Dispose();
        (Hud as IDisposable)?.Dispose();
        (Capture as IDisposable)?.Dispose();
    }
}
