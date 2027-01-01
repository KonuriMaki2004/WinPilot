using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using WinPilot.Core.Automation;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Broker;

/// <summary>
/// Authoritative Multi-Agent WinPilot Coordinator (Broker).
/// Independent of WPF Dispatcher: owns Session Registry, Desktop Exclusive Lease Arbitration,
/// Monotonic LeaseEpoch, User Safety Locks, OS-Handle Orphan Reclamation, and Serialized Execution Gate.
/// </summary>
public sealed partial class WinPilotBroker : IDisposable
{
    private sealed class AgentSessionRecord
    {
        public required string SessionId { get; init; }
        public required string AgentName { get; set; }
        public required string CursorTheme { get; set; }
        public uint ClientPid { get; init; }
        public uint ClientSessionId { get; init; }
        public long ProcessCreationTicks { get; init; }
        public DateTime ConnectedUtc { get; init; }
        public DateTime LastHeartbeatUtc { get; set; }
        public long LastHeartbeatMonoMs { get; set; }
        public string ActionText { get; set; } = string.Empty;
        public bool UserPaused { get; set; }
        public bool ModelPaused { get; set; }
        public WindowIdentity? ProtectedTarget { get; set; }
        public string? ProtectedApplication { get; set; }
        public BackgroundLease? Writer { get; set; }
        public string? BackgroundState { get; set; }
        public long BackgroundRevision { get; set; }
        public SafeWaitHandle? ProcessWaitHandle { get; set; }
        public RegisteredWaitHandle? RegisteredExitWait { get; set; }
        public EventWaitHandle? ProcessExitSignal { get; set; }
    }

    private sealed class ActiveDesktopLease
    {
        public required string LeaseId { get; init; }
        public required string SessionId { get; init; }
        public required string AgentName { get; init; }
        public required long LeaseEpoch { get; init; }
        public required long AcquiredUserInputEpoch { get; init; }
        public IntPtr TargetHwnd { get; init; }
        public int TargetPid { get; init; }
        public string? TargetProcess { get; init; }
        public DateTime AcquiredUtc { get; init; }
        public DateTime ExpiresUtc { get; set; }
        public DateTime HardDeadlineUtc { get; init; }
        public long ExpiresMonoMs { get; set; }
        public long HardDeadlineMonoMs { get; init; }
    }

    private readonly object _stateLock = new();
    private readonly object _execLock = new();
    private readonly Dictionary<string, AgentSessionRecord> _sessions = new(StringComparer.Ordinal);
    private readonly IInputOwnershipSource _ownership;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<long> _monoMsProvider;
    private readonly Func<IntPtr, int, bool>? _isWindowAlive;
    private readonly Timer? _watchdogTimer;
    private ActiveDesktopLease? _activeLease;

    private long _stateEpoch = 1;
    private long _leaseEpoch = 1;
    private long _sessionSeq;
    private long _leaseSeq;

    // Authoritative user locks — NEVER clearable by IPC agents (C05)
    private bool _userPaused;
    private bool _userStopped;
    private bool _userBgOnlyLock;

    // Model-level locks
    private bool _modelPaused;
    private bool _modelStopped;
    private bool _modelBgOnlyLock;

    private string _lastActiveAgentName = "Gemini";
    private string _lastActiveCursorTheme = "gemini";
    private string _lastActionText = string.Empty;
    private string _lastModeLabel = "auto";
    private bool _disposed;

    public event Action? StateChanged;

    public WinPilotBroker(
        IInputOwnershipSource? ownership = null,
        Func<DateTime>? utcNowProvider = null,
        bool enableWatchdog = true,
        AuditLogger? auditLogger = null,
        Func<long>? monotonicMsProvider = null,
        Func<IntPtr, int, bool>? isWindowAlive = null,
        Func<WindowIdentity, string?>? backgroundApplication = null)
    {
        InstanceId = Guid.NewGuid().ToString("N")[..12];
        _ownership = ownership ?? new InputOwnershipMonitor(startHooks: false);
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _monoMsProvider = monotonicMsProvider ?? (() => Environment.TickCount64);
        _isWindowAlive = isWindowAlive;
        _backgroundApplication = backgroundApplication ?? IdentifyApplication;
        Audit = auditLogger ?? new AuditLogger();

        if (enableWatchdog)
        {
            _watchdogTimer = new Timer(_ => SweepExpired(), null, 500, 500);
        }
    }

    /// <summary>
    /// Pure monotonic millisecond clock (Environment.TickCount64 in production, injectable monotonicMsProvider in tests).
    /// Completely decoupled from UTC wall clock so NTP forward/backward jumps NEVER distort Lease or Session TTLs (C02.rollback, X02, X13).
    /// </summary>
    private long GetMonotonicMsLocked(DateTime _) => _monoMsProvider();

