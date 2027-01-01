using System.Diagnostics;
using WinPilot.Core.Automation;
using WinPilot.Core.Native;

namespace WinPilot.Core.Broker;

public sealed partial class WinPilotBroker
{
    private sealed class BackgroundLease(WindowIdentity target, string application, long epoch, long expiresMs)
    {
        public readonly WindowIdentity Target = target;
        public readonly string Application = application;
        public readonly long Epoch = epoch;
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly long ExpiresMs = expiresMs;
        public bool Started;
        public bool InFlight;
        public bool Revoked;
    }

    private readonly Func<WindowIdentity, string?> _backgroundApplication;
    private long _backgroundEpoch;

    private static string? IdentifyApplication(WindowIdentity target)
    {
        try
        {
            if (target.Hwnd == 0 || target != WindowIdentity.Read(target.Hwnd) ||
                Win32.GetAncestor(target.Hwnd, Win32.GA_ROOT) != target.Hwnd) return null;
            using var process = Process.GetProcessById(target.ProcessId);
            return process.ProcessName;
        }
        catch { return null; }
    }

    private void RevokeWritersLocked(string reason)
    {
        foreach (var agent in _sessions.Values) RevokeWriterLocked(agent, reason);
    }

    private void RevokeWriterLocked(AgentSessionRecord agent, string reason)
    {
        if (agent.ProtectedTarget == null && agent.Writer == null) return;
        agent.BackgroundRevision++;
        agent.BackgroundState = reason;
        // Invalidating a token cannot undo a provider method already in progress.
        // Hold its slot until the call drains or its client dies/disconnects.
        if (agent.Writer is { InFlight: true } active) active.Revoked = true;
        else DropWriterLocked(agent);
        _stateEpoch++;
    }

    private void DropWriterLocked(AgentSessionRecord owner)
    {
        var lease = owner.Writer;
        owner.Writer = null;
        if (lease?.Started != true) return;

        // A different agent may have read before, or *during*, this write. It
        // can still read concurrently, but must refresh before its next write.
        // This covers both explicit release and clients lost in mid-delivery.
        foreach (var peer in _sessions.Values)
        {
            if (peer == owner || peer.ProtectedTarget == null) continue;
            if (peer.ProtectedTarget.ProcessId != lease.Target.ProcessId &&
                !string.Equals(peer.ProtectedApplication, lease.Application, StringComparison.OrdinalIgnoreCase)) continue;
            peer.BackgroundRevision++;
            peer.BackgroundState = "needs_observation";
            _stateEpoch++;
        }
    }

