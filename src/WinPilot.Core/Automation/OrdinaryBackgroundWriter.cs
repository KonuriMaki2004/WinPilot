using WinPilot.Core.Broker;
using WinPilot.Core.Models;

namespace WinPilot.Core.Automation;

/// <summary>
/// Coordinate compatibility UIA and PostMessage writes with protected sessions.
/// The ordinary router acquires lazily, and releases before any foreground fallback.
/// A foreground batch already holding desktop_exclusive must validate that token
/// instead of requesting a second grant. A legacy HUD lacks this additional gate.
/// </summary>
internal sealed class OrdinaryBackgroundWriter(
    IHudBackend hud, nint hwnd, string action, ExecutionAuthorityToken? desktop, Func<string?>? externalCheck) : IDisposable
{
    private readonly string? _session = hud.SessionId;
    private readonly string? _broker = hud.BrokerInstanceId;
    private readonly WindowIdentity? _target = hud.RequiresBackgroundWriter ? WindowIdentity.Read(hwnd) : null;
    private BrokerResponse? _lease;
    private bool _began;
    private bool _disposed;

    private BrokerResponse? Send(string type) => hud.SendBackground(new BrokerRequest
    {
        Type = type, BackgroundTarget = _target, SessionId = _session, BrokerInstanceId = _broker,
        LeaseId = _lease?.LeaseId, BackgroundEpoch = _lease?.BackgroundEpoch, ModeLabel = "ordinary", InputAction = action
    });

    public string? Check()
    {
        if (externalCheck?.Invoke() is string abort) return abort;
        if (!hud.RequiresBackgroundWriter) return null;
        if (_disposed || _session == null || _broker == null || hud.SessionId != _session || hud.BrokerInstanceId != _broker)
            return "broker_unavailable";
        if (_target == null || _target != WindowIdentity.Read(hwnd)) return "window_identity_changed";
        if (desktop != null)
        {
            if (desktop.SessionId != _session || desktop.TargetHwnd != hwnd || desktop.TargetPid != _target.ProcessId)
                return "target_conflict";
            if (PilotSession.TryGetLeaseInvalidationError(hud.GetGuardStatus(), desktop, out var reason, out _))
                return reason ?? "lease_invalidated";
            return null;
        }

        if (_lease == null)
        {
            var grant = Send("acquire_background");
            if (grant?.Ok != true || grant.SessionId != _session || grant.BrokerInstanceId != _broker ||
                grant.BackgroundEpoch is not > 0 || string.IsNullOrEmpty(grant.LeaseId))
                return grant?.ErrorCode ?? "broker_unavailable";
            _lease = grant;
        }

        var result = Send(_began ? "check_background" : "begin_background_write");
        if (result?.Ok != true || result.SessionId != _session || result.BrokerInstanceId != _broker ||
            result.LeaseId != _lease.LeaseId || result.BackgroundEpoch != _lease.BackgroundEpoch)
            return result?.ErrorCode ?? "broker_unavailable";
        _began = true;
        return WindowIdentity.Read(hwnd) == _target ? null : "window_identity_changed";
    }

    public ActionResult Denied(string code) => new()
    {
        Action = action, Success = false, Retryable = false, ErrorCode = code,
        Delivery = _began ? "background_postmessage" : "blocked", TargetHwndHex = WindowManager.FormatHwnd(hwnd),
        MayHaveApplied = _began, BackgroundEpoch = _lease?.BackgroundEpoch,
        Message = _began ? "Background delivery may be partial. Inspect the target." : "No writer authorization."
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_lease != null) Send("release_background");
    }
}
