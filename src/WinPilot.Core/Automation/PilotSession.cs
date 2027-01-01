using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Ipc;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed partial class PilotSession
{
    private const int MaxCachedSnapshots = 6;

    private sealed class SnapshotCacheEntry
    {
        public required SnapshotResult Snapshot { get; init; }
        public required Dictionary<string, UiElementInfo> ElementsByRef { get; init; }
        public required Dictionary<string, AutomationElement> LiveUiaByRef { get; init; }
        public TargetBinding? Binding { get; init; }
        public WindowIdentity? Identity { get; init; }
        public Dictionary<string, int[]>? CachedRuntimeIds { get; init; }
        public long CapturedAtMs { get; init; } = Environment.TickCount64;
        public Observation? ProtectedObservation { get; init; }
    }

    private static readonly JsonSerializerOptions CacheJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public IWindowBackend Windows { get; }
    public ICaptureBackend Capture { get; }
    public IUiaBackend Uia { get; }
    public OcrService Ocr { get; } = new();
    public Annotator Annotator { get; } = new();
    public IHudBackend Hud { get; }
    public IInputBackend Input { get; }
    public IInputOwnershipSource? Ownership { get; }
    public AuditLogger Audit { get; }

    private readonly Dictionary<string, SnapshotCacheEntry> _snapshotRing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _snapshotOrder = new();
    private long _snapshotSeq;
    private readonly string _snapshotNamespace = Guid.NewGuid().ToString("N")[..12];
    private SnapshotCacheEntry? _latestEntry;
    private TargetBinding? _activeTargetBinding;
    private string? _lastSeenHudInstanceId;
    private string _defaultMode = "auto"; // "auto" | "background" | "foreground"

    public PilotSession()
    {
        DpiHelper.EnsurePerMonitorDpiAwareness();
        var winMgr = new WindowManager();
        var hud = new HudClient();
        Windows = winMgr;
        Capture = new ScreenCapture();
        Uia = new UiaInspector();
        Hud = hud;
        Audit = new AuditLogger();
        Input = new InputEngine(winMgr, hud);
    }

    /// <summary>
    /// Injectable constructor for deterministic offline routing, failsafe, focus-policy,
    /// audit-redaction, and verification tests.
    /// </summary>
    public PilotSession(
        IWindowBackend windows,
        ICaptureBackend capture,
        IUiaBackend uia,
        IInputBackend input,
        IHudBackend hud,
        IInputOwnershipSource? ownership = null,
        AuditLogger? auditLogger = null)
    {
        Windows = windows;
        Capture = capture;
        Uia = uia;
        Input = input;
        Hud = hud;
        Ownership = ownership;
        Audit = auditLogger ?? new AuditLogger { Enabled = false };
    }

    public string DefaultMode
    {
        get => _defaultMode;
        set => _defaultMode = _protection != null ? "background" : value is "background" or "foreground" ? value : "auto";
    }

    public SnapshotResult? LastSnapshot => _latestEntry?.Snapshot;

    public Task<SnapshotResult> SnapshotAsync(SnapshotOptions options)
        => SnapshotInternalAsync(options, activeBatchToken: null);

    private async Task<SnapshotResult> SnapshotInternalAsync(SnapshotOptions options, ExecutionAuthorityToken? activeBatchToken)
    {
        if (_protection == null) return await CaptureSnapshotAsync(options, activeBatchToken, null);
        if (options.FullScreen || options.MonitorIndex.HasValue ||
            options.CaptureMethod?.ToLowerInvariant() is not ("auto" or "wgc" or "printwindow") ||
            !string.IsNullOrEmpty(options.SaveToPath))
            return SnapshotError("protected_background", "Only window-scoped observation is allowed.", 0);
        _protection.Observer.TrackControls();
        if (Observe(options.Window, out var stamp) is { } blocked)
            return SnapshotError(blocked, "The protected target cannot be observed.", 0);
        options.Window = ProtectedWindow;
        try { return await CaptureSnapshotAsync(options, null, stamp); }
        catch (Exception)
        {
            return SnapshotError("window_capture_unavailable",
                "Window-only capture failed. Try includeScreenshot=false and includeOcr=never.", 0);
        }
    }

    private async Task<SnapshotResult> CaptureSnapshotAsync(SnapshotOptions options,
        ExecutionAuthorityToken? activeBatchToken, Observation? observation)
    {
        var sw = Stopwatch.StartNew();
        WindowInfoModel? targetWin = null;
        bool wantCrop = options.CropWidth.HasValue && options.CropHeight.HasValue &&
                        options.CropWidth.Value > 0 && options.CropHeight.Value > 0;

        // Validate explicit SourceSnapshotId up front
        if (!string.IsNullOrWhiteSpace(options.SourceSnapshotId) &&
            !_snapshotRing.ContainsKey(options.SourceSnapshotId.Trim()))
        {
            return SnapshotError("snapshot_expired",
                $"Source snapshot '{options.SourceSnapshotId}' is no longer in cache (last {MaxCachedSnapshots} kept).",
                sw.ElapsedMilliseconds);
        }

        if (!options.FullScreen && !options.MonitorIndex.HasValue)
        {
            bool hasExplicitWindow = !string.IsNullOrWhiteSpace(options.Window);
            targetWin = _protection != null ? Windows.BuildWindowInfo(_protection.Target.Hwnd) : hasExplicitWindow
                ? Windows.ResolveWindow(options.Window)
                : Windows.GetForegroundWindowInfo() ?? Windows.ResolveWindow(null);

            // CRITICAL: NEVER silently fall back to full desktop monitor when an explicit window was requested!
            if (hasExplicitWindow && targetWin == null)
            {
                if (_protection != null) return SnapshotError("window_identity_changed",
                    "The protected window is no longer available.", sw.ElapsedMilliseconds);
                return SnapshotError("window_not_found",
                    $"Target window '{options.Window}' was not found. Refusing to fall back to full screen; pass fullScreen=true explicitly to capture a monitor.",
                    sw.ElapsedMilliseconds);
            }

            if (targetWin != null)
            {
                if (targetWin.IsMinimized)
                {
                    if (_protection != null)
                        return SnapshotError("window_minimized", "Restore the target manually.", sw.ElapsedMilliseconds);
                    // Restoring a minimized window mutates desktop state -> enforce unified session guard AND Broker desktop lease (P0-2: X06/X07/X09)!
                    var guardStatus = Hud.GetGuardStatus();
                    bool canRestore = guardStatus != null && guardStatus.Ok
                        && !guardStatus.Stopped && !guardStatus.UserStopped
                        && !guardStatus.Paused && !guardStatus.UserPaused
                        && !IsCurrentSessionPaused(guardStatus)
                        && !guardStatus.BackgroundOnlyLock && !guardStatus.UserBackgroundOnlyLock;
                    if (!canRestore)
                    {
                        string errCode = guardStatus == null || !guardStatus.Ok ? "hud_unavailable"
                            : (guardStatus.Stopped || guardStatus.UserStopped) ? "stopped_by_user"
                            : (guardStatus.Paused || guardStatus.UserPaused || IsCurrentSessionPaused(guardStatus)) ? "paused_by_user"
                            : "background_only_locked";
                        return SnapshotError(errCode,
                            $"Target window '{targetWin.Title}' is minimized and cannot be restored while {errCode}.",
                            sw.ElapsedMilliseconds);
                    }

                    string? restoreLeaseId = null;
                    ExecutionAuthorityToken? restoreToken = null;
                    if (activeBatchToken != null && activeBatchToken.TargetHwnd == targetWin.Hwnd)
                    {
                        // Already inside an active batch holding a lease for this window: reuse it without replacing/releasing!
                        if (Hud.Enabled && TryGetLeaseInvalidationError(guardStatus, activeBatchToken, out string? batchLeaseErr, out string? batchLeaseMsg))
                        {
                            return SnapshotError(batchLeaseErr!,
                                batchLeaseMsg ?? $"Target window '{targetWin.Title}' is minimized and batch lease is no longer valid.",
                                sw.ElapsedMilliseconds);
                        }
                        restoreToken = activeBatchToken;
                    }
                    else if (Hud.Enabled)
                    {
                        var lr = Hud.AcquireDesktopLease(targetWin.Hwnd, targetWin.ProcessId, targetWin.ProcessName, 1500);
                        if (lr == null)
                        {
                            return SnapshotError("broker_unavailable",
                                $"Target window '{targetWin.Title}' is minimized and WinPilot Broker did not grant a desktop lease to restore it.",
                                sw.ElapsedMilliseconds);
                        }
                        if (!lr.Ok || string.IsNullOrWhiteSpace(lr.LeaseId))
                        {
                            return SnapshotError(lr.ErrorCode ?? "lease_busy",
                                lr.Message ?? $"Target window '{targetWin.Title}' is minimized and desktop lease is busy.",
                                sw.ElapsedMilliseconds);
                        }
                        restoreLeaseId = lr.LeaseId;
                        restoreToken = new ExecutionAuthorityToken
                        {
                            BrokerInstanceId = lr.BrokerInstanceId ?? string.Empty,
                            SessionId = lr.SessionId ?? string.Empty,
                            LeaseId = lr.LeaseId,
                            LeaseEpoch = lr.LeaseEpoch,
                            CapturedUserInputEpoch = lr.UserInputEpoch,
                            TargetHwnd = targetWin.Hwnd,
                            TargetPid = targetWin.ProcessId,
                            AbortOnUserInput = true
                        };
                    }

                    try
                    {
                        if (Hud.SupportsBrokerWindowActions && restoreToken != null)
                        {
                            var bResp = Hud.ExecuteForegroundThroughBroker(new BrokerRequest
                            {
                                Type = "exec_input",
                                BrokerInstanceId = restoreToken.BrokerInstanceId,
                                SessionId = restoreToken.SessionId,
                                LeaseId = restoreToken.LeaseId,
                                LeaseEpoch = restoreToken.LeaseEpoch,
                                CapturedUserInputEpoch = restoreToken.CapturedUserInputEpoch,
                                TargetHwndHex = targetWin.HwndHex,
                                TargetPid = targetWin.ProcessId,
                                AbortOnUserInput = restoreToken.AbortOnUserInput,
                                InputAction = "restore_window"
                            }, 2500);

                            if (bResp == null || !bResp.Ok)
                            {
                                return SnapshotError(bResp?.ErrorCode ?? "broker_unavailable",
                                    bResp?.Message ?? $"Broker rejected minimized window restore for '{targetWin.Title}'.",
                                    sw.ElapsedMilliseconds);
                            }
                        }
                        else
                        {
                            if (Hud.Enabled && restoreToken != null &&
                                TryGetLeaseInvalidationError(Hud.GetGuardStatus(), restoreToken, out string? rErrCode, out string? rErrMsg))
                            {
                                return SnapshotError(rErrCode!,
                                    rErrMsg ?? $"Desktop lease lost before restoring minimized window '{targetWin.Title}'.",
                                    sw.ElapsedMilliseconds);
                            }
                            Windows.SetWindowState(targetWin.Hwnd, "restore");
                        }
                        await Task.Delay(180);
                        targetWin = Windows.BuildWindowInfo(targetWin.Hwnd) ?? targetWin;
                    }
                    finally
                    {
                        if (restoreLeaseId != null) Hud.ReleaseDesktopLease(restoreLeaseId);
                    }
                }
                _activeTargetBinding = targetWin.ToBinding();
            }
            else
            {
                _activeTargetBinding = null;
            }
        }
        else
        {
            _activeTargetBinding = null;
        }

        var identity = targetWin == null ? null : Windows.ReadIdentity(targetWin.Hwnd);
        RectBox? fullWindowBoundsAtCapture = targetWin?.Bounds;
        bool ocrAlways = string.Equals(options.IncludeOcr, "always", StringComparison.OrdinalIgnoreCase);
        bool ocrAuto = string.Equals(options.IncludeOcr, "auto", StringComparison.OrdinalIgnoreCase);
        bool needPixelsUpfront = options.IncludeScreenshot || wantCrop || ocrAlways || targetWin == null;

        // Fire non-blocking HUD action banner (0ms wait!)
        var ui = WinPilotStrings.Current;
        var mon = targetWin != null
            ? DpiHelper.GetMonitorForWindow(targetWin.Hwnd)
            : DpiHelper.GetMonitorForPoint(0, 0);
        string titleLabel = targetWin != null
            ? (wantCrop
                ? ui.FormatObserveRegion(Truncate(targetWin.Title, 18))
                : ui.FormatObserveWindow(Truncate(targetWin.Title, 22)))
            : ui.ActionObserveDesktop;
        if (_protection == null) Hud.NotifyAction(titleLabel, _defaultMode, mon.Bounds, mon.DpiScale);

        CaptureFrame? frame = null;
        UiaWalkResult? uiaWalk = null;
        var capReqOpts = new CaptureRequestOptions(
            options.CaptureMethod,
            targetWin?.ProcessName,
            options.Freshness,
            options.AfterQpcTicks,
            options.AfterFrameSequence,
            options.FreshnessTimeoutMs);

        if (needPixelsUpfront && options.IncludeUia && targetWin != null)
        {
            var win = targetWin;
            var capTask = Task.Run(() => CaptureBound(win.Hwnd, capReqOpts));
            var uiaTask = Task.Run(() => Uia.InspectWindow(win.Hwnd, win.Bounds, options.MaxElements, options.MaxDepth, options.Query));
            await Task.WhenAll(capTask, uiaTask);
            frame = capTask.Result;
            uiaWalk = uiaTask.Result;
        }
        else
        {
            if (needPixelsUpfront)
            {
                frame = targetWin != null
                    ? CaptureBound(targetWin.Hwnd, capReqOpts)
                    : Capture.CaptureMonitor(options.MonitorIndex);
            }
            if (options.IncludeUia && targetWin != null)
            {
                var uiaBounds = frame?.BoundsScreen ?? targetWin.Bounds;
                uiaWalk = Uia.InspectWindow(targetWin.Hwnd, uiaBounds, options.MaxElements, options.MaxDepth, options.Query);
            }
        }

        bool isCropped = false;
        if (wantCrop && frame != null)
        {
            var localCrop = ResolveCropRect(options, frame);
            frame = ScreenCapture.CropFrame(frame, localCrop);
            isCropped = true;
        }

        RectBox effectiveBounds = frame?.BoundsScreen ?? targetWin?.Bounds ?? DpiHelper.GetVirtualScreenBounds();

        var combinedElements = new List<UiElementInfo>();
        var liveUia = new Dictionary<string, AutomationElement>(StringComparer.OrdinalIgnoreCase);

        if (uiaWalk != null)
        {
            if (_protection != null && (uiaWalk.ClientUnavailable || uiaWalk.TimedOut))
                return SnapshotError(uiaWalk.ClientUnavailable ? "uia_client_unavailable" : "uia_timeout",
                    "No control references were published. A window-only image can be requested with includeUia=false.",
                    sw.ElapsedMilliseconds);
            foreach (var el in uiaWalk.Elements)
            {
                if (isCropped)
                {
                    bool insideCrop = el.BoundsScreen.Right >= effectiveBounds.X
                        && el.BoundsScreen.X <= effectiveBounds.Right
                        && el.BoundsScreen.Bottom >= effectiveBounds.Y
                        && el.BoundsScreen.Y <= effectiveBounds.Bottom;
                    if (!insideCrop) continue;
                }

                el.BoundsLocal = new RectBox(
                    el.BoundsScreen.X - effectiveBounds.X,
                    el.BoundsScreen.Y - effectiveBounds.Y,
                    el.BoundsScreen.Width,
                    el.BoundsScreen.Height);
                combinedElements.Add(el);
                if (uiaWalk.LiveElements.TryGetValue(el.RefId, out var live))
                    liveUia[el.RefId] = live;
            }
        }

        int interactiveUiaCount = combinedElements.Count(e => e.IsInteractive);
        bool runOcr = ocrAlways || (ocrAuto && interactiveUiaCount < 8);

        bool ocrUsed = false;
        string? ocrNote = null;
        if (runOcr)
        {
            frame ??= targetWin != null
                ? CaptureBound(targetWin.Hwnd, capReqOpts)
                : Capture.CaptureMonitor(options.MonitorIndex);

            var (ocrElements, note) = await Ocr.RecognizeAsync(frame, combinedElements, 60, options.Query);
            combinedElements.AddRange(ocrElements);
            ocrUsed = ocrElements.Count > 0;
            ocrNote = note;
        }

        byte[]? imageBytes = null;
        string? mimeType = null;
        int imgW = frame?.RawWidth ?? effectiveBounds.Width;
        int imgH = frame?.RawHeight ?? effectiveBounds.Height;
        double scaleX = 1.0;
        double scaleY = 1.0;
        string? savedPath = null;

        if (options.IncludeScreenshot && frame != null)
        {
            var rendered = Annotator.Render(
                frame,
                combinedElements,
                options.Annotate,
                options.ShowGrid,
                options.MaxEdge,
                options.Format,
                options.Quality);
            imageBytes = rendered.Bytes;
            mimeType = rendered.MimeType;
            imgW = rendered.Width;
            imgH = rendered.Height;
            scaleX = rendered.ScaleToScreenX;
            scaleY = rendered.ScaleToScreenY;

            if (!string.IsNullOrWhiteSpace(options.SaveToPath))
            {
                string fullPath = Path.GetFullPath(options.SaveToPath);
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await File.WriteAllBytesAsync(fullPath, imageBytes);
                savedPath = fullPath;
            }
        }

        var result = new SnapshotResult
        {
            Success = true,
            SnapshotId = $"snap_{_snapshotNamespace}_{Interlocked.Increment(ref _snapshotSeq)}",
            TimestampUtc = DateTime.UtcNow,
            CaptureMethod = frame?.Method ?? "none",
            TargetWindow = targetWin,
            TargetWindowBoundsAtCapture = fullWindowBoundsAtCapture,
            CaptureBoundsScreen = effectiveBounds,
            IsCropped = isCropped,
            ImageWidth = imgW,
            ImageHeight = imgH,
            ScaleToScreenX = Math.Round(scaleX, 4),
            ScaleToScreenY = Math.Round(scaleY, 4),
            ImageBytes = imageBytes,
            ImageMimeType = mimeType,
            SavedPath = savedPath,
            OcrUsed = ocrUsed,
            OcrNote = ocrNote,
            Elements = combinedElements,
            ElementsSummary = BuildCompactSummary(combinedElements, imgW, imgH, scaleX, scaleY),
            FrameSequence = frame?.FrameSequence ?? 0,
            FrameCapturedQpcTicks = frame?.CapturedQpcTicks ?? 0,
            ElapsedMs = sw.ElapsedMilliseconds
        };

        if (identity != null && (identity.ProcessId != targetWin!.ProcessId || Windows.ReadIdentity(targetWin.Hwnd) != identity))
            return SnapshotError("window_closed", "Target changed during capture. Select it again.", sw.ElapsedMilliseconds);

        if (observation.HasValue)
        {
            var error = Observe(options.Window, out var after);
            if (error != null || observation != after || identity != _protection?.Target)
                return SnapshotError(error ?? "needs_observation", "Target changed during capture.", sw.ElapsedMilliseconds);
        }
        var entry = new SnapshotCacheEntry
        {
            Snapshot = result,
            Identity = identity,
            ProtectedObservation = observation,
            ElementsByRef = combinedElements.ToDictionary(e => e.RefId, StringComparer.OrdinalIgnoreCase),
            LiveUiaByRef = liveUia,
            Binding = targetWin?.ToBinding()
        };
        CacheSnapshot(entry);

        return result;
    }

    /// <summary>
    /// Unified safety-guarded window management entrypoint (used by both MCP and CLI).
    /// Blocks all mutating window control when stopped/paused/HUD unavailable, and blocks focus/foreground-launch under background-only lock.
    /// </summary>
    public ActionResult WindowControl(
        string operation,
        string? window = null,
        string? target = null,
        string? arguments = null,
        bool background = false,
        int? x = null,
        int? y = null,
        int? width = null,
        int? height = null,
        string? snapshotId = null)
    {
        var sw = Stopwatch.StartNew();
        if (_protection != null) return ProtectedDenied("window_control");
        string op = (operation ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(op))
            return Fail("window_control", "invalid_argument", "Specify an operation: launch, focus, restore, maximize, minimize, close, or move_resize.");

        if (TryGetGuardFailure($"window_control:{op}", out var blocked, out bool bgLock, out _))
            return blocked;

        if (op == "launch")
        {
            if (bgLock && !background)
            {
                return new ActionResult
                {
                    Success = false,
                    Action = "window_control:launch",
                    Delivery = "blocked",
                    ErrorCode = "background_only_locked",
                    Message = "Launching a foreground window is blocked while background-only lock is active (pass background=true to start minimized).",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            string? launchLeaseId = null;
            if (!background && Hud.Enabled)
            {
                var lr = Hud.AcquireDesktopLease(IntPtr.Zero, 0, target, BrokerIpcConstants.HardMaxDesktopLeaseMs);
                if (lr == null)
                    return Fail("window_control:launch", "broker_unavailable", "WinPilot Broker v2 did not grant a desktop lease for foreground launch.");
                if (!lr.Ok || string.IsNullOrWhiteSpace(lr.LeaseId))
                    return new ActionResult { Success = false, Action = "window_control:launch", Delivery = "blocked", ErrorCode = lr.ErrorCode ?? "lease_busy", Retryable = lr.Retryable, Message = lr.Message ?? "Desktop lease busy." };
                launchLeaseId = lr.LeaseId;
            }

            try
            {
                var (ok, pid, msg) = Windows.LaunchApp(target ?? string.Empty, arguments, background);
                return new ActionResult
                {
                    Success = ok,
                    Action = "window_control:launch",
                    Delivery = background ? "background_launch" : "foreground_launch",
                    ErrorCode = ok ? null : "launch_failed",
                    Message = msg,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            finally
            {
                if (launchLeaseId != null) Hud.ReleaseDesktopLease(launchLeaseId);
            }
        }

        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding: null, out var binding, out _, out _, out _, out var err))
            return Fail($"window_control:{op}", err!.Value.code, err.Value.message);

        if (binding == null || binding.Hwnd == IntPtr.Zero)
            return Fail($"window_control:{op}", "window_not_found", "Target window not found.");

        if (bgLock && op is "focus" or "restore")
        {
            return new ActionResult
            {
                Success = false,
                Action = $"window_control:{op}",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                TargetHwndHex = binding.HwndHex,
                Message = $"Window operation '{op}' steals foreground focus and is blocked while background-only lock is active.",
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        // CRITICAL P0-2 (C03.focus): Acquiring/mutating desktop focus/window state MUST coordinate with Broker desktop lease!
        string? wcLeaseId = null;
        ExecutionAuthorityToken? wcToken = null;
        if (Hud.Enabled && op is "focus" or "restore" or "maximize" or "minimize" or "close" or "move_resize")
        {
            var leaseResp = Hud.AcquireDesktopLease(binding.Hwnd, binding.ProcessId, binding.ProcessName, BrokerIpcConstants.HardMaxDesktopLeaseMs);
            if (leaseResp == null)
            {
                var noLease = Fail($"window_control:{op}", "broker_unavailable", "WinPilot Broker v2 did not grant a desktop lease; refusing uncoordinated window control.");
                noLease.TargetHwndHex = binding.HwndHex;
                RecordActionAudit(noLease, binding);
                return noLease;
            }
            if (!leaseResp.Ok || string.IsNullOrWhiteSpace(leaseResp.LeaseId))
            {
                var busy = new ActionResult
                {
                    Success = false,
                    Action = $"window_control:{op}",
                    Delivery = leaseResp.ErrorCode is "stopped_by_user" or "paused_by_user" ? "paused" : "blocked",
                    ErrorCode = leaseResp.ErrorCode ?? "lease_busy",
                    Retryable = leaseResp.Retryable,
                    TargetHwndHex = binding.HwndHex,
                    Message = leaseResp.Message ?? "Desktop exclusive lease is currently held by another agent.",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
                RecordActionAudit(busy, binding);
                return busy;
            }
            wcLeaseId = leaseResp.LeaseId;
            wcToken = new ExecutionAuthorityToken
            {
                BrokerInstanceId = leaseResp.BrokerInstanceId ?? string.Empty,
                SessionId = leaseResp.SessionId ?? string.Empty,
                LeaseId = leaseResp.LeaseId,
                LeaseEpoch = leaseResp.LeaseEpoch,
                CapturedUserInputEpoch = leaseResp.UserInputEpoch,
                TargetHwnd = binding.Hwnd,
                TargetPid = binding.ProcessId,
                AbortOnUserInput = true
            };
        }

        bool success;
        try
        {
            if (op == "move_resize")
            {
                if (Hud.Enabled && wcToken != null &&
                    TryGetLeaseInvalidationError(Hud.GetGuardStatus(), wcToken, out string? mrErrCode, out string? mrErrMsg))
                {
                    var revoked = new ActionResult
                    {
                        Success = false,
                        Action = "window_control:move_resize",
                        Delivery = "blocked",
                        ErrorCode = mrErrCode,
                        Retryable = false,
                        TargetHwndHex = binding.HwndHex,
                        Message = mrErrMsg ?? "Desktop lease lost before window_control:move_resize.",
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                    RecordActionAudit(revoked, binding);
                    return revoked;
                }
                var cur = Windows.BuildWindowInfo(binding.Hwnd);
                if (cur == null)
                    return Fail("window_control:move_resize", "window_closed", "Target window is no longer available.");
                success = Windows.MoveResizeWindow(
                    binding.Hwnd,
                    x ?? cur.Bounds.X,
                    y ?? cur.Bounds.Y,
                    width ?? cur.Bounds.Width,
                    height ?? cur.Bounds.Height);
            }
            else if (Hud.SupportsBrokerWindowActions && wcToken != null && op is "focus" or "restore")
            {
                var bResp = Hud.ExecuteForegroundThroughBroker(new BrokerRequest
                {
                    Type = "exec_input",
                    BrokerInstanceId = wcToken.BrokerInstanceId,
                    SessionId = wcToken.SessionId,
                    LeaseId = wcToken.LeaseId,
                    LeaseEpoch = wcToken.LeaseEpoch,
                    CapturedUserInputEpoch = wcToken.CapturedUserInputEpoch,
                    TargetHwndHex = binding.HwndHex,
                    TargetPid = binding.ProcessId,
                    AbortOnUserInput = true,
                    InputAction = op == "focus" ? "focus" : "restore_window"
                }, 2500);
                if (bResp == null || !bResp.Ok)
                {
                    var rejected = new ActionResult
                    {
                        Success = false,
                        Action = $"window_control:{op}",
                        Delivery = "blocked",
                        ErrorCode = bResp?.ErrorCode ?? "broker_unavailable",
                        Retryable = bResp?.Retryable,
                        TargetHwndHex = binding.HwndHex,
                        Message = bResp?.Message ?? $"Broker rejected window_control:{op}.",
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                    RecordActionAudit(rejected, binding);
                    return rejected;
                }
                success = true;
            }
            else
            {
                if (Hud.Enabled && wcToken != null &&
                    TryGetLeaseInvalidationError(Hud.GetGuardStatus(), wcToken, out string? wcErrCode, out string? wcErrMsg))
                {
                    var revoked = new ActionResult
                    {
                        Success = false,
                        Action = $"window_control:{op}",
                        Delivery = "blocked",
                        ErrorCode = wcErrCode,
                        Retryable = false,
                        TargetHwndHex = binding.HwndHex,
                        Message = wcErrMsg ?? $"Desktop lease lost before window_control:{op}.",
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                    RecordActionAudit(revoked, binding);
                    return revoked;
                }
                success = Windows.SetWindowState(binding.Hwnd, op);
            }
        }
        finally
        {
            if (wcLeaseId != null) Hud.ReleaseDesktopLease(wcLeaseId);
        }

        var wcRes = new ActionResult
        {
            Success = success,
            Action = $"window_control:{op}",
            Delivery = bgLock ? "background_window" : "window_control",
            ErrorCode = success ? null : "window_control_failed",
            TargetHwndHex = binding.HwndHex,
            Message = success ? $"Executed '{op}' on window {binding.HwndHex} ({binding.Title})." : $"Failed to execute '{op}' on window {binding.HwndHex}.",
            Verification = new VerificationResult { Status = success ? "verified" : "failed", Method = "l0_delivery", ElapsedMs = sw.ElapsedMilliseconds },
            ElapsedMs = sw.ElapsedMilliseconds
        };
        RecordActionAudit(wcRes, binding);
        return wcRes;
    }

    public ActionResult Click(
        string? refId = null,
        int? x = null,
        int? y = null,
        string coordSpace = "snapshot",
        string button = "left",
        string? window = null,
        string? mode = null,
        string? snapshotId = null,
        string? verify = null,
        ExpectSpec? expect = null)
        => ClickInternal(refId, x, y, coordSpace, button, window, mode, snapshotId, verify, expect, pinnedBinding: null, expectedHudInstance: null, fgCtx: null);

    private ActionResult ClickInternal(
        string? refId,
        int? x,
        int? y,
        string coordSpace,
        string button,
        string? window,
        string? mode,
        string? snapshotId,
        string? verify,
        ExpectSpec? expect,
        TargetBinding? pinnedBinding,
        string? expectedHudInstance,
        ForegroundExecutionContext? fgCtx)
    {
        if (_protection != null)
            return ProtectedWrite(new BatchStep { Action = "click", RefId = refId, Button = button, X = x, Y = y,
                Verify = verify, Expect = expect }, window, mode, snapshotId);
        if (TryGetGuardFailure("click", out var blocked, out bool bgLock, out _, expectedHudInstance))
        {
            RecordActionAudit(blocked, pinnedBinding);
            return blocked;
        }

        bool requiresSnapshot = !string.IsNullOrWhiteSpace(refId) ||
            (x.HasValue && y.HasValue && !string.Equals(coordSpace, "screen", StringComparison.OrdinalIgnoreCase));
        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding, out var binding, out var ctx, out var deltaX, out var deltaY, out var err, requiresSnapshot))
            return Fail("click", err!.Value.code, err.Value.message);

        IntPtr targetHwnd = binding?.Hwnd ?? IntPtr.Zero;
        AutomationElement? uiaEl = null;
        RectBox? highlight = null;
        string? label = null;
        int screenX, screenY;

        if (!string.IsNullOrWhiteSpace(refId))
        {
            if (ctx == null || !ctx.ElementsByRef.TryGetValue(refId.Trim(), out var info))
            {
                return Fail("click", "ref_not_found", $"Element ref '{refId}' not found in snapshot '{snapshotId ?? ctx?.Snapshot.SnapshotId ?? "none"}'. Take a fresh snapshot first.");
            }
            var adjusted = info.BoundsScreen.Offset(deltaX, deltaY);
            screenX = adjusted.CenterX;
            screenY = adjusted.CenterY;
            highlight = adjusted;
            label = !string.IsNullOrWhiteSpace(info.Name) ? info.Name : $"{info.ControlType} {info.RefId}";
            if (!TryResolveLiveUia(ctx, info, out uiaEl))
                return Fail("click", "stale_element", "Cannot verify control identity in the bound window. Take a new snapshot.");
        }
        else if (x.HasValue && y.HasValue)
        {
            (screenX, screenY) = MapToScreen(x.Value, y.Value, coordSpace, ctx, deltaX, deltaY);
        }
        else
        {
            return Fail("click", "invalid_argument", "Specify either refId (e.g. 'e3' or 'o2') or (x, y) coordinates.");
        }

        var beforeState = CapturePreActionUiaState(uiaEl, verify, expect);
        var res = Input.Click(targetHwnd, screenX, screenY, button, uiaEl, highlight, mode ?? _defaultMode, bgLock, label, fgCtx);
        if (string.IsNullOrEmpty(res.TargetHwndHex) && binding != null) res.TargetHwndHex = binding.HwndHex;

        ApplyVerification(res, binding, uiaEl, beforeState, verify, expect, typedText: null, textMode: null);
        RecordActionAudit(res, binding);
        return res;
    }

    public ActionResult TypeText(
        string text,
        string? refId = null,
        int? x = null,
        int? y = null,
        string coordSpace = "snapshot",
        bool clearFirst = false,
        bool pressEnter = false,
        string? window = null,
        string? mode = null,
        string? snapshotId = null,
        string? verify = null,
        ExpectSpec? expect = null,
        string? textMode = null,
        string? newlinePolicy = null,
        bool allowSubmit = false)
        => TypeTextInternal(text, refId, x, y, coordSpace, clearFirst, pressEnter, window, mode, snapshotId, verify, expect, textMode, newlinePolicy, allowSubmit, pinnedBinding: null, expectedHudInstance: null, fgCtx: null);

    private ActionResult TypeTextInternal(
        string text,
        string? refId,
        int? x,
        int? y,
        string coordSpace,
        bool clearFirst,
        bool pressEnter,
        string? window,
        string? mode,
        string? snapshotId,
        string? verify,
        ExpectSpec? expect,
        string? textMode,
        string? newlinePolicy,
        bool allowSubmit,
        TargetBinding? pinnedBinding,
        string? expectedHudInstance,
        ForegroundExecutionContext? fgCtx)
    {
        if (_protection != null)
            return ProtectedWrite(new BatchStep { Action = "type", Text = text, RefId = refId, X = x, Y = y,
                ClearFirst = clearFirst, PressEnter = pressEnter, TextMode = textMode, NewlinePolicy = newlinePolicy,
                AllowSubmit = allowSubmit, Verify = verify, Expect = expect }, window, mode, snapshotId);
        if (TryGetGuardFailure("type", out var blocked, out bool bgLock, out _, expectedHudInstance))
        {
            RecordActionAudit(blocked, pinnedBinding);
            return blocked;
        }

        bool requiresSnapshot = !string.IsNullOrWhiteSpace(refId) ||
            (x.HasValue && y.HasValue && !string.Equals(coordSpace, "screen", StringComparison.OrdinalIgnoreCase));
        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding, out var binding, out var ctx, out var deltaX, out var deltaY, out var err, requiresSnapshot))
            return Fail("type", err!.Value.code, err.Value.message);

        IntPtr targetHwnd = binding?.Hwnd ?? IntPtr.Zero;
        AutomationElement? uiaEl = null;
        RectBox? rect = null;

        if (!string.IsNullOrWhiteSpace(refId))
        {
            if (ctx == null || !ctx.ElementsByRef.TryGetValue(refId.Trim(), out var info))
            {
                return Fail("type", "ref_not_found", $"Element ref '{refId}' not found in snapshot '{snapshotId ?? ctx?.Snapshot.SnapshotId ?? "none"}'.");
            }
            var adjusted = info.BoundsScreen.Offset(deltaX, deltaY);
            rect = adjusted;
            if (!TryResolveLiveUia(ctx, info, out uiaEl))
                return Fail("type", "stale_element", "Cannot verify control identity in the bound window. Take a new snapshot.");
        }
        else if (x.HasValue && y.HasValue)
        {
            var (sx, sy) = MapToScreen(x.Value, y.Value, coordSpace, ctx, deltaX, deltaY);
            rect = new RectBox(sx - 2, sy - 2, 4, 4);
        }

        string effectiveTextMode = clearFirst ? "replace" : (string.IsNullOrWhiteSpace(textMode) ? "insert" : textMode);
        var typeOpts = new TypeInputOptions(
            ClearFirst: clearFirst,
            PressEnter: pressEnter,
            TextMode: effectiveTextMode,
            NewlinePolicy: newlinePolicy ?? "preserve",
            AllowSubmit: allowSubmit,
            Mode: mode ?? _defaultMode,
            BackgroundOnlyLock: bgLock,
            BaselineUserInputEpoch: fgCtx?.BaselineUserInputEpoch,
            AbortOnUserInput: fgCtx?.AbortOnUserInput ?? true,
            RestoreCursor: fgCtx?.RestoreCursor ?? true,
            BrokerToken: fgCtx?.BrokerToken,
            MidActionAbortCheck: fgCtx?.MidActionAbortCheck);

        var beforeState = CapturePreActionUiaState(uiaEl, verify, expect);
        var res = Input.TypeText(targetHwnd, text, uiaEl, rect, clearFirst, pressEnter, mode ?? _defaultMode, bgLock, typeOpts);
        if (string.IsNullOrEmpty(res.TargetHwndHex) && binding != null) res.TargetHwndHex = binding.HwndHex;

        ApplyVerification(res, binding, uiaEl, beforeState, verify, expect, typedText: text, textMode: effectiveTextMode);
        RecordActionAudit(res, binding);
        return res;
    }

    public ActionResult Hotkey(
        string keys,
        string? window = null,
        string? mode = null,
        bool allowSystemShortcut = false,
        string? snapshotId = null)
        => HotkeyInternal(keys, window, mode, allowSystemShortcut, snapshotId, pinnedBinding: null, expectedHudInstance: null, fgCtx: null);

    private ActionResult HotkeyInternal(
        string keys,
        string? window,
        string? mode,
        bool allowSystemShortcut,
        string? snapshotId,
        TargetBinding? pinnedBinding,
        string? expectedHudInstance,
        ForegroundExecutionContext? fgCtx)
    {
        if (_protection != null) return ProtectedDenied("hotkey");
        if (TryGetGuardFailure("hotkey", out var blocked, out bool bgLock, out _, expectedHudInstance))
        {
            RecordActionAudit(blocked, pinnedBinding);
            return blocked;
        }

        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding, out var binding, out _, out _, out _, out var err))
            return Fail("hotkey", err!.Value.code, err.Value.message);

        IntPtr targetHwnd = binding?.Hwnd ?? IntPtr.Zero;
        var res = Input.Hotkey(targetHwnd, keys, mode ?? _defaultMode, bgLock, allowSystemShortcut, fgCtx);
        if (string.IsNullOrEmpty(res.TargetHwndHex) && binding != null) res.TargetHwndHex = binding.HwndHex;
        res.Verification ??= new VerificationResult { Status = res.Success ? "verified" : "failed", Method = "l0_delivery" };
        RecordActionAudit(res, binding);
        return res;
    }

    public ActionResult Scroll(
        string direction = "down",
        int amount = 3,
        string? refId = null,
        int? x = null,
        int? y = null,
        string coordSpace = "snapshot",
        string? window = null,
        string? mode = null,
        string? snapshotId = null)
        => ScrollInternal(direction, amount, refId, x, y, coordSpace, window, mode, snapshotId, pinnedBinding: null, expectedHudInstance: null, fgCtx: null);

    private ActionResult ScrollInternal(
        string direction,
        int amount,
        string? refId,
        int? x,
        int? y,
        string coordSpace,
        string? window,
        string? mode,
        string? snapshotId,
        TargetBinding? pinnedBinding,
        string? expectedHudInstance,
        ForegroundExecutionContext? fgCtx)
    {
        if (_protection != null) return ProtectedDenied("scroll");
        if (TryGetGuardFailure("scroll", out var blocked, out bool bgLock, out _, expectedHudInstance))
        {
            RecordActionAudit(blocked, pinnedBinding);
            return blocked;
        }

        bool requiresSnapshot = !string.IsNullOrWhiteSpace(refId) ||
            (x.HasValue && y.HasValue && !string.Equals(coordSpace, "screen", StringComparison.OrdinalIgnoreCase));
        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding, out var binding, out var ctx, out var deltaX, out var deltaY, out var err, requiresSnapshot))
            return Fail("scroll", err!.Value.code, err.Value.message);

        IntPtr targetHwnd = binding?.Hwnd ?? IntPtr.Zero;
        AutomationElement? uiaEl = null;
        int screenX, screenY;

        if (!string.IsNullOrWhiteSpace(refId))
        {
            if (ctx == null || !ctx.ElementsByRef.TryGetValue(refId.Trim(), out var info))
                return Fail("scroll", "ref_not_found", $"Element ref '{refId}' not found in snapshot '{snapshotId ?? ctx?.Snapshot.SnapshotId ?? "none"}'.");
            var adjusted = info.BoundsScreen.Offset(deltaX, deltaY);
            screenX = adjusted.CenterX;
            screenY = adjusted.CenterY;
            if (!TryResolveLiveUia(ctx, info, out uiaEl))
                return Fail("scroll", "stale_element", "Cannot verify control identity in the bound window. Take a new snapshot.");
        }
        else if (x.HasValue && y.HasValue)
        {
            (screenX, screenY) = MapToScreen(x.Value, y.Value, coordSpace, ctx, deltaX, deltaY);
        }
        else if (ctx != null)
        {
            screenX = ctx.Snapshot.CaptureBoundsScreen.CenterX + deltaX;
            screenY = ctx.Snapshot.CaptureBoundsScreen.CenterY + deltaY;
        }
        else if (binding != null && Windows.BuildWindowInfo(binding.Hwnd) is { } wInfo)
        {
            screenX = wInfo.Bounds.CenterX;
            screenY = wInfo.Bounds.CenterY;
        }
        else
        {
            var vs = DpiHelper.GetVirtualScreenBounds();
            screenX = vs.CenterX;
            screenY = vs.CenterY;
        }

        var res = Input.Scroll(targetHwnd, screenX, screenY, direction, amount, uiaEl, mode ?? _defaultMode, bgLock, fgCtx);
        if (string.IsNullOrEmpty(res.TargetHwndHex) && binding != null) res.TargetHwndHex = binding.HwndHex;
        res.Verification ??= new VerificationResult { Status = res.Success ? "verified" : "failed", Method = "l0_delivery" };
        RecordActionAudit(res, binding);
        return res;
    }

    public ActionResult Drag(
        int fromX, int fromY,
        int toX, int toY,
        string coordSpace = "snapshot",
        string? window = null,
        string? mode = null,
        string? snapshotId = null)
        => DragInternal(fromX, fromY, toX, toY, coordSpace, window, mode, snapshotId, pinnedBinding: null, expectedHudInstance: null, fgCtx: null);

    private ActionResult DragInternal(
        int fromX, int fromY,
        int toX, int toY,
        string coordSpace,
        string? window,
        string? mode,
        string? snapshotId,
        TargetBinding? pinnedBinding,
        string? expectedHudInstance,
        ForegroundExecutionContext? fgCtx)
    {
        if (_protection != null) return ProtectedDenied("drag");
        if (TryGetGuardFailure("drag", out var blocked, out bool bgLock, out _, expectedHudInstance))
        {
            RecordActionAudit(blocked, pinnedBinding);
            return blocked;
        }

        bool requiresSnapshot = !string.Equals(coordSpace, "screen", StringComparison.OrdinalIgnoreCase);
        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding, out var binding, out var ctx, out var deltaX, out var deltaY, out var err, requiresSnapshot))
            return Fail("drag", err!.Value.code, err.Value.message);

        IntPtr targetHwnd = binding?.Hwnd ?? IntPtr.Zero;
        var (fx, fy) = MapToScreen(fromX, fromY, coordSpace, ctx, deltaX, deltaY);
        var (tx, ty) = MapToScreen(toX, toY, coordSpace, ctx, deltaX, deltaY);
        var res = Input.Drag(targetHwnd, fx, fy, tx, ty, mode ?? _defaultMode, bgLock, fgCtx);
        if (string.IsNullOrEmpty(res.TargetHwndHex) && binding != null) res.TargetHwndHex = binding.HwndHex;
        res.Verification ??= new VerificationResult { Status = res.Success ? "verified" : "failed", Method = "l0_delivery" };
        RecordActionAudit(res, binding);
        return res;
    }

    public Task<ActionResult> WaitAsync(string? waitForText = null, int timeoutMs = 6000, string? window = null, string? snapshotId = null)
        => WaitInternalAsync(waitForText, timeoutMs, window, snapshotId, pinnedBinding: null, expectedHudInstance: null);

    private async Task<ActionResult> WaitInternalAsync(
        string? waitForText,
        int timeoutMs,
        string? window,
        string? snapshotId,
        TargetBinding? pinnedBinding,
        string? expectedHudInstance)
    {
        var sw = Stopwatch.StartNew();
        if (_protection != null)
        {
            if (CheckProtection(window, out _) is string code) return ProtectedDenied("wait", code);
            window = ProtectedWindow;
            expectedHudInstance = _protection.BrokerId;
        }
        if (TryGetGuardFailure("wait", out var initialBlocked, out _, out _, expectedHudInstance))
            return initialBlocked;

        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding, out var binding, out _, out _, out _, out var err))
            return Fail("wait", err!.Value.code, err.Value.message);

        IntPtr targetHwnd = binding?.Hwnd ?? IntPtr.Zero;
        var ui = WinPilotStrings.Current;
        if (_protection != null && binding?.Hwnd != _protection.Target.Hwnd) return ProtectedDenied("wait", "target_conflict");
        if (_protection == null) Hud.NotifyAction(
            string.IsNullOrWhiteSpace(waitForText) ? ui.ActionWaitStable : ui.FormatWaitText(waitForText),
            _defaultMode);

        CaptureFrame? prev = null;
        int stableStreak = 0;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (TryGetGuardFailure("wait", out var blocked, out _, out _, expectedHudInstance))
                return blocked;
            if (_protection != null && CheckProtection(window, out _, checkHud: false) is string code)
                return ProtectedDenied("wait", code);

            if (binding != null && !Windows.IsWindowAlive(binding.Hwnd, binding.ProcessId))
                return Fail("wait", "window_closed", "Bound target window closed during wait.");

            if (!string.IsNullOrWhiteSpace(waitForText))
            {
                if (targetHwnd != IntPtr.Zero)
                {
                    var winInfo = Windows.BuildWindowInfo(targetHwnd);
                    var bounds = winInfo?.Bounds ?? new RectBox(0, 0, 1920, 1080);
                    var walk = Uia.InspectWindow(targetHwnd, bounds, 80, 12, waitForText, 1200);
                    if (_protection != null)
                    {
                        if (CheckProtection(window, out _) is string interrupted) return ProtectedDenied("wait", interrupted);
                        if (walk.ClientUnavailable || walk.TimedOut)
                            return ProtectedDenied("wait", walk.ClientUnavailable ? "uia_client_unavailable" : "uia_timeout");
                    }
                    if (walk.Elements.Count > 0)
                    {
                        return new ActionResult
                        {
                            Success = true,
                            Action = "wait",
                            Delivery = "background_uia",
                            TargetHwndHex = binding?.HwndHex,
                            Message = $"Found matching UI text '{waitForText}' after {sw.ElapsedMilliseconds}ms.",
                            Verification = new VerificationResult { Status = "verified", Method = "uia_text_poll", ElapsedMs = sw.ElapsedMilliseconds },
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }
                }
            }
            else
            {
                CaptureFrame curr;
                try
                {
                    curr = targetHwnd != IntPtr.Zero
                        ? CaptureBound(targetHwnd, new CaptureRequestOptions())
                        : Capture.CaptureMonitor(null);
                }
                catch when (_protection != null) { return ProtectedDenied("wait", "window_capture_unavailable"); }

                if (_protection != null && CheckProtection(window, out _) is string interrupted)
                    return ProtectedDenied("wait", interrupted);
                if (prev != null)
                {
                    double diff = ScreenCapture.ComputeFrameDiff(prev, curr);
                    if (diff < 0.0025)
                    {
                        stableStreak++;
                        if (stableStreak >= 2)
                        {
                            return new ActionResult
                            {
                                Success = true,
                                Action = "wait",
                                Delivery = "visual_stable",
                                TargetHwndHex = binding?.HwndHex,
                                Message = $"Screen stabilized after {sw.ElapsedMilliseconds}ms (diff={diff:F5}).",
                                Verification = new VerificationResult { Status = "verified", Method = "frame_diff", ElapsedMs = sw.ElapsedMilliseconds },
                                ElapsedMs = sw.ElapsedMilliseconds
                            };
                        }
                    }
                    else
                    {
                        stableStreak = 0;
                    }
                }
                prev = curr;
            }

            await Task.Delay(250);
        }

        return Fail("wait", "wait_timeout", $"Wait timed out after {timeoutMs}ms.");
    }

    public async Task<BatchResult> ExecuteBatchAsync(
        IReadOnlyList<BatchStep> steps,
        string? window = null,
        string? mode = null,
        bool snapshotAfter = true,
        SnapshotOptions? finalSnapshotOptions = null,
        string? snapshotId = null,
        FocusPolicy? focusPolicy = null)
    {
        var sw = Stopwatch.StartNew();
        if (_protection != null)
            return await ProtectedBatchAsync(steps, window, mode, snapshotId, snapshotAfter, finalSnapshotOptions, focusPolicy);
        var batch = new BatchResult { TotalSteps = steps.Count };
        var policy = focusPolicy ?? new FocusPolicy();
        bool isBatchFocusScope = string.Equals(policy.Scope, "batch", StringComparison.OrdinalIgnoreCase);
        bool wantConditionalRestore = string.Equals(policy.Restore, "if_safe", StringComparison.OrdinalIgnoreCase);
        int maxLeaseMs = Math.Clamp(policy.MaxLeaseMs, 250, BrokerIpcConstants.HardMaxDesktopLeaseMs);
        bool abortOnUser = policy.AbortOnUserInput;

        // 1. Unified safety guard at batch start (capture HUD InstanceId to catch mid-batch restarts)
        if (TryGetGuardFailure("batch", out var guardFail, out bool bgLock, out string? hudInstanceId))
        {
            batch.Success = false;
            batch.ErrorCode = guardFail.ErrorCode;
            batch.Message = guardFail.Message;
            batch.StepResults.Add(guardFail);
            batch.ElapsedMs = sw.ElapsedMilliseconds;
            return batch;
        }

        // 2. Pin ONE authoritative TargetBinding for ALL steps AND final snapshotAfter!
        bool batchRequiresSnapshot = steps.Any(s =>
            !string.IsNullOrWhiteSpace(s.RefId) ||
            (s.Action.ToLowerInvariant() is "click" or "type" or "scroll" or "drag" &&
             (s.X.HasValue || s.Y.HasValue || s.ToX.HasValue || s.ToY.HasValue)));
        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding: null, out var pinnedBinding, out _, out _, out _, out var bindErr, batchRequiresSnapshot))
        {
            batch.Success = false;
            batch.ErrorCode = bindErr!.Value.code;
            batch.Message = bindErr.Value.message;
            batch.StepResults.Add(Fail("batch", bindErr.Value.code, bindErr.Value.message));
            batch.ElapsedMs = sw.ElapsedMilliseconds;
            return batch;
        }

        batch.BoundWindowHwndHex = pinnedBinding?.HwndHex;

        // 3. Acquire optional Broker desktop exclusive lease + batch focus lease
        bool strictBgBatch = bgLock || string.Equals(mode ?? _defaultMode, "background", StringComparison.OrdinalIgnoreCase);
        WindowInfoModel? originalFg = isBatchFocusScope ? Windows.GetForegroundWindowInfo() : null;
        bool focusWasChangedForBatch = false;
        bool userInterrupted = false;
        string? leasedId = null;
        ExecutionAuthorityToken? brokerToken = null;
        long? baselineUserEpoch = Ownership?.UserInputEpoch;
        var leaseClock = Stopwatch.StartNew();

        if (!strictBgBatch && pinnedBinding != null && Hud.Enabled)
        {
            var leaseResp = Hud.AcquireDesktopLease(pinnedBinding.Hwnd, pinnedBinding.ProcessId, pinnedBinding.ProcessName, maxLeaseMs);
            if (leaseResp == null)
            {
                // CRITICAL P0-2 (C03.noLease): When HUD/Broker is enabled, NEVER execute foreground batch without an explicit Broker lease!
                batch.Success = false;
                batch.ErrorCode = "broker_unavailable";
                batch.Retryable = false;
                batch.Message = "WinPilot Broker v2 did not grant a desktop lease; batch aborted fail-closed.";
                batch.StepResults.Add(Fail("batch", "broker_unavailable", batch.Message));
                batch.ElapsedMs = sw.ElapsedMilliseconds;
                return batch;
            }

            if (!leaseResp.Ok || string.IsNullOrWhiteSpace(leaseResp.LeaseId))
            {
                batch.Success = false;
                batch.ErrorCode = leaseResp.ErrorCode ?? "lease_busy";
                batch.Retryable = leaseResp.Retryable;
                batch.Message = leaseResp.Message ?? "Desktop exclusive lease rejected by Broker.";
                batch.StepResults.Add(Fail("batch", batch.ErrorCode, batch.Message));
                batch.ElapsedMs = sw.ElapsedMilliseconds;
                return batch;
            }

            leasedId = leaseResp.LeaseId;
            batch.LeaseEpoch = leaseResp.LeaseEpoch;
            baselineUserEpoch ??= leaseResp.UserInputEpoch;
            brokerToken = new ExecutionAuthorityToken
            {
                BrokerInstanceId = leaseResp.BrokerInstanceId ?? string.Empty,
                SessionId = leaseResp.SessionId ?? string.Empty,
                LeaseId = leaseResp.LeaseId,
                LeaseEpoch = leaseResp.LeaseEpoch,
                CapturedUserInputEpoch = baselineUserEpoch.Value,
                TargetHwnd = pinnedBinding.Hwnd,
                TargetPid = pinnedBinding.ProcessId,
                AbortOnUserInput = abortOnUser
            };
        }

        try
        {
            if (isBatchFocusScope && !strictBgBatch && pinnedBinding != null)
            {
                if (abortOnUser && Ownership != null && baselineUserEpoch.HasValue && Ownership.HasUserIntervenedSince(baselineUserEpoch.Value))
                {
                    userInterrupted = true;
                    return AbortBatchUserInterrupted(batch, sw);
                }

                if (originalFg == null || originalFg.Hwnd != pinnedBinding.Hwnd)
                {
                    bool focusedOk;
                    string focusErrCode = "focus_failed";
                    string focusErrMsg = $"Failed to acquire batch focus lease on window {pinnedBinding.HwndHex}.";

                    if (Hud.SupportsBrokerWindowActions && brokerToken != null)
                    {
                        var bFocus = Hud.ExecuteForegroundThroughBroker(new BrokerRequest
                        {
                            Type = "exec_input",
                            BrokerInstanceId = brokerToken.BrokerInstanceId,
                            SessionId = brokerToken.SessionId,
                            LeaseId = brokerToken.LeaseId,
                            LeaseEpoch = brokerToken.LeaseEpoch,
                            CapturedUserInputEpoch = brokerToken.CapturedUserInputEpoch,
                            TargetHwndHex = pinnedBinding.HwndHex,
                            TargetPid = pinnedBinding.ProcessId,
                            AbortOnUserInput = brokerToken.AbortOnUserInput,
                            InputAction = "focus"
                        }, 2500);
                        focusedOk = bFocus != null && bFocus.Ok;
                        if (!focusedOk)
                        {
                            focusErrCode = bFocus?.ErrorCode ?? "broker_unavailable";
                            focusErrMsg = bFocus?.Message ?? focusErrMsg;
                        }
                    }
                    else
                    {
                        if (Hud.Enabled && brokerToken != null &&
                            TryGetLeaseInvalidationError(Hud.GetGuardStatus(), brokerToken, out string? initErrCode, out string? initErrMsg))
                        {
                            focusedOk = false;
                            focusErrCode = initErrCode!;
                            focusErrMsg = initErrMsg ?? focusErrMsg;
                        }
                        else
                        {
                            focusedOk = Windows.FocusWindow(pinnedBinding.Hwnd);
                        }
                    }

                    if (!focusedOk)
                    {
                        batch.Success = false;
                        batch.ErrorCode = focusErrCode;
                        batch.FocusRestored = false;
                        batch.Message = focusErrMsg;
                        batch.StepResults.Add(Fail("batch", focusErrCode, focusErrMsg));
                        batch.ElapsedMs = sw.ElapsedMilliseconds;
                        return batch;
                    }
                    focusWasChangedForBatch = true;
                }
            }

            var fgCtx = new ForegroundExecutionContext(
                BaselineUserInputEpoch: baselineUserEpoch,
                AbortOnUserInput: abortOnUser,
                RestoreCursor: !isBatchFocusScope,
                SkipFocusIfAlreadyTarget: isBatchFocusScope,
                BrokerToken: brokerToken);

            foreach (var step in steps)
            {
                // Re-verify live Broker lease ownership before every step so an expired/handed-off lease NEVER acts (X04/X12!)
                if (brokerToken != null && Hud.Enabled && !strictBgBatch)
                {
                    var liveStatus = Hud.GetGuardStatus();
                    if (TryGetLeaseInvalidationError(liveStatus, brokerToken, out string? leaseErrCode, out string? leaseErrMsg))
                    {
                        var revErr = Fail(step.Action, leaseErrCode!, leaseErrMsg!);
                        batch.StepResults.Add(revErr);
                        batch.Success = false;
                        batch.ErrorCode = leaseErrCode;
                        batch.Message = leaseErrMsg;
                        batch.ElapsedMs = sw.ElapsedMilliseconds;
                        return batch;
                    }
                }

                // Enforce batch lease hard deadline across ALL leased batches (both scope=step and scope=batch: X04/X12!)
                if (leasedId != null && !strictBgBatch && leaseClock.ElapsedMilliseconds >= maxLeaseMs)
                {
                    var expErr = Fail(step.Action, "lease_expired", $"Batch desktop lease exceeded maxLeaseMs={maxLeaseMs}ms.");
                    batch.StepResults.Add(expErr);
                    batch.Success = false;
                    batch.ErrorCode = "lease_expired";
                    batch.Message = expErr.Message;
                    batch.ElapsedMs = sw.ElapsedMilliseconds;
                    return batch;
                }

                // Enforce instant user takeover abort before every step!
                if (abortOnUser && Ownership != null && baselineUserEpoch.HasValue &&
                    (!Ownership.IsHealthy || Ownership.HasUserIntervenedSince(baselineUserEpoch.Value)))
                {
                    userInterrupted = true;
                    return AbortBatchUserInterrupted(batch, sw);
                }

                // Verify pinned window is still alive before each step
                if (pinnedBinding != null && !Windows.IsWindowAlive(pinnedBinding.Hwnd, pinnedBinding.ProcessId))
                {
                    var closedErr = Fail(step.Action, "window_closed", $"Bound window {pinnedBinding.HwndHex} ({pinnedBinding.Title}) closed mid-batch.");
                    batch.StepResults.Add(closedErr);
                    batch.Success = false;
                    batch.ErrorCode = closedErr.ErrorCode;
                    batch.Message = closedErr.Message;
                    batch.ElapsedMs = sw.ElapsedMilliseconds;
                    return batch;
                }

                ActionResult res = step.Action.ToLowerInvariant() switch
                {
                    "click" => ClickInternal(step.RefId, step.X, step.Y, "snapshot", step.Button ?? "left", window, mode, snapshotId, step.Verify, step.Expect, pinnedBinding, hudInstanceId, fgCtx),
                    "type" => TypeTextInternal(step.Text ?? "", step.RefId, step.X, step.Y, "snapshot", step.ClearFirst, step.PressEnter, window, mode, snapshotId, step.Verify, step.Expect, step.TextMode, step.NewlinePolicy, step.AllowSubmit, pinnedBinding, hudInstanceId, fgCtx),
                    "hotkey" => HotkeyInternal(step.Keys ?? "", window, mode, step.AllowSystemShortcut, snapshotId, pinnedBinding, hudInstanceId, fgCtx),
                    "scroll" => ScrollInternal(step.Direction ?? "down", step.Amount, step.RefId, step.X, step.Y, "snapshot", window, mode, snapshotId, pinnedBinding, hudInstanceId, fgCtx),
                    "drag" => DragInternal(step.X ?? 0, step.Y ?? 0, step.ToX ?? 0, step.ToY ?? 0, "snapshot", window, mode, snapshotId, pinnedBinding, hudInstanceId, fgCtx),
                    "wait" => await WaitInternalAsync(step.WaitForText, step.TimeoutMs, window, snapshotId, pinnedBinding, hudInstanceId),
                    "focus" => FocusTargetInternal(window, mode, snapshotId, pinnedBinding, hudInstanceId, brokerToken),
                    _ => Fail(step.Action, "unknown_action", $"Unknown batch action '{step.Action}'.")
                };

                batch.StepResults.Add(res);
                if (!res.Success)
                {
                    if (res.ErrorCode == "user_interrupted")
                    {
                        userInterrupted = true;
                        batch.Retryable = false;
                        batch.FocusRestored = false;
                        batch.CursorRestored = false;
                    }
                    batch.Success = false;
                    batch.ErrorCode = res.ErrorCode;
                    batch.Message = res.Message;
                    batch.ElapsedMs = sw.ElapsedMilliseconds;
                    return batch;
                }

                batch.CompletedSteps++;

                // Reuse DelayAfterMs budget if verification already waited
                int remainingDelay = step.DelayAfterMs - (int)(res.Verification?.ElapsedMs ?? 0);
                if (remainingDelay > 0)
                {
                    await Task.Delay(Math.Min(remainingDelay, 5000));
                }
            }

            long actionsCompletedQpc = Stopwatch.GetTimestamp();
            // CRITICAL (B04.binding): Resolve previous FrameSequence strictly for pinnedBinding.Hwnd, NEVER _latestEntry from another window!
            long prevFrameSeq = GetLastFrameSequenceForWindow(snapshotId, pinnedBinding);

            batch.Success = true;
            if (snapshotAfter)
            {
                // CRITICAL (B04): Always recapture the EXACT pinned batch binding with freshness='after_action'
                // so a cached pre-action frame is NEVER mistaken for post-action verification!
                var opts = finalSnapshotOptions ?? new SnapshotOptions
                {
                    Window = pinnedBinding?.HwndHex ?? window ?? _latestEntry?.Binding?.HwndHex
                };
                if (pinnedBinding != null && string.IsNullOrWhiteSpace(opts.Window))
                    opts.Window = pinnedBinding.HwndHex;

                opts.Freshness = "after_action";
                opts.AfterQpcTicks = actionsCompletedQpc;
                opts.AfterFrameSequence = prevFrameSeq;

                batch.FinalSnapshot = await SnapshotInternalAsync(opts, activeBatchToken: brokerToken);
            }
            batch.ElapsedMs = sw.ElapsedMilliseconds;
            return batch;
        }
        finally
        {
            // CRITICAL P0-2 (C03.restore, C05.afterStep, C05.restoreEpoch, X03.expiredRestore, X05.bgRestore):
            // 1. Focus restore MUST occur BEFORE releasing the desktop lease (never after handoff to another agent!)
            // 2. NEVER restore focus if batch failed, lease expired/revoked, BG-only lock enabled, user stopped/paused, or Broker UserInputEpoch advanced!
            if (isBatchFocusScope && wantConditionalRestore && focusWasChangedForBatch && originalFg != null && pinnedBinding != null)
            {
                bool canRestore = batch.Success && !userInterrupted;

                if (canRestore && leasedId != null && leaseClock.ElapsedMilliseconds >= maxLeaseMs)
                {
                    canRestore = false;
                }

                if (canRestore && abortOnUser && Ownership != null && baselineUserEpoch.HasValue)
                {
                    canRestore = Ownership.IsHealthy && !Ownership.HasUserIntervenedSince(baselineUserEpoch.Value);
                }

                if (canRestore)
                {
                    var liveGuard = Hud.GetGuardStatus();
                    if (liveGuard == null || !liveGuard.Ok ||
                        liveGuard.Stopped || liveGuard.UserStopped ||
                        liveGuard.Paused || liveGuard.UserPaused ||
                        liveGuard.BackgroundOnlyLock || liveGuard.UserBackgroundOnlyLock ||
                        IsCurrentSessionPaused(liveGuard))
                    {
                        canRestore = false;
                    }
                    else
                    {
                        // Catch Broker-side user input takeover even when local Ownership == null (C05.restoreEpoch!)
                        if (abortOnUser && baselineUserEpoch.HasValue && liveGuard.UserInputEpoch > 0 && liveGuard.UserInputEpoch != baselineUserEpoch.Value)
                            canRestore = false;

                        // Confirm WE STILL HOLD the exact unexpired lease before mutating focus (X03.expiredRestore!)
                        if (brokerToken != null && Hud.Enabled && TryGetLeaseInvalidationError(liveGuard, brokerToken, out _, out _))
                            canRestore = false;
                    }
                }

                if (canRestore)
                {
                    if (Hud.SupportsBrokerWindowActions && brokerToken != null)
                    {
                        var bRestore = Hud.ExecuteForegroundThroughBroker(new BrokerRequest
                        {
                            Type = "exec_input",
                            BrokerInstanceId = brokerToken.BrokerInstanceId,
                            SessionId = brokerToken.SessionId,
                            LeaseId = brokerToken.LeaseId,
                            LeaseEpoch = brokerToken.LeaseEpoch,
                            CapturedUserInputEpoch = brokerToken.CapturedUserInputEpoch,
                            TargetHwndHex = pinnedBinding.HwndHex,
                            TargetPid = pinnedBinding.ProcessId,
                            RestoreHwndHex = originalFg.HwndHex,
                            RestorePid = originalFg.ProcessId,
                            AbortOnUserInput = brokerToken.AbortOnUserInput,
                            InputAction = "restore_focus"
                        }, 2500);
                        batch.FocusRestored = bRestore != null && bRestore.Ok;
                    }
                    else
                    {
                        var curFg = Windows.GetForegroundWindowInfo();
                        bool stillOnTarget = curFg != null && curFg.Hwnd == pinnedBinding.Hwnd;
                        bool origAlive = Windows.IsWindowAlive(originalFg.Hwnd, originalFg.ProcessId);
                        batch.FocusRestored = (stillOnTarget && origAlive) && Windows.FocusWindow(originalFg.Hwnd);
                    }
                }
                else
                {
                    batch.FocusRestored = false;
                }
            }

            if (leasedId != null)
            {
                Hud.ReleaseDesktopLease(leasedId);
            }
        }
    }

    private static BatchResult AbortBatchUserInterrupted(BatchResult batch, Stopwatch sw)
    {
        batch.Success = false;
        batch.ErrorCode = "user_interrupted";
        batch.Retryable = false;
        batch.FocusRestored = false;
        batch.CursorRestored = false;
        batch.Message = "User or external input took over; batch aborted immediately without restoring focus or cursor.";
        batch.StepResults.Add(new ActionResult
        {
            Success = false,
            Action = "batch",
            Delivery = "interrupted",
            ErrorCode = "user_interrupted",
            Retryable = false,
            FocusRestored = false,
            CursorRestored = false,
            Message = batch.Message
        });
        batch.ElapsedMs = sw.ElapsedMilliseconds;
        return batch;
    }

    // --- TargetBinding, Snapshot Ring Buffer, Drift Compensation & Verification ---

    private void CacheSnapshot(SnapshotCacheEntry entry)
    {
        string id = entry.Snapshot.SnapshotId;
        _snapshotRing[id] = entry;
        _snapshotOrder.Enqueue(id);
        while (_snapshotOrder.Count > MaxCachedSnapshots)
        {
            string oldest = _snapshotOrder.Dequeue();
            if (!string.Equals(oldest, id, StringComparison.OrdinalIgnoreCase))
            {
                _snapshotRing.Remove(oldest);
            }
        }
        _latestEntry = entry;
    }

    private RectBox ResolveCropRect(SnapshotOptions options, CaptureFrame fullFrame)
    {
        int x = options.CropX ?? 0;
        int y = options.CropY ?? 0;
        int w = options.CropWidth ?? fullFrame.RawWidth;
        int h = options.CropHeight ?? fullFrame.RawHeight;

        SnapshotCacheEntry? src = null;
        if (!string.IsNullOrWhiteSpace(options.SourceSnapshotId))
            _snapshotRing.TryGetValue(options.SourceSnapshotId.Trim(), out src);
        else
            src = _latestEntry;

        if (src != null && src.Snapshot.CaptureBoundsScreen == fullFrame.BoundsScreen)
        {
            x = (int)Math.Round(x * src.Snapshot.ScaleToScreenX);
            y = (int)Math.Round(y * src.Snapshot.ScaleToScreenY);
            w = (int)Math.Round(w * src.Snapshot.ScaleToScreenX);
            h = (int)Math.Round(h * src.Snapshot.ScaleToScreenY);
        }

        return new RectBox(x, y, w, h);
    }

    private static bool IsSameTarget(TargetBinding? a, TargetBinding? b)
        => a != null && b != null && a.Hwnd == b.Hwnd && a.ProcessId == b.ProcessId;

    private bool TryResolveTargetContext(
        string? snapshotId,
        string? window,
        TargetBinding? pinnedBinding,
        out TargetBinding? binding,
        out SnapshotCacheEntry? ctx,
        out int deltaX,
        out int deltaY,
        out (string code, string message)? error,
        bool requiresSnapshotContext = false)
    {
        binding = null;
        ctx = null;
        deltaX = 0;
        deltaY = 0;
        error = null;

        bool hasSnapId = !string.IsNullOrWhiteSpace(snapshotId);
        bool hasExplicitWin = !string.IsNullOrWhiteSpace(window);

        // 1. Resolve snapshot cache context if snapshotId was explicitly requested
        if (hasSnapId)
        {
            if (!_snapshotRing.TryGetValue(snapshotId!.Trim(), out ctx))
            {
                error = ("snapshot_expired", $"Snapshot '{snapshotId}' is no longer in cache (last {MaxCachedSnapshots} kept). Take a fresh snapshot.");
                return false;
            }
        }

        // 2. Resolve explicit window selector if provided (NEVER silently fall back if not found!)
        TargetBinding? explicitBinding = null;
        if (hasExplicitWin)
        {
            var resolvedWin = Windows.ResolveWindow(window);
            if (resolvedWin == null)
            {
                error = ("window_not_found", $"Target window '{window}' was not found. Refusing to fall back to foreground window.");
                return false;
            }
            explicitBinding = resolvedWin.ToBinding();
        }

        // 3. Reject conflicting snapshotId vs explicit window selector (match BOTH HWND and PID)
        if (ctx?.Binding != null && explicitBinding != null && !IsSameTarget(ctx.Binding, explicitBinding))
        {
            error = ("target_conflict",
                $"Snapshot '{snapshotId}' belongs to window {ctx.Binding.HwndHex} (PID {ctx.Binding.ProcessId}, {ctx.Binding.Title}), which conflicts with explicit window '{window}' ({explicitBinding.HwndHex}, PID {explicitBinding.ProcessId}).");
            return false;
        }

        // 4. Determine final authoritative binding (pinned batch binding > snapshot binding > explicit window > active/latest > foreground)
        if (pinnedBinding != null)
        {
            binding = pinnedBinding;
            if (ctx == null && IsSameTarget(_latestEntry?.Binding, pinnedBinding))
                ctx = _latestEntry;
        }
        else if (ctx?.Binding != null)
        {
            binding = ctx.Binding;
        }
        else if (explicitBinding != null)
        {
            binding = explicitBinding;
            if (IsSameTarget(_latestEntry?.Binding, explicitBinding))
                ctx = _latestEntry;
        }
        else if (!hasSnapId)
        {
            ctx = _latestEntry;
            if (ctx?.Binding != null)
                binding = ctx.Binding;
            else if (_activeTargetBinding != null && Windows.IsWindowAlive(_activeTargetBinding.Hwnd, _activeTargetBinding.ProcessId))
                binding = _activeTargetBinding;
            else
                binding = Windows.GetForegroundWindowInfo()?.ToBinding();
        }

        if (binding == null || binding.Hwnd == IntPtr.Zero)
            return true;

        // 5. Verify bound HWND is still alive AND still belongs to the same ProcessId
        if (!Windows.IsWindowAlive(binding.Hwnd, binding.ProcessId) ||
            (ctx?.Identity != null && Windows.ReadIdentity(binding.Hwnd) != ctx.Identity))
        {
            if (hasSnapId || hasExplicitWin || pinnedBinding != null || requiresSnapshotContext)
            {
                var closed = binding;
                ctx = null;
                binding = null;
                error = ("window_closed", $"Target window {closed.HwndHex} ({closed.Title}) has been closed or its handle was recycled. Take a fresh snapshot.");
                return false;
            }
            // Non-snapshot-dependent fallback: clear stale snapshot ctx so old window's elements are NEVER paired with the new foreground window!
            ctx = null;
            binding = Windows.GetForegroundWindowInfo()?.ToBinding();
            return true;
        }

        // Ensure any reused snapshot ctx strictly matches the resolved target's HWND + PID
        if (ctx?.Binding != null && !IsSameTarget(ctx.Binding, binding))
        {
            ctx = null;
        }

        // 6. Move compensation & resize drift guard when acting against a cached snapshot of this window (HWND + PID match)
        if (ctx != null && IsSameTarget(ctx.Binding, binding) && ctx.Snapshot.TargetWindowBoundsAtCapture is RectBox oldBounds)
        {
            var curInfo = Windows.BuildWindowInfo(binding.Hwnd);
            if (curInfo != null && curInfo.ProcessId == binding.ProcessId && curInfo.Bounds.Width > 0 && curInfo.Bounds.Height > 0)
            {
                int dw = Math.Abs(curInfo.Bounds.Width - oldBounds.Width);
                int dh = Math.Abs(curInfo.Bounds.Height - oldBounds.Height);
                if (dw > 28 || dh > 28)
                {
                    error = ("window_resized",
                        $"Target window resized from {oldBounds.Width}x{oldBounds.Height} to {curInfo.Bounds.Width}x{curInfo.Bounds.Height} since snapshot '{ctx.Snapshot.SnapshotId}'. Take a fresh snapshot.");
                    return false;
                }
                deltaX = curInfo.Bounds.X - oldBounds.X;
                deltaY = curInfo.Bounds.Y - oldBounds.Y;
            }
        }

        return true;
    }

    private long GetLastFrameSequenceForWindow(string? snapshotId, TargetBinding? binding)
    {
        if (binding == null) return 0;

        if (!string.IsNullOrWhiteSpace(snapshotId) &&
            _snapshotRing.TryGetValue(snapshotId.Trim(), out var byId) &&
            byId.Binding?.Hwnd == binding.Hwnd)
        {
            return byId.Snapshot.FrameSequence;
        }

        SnapshotCacheEntry? latestForWin = null;
        foreach (var entry in _snapshotRing.Values)
        {
            if (entry.Binding?.Hwnd == binding.Hwnd &&
                (latestForWin == null || entry.Snapshot.TimestampUtc >= latestForWin.Snapshot.TimestampUtc))
            {
                latestForWin = entry;
            }
        }
        return latestForWin?.Snapshot.FrameSequence ?? 0;
    }

    private ActionResult FocusTargetInternal(
        string? window,
        string? mode,
        string? snapshotId,
        TargetBinding? pinnedBinding,
        string? expectedHudInstance,
        ExecutionAuthorityToken? activeBatchToken)
    {
        if (TryGetGuardFailure("focus", out var blocked, out bool bgLock, out _, expectedHudInstance))
            return blocked;

        bool strictBg = bgLock || string.Equals(mode ?? _defaultMode, "background", StringComparison.OrdinalIgnoreCase);
        if (strictBg)
        {
            return new ActionResult
            {
                Success = false,
                Action = "focus",
                Delivery = "blocked",
                ErrorCode = "background_only_locked",
                Message = "Focusing a window is blocked in background mode or while background-only lock is active."
            };
        }

        if (!TryResolveTargetContext(snapshotId, window, pinnedBinding, out var binding, out _, out _, out _, out var err))
            return Fail("focus", err!.Value.code, err.Value.message);

        if (binding == null || binding.Hwnd == IntPtr.Zero)
            return Fail("focus", "window_not_found", "No target window to focus.");

        string? adHocLeaseId = null;
        ExecutionAuthorityToken? focusToken = activeBatchToken;
        if (Hud.Enabled)
        {
            if (activeBatchToken != null)
            {
                // CRITICAL P0-1 (X04.staleStep / X12.pipeHandoff): Re-confirm batch lease is STILL held by us on live Broker!
                var liveGuard = Hud.GetGuardStatus();
                if (TryGetLeaseInvalidationError(liveGuard, activeBatchToken, out string? errCode, out string? errMsg))
                {
                    return new ActionResult
                    {
                        Success = false,
                        Action = "focus",
                        Delivery = "blocked",
                        ErrorCode = errCode,
                        Retryable = false,
                        TargetHwndHex = binding.HwndHex,
                        Message = errMsg ?? "Batch desktop lease expired or was handed off before focus step."
                    };
                }
            }
            else
            {
                var leaseResp = Hud.AcquireDesktopLease(binding.Hwnd, binding.ProcessId, binding.ProcessName, BrokerIpcConstants.HardMaxDesktopLeaseMs);
                if (leaseResp == null)
                    return Fail("focus", "broker_unavailable", "WinPilot Broker v2 did not grant a desktop lease for focus.");
                if (!leaseResp.Ok || string.IsNullOrWhiteSpace(leaseResp.LeaseId))
                    return new ActionResult { Success = false, Action = "focus", Delivery = "blocked", ErrorCode = leaseResp.ErrorCode ?? "lease_busy", Retryable = leaseResp.Retryable, TargetHwndHex = binding.HwndHex, Message = leaseResp.Message ?? "Desktop lease busy." };
                adHocLeaseId = leaseResp.LeaseId;
                focusToken = new ExecutionAuthorityToken
                {
                    BrokerInstanceId = leaseResp.BrokerInstanceId ?? string.Empty,
                    SessionId = leaseResp.SessionId ?? string.Empty,
                    LeaseId = leaseResp.LeaseId,
                    LeaseEpoch = leaseResp.LeaseEpoch,
                    CapturedUserInputEpoch = leaseResp.UserInputEpoch,
                    TargetHwnd = binding.Hwnd,
                    TargetPid = binding.ProcessId,
                    AbortOnUserInput = true
                };
            }
        }

        try
        {
            // When connected to a live Broker executor, dispatch focus authoritatively under Broker _execLock (zero TOCTOU).
            if (Hud.SupportsBrokerWindowActions && focusToken != null)
            {
                var brokerFocus = Hud.ExecuteForegroundThroughBroker(new BrokerRequest
                {
                    Type = "exec_input",
                    BrokerInstanceId = focusToken.BrokerInstanceId,
                    SessionId = focusToken.SessionId,
                    LeaseId = focusToken.LeaseId,
                    LeaseEpoch = focusToken.LeaseEpoch,
                    CapturedUserInputEpoch = focusToken.CapturedUserInputEpoch,
                    TargetHwndHex = binding.HwndHex,
                    TargetPid = binding.ProcessId,
                    AbortOnUserInput = focusToken.AbortOnUserInput,
                    InputAction = "focus"
                }, 2500);

                if (brokerFocus == null)
                    return Fail("focus", "broker_unavailable", "Broker did not respond to authoritative focus request.");

                return brokerFocus.ActionResult ?? new ActionResult
                {
                    Success = brokerFocus.Ok,
                    Action = "focus",
                    Delivery = brokerFocus.Ok ? "broker_foreground" : "blocked",
                    TargetHwndHex = binding.HwndHex,
                    ErrorCode = brokerFocus.ErrorCode,
                    Retryable = brokerFocus.Retryable,
                    Message = brokerFocus.Message ?? (brokerFocus.Ok ? $"Focused window {binding.HwndHex} via Broker." : "Broker rejected focus.")
                };
            }

            if (Hud.Enabled && focusToken != null && activeBatchToken == null &&
                TryGetLeaseInvalidationError(Hud.GetGuardStatus(), focusToken, out string? postAcqErrCode, out string? postAcqErrMsg))
            {
                return new ActionResult
                {
                    Success = false,
                    Action = "focus",
                    Delivery = "blocked",
                    ErrorCode = postAcqErrCode,
                    Retryable = false,
                    TargetHwndHex = binding.HwndHex,
                    Message = postAcqErrMsg ?? "Desktop lease lost before focus."
                };
            }

            bool ok = Windows.FocusWindow(binding.Hwnd);
            return new ActionResult
            {
                Success = ok,
                Action = "focus",
                Delivery = "foreground_direct",
                TargetHwndHex = binding.HwndHex,
                ErrorCode = ok ? null : "focus_failed",
                Message = ok ? $"Focused window {binding.HwndHex}." : $"Failed to focus window {binding.HwndHex}.",
                Verification = new VerificationResult { Status = ok ? "verified" : "failed", Method = "focus_check" }
            };
        }
        finally
        {
            if (adHocLeaseId != null) Hud.ReleaseDesktopLease(adHocLeaseId);
        }
    }

    internal static bool TryGetLeaseInvalidationError(
        HudStatusResponse? liveGuard,
        ExecutionAuthorityToken token,
        out string? errorCode,
        out string? message)
    {
        errorCode = null;
        message = null;

        if (liveGuard == null || !liveGuard.Ok)
        {
            errorCode = "broker_unavailable";
            message = "WinPilot Broker status is unavailable; refusing unverified desktop action.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(token.BrokerInstanceId) &&
            !string.IsNullOrWhiteSpace(liveGuard.InstanceId) &&
            !string.Equals(token.BrokerInstanceId, liveGuard.InstanceId, StringComparison.Ordinal))
        {
            errorCode = "broker_restarted";
            message = "WinPilot Broker restarted; batch lease is no longer valid.";
            return true;
        }

        if (liveGuard.ActiveLease == null)
        {
            errorCode = "lease_expired";
            message = "Batch desktop lease has expired or been revoked.";
            return true;
        }

        if (!string.Equals(liveGuard.ActiveLease.LeaseId, token.LeaseId, StringComparison.Ordinal) ||
            liveGuard.ActiveLease.LeaseEpoch != token.LeaseEpoch)
        {
            errorCode = "lease_revoked";
            message = $"Desktop lease is now held by '{liveGuard.ActiveLease.AgentName}' (epoch {liveGuard.ActiveLease.LeaseEpoch}); old batch token (epoch {token.LeaseEpoch}) rejected.";
            return true;
        }

        return false;
    }

    private bool TryGetGuardFailure(
        string action,
        out ActionResult failure,
        out bool backgroundOnlyLock,
        out string? hudInstanceId,
        string? expectedHudInstance = null)
    {
        backgroundOnlyLock = false;
        hudInstanceId = null;
        failure = default!;

        var status = Hud.GetGuardStatus();

        // Fail-closed: if HUD control channel is enabled yet unreachable / EOF / invalid JSON / Ok=false -> BLOCK!
        if (status == null || !status.Ok || string.IsNullOrWhiteSpace(status.InstanceId))
        {
            failure = new ActionResult
            {
                Success = false,
                Action = action,
                Delivery = "blocked",
                ErrorCode = "hud_unavailable",
                Message = "WinPilot HUD safety channel is unavailable or returned an invalid status; mutating actions are paused fail-closed until the HUD responds."
            };
            return true;
        }

        hudInstanceId = status.InstanceId;
        if (!string.IsNullOrWhiteSpace(expectedHudInstance) &&
            !string.Equals(expectedHudInstance, status.InstanceId, StringComparison.Ordinal))
        {
            failure = new ActionResult
            {
                Success = false,
                Action = action,
                Delivery = "blocked",
                ErrorCode = "hud_restarted",
                Message = "WinPilot HUD restarted during the active batch; aborted fail-closed so user safety state can be re-confirmed."
            };
            return true;
        }

        _lastSeenHudInstanceId = status.InstanceId;
        if (_protection != null && Hud.RequiresBackgroundWriter &&
            (!status.Visible || !status.SupportsBackgroundProtection ||
             status.Sessions?.Any(s => s.SessionId == _protection.SessionId && s.ProtectedWindow == ProtectedWindow) != true))
        {
            failure = Fail(action, "hud_unavailable", "The bound safety controls are not available.");
            return true;
        }
        backgroundOnlyLock = status.BackgroundOnlyLock || status.UserBackgroundOnlyLock;

        if (status.Stopped || status.UserStopped)
        {
            failure = new ActionResult
            {
                Success = false,
                Action = action,
                Delivery = "paused",
                ErrorCode = "stopped_by_user",
                Message = "User stopped WinPilot via HUD / Emergency Hotkey (Ctrl+Alt+Esc). Only the user can resume via the HUD."
            };
            return true;
        }
        if (status.Paused || status.UserPaused || IsCurrentSessionPaused(status))
        {
            failure = new ActionResult
            {
                Success = false,
                Action = action,
                Delivery = "paused",
                ErrorCode = "paused_by_user",
                Message = "User paused WinPilot (or paused this agent session) on the HUD. Wait for the user to click Resume before sending further actions."
            };
            return true;
        }
        return false;
    }

    private bool IsCurrentSessionPaused(HudStatusResponse status)
    {
        if (status.Sessions == null || status.Sessions.Count == 0) return false;

        if (!string.IsNullOrWhiteSpace(Hud.SessionId))
        {
            var byId = status.Sessions.FirstOrDefault(s => string.Equals(s.SessionId, Hud.SessionId, StringComparison.Ordinal));
            if (byId != null) return byId.Paused || byId.UserPaused;
        }

        var byName = status.Sessions.Where(s => string.Equals(s.AgentName, Hud.AgentName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1)
            return byName[0].Paused || byName[0].UserPaused;

        return false;
    }

    // --- L0 / L1 / L2 Verify-after-Act Helpers ---

    private sealed record PreActionUiaState(string? ToggleState, string? ExpandState, string? Value, bool? IsSelected);

    private static PreActionUiaState? CapturePreActionUiaState(AutomationElement? el, string? verify, ExpectSpec? expect)
    {
        bool wantL1 = expect != null || string.Equals(verify, "l1", StringComparison.OrdinalIgnoreCase) || string.Equals(verify, "auto", StringComparison.OrdinalIgnoreCase);
        if (!wantL1 || el == null) return null;

        try
        {
            string? tog = null, exp = null, val = null;
            bool? sel = null;
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object? to) && to is TogglePattern tp)
                tog = tp.Current.ToggleState.ToString();
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? eo) && eo is ExpandCollapsePattern ep)
                exp = ep.Current.ExpandCollapseState.ToString();
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object? vo) && vo is ValuePattern vp)
                val = vp.Current.Value;
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? so) && so is SelectionItemPattern sp)
                sel = sp.Current.IsSelected;
            return new PreActionUiaState(tog, exp, val, sel);
        }
        catch
        {
            return null;
        }
    }

    private void ApplyVerification(
        ActionResult res,
        TargetBinding? binding,
        AutomationElement? uiaEl,
        PreActionUiaState? before,
        string? verify,
        ExpectSpec? expect,
        string? typedText,
        string? textMode,
        BrokerResponse? backgroundLease = null)
    {
        if (!res.Success)
        {
            res.Verification ??= new VerificationResult { Status = "failed", Method = "l0_delivery", Detail = res.ErrorCode };
            return;
        }

        string mode = (verify ?? (expect != null ? "l1" : "l0")).Trim().ToLowerInvariant();
        if (mode == "none" && expect == null)
        {
            res.Verification = new VerificationResult { Status = "not_requested" };
            return;
        }

        var vsw = Stopwatch.StartNew();

        // L2 Explicit Expect Assertion (highest priority when specified)
        if (expect != null && !string.IsNullOrWhiteSpace(expect.Kind))
        {
            var l2 = EvaluateExpect(binding, uiaEl, expect, vsw, backgroundLease);
            res.Verification = l2;
            if (l2.Status is "failed" or "unsupported" or "unknown")
            {
                res.Success = false;
                res.ErrorCode = l2.Status switch
                {
                    "unsupported" => "expectation_unsupported",
                    "unknown" => "expectation_unknown",
                    _ => "expectation_failed"
                };
                res.Message = $"Action delivered, but explicit expectation '{expect.Kind}' did not verify ({l2.Status}): {l2.Detail}";
            }
            return;
        }

        // Preserve staged verification already performed by InputEngine Tier 1A ValuePattern
        if (res.Verification != null && string.Equals(res.Verification.Method, "uia_readback_staged", StringComparison.Ordinal))
            return;

        // L1 Automatic lightweight probe (single-element UIA readback, ~5-20ms, zero full tree walk!)
        if (mode is "auto" or "l1" && uiaEl != null)
        {
            Thread.Sleep(20);
            try
            {
                if (typedText != null && uiaEl.TryGetCurrentPattern(ValuePattern.Pattern, out object? vo) && vo is ValuePattern vp)
                {
                    string afterVal = vp.Current.Value ?? string.Empty;
                    var verdict = TypeVerification.EvaluateValueReadback(before?.Value, afterVal, typedText, textMode ?? "insert");
                    res.Verification = new VerificationResult
                    {
                        Status = verdict == ValueReadbackVerdict.Matched ? "verified" : "unknown",
                        Method = "uia_readback",
                        Detail = verdict == ValueReadbackVerdict.Matched
                            ? "ValuePattern matched expected text delta."
                            : $"ValuePattern readback verdict={verdict}.",
                        ElapsedMs = vsw.ElapsedMilliseconds
                    };
                    return;
                }

                if (before?.ToggleState != null && uiaEl.TryGetCurrentPattern(TogglePattern.Pattern, out object? to) && to is TogglePattern tp)
                {
                    string after = tp.Current.ToggleState.ToString();
                    bool changed = !string.Equals(before.ToggleState, after, StringComparison.Ordinal);
                    res.Verification = new VerificationResult
                    {
                        Status = changed ? "verified" : "unknown",
                        Method = "uia_readback",
                        Detail = $"ToggleState {before.ToggleState} -> {after}",
                        ElapsedMs = vsw.ElapsedMilliseconds
                    };
                    return;
                }

                if (before?.ExpandState != null && uiaEl.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? eo) && eo is ExpandCollapsePattern ep)
                {
                    string after = ep.Current.ExpandCollapseState.ToString();
                    bool changed = !string.Equals(before.ExpandState, after, StringComparison.Ordinal);
                    res.Verification = new VerificationResult
                    {
                        Status = changed ? "verified" : "unknown",
                        Method = "uia_readback",
                        Detail = $"ExpandCollapseState {before.ExpandState} -> {after}",
                        ElapsedMs = vsw.ElapsedMilliseconds
                    };
                    return;
                }

                if (before?.IsSelected != null && uiaEl.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? so) && so is SelectionItemPattern sp)
                {
                    bool selected = sp.Current.IsSelected;
                    res.Verification = new VerificationResult
                    {
                        Status = selected ? "verified" : "unknown",
                        Method = "uia_readback",
                        Detail = $"IsSelected={selected}",
                        ElapsedMs = vsw.ElapsedMilliseconds
                    };
                    return;
                }
            }
            catch (ElementNotAvailableException)
            {
                // Often happens cleanly when clicking OK/Close dismissed a dialog; mark unknown (never blind retry!)
                res.Verification = new VerificationResult
                {
                    Status = "unknown",
                    Method = "uia_readback",
                    Detail = "Target element became unavailable after action (UI may have navigated or closed).",
                    ElapsedMs = vsw.ElapsedMilliseconds
                };
                return;
            }
            catch { }
        }

        // L0 Delivery-only verification
        res.Verification = new VerificationResult
        {
            Status = "verified",
            Method = "l0_delivery",
            Detail = res.Delivery,
            ElapsedMs = vsw.ElapsedMilliseconds
        };
    }

    private VerificationResult EvaluateExpect(TargetBinding? binding, AutomationElement? uiaEl, ExpectSpec expect,
        Stopwatch sw, BrokerResponse? backgroundLease)
    {
        int timeoutMs = Math.Clamp(expect.TimeoutMs, 100, 15000);
        string kind = expect.Kind.Trim().ToLowerInvariant();
        string? lastObserved = null;

        while (sw.ElapsedMilliseconds <= timeoutMs)
        {
            if (_protection != null)
            {
                // Do not keep polling after a pause, TTL or pipe loss. If the
                // application just opened a modal we can still verify its own
                // title, but must not inspect the dialog or wait for it to close.
                var grant = BackgroundRpc("check_background", backgroundLease);
                string? lost = grant.Ok ? CheckProtection(null, out _) : grant.ErrorCode ?? "broker_unavailable";
                if (lost != null && (lost != "target_dialog" || kind != "window_title_contains"))
                    return new VerificationResult { Status = "unknown", Method = "expect", Detail = lost, ElapsedMs = sw.ElapsedMilliseconds };
            }
            try
            {
                switch (kind)
                {
                    case "toggle_state":
                        if (uiaEl == null)
                            return new VerificationResult { Status = "unsupported", Method = "uia_readback", Detail = "No live UIA element for toggle_state check.", ElapsedMs = sw.ElapsedMilliseconds };
                        if (uiaEl.TryGetCurrentPattern(TogglePattern.Pattern, out object? to) && to is TogglePattern tp)
                        {
                            lastObserved = tp.Current.ToggleState.ToString();
                            if (string.Equals(lastObserved, expect.EqualsValue, StringComparison.OrdinalIgnoreCase))
                                return new VerificationResult { Status = "verified", Method = "uia_readback", Detail = $"ToggleState={lastObserved}", ElapsedMs = sw.ElapsedMilliseconds };
                        }
                        break;

                    case "value_equals":
                    case "value_contains":
                        if (uiaEl == null)
                            return new VerificationResult { Status = "unsupported", Method = "uia_readback", Detail = "No live UIA element for value check.", ElapsedMs = sw.ElapsedMilliseconds };
                        if (uiaEl.TryGetCurrentPattern(ValuePattern.Pattern, out object? vo) && vo is ValuePattern vp)
                        {
                            lastObserved = vp.Current.Value ?? string.Empty;
                            bool ok = kind == "value_equals"
                                ? string.Equals(lastObserved, expect.EqualsValue ?? expect.Text ?? string.Empty, StringComparison.Ordinal)
                                : lastObserved.Contains(expect.Text ?? expect.EqualsValue ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                            if (ok)
                                return new VerificationResult { Status = "verified", Method = "uia_readback", Detail = $"Value matched '{Truncate(lastObserved, 40)}'", ElapsedMs = sw.ElapsedMilliseconds };
                        }
                        break;

                    case "text_appears":
                        if (binding != null && !string.IsNullOrWhiteSpace(expect.Text))
                        {
                            var info = Windows.BuildWindowInfo(binding.Hwnd);
                            var bounds = info?.Bounds ?? new RectBox(0, 0, 1920, 1080);
                            var walk = Uia.InspectWindow(binding.Hwnd, bounds, 80, 12, expect.Text, 800);
                            if (_protection != null && (walk.ClientUnavailable || walk.TimedOut))
                                return new VerificationResult { Status = "unknown", Method = "uia_text_poll",
                                    Detail = walk.ClientUnavailable ? "uia_client_unavailable" : "uia_timeout",
                                    ElapsedMs = sw.ElapsedMilliseconds };
                            if (walk.Elements.Count > 0)
                                return new VerificationResult { Status = "verified", Method = "uia_text_poll", Detail = $"Found text '{expect.Text}'", ElapsedMs = sw.ElapsedMilliseconds };
                            lastObserved = $"text '{expect.Text}' not found";
                        }
                        break;

                    case "window_title_contains":
                        if (binding != null && !string.IsNullOrWhiteSpace(expect.Text))
                        {
                            var info = Windows.BuildWindowInfo(binding.Hwnd);
                            lastObserved = info?.Title ?? "";
                            if (lastObserved.Contains(expect.Text, StringComparison.OrdinalIgnoreCase))
                                return new VerificationResult { Status = "verified", Method = "window_title", Detail = $"Title='{lastObserved}'", ElapsedMs = sw.ElapsedMilliseconds };
                        }
                        break;

                    case "focus_gained":
                        if (binding != null)
                        {
                            var fg = Windows.GetForegroundWindowInfo();
                            lastObserved = fg?.HwndHex ?? "none";
                            if (fg != null && WindowOwnership.IsApprovedForegroundTarget(binding.Hwnd, fg.Hwnd))
                                return new VerificationResult { Status = "verified", Method = "focus_check", Detail = $"Foreground={fg.HwndHex}", ElapsedMs = sw.ElapsedMilliseconds };
                        }
                        break;

                    default:
                        return new VerificationResult { Status = "unsupported", Method = "expect", Detail = $"Unsupported expect kind '{expect.Kind}'.", ElapsedMs = sw.ElapsedMilliseconds };
                }
            }
            catch (ElementNotAvailableException)
            {
                return new VerificationResult
                {
                    Status = "unknown",
                    Method = "uia_readback",
                    Detail = "Element became unavailable while verifying expectation.",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            catch { }

            if (sw.ElapsedMilliseconds >= timeoutMs) break;
            Thread.Sleep(60);
        }

        return new VerificationResult
        {
            Status = "failed",
            Method = kind,
            Detail = $"Timed out after {timeoutMs}ms (last observed: {lastObserved ?? "none"}).",
            ElapsedMs = sw.ElapsedMilliseconds
        };
    }

    private static (int screenX, int screenY) MapToScreen(int x, int y, string coordSpace, SnapshotCacheEntry? ctx, int deltaX, int deltaY)
    {
        if (string.Equals(coordSpace, "screen", StringComparison.OrdinalIgnoreCase) || ctx == null)
        {
            return (x, y);
        }

        int sx = ctx.Snapshot.CaptureBoundsScreen.X + deltaX + (int)Math.Round(x * ctx.Snapshot.ScaleToScreenX);
        int sy = ctx.Snapshot.CaptureBoundsScreen.Y + deltaY + (int)Math.Round(y * ctx.Snapshot.ScaleToScreenY);
        return (sx, sy);
    }

    public static string BuildCompactSummary(List<UiElementInfo> elements, int imgW, int imgH, double scaleX, double scaleY)
    {
        var repeatedEditNames = elements
            .Where(e => e.ControlType.Equals("Edit", StringComparison.OrdinalIgnoreCase) && e.Name.Length >= 16)
            .GroupBy(e => e.Name)
            .Where(g => g.Count() >= 4)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine($"Image {imgW}x{imgH}px (act by refId e*/o* or image x,y):");
        foreach (var el in elements)
        {
            int ix = (int)Math.Round(el.BoundsLocal.CenterX / Math.Max(0.01, scaleX));
            int iy = (int)Math.Round(el.BoundsLocal.CenterY / Math.Max(0.01, scaleY));
            string displayName = repeatedEditNames.Contains(el.Name) ? "" : el.Name;
            string namePart = string.IsNullOrEmpty(displayName) ? "" : $" \"{displayName}\"";
            string valPart = string.IsNullOrWhiteSpace(el.Value) ? "" : $" val=\"{el.Value}\"";
            string statePart = (!el.IsEnabled ? " [disabled]" : "") + (el.IsFocused ? " [focused]" : "");

            var notablePats = el.Patterns.Where(p => p is not ("Invoke" or "Value")).ToList();
            string patPart = notablePats.Count > 0 ? $" ({string.Join(",", notablePats)})" : "";

            sb.AppendLine($"[{el.RefId}] {el.ControlType}{namePart}{valPart}{statePart}{patPart} @{ix},{iy}");
        }
        return sb.ToString().TrimEnd();
    }

    private void RecordActionAudit(ActionResult res, TargetBinding? binding)
    {
        Audit.Record(new AuditEvent
        {
            ActionId = AuditLogger.NextActionId(),
            Agent = Hud.AgentName,
            SessionId = Hud.SessionId,
            BrokerInstanceId = Hud.BrokerInstanceId ?? _lastSeenHudInstanceId,
            LeaseEpoch = Hud.LastKnownLeaseEpoch,
            UserInputEpoch = Ownership?.UserInputEpoch ?? Hud.LastKnownUserInputEpoch,
            TargetHwnd = res.TargetHwndHex ?? binding?.HwndHex,
            TargetProcess = binding?.ProcessName,
            Action = res.Action,
            Delivery = res.Delivery,
            VerificationStatus = res.Verification?.Status ?? "not_requested",
            ForegroundImpact = res.ForegroundImpact,
            MayHaveApplied = res.MayHaveApplied,
            BackgroundEpoch = res.BackgroundEpoch,
            Success = res.Success,
            ErrorCode = res.ErrorCode,
            ElapsedMs = res.ElapsedMs
        });
    }

    private static SnapshotResult SnapshotError(string code, string message, long elapsedMs) => new()
    {
        Success = false,
        ErrorCode = code,
        ErrorMessage = message,
        CaptureMethod = "none",
        ElapsedMs = elapsedMs
    };

    private static ActionResult Fail(string action, string code, string msg) => new()
    {
        Success = false,
        Action = action,
        Delivery = "error",
        ErrorCode = code,
        Message = msg
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
