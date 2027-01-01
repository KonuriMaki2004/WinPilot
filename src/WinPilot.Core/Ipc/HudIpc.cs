using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;

namespace WinPilot.Core.Ipc;

public static class HudIpcConstants
{
    public const string PipeName = "WinPilot.Hud.v1";
    public const string MutexName = @"Global\WinPilot.Hud.SingleInstance.v1";
}

public sealed class HudClient : IHudBackend, IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ConcurrentQueue<HudCommand> _asyncQueue = new();
    private readonly SemaphoreSlim _asyncSignal = new(0);
    private readonly BrokerClient _broker = new();
    private volatile bool _workerStarted;
    private volatile bool _hudKnownAlive;
    private bool _launchAttempted;

    private string _agentName = Environment.GetEnvironmentVariable("WINPILOT_AGENT_NAME") ?? "Gemini";
    private string _cursorTheme = CursorThemeResolver.Resolve(
        Environment.GetEnvironmentVariable("WINPILOT_AGENT_NAME"),
        Environment.GetEnvironmentVariable("WINPILOT_CURSOR_THEME"));

    public string AgentName
    {
        get => _agentName;
        set
        {
            _agentName = string.IsNullOrWhiteSpace(value) ? "Gemini" : value.Trim();
            _broker.AgentName = _agentName;
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WINPILOT_CURSOR_THEME")))
            {
                _cursorTheme = CursorThemeResolver.Resolve(_agentName, null);
                _broker.CursorTheme = _cursorTheme;
            }
        }
    }

    public string CursorTheme
    {
        get => _cursorTheme;
        set
        {
            _cursorTheme = CursorThemeResolver.Resolve(_agentName, value);
            _broker.CursorTheme = _cursorTheme;
        }
    }

    public string? LanguageOverride { get; set; }
    public bool Enabled { get; set; } = !string.Equals(Environment.GetEnvironmentVariable("WINPILOT_NO_HUD"), "1", StringComparison.OrdinalIgnoreCase);

    public string? SessionId => _broker.SessionId;
    public string? BrokerInstanceId => _broker.BrokerInstanceId;
    public long LastKnownLeaseEpoch => _broker.LastKnownLeaseEpoch;
    public long LastKnownUserInputEpoch => _broker.LastKnownUserInputEpoch;
    // Architectural capability determined solely by Enabled mode, NEVER transient pipe connection state:
    // if a Broker pipe disconnects after AcquireDesktopLease, window actions MUST fail closed via Broker
    // rather than silently falling back to uncoordinated local Win32 calls (P0-B: Y06/Y07/Y08).
    public bool SupportsBrokerWindowActions => Enabled;
    public bool RequiresBackgroundWriter { get; private set; }

    public BrokerResponse? SendBackground(BrokerRequest request)
    {
        // A protected grant is tied to this connection. A reconnect cannot
        // supply authority for a previously observed window or lease.
        if ((!Enabled && request.ModeLabel != "ordinary") || !_broker.IsConnected || request.SessionId != SessionId ||
            request.BrokerInstanceId != BrokerInstanceId) return null;
        var reply = _broker.Send(request, 550);
        if (request.Type != "bind_background" || reply?.Ok != true) return reply;
        // The WPF pill is created lazily on a cold start. Never expose a
        // protected MCP until its actual pause controls are visible.
        var start = Stopwatch.StartNew();
        do
        {
            var guard = TrySend(new HudCommand { Type = "get_status" }, 1200);
            if (guard == null || guard.InstanceId != request.BrokerInstanceId ||
                guard.Stopped || guard.UserStopped || guard.Paused || guard.UserPaused) return null;
            var session = guard.Sessions?.FirstOrDefault(s => s.SessionId == request.SessionId);
            if (session == null || session.Paused || session.UserPaused ||
                session.ProtectedWindow != request.BackgroundTarget?.HwndHex) return null;
            if (guard.Visible) return reply;
            Thread.Sleep(20);
        } while (start.ElapsedMilliseconds < 1800);
        return null;
    }

    public bool EnsureHudRunning()
    {
        if (!Enabled) return false;
        if (TrySend(new HudCommand { Type = "get_status" }, 90) != null)
        {
            _hudKnownAlive = true;
            _broker.TryEnsureConnected(180);
            return true;
        }

        if (_launchAttempted) return false;
        _launchAttempted = true;

        string? hudExe = ResolveHudExecutable();
        if (hudExe == null) return false;

        try
        {
            // CRITICAL: Launch via Win32 CreateProcessW(bInheritHandles=false, DETACHED_PROCESS | CREATE_BREAKAWAY_FROM_JOB)
            // so WinPilot.Hud.exe NEVER inherits stdin/stdout/stderr pipes from CLI or MCP hosts!
            string workDir = Path.GetDirectoryName(hudExe) ?? AppContext.BaseDirectory;
            string launchArgs = $"--agent-name \"{AgentName}\" --cursor-theme \"{CursorTheme}\"";
            string? langArg = LanguageOverride ?? AppLocaleResolver.OverrideLanguage;
            if (!string.IsNullOrWhiteSpace(langArg))
            {
                launchArgs += $" --lang \"{langArg}\"";
            }
            Native.Win32.StartDetachedProcess(hudExe, launchArgs, workDir);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2500)
            {
                Thread.Sleep(80);
                if (TrySend(new HudCommand { Type = "get_status" }, 150) != null)
                {
                    _hudKnownAlive = true;
                    _broker.TryEnsureConnected(250);
                    return true;
                }
            }
        }
        catch
        {
            // HUD launch failure will be caught fail-closed by GetGuardStatus()
        }
        return false;
    }

    public BrokerResponse? AcquireDesktopLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = BrokerIpcConstants.HardMaxDesktopLeaseMs)
    {
        if (!Enabled)
        {
            // Even in --no-hud mode, if a live Broker/HUD is running, coordinate with it!
            if (_broker.TryEnsureConnected(60))
                return _broker.AcquireLease(targetHwnd, targetPid, targetProcess, ttlMs);
            return null;
        }

        if (!_broker.IsConnected && !EnsureHudRunning())
            return null;

        return _broker.AcquireLease(targetHwnd, targetPid, targetProcess, ttlMs);
    }

    public void ReleaseDesktopLease(string? leaseId)
    {
        if (_broker.IsConnected)
            _broker.ReleaseLease(leaseId);
    }

    public BrokerResponse? ExecuteForegroundThroughBroker(BrokerRequest request, int timeoutMs = 10000)
    {
        if (!Enabled && !_broker.IsConnected)
            return null;

        if (!_broker.IsConnected)
        {
            // A prior lease/token cannot survive a pipe disconnect (EOF already revoked it on Broker);
            // fail closed immediately without trying to reconnect or spawn a new HUD instance.
            if (!string.IsNullOrWhiteSpace(request.LeaseId) || !string.IsNullOrWhiteSpace(request.BrokerInstanceId))
                return null;
            if (!Enabled || !EnsureHudRunning())
                return null;
        }

        return _broker.ExecuteForegroundInput(request, timeoutMs);
    }

    public void Dispose()
    {
        _broker.Dispose();
    }

    public HudStatusResponse? GetStatus()
    {
        if (!Enabled)
        {
            // Even when --no-hud is set, check if a live HUD already holds user locks
            var live = TrySend(new HudCommand { Type = "get_status" }, 40);
            if (live != null) return live;

            var loc = AppLocaleResolver.Resolve();
            return new HudStatusResponse
            {
                Ok = true,
                InstanceId = "headless",
                Visible = false,
                AgentName = AgentName,
                Language = loc.Tag,
                LanguageSource = loc.Source
            };
        }

        var resp = TrySend(new HudCommand { Type = "get_status" }, _hudKnownAlive ? 150 : 90);
        if (resp != null) _hudKnownAlive = true;
        return resp;
    }

    /// <summary>
    /// Authoritative fail-closed safety guard check used before every mutating action.
    /// - When HUD is enabled: verifies live HUD connectivity (auto-launching once if not started yet);
    ///   returns null if HUD is unreachable, returned EOF, empty JSON, or Ok != true.
    /// - When --no-hud is explicitly configured: still probes any running HUD instance so a new
    ///   --no-hud process can NEVER bypass an active user emergency stop or background-only lock.
    /// </summary>
    public HudStatusResponse? GetGuardStatus()
    {
        HudStatusResponse? ObserveCapabilities(HudStatusResponse status)
        {
            if (status.SupportsBackgroundProtection) RequiresBackgroundWriter = true;
            if (!RequiresBackgroundWriter) return status;
            // Once an authoritative gate was seen, a reconnect or incompatible
            // HUD cannot downgrade this process to uncoordinated local writes.
            if (!status.SupportsBackgroundProtection || !_broker.TryEnsureConnected(500) ||
                _broker.BrokerInstanceId != status.InstanceId) return null;
            return status;
        }
        if (!Enabled)
        {
            var live = TrySend(new HudCommand { Type = "get_status" }, 150);
            if (live != null) return ObserveCapabilities(live);
            if (RequiresBackgroundWriter) return null;

            var loc = AppLocaleResolver.Resolve();
            return new HudStatusResponse
            {
                Ok = true,
                InstanceId = "headless",
                Visible = false,
                AgentName = AgentName,
                Language = loc.Tag,
                LanguageSource = loc.Source
            };
        }

        // A second client can arrive while the first one is creating the
        // non-activating WPF pill. Allow cold initialization, never skip it.
        var resp = TrySend(new HudCommand { Type = "get_status" }, _hudKnownAlive ? 200 : 1200);
        if (resp != null)
        {
            _hudKnownAlive = true;
            if (!_broker.IsConnected) _broker.TryEnsureConnected(500);
            return ObserveCapabilities(resp);
        }

        if (!_hudKnownAlive && EnsureHudRunning())
        {
            resp = TrySend(new HudCommand { Type = "get_status" }, 250);
            if (resp != null)
            {
                _hudKnownAlive = true;
                return ObserveCapabilities(resp);
            }
        }

        // Fail-closed: HUD is enabled but unreachable / broken / EOF
        return null;
    }

    public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300)
    {
        if (!Enabled) return null;
        if (string.IsNullOrEmpty(cmd.AgentName)) cmd.AgentName = AgentName;
        if (string.IsNullOrEmpty(cmd.CursorTheme)) cmd.CursorTheme = CursorTheme;
        if (string.IsNullOrEmpty(cmd.SessionId)) cmd.SessionId = SessionId;
        if (string.IsNullOrEmpty(cmd.Language) && !string.IsNullOrWhiteSpace(LanguageOverride))
            cmd.Language = LanguageOverride;

        var resp = TrySend(cmd, timeoutMs);
        if (resp != null)
        {
            _hudKnownAlive = true;
            return resp;
        }

        if (cmd.Type != "shutdown" && cmd.Type != "hide")
        {
            if (EnsureHudRunning())
            {
                if (string.IsNullOrEmpty(cmd.SessionId)) cmd.SessionId = SessionId;
                resp = TrySend(cmd, timeoutMs);
            }
        }
        return resp;
    }

    /// <summary>
    /// Enqueues a non-blocking visual HUD update on a dedicated single-consumer background worker
    /// so HUD pipe IPC never adds latency to snapshots, clicks, or typing.
    /// </summary>
    public void SendAsyncFireAndForget(HudCommand cmd)
    {
        if (!Enabled) return;
        if (string.IsNullOrEmpty(cmd.AgentName)) cmd.AgentName = AgentName;
        if (string.IsNullOrEmpty(cmd.CursorTheme)) cmd.CursorTheme = CursorTheme;
        if (string.IsNullOrEmpty(cmd.SessionId)) cmd.SessionId = SessionId;
        if (string.IsNullOrEmpty(cmd.Language) && !string.IsNullOrWhiteSpace(LanguageOverride))
            cmd.Language = LanguageOverride;

        while (_asyncQueue.Count >= 8)
            _asyncQueue.TryDequeue(out _);

        _asyncQueue.Enqueue(cmd);
        EnsureWorkerRunning();
        _asyncSignal.Release();
    }

    public void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null)
    {
        SendAsyncFireAndForget(new HudCommand
        {
            Type = "status_update",
            AgentName = AgentName,
            ActionText = actionText,
            ModeLabel = modeLabel,
            MonitorBounds = monitorBounds,
            MonitorDpiScale = dpiScale
        });
    }

    public void NotifyCursorVisual(
        string actionText,
        string modeLabel,
        int screenX,
        int screenY,
        RectBox? highlight = null,
        RectBox? monitorBounds = null,
        double? dpiScale = null)
    {
        SendAsyncFireAndForget(new HudCommand
        {
            Type = "cursor_move",
            AgentName = AgentName,
            ActionText = actionText,
            ModeLabel = modeLabel,
            X = screenX,
            Y = screenY,
            HighlightRect = highlight,
            MonitorBounds = monitorBounds,
            MonitorDpiScale = dpiScale
        });
    }

    public void NotifyClickVisual(
        string actionText,
        string modeLabel,
        int screenX,
        int screenY,
        string button = "left",
        RectBox? highlight = null,
        RectBox? monitorBounds = null,
        double? dpiScale = null)
    {
        SendAsyncFireAndForget(new HudCommand
        {
            Type = "click_ripple",
            AgentName = AgentName,
            ActionText = actionText,
            ModeLabel = modeLabel,
            X = screenX,
            Y = screenY,
            Button = button,
            HighlightRect = highlight,
            MonitorBounds = monitorBounds,
            MonitorDpiScale = dpiScale
        });
    }

    public void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null)
    {
        SendAsyncFireAndForget(new HudCommand
        {
            Type = "cursor_move",
            AgentName = AgentName,
            X = screenX,
            Y = screenY,
            HighlightRect = highlight
        });
    }

    public void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null)
    {
        SendAsyncFireAndForget(new HudCommand
        {
            Type = "click_ripple",
            AgentName = AgentName,
            X = screenX,
            Y = screenY,
            Button = button,
            HighlightRect = highlight
        });
    }

    /// <summary>
    /// Validates a raw JSON line received from the HUD named pipe strictly (fail-closed).
    /// Rejects EOF/empty lines, invalid JSON, empty "{}" objects, Ok != true, or missing InstanceId.
    /// </summary>
    public static HudStatusResponse? ParseStrictHudResponse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var resp = JsonSerializer.Deserialize<HudStatusResponse>(line, JsonOpts);
            if (resp == null || !resp.Ok || string.IsNullOrWhiteSpace(resp.InstanceId))
                return null;
            return resp;
        }
        catch
        {
            return null;
        }
    }

    private void EnsureWorkerRunning()
    {
        if (_workerStarted) return;
        lock (_asyncSignal)
        {
            if (_workerStarted) return;
            _workerStarted = true;
            var t = new Thread(RunAsyncWorker)
            {
                IsBackground = true,
                Name = "WinPilot.HudDispatch"
            };
            t.Start();
        }
    }

    private void RunAsyncWorker()
    {
        while (true)
        {
            try
            {
                _asyncSignal.Wait();
                while (_asyncQueue.TryDequeue(out var cmd))
                {
                    Send(cmd, 180);
                }
            }
            catch
            {
                // Best-effort HUD visual dispatch; never crash host process
            }
        }
    }

    private static HudStatusResponse? TrySend(HudCommand cmd, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(Math.Max(40, timeoutMs));
            using var pipe = new NamedPipeClientStream(".", HudIpcConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.ConnectAsync(cts.Token).GetAwaiter().GetResult();

            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);

            string json = JsonSerializer.Serialize(cmd, JsonOpts);
            writer.WriteLineAsync(json.AsMemory(), cts.Token).GetAwaiter().GetResult();

            string? line = reader.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
            return ParseStrictHudResponse(line);
        }
        catch
        {
            return null;
        }
    }

    public static string? ResolveHudExecutable()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "WinPilot.Hud.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "WinPilot.Hud", "bin", "Debug", "net9.0-windows10.0.19041.0", "WinPilot.Hud.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "WinPilot.Hud", "bin", "Release", "net9.0-windows10.0.19041.0", "WinPilot.Hud.exe"))
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}