    public string InstanceId { get; }
    public IntPtr InputTag => _ownership.InputTag;
    public long UserInputEpoch => _ownership.UserInputEpoch;
    public bool OwnershipMonitorHealthy => _ownership.IsHealthy;
    public AuditLogger Audit { get; }

    public long StateEpoch { get { lock (_stateLock) return _stateEpoch; } }
    public long LeaseEpoch { get { lock (_stateLock) return _leaseEpoch; } }

    public bool EffectivePaused { get { lock (_stateLock) return _userPaused || _modelPaused; } }
    public bool EffectiveStopped { get { lock (_stateLock) return _userStopped || _modelStopped; } }
    public bool EffectiveBgOnlyLock { get { lock (_stateLock) return _userBgOnlyLock || _modelBgOnlyLock; } }

    // --- Authoritative User Actions (Physical HUD Buttons & Global Hotkey Ctrl+Alt+Esc) ---

    public void TriggerUserPauseToggle()
    {
        lock (_stateLock)
        {
            _stateEpoch++;
            if (_userStopped || _modelStopped)
            {
                _userStopped = false;
                _modelStopped = false;
                _userPaused = false;
                _modelPaused = false;
                foreach (var s in _sessions.Values) { s.UserPaused = false; s.ModelPaused = false; }
            }
            else if (_userPaused || _modelPaused)
            {
                _userPaused = false;
                _modelPaused = false;
                foreach (var s in _sessions.Values) { s.UserPaused = false; s.ModelPaused = false; }
            }
            else
            {
                _userPaused = true;
                RevokeWritersLocked("paused_by_user");
                RevokeActiveLeaseLocked("paused_by_user");
            }
        }
        NotifyStateChanged();
    }

    public void TriggerUserEmergencyStop()
    {
        lock (_stateLock)
        {
            _stateEpoch++;
            _userStopped = true;
            _userPaused = true;
            RevokeWritersLocked("stopped_by_user");
            RevokeActiveLeaseLocked("stopped_by_user");
        }
        NotifyStateChanged();
    }

    public void TriggerUserBackgroundLockToggle()
    {
        lock (_stateLock)
        {
            _stateEpoch++;
            _userBgOnlyLock = !_userBgOnlyLock;
            if (!_userBgOnlyLock)
            {
                _modelBgOnlyLock = false;
            }
            else
            {
                // Locking background-only immediately revokes any foreground desktop lease
                RevokeActiveLeaseLocked("background_only_locked");
            }
        }
        NotifyStateChanged();
    }

    public void TriggerUserAgentPauseToggle(string sessionId)
    {
        lock (_stateLock)
        {
            if (!_sessions.TryGetValue(sessionId, out var rec)) return;
            _stateEpoch++;
            rec.UserPaused = !rec.UserPaused;
            if (rec.UserPaused) RevokeWriterLocked(rec, "agent_paused_by_user");
            if (!rec.UserPaused) rec.ModelPaused = false;
            if (rec.UserPaused && _activeLease?.SessionId == sessionId)
            {
                RevokeActiveLeaseLocked("agent_paused_by_user");
            }
        }
        NotifyStateChanged();
    }

    // --- Model / IPC Safety Commands (Cannot Override User Locks: C05) ---

    public (bool ok, string? errorCode, string? message) TryModelPause(string? sessionId = null)
    {
        lock (_stateLock)
        {
            _stateEpoch++;
            if (!string.IsNullOrWhiteSpace(sessionId) && _sessions.TryGetValue(sessionId, out var rec))
            {
                rec.ModelPaused = true;
                RevokeWriterLocked(rec, "agent_paused");
                if (_activeLease?.SessionId == sessionId)
                    RevokeActiveLeaseLocked("agent_paused");
            }
            else
            {
                _modelPaused = true;
                RevokeWritersLocked("paused");
                RevokeActiveLeaseLocked("paused");
            }
        }
        NotifyStateChanged();
        return (true, null, null);
    }

    public (bool ok, string? errorCode, string? message) TryModelResume(string? sessionId = null)
    {
        lock (_stateLock)
        {
            if (_userStopped || _userPaused)
            {
                return (false, "user_lock_active", "User pause or emergency stop is active. Only the user can resume via the HUD.");
            }

            if (!string.IsNullOrWhiteSpace(sessionId) && _sessions.TryGetValue(sessionId, out var rec))
            {
                if (rec.UserPaused)
                    return (false, "user_lock_active", $"Agent '{rec.AgentName}' was paused by the user. Only the user can resume it on the HUD.");
                _stateEpoch++;
                rec.ModelPaused = false;
            }
            else
            {
                _stateEpoch++;
                _modelPaused = false;
                _modelStopped = false;
            }
        }
        NotifyStateChanged();
        return (true, null, null);
    }