    /// <summary>
    /// Per-application writer gate. The server derives the resource from the verified
    /// process, never a client-supplied title. Separate processes running the same
    /// executable may edit one document, so they also serialize. The input epoch
    /// of a user typing in an unrelated foreground window is intentionally ignored.
    /// </summary>
    public BrokerResponse BackgroundCommand(string? connectionSession, BrokerRequest request)
    {
        if (connectionSession == null || connectionSession != request.SessionId)
            return Reject("session_mismatch", "The pipe does not own that session.");
        if (request.BrokerInstanceId != InstanceId)
            return Reject("broker_restarted", "The bound Broker is no longer available.");

        var target = request.BackgroundTarget;
        bool cleanup = request.Type is "release_background" or "finish_background_write" ||
            (request.Type == "background_status" && request.ModeLabel == "target_closed");
        string? application = target == null || cleanup ? null : _backgroundApplication(target);
        if (target == null || (!cleanup && string.IsNullOrEmpty(application)))
            return Reject("window_identity_changed", "The original window could not be verified.");

        lock (_stateLock)
        {
            long now = _monoMsProvider();
            SweepExpiredLocked(_utcNow(), now);
            if (!_sessions.TryGetValue(connectionSession, out var agent))
                return Reject("session_expired", "The session has expired.");
            if (agent.ClientSessionId == 0 || agent.ClientSessionId != target.SessionId)
                return Reject("session_mismatch", "Window and client must share a Windows session.");
            if (agent.ProtectedTarget != null && agent.ProtectedTarget != target)
                return Reject("target_conflict", "This session is bound to another window.");

            var lease = agent.Writer;
            BrokerResponse Success() => new()
            {
                Ok = true, BrokerInstanceId = InstanceId, SessionId = agent.SessionId,
                LeaseId = agent.Writer?.Id, BackgroundEpoch = agent.Writer?.Epoch,
                BackgroundRevision = agent.BackgroundRevision, StateEpoch = _stateEpoch,
                UserInputEpoch = _ownership.UserInputEpoch, LeaseEpoch = _leaseEpoch
            };
            void Publish(string state)
            {
                if (agent.BackgroundState == state) return;
                agent.BackgroundState = state;
                _stateEpoch++;
                NotifyStateChangedAsync();
            }

            if (request.Type is "check_background" or "begin_background_write" or "finish_background_write" or "release_background")
            {
                if (lease == null || lease.Target != target || lease.Epoch != request.BackgroundEpoch || lease.Id != request.LeaseId)
                    return Reject("lease_invalidated", "The background grant is no longer active.");
                if (request.Type == "release_background")
                {
                    DropWriterLocked(agent);
                    if (!lease.Revoked) Publish(StatusLabel(request.ModeLabel));
                    return Success();
                }
                if (request.Type == "finish_background_write")
                {
                    lease.InFlight = false;
                    if (lease.Revoked) DropWriterLocked(agent);
                }
                if (lease.Revoked)
                    return Reject("lease_invalidated", "The background grant was revoked.");
            }

            if (EffectiveStoppedLocked()) return Reject("stopped_by_user", "WinPilot was stopped.");
            if (EffectivePausedLocked() || agent.UserPaused || agent.ModelPaused)
                return Reject("paused_by_user", "WinPilot or this agent is paused.");

            switch (request.Type)
            {
                case "bind_background":
                    if (agent.Writer != null || _activeLease?.SessionId == connectionSession)
                        return Reject("lease_busy", "Cannot change policy with an active grant.");
                    agent.ProtectedTarget = target;
                    agent.ProtectedApplication = application;
                    Publish("ready");
                    return Success();

                case "background_status":
                    if (agent.ProtectedTarget == null) return Reject("target_unbound", "Bind the window first.");
                    Publish(StatusLabel(request.ModeLabel));
                    return Success();

                case "acquire_background":
                    if (agent.ProtectedTarget == null && request.ModeLabel != "ordinary")
                        return Reject("target_unbound", "Bind the window first.");
                    if (_activeLease != null || lease != null || _sessions.Values.Any(s =>
                            s.Writer is { } active && (active.Target.ProcessId == target.ProcessId ||
                                string.Equals(active.Application, application, StringComparison.OrdinalIgnoreCase))))
                    {
                        Publish("target_busy");
                        return Reject("target_busy", "Another writer holds the application. Observe again before writing.");
                    }
                    agent.Writer = new BackgroundLease(target, application!, ++_backgroundEpoch,
                        now + BrokerIpcConstants.HardMaxDesktopLeaseMs);
                    Publish("writing");
                    return Success();

                case "begin_background_write":
                    if (lease!.InFlight) return Reject("target_busy", "Delivery is already in progress.");
                    lease.Started = true;
                    lease.InFlight = true;
                    Publish(request.InputAction == "type" ? "uia_value" : request.InputAction == "click" ? "uia_invoke" : "writing");
                    return Success();

                case "check_background":
                case "finish_background_write":
                    return Success();
                default:
                    return Reject("unknown_command", "Unknown background command.");
            }
        }
    }

    // Only fixed state codes reach the HUD. Never use command text, control labels or document titles.
    private static string StatusLabel(string? state) => state switch
    {
        "uia_delivery_unknown" or "uia_value_rejected" or "expectation_unknown" => "delivery_unknown",
        "window_identity_changed" or "window_closed" => "target_closed",
        "lease_invalidated" => "lease_expired",
        "foreground_unknown" => "needs_observation",
        "observing" or "target_busy" or "target_in_use" or "target_dialog" or "lease_expired" or
        "foreground_changed" or "window_minimized" or "needs_observation" or "denied" or
        "uia_invoke" or "uia_value" or "target_closed" or "delivery_unknown" => state,
        _ => "ready"
    };
}
