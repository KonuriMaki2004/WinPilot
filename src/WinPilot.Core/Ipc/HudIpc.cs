using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;

namespace WinPilot.Core.Ipc;

public static class HudIpcConstants
{
    public const string PipeName = "WinPilot.Hud.v1";
    public const string MutexName = @"Global\WinPilot.Hud.SingleInstance.v1";
}

public sealed class HudClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ConcurrentQueue<HudCommand> _asyncQueue = new();
    private readonly SemaphoreSlim _asyncSignal = new(0);
    private volatile bool _workerStarted;
    private volatile bool _hudKnownAlive;
    private bool _launchAttempted;

    public string AgentName { get; set; } = Environment.GetEnvironmentVariable("WINPILOT_AGENT_NAME") ?? "Gemini";
    public string? LanguageOverride { get; set; }
    public bool Enabled { get; set; } = !string.Equals(Environment.GetEnvironmentVariable("WINPILOT_NO_HUD"), "1", StringComparison.OrdinalIgnoreCase);

    public bool EnsureHudRunning()
    {
        if (!Enabled) return false;
        if (TrySend(new HudCommand { Type = "get_status" }, 90) != null)
        {
            _hudKnownAlive = true;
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
            string launchArgs = $"--agent-name \"{AgentName}\"";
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
                    return true;
                }
            }
        }
        catch
        {
            // HUD is best-effort; never crash automation if HUD fails to launch.
        }
        return false;
    }

    public HudStatusResponse? GetStatus()
    {
        if (!Enabled)
        {
            var loc = AppLocaleResolver.Resolve();
            return new HudStatusResponse
            {
                Ok = true,
                Visible = false,
                AgentName = AgentName,
                Language = loc.Tag,
                LanguageSource = loc.Source
            };
        }

        // Fast timeout so GetStatus never drags clicks/actions if HUD is absent
        var resp = TrySend(new HudCommand { Type = "get_status" }, _hudKnownAlive ? 150 : 60);
        if (resp != null) _hudKnownAlive = true;
        return resp;
    }

    public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300)
    {
        if (!Enabled) return null;
        if (string.IsNullOrEmpty(cmd.AgentName)) cmd.AgentName = AgentName;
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
                resp = TrySend(cmd, timeoutMs);
            }
        }
        return resp;
    }

    /// <summary>
    /// Enqueues a non-blocking visual HUD update on a dedicated single-consumer background worker
    /// so HUD pipe IPC and cold-start never add latency to snapshots, clicks, or typing.
    /// </summary>
    public void SendAsyncFireAndForget(HudCommand cmd)
    {
        if (!Enabled) return;
        if (string.IsNullOrEmpty(cmd.AgentName)) cmd.AgentName = AgentName;
        if (string.IsNullOrEmpty(cmd.Language) && !string.IsNullOrWhiteSpace(LanguageOverride))
            cmd.Language = LanguageOverride;

        // Keep queue bounded so stale animations never pile up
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
            using var cts = new CancellationTokenSource(Math.Max(50, timeoutMs));
            using var pipe = new NamedPipeClientStream(".", HudIpcConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.ConnectAsync(cts.Token).GetAwaiter().GetResult();

            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);

            string json = JsonSerializer.Serialize(cmd, JsonOpts);
            writer.WriteLineAsync(json.AsMemory(), cts.Token).GetAwaiter().GetResult();

            string? line = reader.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(line)) return new HudStatusResponse { Ok = true };
            return JsonSerializer.Deserialize<HudStatusResponse>(line, JsonOpts);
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