    public void ModelStop()
    {
        lock (_stateLock)
        {
            _stateEpoch++;
            _modelStopped = true;
            _modelPaused = true;
            RevokeWritersLocked("stopped");
            RevokeActiveLeaseLocked("stopped");
        }
        NotifyStateChanged();
    }

    public (bool ok, string? errorCode, string? message) TrySetModelBgOnlyLock(bool enable)
    {
        lock (_stateLock)
        {
            if (!enable && _userBgOnlyLock)
            {
                return (false, "user_lock_active", "Cannot disable user background-only lock via IPC; user must toggle it on the HUD.");
            }
            _stateEpoch++;
            _modelBgOnlyLock = enable;
            if (enable) RevokeActiveLeaseLocked("background_only_locked");
        }
        NotifyStateChanged();
        return (true, null, null);
    }

    public void UpdateVisualMetadata(string? sessionId, string? agentName, string? cursorTheme, string? actionText, string? modeLabel)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(agentName))
                _lastActiveAgentName = agentName.Trim();

            _lastActiveCursorTheme = CursorThemeResolver.Resolve(_lastActiveAgentName, cursorTheme);

            if (!string.IsNullOrWhiteSpace(actionText))
                _lastActionText = actionText;
            if (!string.IsNullOrWhiteSpace(modeLabel))
                _lastModeLabel = modeLabel;

            if (!string.IsNullOrWhiteSpace(sessionId) && _sessions.TryGetValue(sessionId, out var rec))
            {
                DateTime now = _utcNow();
                rec.LastHeartbeatUtc = now;
                rec.LastHeartbeatMonoMs = GetMonotonicMsLocked(now);
                if (!string.IsNullOrWhiteSpace(agentName)) rec.AgentName = agentName.Trim();
                rec.CursorTheme = CursorThemeResolver.Resolve(rec.AgentName, cursorTheme ?? rec.CursorTheme);
                if (!string.IsNullOrWhiteSpace(actionText)) rec.ActionText = actionText;
            }
        }
    }

    // --- Session Lifecycle & OS Process Exit Monitoring (C01) ---

    public BrokerResponse RegisterSession(
        string agentName,
        string? cursorTheme,
        uint verifiedClientPid,
        uint verifiedClientSessionId,
        bool attachOsProcessExitWatch = true)
    {
        string cleanName = string.IsNullOrWhiteSpace(agentName) ? "Gemini" : agentName.Trim();
        string theme = CursorThemeResolver.Resolve(cleanName, cursorTheme);
        string sessionId = $"sess_{InstanceId}_{Interlocked.Increment(ref _sessionSeq):D4}";
        DateTime now = _utcNow();
        long creationTicks = verifiedClientPid != 0 ? Win32.TryGetProcessCreationTicks(verifiedClientPid) : 0;

        var rec = new AgentSessionRecord
        {
            SessionId = sessionId,
            AgentName = cleanName,
            CursorTheme = theme,
            ClientPid = verifiedClientPid,
            ClientSessionId = verifiedClientSessionId,
            ProcessCreationTicks = creationTicks,
            ConnectedUtc = now,
            LastHeartbeatUtc = now
        };

        if (attachOsProcessExitWatch && verifiedClientPid != 0 && verifiedClientPid != (uint)Environment.ProcessId)
        {
            AttachProcessExitWatcher(rec);
        }

        lock (_stateLock)
        {
            rec.LastHeartbeatMonoMs = GetMonotonicMsLocked(now);
            _sessions[sessionId] = rec;
            _lastActiveAgentName = cleanName;
            _lastActiveCursorTheme = theme;
            _stateEpoch++;
        }

        NotifyStateChanged();
        return new BrokerResponse
        {
            Ok = true,
            BrokerInstanceId = InstanceId,
            SessionId = sessionId,
            LeaseEpoch = LeaseEpoch,
            StateEpoch = StateEpoch,
            UserInputEpoch = UserInputEpoch,
            InputTag = InputTag.ToInt64(),
            Status = BuildStatusSnapshot()
        };
    }

    public BrokerResponse Heartbeat(string sessionId, string? brokerInstanceId, string? actionText = null)
    {
        if (!string.IsNullOrWhiteSpace(brokerInstanceId) && !string.Equals(brokerInstanceId, InstanceId, StringComparison.Ordinal))
        {
            return Reject("broker_restarted", "Broker restarted; re-register session before acting.");
        }

        lock (_stateLock)
        {
            DateTime now = _utcNow();
            long nowMono = GetMonotonicMsLocked(now);
            SweepExpiredLocked(now, nowMono);
            if (!_sessions.TryGetValue(sessionId, out var rec))
            {
                return Reject("session_expired", $"Session '{sessionId}' is no longer registered.");
            }
            rec.LastHeartbeatUtc = now;
            rec.LastHeartbeatMonoMs = nowMono;
            if (!string.IsNullOrWhiteSpace(actionText)) rec.ActionText = actionText;
            // NOTE: Heartbeat ONLY refreshes Session TTL; it NEVER extends DesktopLease HardDeadlineMonoMs!
        }

        return new BrokerResponse
        {
            Ok = true,
            BrokerInstanceId = InstanceId,
            SessionId = sessionId,
            LeaseEpoch = LeaseEpoch,
            StateEpoch = StateEpoch,
            UserInputEpoch = UserInputEpoch,
            InputTag = InputTag.ToInt64(),
            Status = BuildStatusSnapshot()
        };
    }

    public void UnregisterSession(string sessionId, string reason = "disconnected")
    {
        AgentSessionRecord? removed = null;
        bool changed = false;
        lock (_stateLock)
        {
            if (_sessions.Remove(sessionId, out removed))
            {
                DropWriterLocked(removed);
                changed = true;
                _stateEpoch++;
            }
            if (_activeLease != null && string.Equals(_activeLease.SessionId, sessionId, StringComparison.Ordinal))
            {
                RevokeActiveLeaseLocked(reason);
                changed = true;
            }
        }

        DisposeSessionWatchers(removed);
        if (changed) NotifyStateChanged();
    }

    /// <summary>
    /// Simulates or handles OS client process death (also triggered automatically by RegisterWaitForSingleObject).
    /// Immediately revokes any lease held by the dead client process without waiting for TTL!
    /// </summary>
    public void OnClientProcessExited(string sessionId)
    {
        UnregisterSession(sessionId, "client_process_exited");
    }

    // --- Desktop Exclusive Lease Arbitration (C02, C03, C04, C05) ---

    public BrokerResponse AcquireDesktopLease(
        string sessionId,
        string? brokerInstanceId,
        IntPtr targetHwnd,
        int targetPid,
        string? targetProcess,
        int requestedTtlMs = BrokerIpcConstants.HardMaxDesktopLeaseMs)
    {
        if (!string.IsNullOrWhiteSpace(brokerInstanceId) && !string.Equals(brokerInstanceId, InstanceId, StringComparison.Ordinal))
        {
            return Reject("broker_restarted", "Broker instance changed; session and previous leases are invalid.");
        }

        int ttlMs = Math.Clamp(requestedTtlMs, 200, BrokerIpcConstants.HardMaxDesktopLeaseMs);

        lock (_stateLock)
        {
            DateTime now = _utcNow();
            long nowMono = GetMonotonicMsLocked(now);
            SweepExpiredLocked(now, nowMono);

            if (EffectiveStoppedLocked())
                return Reject("stopped_by_user", "User emergency stop is active.");
            if (EffectivePausedLocked())
                return Reject("paused_by_user", "WinPilot is paused.");
            if (EffectiveBgOnlyLockLocked())
                return Reject("background_only_locked", "Foreground desktop lease cannot be acquired while background-only lock is active.");

            if (!_sessions.TryGetValue(sessionId, out var session))
                return Reject("session_expired", $"Session '{sessionId}' is not active.");
            if (session.UserPaused || session.ModelPaused)
                return Reject("paused_by_user", $"Agent '{session.AgentName}' is paused.");

            if (session.ProtectedTarget != null)
                return Reject("protected_background", "A window-bound background session cannot acquire the desktop.");
            if (_sessions.Values.Any(s => s.Writer != null))
                return Reject("target_busy", "Wait for active background writes to finish.");

            if (_activeLease != null)
            {
                if (!string.Equals(_activeLease.SessionId, sessionId, StringComparison.Ordinal))
                {
                    return new BrokerResponse
                    {
                        Ok = false,
                        BrokerInstanceId = InstanceId,
                        LeaseEpoch = _leaseEpoch,
                        StateEpoch = _stateEpoch,
                        UserInputEpoch = UserInputEpoch,
                        ErrorCode = "lease_busy",
                        Retryable = true,
                        Message = $"Desktop exclusive lease is currently held by agent '{_activeLease.AgentName}' (epoch {_activeLease.LeaseEpoch}).",
                        Status = BuildStatusSnapshotLocked()
                    };
                }

                // Same session re-acquiring replaces its old lease with a fresh monotonic epoch
                RevokeActiveLeaseLocked("replaced");
            }

            long epoch = ++_leaseEpoch;
            long userEpoch = _ownership.UserInputEpoch;
            string leaseId = $"lease_{InstanceId}_{Interlocked.Increment(ref _leaseSeq):D5}";
            var deadline = now.AddMilliseconds(ttlMs);
            long deadlineMono = nowMono + ttlMs;

            _activeLease = new ActiveDesktopLease
            {
                LeaseId = leaseId,
                SessionId = sessionId,
                AgentName = session.AgentName,
                LeaseEpoch = epoch,
                AcquiredUserInputEpoch = userEpoch,
                TargetHwnd = targetHwnd,
                TargetPid = targetPid,
                TargetProcess = targetProcess,
                AcquiredUtc = now,
                ExpiresUtc = deadline,
                HardDeadlineUtc = deadline,
                ExpiresMonoMs = deadlineMono,
                HardDeadlineMonoMs = deadlineMono
            };

            session.LastHeartbeatUtc = now;
            session.LastHeartbeatMonoMs = nowMono;
            _lastActiveAgentName = session.AgentName;
            _lastActiveCursorTheme = session.CursorTheme;
            _stateEpoch++;

            var resp = new BrokerResponse
            {
                Ok = true,
                BrokerInstanceId = InstanceId,
                SessionId = sessionId,
                LeaseId = leaseId,
                LeaseEpoch = epoch,
                StateEpoch = _stateEpoch,
                UserInputEpoch = userEpoch,
                InputTag = InputTag.ToInt64(),
                Status = BuildStatusSnapshotLocked()
            };
            NotifyStateChangedAsync();
            return resp;
        }
    }

    public BrokerResponse ReleaseDesktopLease(string sessionId, string? leaseId, string? brokerInstanceId)
    {
        if (!string.IsNullOrWhiteSpace(brokerInstanceId) && !string.Equals(brokerInstanceId, InstanceId, StringComparison.Ordinal))
        {
            return Reject("broker_restarted", "Broker instance changed.");
        }

        bool released = false;
        lock (_stateLock)
        {
            if (_activeLease != null &&
                string.Equals(_activeLease.SessionId, sessionId, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(leaseId) || string.Equals(_activeLease.LeaseId, leaseId, StringComparison.Ordinal)))
            {
                RevokeActiveLeaseLocked("released");
                released = true;
            }
        }

        if (released) NotifyStateChanged();
        return new BrokerResponse
        {
            Ok = true,
            BrokerInstanceId = InstanceId,
            SessionId = sessionId,
            LeaseEpoch = LeaseEpoch,
            StateEpoch = StateEpoch,
            UserInputEpoch = UserInputEpoch,
            Status = BuildStatusSnapshot()
        };
    }

    /// <summary>
    /// Validates an execution authority token immediately before ANY foreground Win32 input.
    /// Rejects stale/suspended MCP processes (C02), rival agents (C03), restarted brokers (C04),
    /// user locks (C05), and mid-flight user input takeover (A04/A05).
    /// </summary>
    public (bool valid, string? errorCode, string? message) ValidateExecutionToken(ExecutionAuthorityToken token)
    {
        if (!string.Equals(token.BrokerInstanceId, InstanceId, StringComparison.Ordinal))
            return (false, "broker_restarted", "Broker restarted; execution token is no longer valid.");

        if (token.AbortOnUserInput && !_ownership.IsHealthy)
            return (false, "input_monitor_unhealthy", "Low-level input ownership monitor is unhealthy; foreground execution halted fail-closed.");

        lock (_stateLock)
        {
            DateTime now = _utcNow();
            long nowMono = GetMonotonicMsLocked(now);
            SweepExpiredLocked(now, nowMono);

            if (EffectiveStoppedLocked())
                return (false, "stopped_by_user", "User emergency stop is active.");
            if (EffectivePausedLocked())
                return (false, "paused_by_user", "WinPilot is paused.");
            if (EffectiveBgOnlyLockLocked())
                return (false, "background_only_locked", "Foreground action blocked by background-only lock.");

            if (!_sessions.TryGetValue(token.SessionId, out var session))
                return (false, "session_expired", "Agent session expired or disconnected.");
            if (session.UserPaused || session.ModelPaused)
                return (false, "paused_by_user", $"Agent '{session.AgentName}' is paused.");

            if (_activeLease == null)
                return (false, "lease_expired", "Desktop exclusive lease expired or was revoked.");
            if (!string.Equals(_activeLease.LeaseId, token.LeaseId, StringComparison.Ordinal) ||
                !string.Equals(_activeLease.SessionId, token.SessionId, StringComparison.Ordinal) ||
                _activeLease.LeaseEpoch != token.LeaseEpoch)
            {
                return (false, "lease_revoked", $"Lease epoch mismatch (expected {_activeLease.LeaseEpoch}, token {token.LeaseEpoch}).");
            }

            // Enforce monotonic hard deadline (immune to UTC wall-clock rollbacks: C02.rollback!)
            if (nowMono >= _activeLease.ExpiresMonoMs || nowMono >= _activeLease.HardDeadlineMonoMs)
            {
                RevokeActiveLeaseLocked("lease_expired");
                return (false, "lease_expired", "Desktop exclusive lease exceeded its monotonic TTL hard cap.");
            }

            // Strict P0-3 TargetBinding validation: verify BOTH HWND AND PID match leased target!
            if (_activeLease.TargetHwnd != IntPtr.Zero && token.TargetHwnd != _activeLease.TargetHwnd)
                return (false, "target_conflict", "Action target HWND does not match leased TargetBinding.");

            if (_activeLease.TargetPid > 0 && token.TargetPid != _activeLease.TargetPid)
                return (false, "target_conflict", $"Action target PID ({token.TargetPid}) does not match leased PID ({_activeLease.TargetPid}).");

            if (_isWindowAlive != null && _activeLease.TargetHwnd != IntPtr.Zero && _activeLease.TargetPid > 0 &&
                !_isWindowAlive(_activeLease.TargetHwnd, _activeLease.TargetPid))
            {
                RevokeActiveLeaseLocked("window_closed");
                return (false, "window_closed", "Leased target window closed or its HWND was recycled to a different process.");
            }

            if (token.AbortOnUserInput && _ownership.HasUserIntervenedSince(token.CapturedUserInputEpoch))
            {
                RevokeActiveLeaseLocked("user_interrupted");
                return (false, "user_interrupted", "User or external input detected; foreground execution aborted immediately.");
            }

            return (true, null, null);
        }
    }

    /// <summary>
    /// Creates a live revocable authority check delegate bound to a specific ExecutionAuthorityToken
    /// so every sub-step checkpoint (move->down, between Unicode chunks, before focus/cursor restore)
    /// instantaneously honors Emergency Stop, per-agent pause, disconnect, TTL expiry, and user takeover (P0-1).
    /// </summary>
    public Func<string?> CreateRevocableAbortCheck(ExecutionAuthorityToken token)
        => () =>
        {
            var (valid, code, _) = ValidateExecutionToken(token);
            return valid ? null : (code ?? "lease_revoked");
        };

    /// <summary>
    /// Serialized authoritative execution gate inside the Broker (with revocable mid-action check passed to executor).
    /// </summary>
    public ActionResult ExecuteForegroundAuthoritative(
        ExecutionAuthorityToken token,
        string actionName,
        Func<ActionResult> executor)
        => ExecuteForegroundAuthoritative(token, actionName, _ => executor());

    public ActionResult ExecuteForegroundAuthoritative(
        ExecutionAuthorityToken token,
        string actionName,
        Func<Func<string?>, ActionResult> executor)
    {
        var sw = Stopwatch.StartNew();
        lock (_execLock)
        {
            var (valid, errCode, errMsg) = ValidateExecutionToken(token);
            if (!valid)
            {
                bool isUserInt = errCode == "user_interrupted";
                var denied = new ActionResult
                {
                    Success = false,
                    Action = actionName,
                    Delivery = errCode is "stopped_by_user" or "paused_by_user" ? "paused" : "blocked",
                    ErrorCode = errCode,
                    Retryable = isUserInt ? false : (errCode == "lease_busy"),
                    FocusRestored = isUserInt ? false : null,
                    CursorRestored = isUserInt ? false : null,
                    Message = errMsg ?? "Broker rejected execution.",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
                RecordAudit(token, actionName, denied);
                return denied;
            }

            var abortCheck = CreateRevocableAbortCheck(token);
            var result = executor(abortCheck);
            RecordAudit(token, actionName, result);
            return result;
        }
    }

    public void SweepExpired()
    {
        bool changed;
        lock (_stateLock)
        {
            DateTime now = _utcNow();
            changed = SweepExpiredLocked(now, GetMonotonicMsLocked(now));
        }
        if (changed) NotifyStateChanged();
    }

    public HudStatusResponse BuildStatusSnapshot(bool visible = false, string language = "en", string? languageSource = null, string? errorCode = null, string? message = null)
    {
        lock (_stateLock)
        {
            DateTime now = _utcNow();
            SweepExpiredLocked(now, GetMonotonicMsLocked(now));
            return BuildStatusSnapshotLocked(visible, language, languageSource, errorCode, message);
        }
    }

    private HudStatusResponse BuildStatusSnapshotLocked(bool visible = false, string language = "en", string? languageSource = null, string? errorCode = null, string? message = null)
    {
        var activeSessions = _sessions.Values
            .OrderByDescending(s => _activeLease?.SessionId == s.SessionId)
            .ThenByDescending(s => s.LastHeartbeatUtc)
            .Select(s => new AgentSessionSummary
            {
                SessionId = s.SessionId,
                AgentName = s.AgentName,
                CursorTheme = s.CursorTheme,
                ClientPid = (int)s.ClientPid,
                Paused = s.UserPaused || s.ModelPaused || EffectivePausedLocked(),
                UserPaused = s.UserPaused || _userPaused,
                HoldsLease = _activeLease?.SessionId == s.SessionId,
                ProtectedWindow = s.ProtectedTarget?.HwndHex,
                BackgroundState = s.BackgroundState,
                BackgroundRevision = s.BackgroundRevision,
                ActionText = s.ActionText,
                LastSeenUtc = s.LastHeartbeatUtc
            })
            .ToList();

        DesktopLeaseSummary? leaseSummary = _activeLease == null ? null : new DesktopLeaseSummary
        {
            LeaseId = _activeLease.LeaseId,
            SessionId = _activeLease.SessionId,
            AgentName = _activeLease.AgentName,
            LeaseEpoch = _activeLease.LeaseEpoch,
            AcquiredUserInputEpoch = _activeLease.AcquiredUserInputEpoch,
            TargetHwndHex = _activeLease.TargetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(_activeLease.TargetHwnd) : null,
            ExpiresUtc = _activeLease.ExpiresUtc,
            HardDeadlineUtc = _activeLease.HardDeadlineUtc
        };

        string displayAgent = _activeLease?.AgentName ?? _lastActiveAgentName;
        string displayTheme = _activeLease != null && _sessions.TryGetValue(_activeLease.SessionId, out var leaseSess)
            ? leaseSess.CursorTheme
            : _lastActiveCursorTheme;

        return new HudStatusResponse
        {
            Ok = true,
            InstanceId = InstanceId,
            StateEpoch = _stateEpoch,
            LeaseEpoch = _leaseEpoch,
            UserInputEpoch = _ownership.UserInputEpoch,
            InputTag = _ownership.InputTag.ToInt64(),
            ErrorCode = errorCode,
            Message = message,
            Visible = visible,
            Paused = EffectivePausedLocked(),
            Stopped = EffectiveStoppedLocked(),
            BackgroundOnlyLock = EffectiveBgOnlyLockLocked(),
            UserPaused = _userPaused,
            UserStopped = _userStopped,
            UserBackgroundOnlyLock = _userBgOnlyLock,
            AgentName = displayAgent,
            CursorTheme = displayTheme,
            ActionText = _lastActionText,
            ModeLabel = _lastModeLabel,
            Language = language,
            LanguageSource = languageSource,
            ActiveLease = leaseSummary,
            SupportsBackgroundProtection = true,
            Sessions = activeSessions.Count > 0 ? activeSessions : null
        };
    }

    private bool SweepExpiredLocked(DateTime now, long nowMono)
    {
        bool changed = false;

        if (_activeLease != null && (nowMono >= _activeLease.ExpiresMonoMs || nowMono >= _activeLease.HardDeadlineMonoMs))
        {
            RevokeActiveLeaseLocked("lease_expired");
            changed = true;
        }

        List<AgentSessionRecord>? dead = null;
        foreach (var s in _sessions.Values)
        {
            if (s.Writer is { Revoked: false } writer && nowMono >= writer.ExpiresMs)
            {
                RevokeWriterLocked(s, "lease_expired");
                changed = true;
            }
            if ((nowMono - s.LastHeartbeatMonoMs) > BrokerIpcConstants.DefaultSessionTtlMs)
            {
                dead ??= new List<AgentSessionRecord>();
                dead.Add(s);
            }
        }

        if (dead != null)
        {
            foreach (var s in dead)
            {
                _sessions.Remove(s.SessionId);
                DropWriterLocked(s);
                if (_activeLease?.SessionId == s.SessionId)
                    RevokeActiveLeaseLocked("session_timeout");
                DisposeSessionWatchers(s);
                _stateEpoch++;
                changed = true;
            }
        }

        return changed;
    }

    private void RevokeActiveLeaseLocked(string reason)
    {
        if (_activeLease == null) return;
        _activeLease = null;
        _leaseEpoch++;
        _stateEpoch++;
        _ = reason;
    }

    private void AttachProcessExitWatcher(AgentSessionRecord rec)
    {
        try
        {
            IntPtr hProc = Win32.OpenProcess(Win32.SYNCHRONIZE | Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, rec.ClientPid);
            if (hProc == IntPtr.Zero) return;

            var safeHandle = new SafeWaitHandle(hProc, ownsHandle: true);
            // Verify process creation time matches so PID reuse before OpenProcess cannot bind wrong process
            if (rec.ProcessCreationTicks != 0 &&
                Win32.GetProcessTimes(hProc, out long actualCreation, out _, out _, out _) &&
                actualCreation != rec.ProcessCreationTicks)
            {
                safeHandle.Dispose();
                return;
            }

            var waitObj = new ProcessWaitObject(safeHandle);
            rec.ProcessWaitHandle = safeHandle;
            rec.ProcessExitSignal = waitObj;
            rec.RegisteredExitWait = ThreadPool.RegisterWaitForSingleObject(
                waitObj,
                (state, timedOut) =>
                {
                    if (!timedOut && state is string sid)
                    {
                        // Non-blocking revocation trigger when OS signals process handle exit
                        Task.Run(() => OnClientProcessExited(sid));
                    }
                },
                rec.SessionId,
                Timeout.Infinite,
                executeOnlyOnce: true);
        }
        catch
        {
            // Fall back cleanly to Pipe EOF + Session TTL
        }
    }

    private static void DisposeSessionWatchers(AgentSessionRecord? rec)
    {
        if (rec == null) return;
        try { rec.RegisteredExitWait?.Unregister(null); } catch { }
        try { rec.ProcessExitSignal?.Dispose(); } catch { }
        try { rec.ProcessWaitHandle?.Dispose(); } catch { }
        rec.RegisteredExitWait = null;
        rec.ProcessExitSignal = null;
        rec.ProcessWaitHandle = null;
    }

    private void RecordAudit(ExecutionAuthorityToken token, string actionName, ActionResult res)
    {
        string agentName = _lastActiveAgentName;
        string? targetProcess = null;
        lock (_stateLock)
        {
            if (_sessions.TryGetValue(token.SessionId, out var s))
                agentName = s.AgentName;
            if (_activeLease != null && _activeLease.SessionId == token.SessionId)
                targetProcess = _activeLease.TargetProcess;
        }

        Audit.Record(new AuditEvent
        {
            ActionId = AuditLogger.NextActionId(),
            Agent = agentName,
            SessionId = token.SessionId,
            BrokerInstanceId = InstanceId,
            LeaseEpoch = token.LeaseEpoch,
            UserInputEpoch = _ownership.UserInputEpoch,
            TargetHwnd = res.TargetHwndHex ?? (token.TargetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(token.TargetHwnd) : null),
            TargetProcess = targetProcess,
            Action = actionName,
            Delivery = res.Delivery,
            VerificationStatus = res.Verification?.Status ?? "not_requested",
            Success = res.Success,
            ErrorCode = res.ErrorCode,
            ElapsedMs = res.ElapsedMs
        });
    }

    private bool EffectivePausedLocked() => _userPaused || _modelPaused;
    private bool EffectiveStoppedLocked() => _userStopped || _modelStopped;
    private bool EffectiveBgOnlyLockLocked() => _userBgOnlyLock || _modelBgOnlyLock;

    private BrokerResponse Reject(string code, string msg) => new()
    {
        Ok = false,
        BrokerInstanceId = InstanceId,
        LeaseEpoch = LeaseEpoch,
        StateEpoch = StateEpoch,
        UserInputEpoch = UserInputEpoch,
        ErrorCode = code,
        Message = msg,
        Retryable = false
    };

    private void NotifyStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    private void NotifyStateChangedAsync()
    {
        Task.Run(NotifyStateChanged);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watchdogTimer?.Dispose();
        lock (_stateLock)
        {
            foreach (var s in _sessions.Values) DisposeSessionWatchers(s);
            _sessions.Clear();
            _activeLease = null;
        }
    }

    private sealed class ProcessWaitObject : EventWaitHandle
    {
        public ProcessWaitObject(SafeWaitHandle handle) : base(false, EventResetMode.ManualReset)
        {
            SafeWaitHandle = handle;
        }
    }
}
