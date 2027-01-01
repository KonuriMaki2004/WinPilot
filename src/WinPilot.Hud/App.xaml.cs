using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Ipc;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Hud;

public partial class App : Application
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private Mutex? _singleInstanceMutex;
    private BorderOverlayWindow? _borderWindow;
    private StatusPillWindow? _pillWindow;
    private CancellationTokenSource? _pipeCts;
    private DispatcherTimer? _idleTimer;
    private DispatcherTimer? _localeReloadDebounce;
    private readonly List<FileSystemWatcher> _configWatchers = new();

    // Independent Broker + Low-Level Input Ownership Monitor (never blocked by WPF Dispatcher!)
    private InputOwnershipMonitor? _ownershipMonitor;
    private WinPilotBroker? _broker;
    private BrokerPipeServer? _brokerPipeServer;
    private WindowManager? _brokerWindows;
    private InputEngine? _brokerInput;

    private string _agentName = "Gemini";
    private string _cursorTheme = "gemini";
    private string _actionText = string.Empty;
    private bool _hasCustomActionText;
    private string _modeLabel = "auto";
    private string _activeLangTag = "en";
    private bool _visible;
    private bool _pillOnly;
    private bool _stayVisible;
    private DateTime _lastActivityUtc = DateTime.UtcNow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DpiHelper.EnsurePerMonitorDpiAwareness();

        _singleInstanceMutex = new Mutex(true, HudIpcConstants.MutexName, out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        bool showImmediately = false;
        string? explicitTheme = null;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--agent-name" && i + 1 < e.Args.Length)
                _agentName = e.Args[++i];
            else if (e.Args[i] == "--cursor-theme" && i + 1 < e.Args.Length)
                explicitTheme = e.Args[++i];
            else if (e.Args[i] == "--lang" && i + 1 < e.Args.Length)
                AppLocaleResolver.OverrideLanguage = e.Args[++i];
            else if (e.Args[i] == "--show")
                showImmediately = true;
            else if (e.Args[i] == "--stay")
            {
                showImmediately = true;
                _stayVisible = true;
            }
        }
        _cursorTheme = CursorThemeResolver.Resolve(_agentName, explicitTheme);

        // 1. Start independent Input Ownership Monitor (dedicated hook thread) + Multi-Agent Broker
        _brokerWindows = new WindowManager();
        _ownershipMonitor = new InputOwnershipMonitor(startHooks: true);
        _broker = new WinPilotBroker(_ownershipMonitor, enableWatchdog: true, isWindowAlive: _brokerWindows.IsWindowAlive);
        _broker.UpdateVisualMetadata(null, _agentName, _cursorTheme, null, _modeLabel);
        _broker.StateChanged += () => Dispatcher.BeginInvoke(RefreshUi);

        // Authoritative Broker-side foreground input executor (runs outside WPF Dispatcher!)
        var localVisualSink = new BrokerLocalVisualSink(this);
        _brokerInput = new InputEngine(_brokerWindows, localVisualSink, _ownershipMonitor, isBrokerExecutor: true);
        _brokerPipeServer = new BrokerPipeServer(
            _broker,
            ExecuteBrokerForegroundAction,
            cmd => Dispatcher.BeginInvoke(() => HandleCommand(cmd)));
        _brokerPipeServer.Start();

        var initialLocale = AppLocaleResolver.Resolve(forceRefresh: true);
        _activeLangTag = initialLocale.Tag;

        _borderWindow = new BorderOverlayWindow();
        _pillWindow = new StatusPillWindow();

        _pillWindow.PauseToggled += () =>
        {
            _broker.TriggerUserPauseToggle();
            RefreshUi();
        };

        _pillWindow.StopRequested += () =>
        {
            _broker.TriggerUserEmergencyStop();
            _stayVisible = false;
            RefreshUi();
            var hideDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            hideDelay.Tick += (_, _) =>
            {
                hideDelay.Stop();
                if (_broker.EffectiveStopped && _broker.BuildStatusSnapshot().Sessions?.Any(s => s.ProtectedWindow != null) != true)
                    HideHud();
            };
            hideDelay.Start();
        };

        _pillWindow.BackgroundLockToggled += () =>
        {
            _broker.TriggerUserBackgroundLockToggle();
            RefreshUi();
        };

        _pillWindow.AgentPauseToggled += sid =>
        {
            _broker.TriggerUserAgentPauseToggle(sid);
            RefreshUi();
        };

        var primary = DpiHelper.GetMonitors().FirstOrDefault(m => m.IsPrimary)
                      ?? new MonitorInfoModel { Bounds = DpiHelper.GetVirtualScreenBounds(), DpiScale = 1.0 };
        _borderWindow.SetAgentIdentity(_agentName, _cursorTheme);
        _borderWindow.SetMonitor(primary.Bounds, primary.DpiScale);
        RefreshUi();

        if (showImmediately)
        {
            ShowHud(primary.Bounds, primary.DpiScale);
        }

        SetupAntigravityConfigWatchers();

        // Auto-hide after 45s of complete inactivity unless pinned (--stay)
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _idleTimer.Tick += (_, _) =>
        {
            if (!_stayVisible && _visible && !_broker.EffectivePaused && !_broker.EffectiveStopped &&
                _broker.BuildStatusSnapshot().Sessions?.Any(s => s.ProtectedWindow != null) != true &&
                (DateTime.UtcNow - _lastActivityUtc).TotalSeconds > 45)
            {
                HideHud();
            }
        };
        _idleTimer.Start();

        // 2. Start legacy WinPilot.Hud.v1 pipe (all state mutations unified into _broker!)
        _pipeCts = new CancellationTokenSource();
        _ = Task.Run(() => RunPipeServerAsync(_pipeCts.Token));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        _brokerPipeServer?.Dispose();
        _broker?.Dispose();
        _ownershipMonitor?.Dispose();
        foreach (var w in _configWatchers)
        {
            try { w.Dispose(); } catch { }
        }
        _configWatchers.Clear();
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private ActionResult ExecuteBrokerForegroundAction(BrokerRequest req, ExecutionAuthorityToken token, Func<string?> abortCheck)
    {
        if (_brokerInput == null || _brokerWindows == null)
        {
            return new ActionResult
            {
                Success = false,
                Action = req.InputAction ?? "unknown",
                Delivery = "error",
                ErrorCode = "executor_unavailable",
                Message = "Broker input executor not initialized."
            };
        }

        IntPtr targetHwnd = token.TargetHwnd;
        string act = (req.InputAction ?? string.Empty).Trim().ToLowerInvariant();
        bool forceFg = string.Equals(req.Mode, "foreground", StringComparison.OrdinalIgnoreCase);

        var fgCtx = new ForegroundExecutionContext(
            BaselineUserInputEpoch: token.CapturedUserInputEpoch,
            AbortOnUserInput: token.AbortOnUserInput,
            RestoreCursor: !forceFg,
            SkipFocusIfAlreadyTarget: false,
            BrokerToken: token,
            MidActionAbortCheck: abortCheck);

        return act switch
        {
            "click" => _brokerInput.ExecuteForegroundClick(
                targetHwnd,
                req.X ?? 0,
                req.Y ?? 0,
                req.Button ?? "left",
                forceFg,
                req.HighlightRect,
                fgCtx),

            "type" => ExecuteBrokerForegroundType(targetHwnd, req, forceFg, fgCtx),

            "hotkey" => _brokerInput.Hotkey(
                targetHwnd,
                req.Keys ?? string.Empty,
                mode: "foreground",
                backgroundOnlyLock: false,
                allowSystemShortcut: req.AllowSystemShortcut,
                fgCtx: fgCtx),

            "scroll" => _brokerInput.Scroll(
                targetHwnd,
                req.X ?? 0,
                req.Y ?? 0,
                req.Direction ?? "down",
                req.Amount,
                uiaElement: null,
                mode: "foreground",
                backgroundOnlyLock: false,
                fgCtx: fgCtx),

            "drag" => _brokerInput.Drag(
                targetHwnd,
                req.X ?? 0,
                req.Y ?? 0,
                req.ToX ?? 0,
                req.ToY ?? 0,
                mode: "foreground",
                backgroundOnlyLock: false,
                fgCtx: fgCtx),

            "focus" => ExecuteBrokerForegroundFocus(targetHwnd, abortCheck),

            "restore_window" => ExecuteBrokerForegroundRestoreWindow(targetHwnd, abortCheck),

            "restore_focus" => ExecuteBrokerForegroundRestoreFocus(targetHwnd, req, abortCheck),

            _ => new ActionResult
            {
                Success = false,
                Action = act,
                Delivery = "error",
                ErrorCode = "unknown_action",
                Message = $"Unknown Broker foreground action '{act}'."
            }
        };
    }

    private ActionResult ExecuteBrokerForegroundFocus(IntPtr targetHwnd, Func<string?> abortCheck)
    {
        if (abortCheck() is string code)
        {
            return new ActionResult
            {
                Success = false,
                Action = "focus",
                Delivery = "blocked",
                ErrorCode = code,
                Retryable = false,
                TargetHwndHex = targetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(targetHwnd) : null,
                Message = $"Broker aborted focus ({code})."
            };
        }
        bool ok = targetHwnd != IntPtr.Zero && _brokerWindows != null && _brokerWindows.FocusWindow(targetHwnd);
        return new ActionResult
        {
            Success = ok,
            Action = "focus",
            Delivery = "broker_foreground",
            TargetHwndHex = targetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(targetHwnd) : null,
            ErrorCode = ok ? null : "focus_failed",
            Message = ok ? $"Focused window {WindowManager.FormatHwnd(targetHwnd)} via Broker." : "Failed to focus target window.",
            Verification = new VerificationResult { Status = ok ? "verified" : "failed", Method = "focus_check" }
        };
    }

    private ActionResult ExecuteBrokerForegroundRestoreWindow(IntPtr targetHwnd, Func<string?> abortCheck)
    {
        if (abortCheck() is string code)
        {
            return new ActionResult
            {
                Success = false,
                Action = "restore_window",
                Delivery = "blocked",
                ErrorCode = code,
                Retryable = false,
                TargetHwndHex = targetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(targetHwnd) : null,
                Message = $"Broker aborted window restore ({code})."
            };
        }
        bool ok = targetHwnd != IntPtr.Zero && _brokerWindows != null && _brokerWindows.SetWindowState(targetHwnd, "restore");
        return new ActionResult
        {
            Success = ok,
            Action = "restore_window",
            Delivery = "broker_foreground",
            TargetHwndHex = targetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(targetHwnd) : null,
            ErrorCode = ok ? null : "window_control_failed",
            Message = ok ? $"Restored window {WindowManager.FormatHwnd(targetHwnd)} via Broker." : "Failed to restore target window.",
            Verification = new VerificationResult { Status = ok ? "verified" : "failed", Method = "l0_delivery" }
        };
    }

    private ActionResult ExecuteBrokerForegroundRestoreFocus(IntPtr leasedTargetHwnd, BrokerRequest req, Func<string?> abortCheck)
    {
        if (abortCheck() is string code)
        {
            return new ActionResult
            {
                Success = false,
                Action = "restore_focus",
                Delivery = "blocked",
                ErrorCode = code,
                Retryable = false,
                FocusRestored = false,
                Message = $"Broker aborted conditional focus restore ({code})."
            };
        }

        if (_brokerWindows == null || string.IsNullOrWhiteSpace(req.RestoreHwndHex) || !WindowManager.TryParseHwnd(req.RestoreHwndHex, out IntPtr restoreHwnd) || restoreHwnd == IntPtr.Zero)
        {
            return new ActionResult
            {
                Success = false,
                Action = "restore_focus",
                Delivery = "blocked",
                ErrorCode = "invalid_argument",
                FocusRestored = false,
                Message = "Invalid restore target window."
            };
        }

        var curFg = _brokerWindows.GetForegroundWindowInfo();
        bool stillOnTarget = curFg != null && curFg.Hwnd == leasedTargetHwnd;
        bool origAlive = _brokerWindows.IsWindowAlive(restoreHwnd, req.RestorePid ?? 0);
        if (!stillOnTarget || !origAlive)
        {
            return new ActionResult
            {
                Success = false,
                Action = "restore_focus",
                Delivery = "skipped",
                ErrorCode = !stillOnTarget ? "foreground_changed" : "window_closed",
                FocusRestored = false,
                Message = !stillOnTarget ? "Foreground drifted from leased target; skipped focus restore." : "Original foreground window closed; skipped focus restore."
            };
        }

        // CRITICAL P0-A (Y03.stopAtRestore / Y04.takeoverAtRestore): Re-verify revocable Broker authority
        // immediately before FocusWindow so emergency stop, user takeover, or expiry during the Win32
        // foreground/liveness queries NEVER slips through into a focus switch.
        if (abortCheck() is string preFocusAbort)
        {
            return new ActionResult
            {
                Success = false,
                Action = "restore_focus",
                Delivery = "blocked",
                ErrorCode = preFocusAbort,
                Retryable = false,
                FocusRestored = false,
                Message = $"Broker aborted conditional focus restore immediately before focus ({preFocusAbort})."
            };
        }

        bool ok = _brokerWindows.FocusWindow(restoreHwnd);
        return new ActionResult
        {
            Success = ok,
            Action = "restore_focus",
            Delivery = "broker_foreground",
            TargetHwndHex = req.RestoreHwndHex,
            FocusRestored = ok,
            ErrorCode = ok ? null : "focus_failed",
            Message = ok ? $"Conditionally restored focus to {req.RestoreHwndHex} via Broker." : "Failed to restore focus.",
            Verification = new VerificationResult { Status = ok ? "verified" : "failed", Method = "focus_check" }
        };
    }

    private ActionResult ExecuteBrokerForegroundType(
        IntPtr targetHwnd,
        BrokerRequest req,
        bool forceFg,
        ForegroundExecutionContext fgCtx)
    {
        string text = req.Text ?? string.Empty;
        string procName = targetHwnd != IntPtr.Zero ? (_brokerWindows?.BuildWindowInfo(targetHwnd)?.ProcessName ?? "") : "";
        string winClass = targetHwnd != IntPtr.Zero ? Win32.GetWindowClass(targetHwnd) : "";
        var mlPlan = TypeVerification.PlanMultilineStrategy(
            text, procName, winClass, req.NewlinePolicy ?? "preserve", req.PressEnter, req.AllowSubmit, strictBackground: false);

        if (mlPlan.Strategy == MultilineDeliveryStrategy.Unsupported)
        {
            return new ActionResult
            {
                Success = false,
                Action = "type",
                Delivery = "blocked",
                ErrorCode = mlPlan.ErrorCode ?? "multiline_input_unsupported",
                Retryable = false,
                Message = mlPlan.Message ?? "Multiline input rejected."
            };
        }

        return _brokerInput!.ExecuteForegroundType(
            targetHwnd,
            text,
            req.HighlightRect,
            req.ClearFirst,
            req.PressEnter,
            mlPlan.Strategy == MultilineDeliveryStrategy.ShiftEnter,
            forceFg,
            fgCtx);
    }

    private void SetupAntigravityConfigWatchers()
    {
        _localeReloadDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _localeReloadDebounce.Tick += (_, _) =>
        {
            _localeReloadDebounce.Stop();
            AppLocaleResolver.InvalidateCache();
            var resolved = AppLocaleResolver.Resolve(forceRefresh: true);
            if (!string.Equals(resolved.Tag, _activeLangTag, StringComparison.OrdinalIgnoreCase))
            {
                _activeLangTag = resolved.Tag;
                RefreshUi();
            }
        };

        var byDir = AppLocaleResolver.GetWatchableConfigFiles()
            .GroupBy(f => Path.GetDirectoryName(f) ?? "", StringComparer.OrdinalIgnoreCase);

        foreach (var group in byDir)
        {
            string dir = group.Key;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

            var fileNames = group
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            try
            {
                var watcher = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };

                void TriggerIfMatch(string? name)
                {
                    if (string.IsNullOrWhiteSpace(name) || !fileNames.Contains(name)) return;
                    Dispatcher.BeginInvoke(() =>
                    {
                        _localeReloadDebounce?.Stop();
                        _localeReloadDebounce?.Start();
                    });
                }

                watcher.Changed += (_, ev) => TriggerIfMatch(ev.Name);
                watcher.Created += (_, ev) => TriggerIfMatch(ev.Name);
                watcher.Renamed += (_, ev) => TriggerIfMatch(ev.Name);
                _configWatchers.Add(watcher);
            }
            catch { }
        }
    }

    private async Task RunPipeServerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecuredLegacyPipe();
                await server.WaitForConnectionAsync(ct);

                var connected = server;
                server = null;
                _ = Task.Run(() => HandlePipeClientAsync(connected, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                await Task.Delay(50, ct);
            }
        }
    }

    private static NamedPipeServerStream CreateSecuredLegacyPipe()
    {
        try
        {
            var ps = new PipeSecurity();
            var currentSid = WindowsIdentity.GetCurrent().User;
            if (currentSid != null)
            {
                ps.AddAccessRule(new PipeAccessRule(currentSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
            return NamedPipeServerStreamAcl.Create(
                HudIpcConstants.PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 8192,
                outBufferSize: 8192,
                pipeSecurity: ps);
        }
        catch
        {
            return new NamedPipeServerStream(
                HudIpcConstants.PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }
    }

    private async Task HandlePipeClientAsync(NamedPipeServerStream server, CancellationToken shutdownCt)
    {
        using (server)
        using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCt))
        {
            connCts.CancelAfter(2000);
            try
            {
                using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                string? line = await reader.ReadLineAsync(connCts.Token);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    HudCommand? cmd = null;
                    try { cmd = JsonSerializer.Deserialize<HudCommand>(line, JsonOpts); } catch { }
                    var response = await Dispatcher.InvokeAsync(() => HandleCommand(cmd));
                    await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOpts).AsMemory(), connCts.Token);
                }
            }
            catch { }
        }
    }

    private HudStatusResponse HandleCommand(HudCommand? cmd)
    {
        if (cmd == null || _broker == null) return BuildStatus();

        if (!string.IsNullOrWhiteSpace(cmd.AgentName))
        {
            _agentName = cmd.AgentName.Trim();
            _cursorTheme = CursorThemeResolver.Resolve(_agentName, cmd.CursorTheme);
            _borderWindow?.SetAgentIdentity(_agentName, _cursorTheme);
        }
        else if (!string.IsNullOrWhiteSpace(cmd.CursorTheme))
        {
            _cursorTheme = CursorThemeResolver.Resolve(_agentName, cmd.CursorTheme);
            _borderWindow?.SetAgentIdentity(_agentName, _cursorTheme);
        }

        if (!string.IsNullOrWhiteSpace(cmd.Language))
        {
            AppLocaleResolver.OverrideLanguage = cmd.Language;
        }

        string? errorCode = null;
        string? message = null;

        switch (cmd.Type.ToLowerInvariant())
        {
            case "show":
                _lastActivityUtc = DateTime.UtcNow;
                if (cmd.StayVisible.HasValue) _stayVisible = cmd.StayVisible.Value;
                if (!string.IsNullOrWhiteSpace(cmd.ActionText))
                {
                    _actionText = cmd.ActionText;
                    _hasCustomActionText = true;
                }
                else
                {
                    _hasCustomActionText = false;
                }
                if (!string.IsNullOrWhiteSpace(cmd.ModeLabel)) _modeLabel = cmd.ModeLabel;
                if (cmd.BackgroundOnlyLock.HasValue)
                {
                    var (ok, ec, msg) = _broker.TrySetModelBgOnlyLock(cmd.BackgroundOnlyLock.Value);
                    if (!ok) { errorCode = ec; message = msg; }
                }
                _broker.UpdateVisualMetadata(cmd.SessionId, _agentName, _cursorTheme, _hasCustomActionText ? _actionText : null, _modeLabel);
                ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                break;

            case "hide":
                if (_broker.BuildStatusSnapshot().Sessions?.Any(s => s.ProtectedWindow != null) == true)
                    return BuildStatus("protected_background", "Keep protected sessions visible.");
                _stayVisible = false;
                HideHud();
                break;

            case "status_update":
                _lastActivityUtc = DateTime.UtcNow;
                ApplyOptionalActionMeta(cmd, ref errorCode, ref message);
                _broker.UpdateVisualMetadata(cmd.SessionId, _agentName, _cursorTheme, _hasCustomActionText ? _actionText : null, _modeLabel);
                if ((!_visible || _pillOnly) && !_broker.EffectiveStopped) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                else if (_visible)
                {
                    if (cmd.MonitorBounds.HasValue)
                    {
                        double dpi = cmd.MonitorDpiScale ?? 1.0;
                        _borderWindow?.SetMonitor(cmd.MonitorBounds.Value, dpi);
                        _pillWindow?.PositionOnMonitor(cmd.MonitorBounds.Value, dpi);
                    }
                    RefreshUi();
                }
                break;

            case "set_language":
                RefreshUi();
                break;

            case "cursor_move":
                _lastActivityUtc = DateTime.UtcNow;
                ApplyOptionalActionMeta(cmd, ref errorCode, ref message);
                _broker.UpdateVisualMetadata(cmd.SessionId, _agentName, _cursorTheme, _hasCustomActionText ? _actionText : null, _modeLabel);
                if ((!_visible || _pillOnly) && !_broker.EffectiveStopped) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                else if (_visible && (!string.IsNullOrWhiteSpace(cmd.ActionText) || !string.IsNullOrWhiteSpace(cmd.ModeLabel) || !string.IsNullOrWhiteSpace(cmd.AgentName))) RefreshUi();
                if (cmd.X.HasValue && cmd.Y.HasValue && _visible)
                    _borderWindow?.MoveVirtualCursor(cmd.X.Value, cmd.Y.Value, cmd.HighlightRect);
                break;

            case "click_ripple":
                _lastActivityUtc = DateTime.UtcNow;
                ApplyOptionalActionMeta(cmd, ref errorCode, ref message);
                _broker.UpdateVisualMetadata(cmd.SessionId, _agentName, _cursorTheme, _hasCustomActionText ? _actionText : null, _modeLabel);
                if ((!_visible || _pillOnly) && !_broker.EffectiveStopped) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                else if (_visible && (!string.IsNullOrWhiteSpace(cmd.ActionText) || !string.IsNullOrWhiteSpace(cmd.ModeLabel) || !string.IsNullOrWhiteSpace(cmd.AgentName))) RefreshUi();
                if (cmd.X.HasValue && cmd.Y.HasValue && _visible)
                {
                    _borderWindow?.PlayClickRipple(cmd.X.Value, cmd.Y.Value, cmd.Button ?? "left");
                    if (cmd.HighlightRect.HasValue) _borderWindow?.ShowHighlight(cmd.HighlightRect.Value);
                }
                break;

            case "highlight":
                _lastActivityUtc = DateTime.UtcNow;
                if ((!_visible || _pillOnly) && !_broker.EffectiveStopped) ShowHud(cmd.MonitorBounds, cmd.MonitorDpiScale);
                if (cmd.HighlightRect.HasValue && _visible) _borderWindow?.ShowHighlight(cmd.HighlightRect.Value);
                break;

            case "pause":
            case "pause_agent":
                _broker.TryModelPause(cmd.Type.Equals("pause_agent", StringComparison.OrdinalIgnoreCase) ? cmd.SessionId : null);
                RefreshUi();
                break;

            case "resume":
            case "resume_agent":
            {
                var (ok, ec, msg) = _broker.TryModelResume(cmd.Type.Equals("resume_agent", StringComparison.OrdinalIgnoreCase) ? cmd.SessionId : null);
                if (!ok) { errorCode = ec; message = msg; }
                else { _lastActivityUtc = DateTime.UtcNow; RefreshUi(); }
                break;
            }

            case "stop":
                _broker.ModelStop();
                RefreshUi();
                break;

            case "set_mode":
                if (!string.IsNullOrWhiteSpace(cmd.ModeLabel)) _modeLabel = cmd.ModeLabel;
                if (cmd.BackgroundOnlyLock.HasValue)
                {
                    var (ok, ec, msg) = _broker.TrySetModelBgOnlyLock(cmd.BackgroundOnlyLock.Value);
                    if (!ok) { errorCode = ec; message = msg; }
                }
                RefreshUi();
                break;

            case "shutdown":
                if (_broker.BuildStatusSnapshot().Sessions?.Any(s => s.ProtectedWindow != null) == true)
                    return BuildStatus("protected_background", "Disconnect bound sessions before shutting down the HUD.");
                Dispatcher.BeginInvoke(() => Shutdown(0));
                break;
        }

        return BuildStatus(errorCode, message);
    }

    private void ApplyOptionalActionMeta(HudCommand cmd, ref string? errorCode, ref string? message)
    {
        if (!string.IsNullOrWhiteSpace(cmd.ActionText))
        {
            _actionText = cmd.ActionText;
            _hasCustomActionText = true;
        }
        if (!string.IsNullOrWhiteSpace(cmd.ModeLabel))
            _modeLabel = cmd.ModeLabel;
        if (cmd.BackgroundOnlyLock.HasValue && _broker != null)
        {
            var (ok, ec, msg) = _broker.TrySetModelBgOnlyLock(cmd.BackgroundOnlyLock.Value);
            if (!ok) { errorCode = ec; message = msg; }
        }
    }

    private void ShowHud(RectBox? bounds = null, double? dpiScale = null)
    {
        var mon = bounds.HasValue
            ? new MonitorInfoModel { Bounds = bounds.Value, DpiScale = dpiScale ?? 1.0 }
            : (DpiHelper.GetMonitors().FirstOrDefault(m => m.IsPrimary)
               ?? new MonitorInfoModel { Bounds = DpiHelper.GetVirtualScreenBounds(), DpiScale = 1.0 });

        _visible = true;
        _pillOnly = false;
        _borderWindow?.SetAgentIdentity(_agentName, _cursorTheme);
        _borderWindow?.Show();
        _borderWindow?.SetMonitor(mon.Bounds, mon.DpiScale);

        RefreshUi();
        _pillWindow?.Show();
        _pillWindow?.PositionOnMonitor(mon.Bounds, mon.DpiScale);
    }

    private void HideHud()
    {
        _visible = false;
        _borderWindow?.Hide();
        _pillWindow?.Hide();
    }

    private void RefreshUi()
    {
        if (_broker == null) return;
        var ui = ResolveUiStrings();
        var status = _broker.BuildStatusSnapshot(_visible, _activeLangTag);
        bool protectedActive = status.Sessions?.Any(s => s.ProtectedWindow != null) == true;
        bool onlyProtected = protectedActive && status.Sessions!.All(s => s.ProtectedWindow != null);
        if (protectedActive && !_visible)
        {
            // A bound MCP only needs the non-activating pill and its controls.
            // No full-screen border, animated pointer or action label from a document.
            _visible = true;
            _pillWindow?.Show();
            var monitor = DpiHelper.GetMonitors().FirstOrDefault(m => m.IsPrimary);
            if (monitor != null) _pillWindow?.PositionOnMonitor(monitor.Bounds, monitor.DpiScale);
        }
        if (onlyProtected)
        {
            _pillOnly = true;
            _borderWindow?.Hide();
        }
        else if (_pillOnly && !protectedActive && status.Sessions?.Count == 0)
        {
            _pillOnly = false;
            if (_stayVisible && _visible) _borderWindow?.Show();
            else if (!status.Paused && !status.Stopped) HideHud();
        }
        _borderWindow?.SetAgentIdentity(status.AgentName, status.CursorTheme);
        _pillWindow?.UpdateView(
            status.AgentName,
            status.CursorTheme,
            onlyProtected ? ui.Protection.Banner : EffectiveActionText(ui),
            onlyProtected ? "background" : _modeLabel,
            status.Paused,
            status.Stopped,
            status.BackgroundOnlyLock,
            ui,
            status.Sessions);
        _borderWindow?.SetPausedVisual(status.Paused || status.Stopped);
    }

    private UiStrings ResolveUiStrings()
    {
        var loc = AppLocaleResolver.Resolve();
        _activeLangTag = loc.Tag;
        return WinPilotStrings.ForLocale(loc.Tag);
    }

    private string EffectiveActionText(UiStrings ui)
        => _hasCustomActionText && !string.IsNullOrWhiteSpace(_actionText) ? _actionText : ui.SubtitleReadyMode;

    private HudStatusResponse BuildStatus(string? errorCode = null, string? message = null)
    {
        var loc = AppLocaleResolver.Resolve();
        _activeLangTag = loc.Tag;
        var ui = WinPilotStrings.ForLocale(loc.Tag);
        if (_broker == null)
        {
            return new HudStatusResponse { Ok = false, ErrorCode = "broker_not_ready" };
        }
        var snap = _broker.BuildStatusSnapshot(_visible, loc.Tag, loc.Source, errorCode, message);
        snap.ActionText = EffectiveActionText(ui);
        snap.ModeLabel = _modeLabel;
        return snap;
    }

    private sealed class BrokerLocalVisualSink : IHudBackend
    {
        private readonly App _app;
        public BrokerLocalVisualSink(App app) => _app = app;
        public string AgentName { get => _app._agentName; set { } }
        public string CursorTheme { get => _app._cursorTheme; set { } }
        public string? LanguageOverride { get; set; }
        public bool Enabled { get; set; } = true;
        public string? SessionId => null;
        public string? BrokerInstanceId => _app._broker?.InstanceId;
        public long LastKnownLeaseEpoch => _app._broker?.LeaseEpoch ?? 0;
        public long LastKnownUserInputEpoch => _app._broker?.UserInputEpoch ?? 0;
        public HudStatusResponse? GetStatus() => _app._broker?.BuildStatusSnapshot(_app._visible);
        public HudStatusResponse? GetGuardStatus() => GetStatus();
        public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300) => GetStatus();
        public BrokerResponse? AcquireDesktopLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = 3000) => null;
        public void ReleaseDesktopLease(string? leaseId) { }
        public BrokerResponse? ExecuteForegroundThroughBroker(BrokerRequest request, int timeoutMs = 10000) => null;
        public void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyCursorVisual(string actionText, string modeLabel, int screenX, int screenY, RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyClickVisual(string actionText, string modeLabel, int screenX, int screenY, string button = "left", RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null)
            => _app.Dispatcher.BeginInvoke(() => _app._borderWindow?.MoveVirtualCursor(screenX, screenY, highlight));
        public void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null)
            => _app.Dispatcher.BeginInvoke(() => _app._borderWindow?.PlayClickRipple(screenX, screenY, button));
    }
}
