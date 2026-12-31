using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using WinPilot.Core.Ipc;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed class PilotSession
{
    private const int MaxCachedSnapshots = 6;

    private sealed class SnapshotCacheEntry
    {
        public required SnapshotResult Snapshot { get; init; }
        public required Dictionary<string, UiElementInfo> ElementsByRef { get; init; }
        public required Dictionary<string, AutomationElement> LiveUiaByRef { get; init; }
        public IntPtr TargetHwnd { get; init; }
    }

    private static readonly JsonSerializerOptions CacheJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public WindowManager Windows { get; } = new();
    public ScreenCapture Capture { get; } = new();
    public UiaInspector Uia { get; } = new();
    public OcrService Ocr { get; } = new();
    public Annotator Annotator { get; } = new();
    public HudClient Hud { get; } = new();
    public InputEngine Input { get; }

    private readonly Dictionary<string, SnapshotCacheEntry> _snapshotRing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _snapshotOrder = new();
    private SnapshotCacheEntry? _latestEntry;
    private IntPtr _activeTargetHwnd;
    private string _defaultMode = "auto"; // "auto" | "background" | "foreground"

    public PilotSession()
    {
        DpiHelper.EnsurePerMonitorDpiAwareness();
        Input = new InputEngine(Windows, Hud);
    }

    public string DefaultMode
    {
        get => _defaultMode;
        set => _defaultMode = value is "background" or "foreground" ? value : "auto";
    }

    public SnapshotResult? LastSnapshot => _latestEntry?.Snapshot;

    public async Task<SnapshotResult> SnapshotAsync(SnapshotOptions options)
    {
        var sw = Stopwatch.StartNew();
        WindowInfoModel? targetWin = null;
        bool wantCrop = options.CropWidth.HasValue && options.CropHeight.HasValue &&
                        options.CropWidth.Value > 0 && options.CropHeight.Value > 0;

        if (!options.FullScreen && !options.MonitorIndex.HasValue)
        {
            targetWin = Windows.ResolveWindow(options.Window);
            if (targetWin != null)
            {
                if (targetWin.IsMinimized)
                {
                    Windows.SetWindowState(targetWin.Hwnd, "restore");
                    await Task.Delay(180);
                    targetWin = Windows.BuildWindowInfo(targetWin.Hwnd) ?? targetWin;
                }
                _activeTargetHwnd = targetWin.Hwnd;
            }
            else
            {
                _activeTargetHwnd = IntPtr.Zero;
            }
        }
        else
        {
            _activeTargetHwnd = IntPtr.Zero;
        }

        RectBox? fullWindowBoundsAtCapture = targetWin?.Bounds;
        bool ocrAlways = string.Equals(options.IncludeOcr, "always", StringComparison.OrdinalIgnoreCase);
        bool ocrAuto = string.Equals(options.IncludeOcr, "auto", StringComparison.OrdinalIgnoreCase);
        bool needPixelsUpfront = options.IncludeScreenshot || wantCrop || ocrAlways || targetWin == null;

        // Fire non-blocking HUD action banner immediately (0ms wait!)
        var ui = WinPilotStrings.Current;
        var mon = targetWin != null
            ? DpiHelper.GetMonitorForWindow(targetWin.Hwnd)
            : DpiHelper.GetMonitorForPoint(0, 0);
        string titleLabel = targetWin != null
            ? (wantCrop
                ? ui.FormatObserveRegion(Truncate(targetWin.Title, 18))
                : ui.FormatObserveWindow(Truncate(targetWin.Title, 22)))
            : ui.ActionObserveDesktop;
        Hud.NotifyAction(titleLabel, _defaultMode, mon.Bounds, mon.DpiScale);

        CaptureFrame? frame = null;
        UiaWalkResult? uiaWalk = null;

        // Run Screen Capture & UIA Walk IN PARALLEL when both are needed!
        // When IncludeScreenshot=false and UIA-only is requested, skip CaptureWindow completely (zero GPU/PrintWindow overhead).
        if (needPixelsUpfront && options.IncludeUia && targetWin != null)
        {
            var win = targetWin;
            var capTask = Task.Run(() => Capture.CaptureWindow(win.Hwnd, options.CaptureMethod, win.ProcessName));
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
                    ? Capture.CaptureWindow(targetWin.Hwnd, options.CaptureMethod, targetWin.ProcessName)
                    : Capture.CaptureMonitor(options.MonitorIndex);
            }
            if (options.IncludeUia && targetWin != null)
            {
                var uiaBounds = frame?.BoundsScreen ?? targetWin.Bounds;
                uiaWalk = Uia.InspectWindow(targetWin.Hwnd, uiaBounds, options.MaxElements, options.MaxDepth, options.Query);
            }
        }

        // Optional 1:1 region zoom crop (maps coords from SourceSnapshotId / previous snapshot if provided)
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

                // Keep BoundsLocal tightly aligned with effectiveBounds (e.g. after crop or slight DWM frame adjustment)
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
            // Lazy capture only if UIA-only mode actually needed OCR fallback
            frame ??= targetWin != null
                ? Capture.CaptureWindow(targetWin.Hwnd, options.CaptureMethod, targetWin.ProcessName)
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
            SnapshotId = $"snap_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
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
            ElapsedMs = sw.ElapsedMilliseconds
        };

        var entry = new SnapshotCacheEntry
        {
            Snapshot = result,
            ElementsByRef = combinedElements.ToDictionary(e => e.RefId, StringComparer.OrdinalIgnoreCase),
            LiveUiaByRef = liveUia,
            TargetHwnd = targetWin?.Hwnd ?? IntPtr.Zero
        };
        CacheSnapshot(entry);

        return result;
    }

    public void SaveCliCache()
    {
        if (_latestEntry == null) return;
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "winpilot_last_snapshot.json");
            File.WriteAllText(path, JsonSerializer.Serialize(_latestEntry.Snapshot, CacheJsonOpts));
        }
        catch { }
    }

    public void LoadCliCache()
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "winpilot_last_snapshot.json");
            if (!File.Exists(path)) return;
            var cached = JsonSerializer.Deserialize<SnapshotResult>(File.ReadAllText(path), CacheJsonOpts);
            if (cached == null) return;

            IntPtr hwnd = IntPtr.Zero;
            if (cached.TargetWindow != null && WindowManager.TryParseHwnd(cached.TargetWindow.HwndHex, out IntPtr parsed))
            {
                hwnd = parsed;
                _activeTargetHwnd = hwnd;
            }

            var entry = new SnapshotCacheEntry
            {
                Snapshot = cached,
                ElementsByRef = cached.Elements.ToDictionary(e => e.RefId, StringComparer.OrdinalIgnoreCase),
                LiveUiaByRef = new Dictionary<string, AutomationElement>(StringComparer.OrdinalIgnoreCase),
                TargetHwnd = hwnd
            };
            CacheSnapshot(entry);
        }
        catch { }
    }

    public ActionResult Click(
        string? refId = null,
        int? x = null,
        int? y = null,
        string coordSpace = "snapshot",
        string button = "left",
        string? window = null,
        string? mode = null,
        string? snapshotId = null)
    {
        if (TryGetGuardFailure("click", out var blocked, out bool bgLock)) return blocked;

        if (!TryResolveSnapshotContext(snapshotId, window, out var ctx, out var deltaX, out var deltaY, out var staleErr))
            return Fail("click", staleErr!.Value.code, staleErr.Value.message);

        IntPtr targetHwnd = ResolveTargetHwnd(window, ctx);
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
            uiaEl = ResolveLiveUia(ctx, info, adjusted);
        }
        else if (x.HasValue && y.HasValue)
        {
            (screenX, screenY) = MapToScreen(x.Value, y.Value, coordSpace, ctx, deltaX, deltaY);
        }
        else
        {
            return Fail("click", "invalid_argument", "Specify either refId (e.g. 'e3' or 'o2') or (x, y) coordinates.");
        }

        return Input.Click(targetHwnd, screenX, screenY, button, uiaEl, highlight, mode ?? _defaultMode, bgLock, label);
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
        string? snapshotId = null)
    {
        if (TryGetGuardFailure("type", out var blocked, out bool bgLock)) return blocked;

        if (!TryResolveSnapshotContext(snapshotId, window, out var ctx, out var deltaX, out var deltaY, out var staleErr))
            return Fail("type", staleErr!.Value.code, staleErr.Value.message);

        IntPtr targetHwnd = ResolveTargetHwnd(window, ctx);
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
            uiaEl = ResolveLiveUia(ctx, info, adjusted);
        }
        else if (x.HasValue && y.HasValue)
        {
            var (sx, sy) = MapToScreen(x.Value, y.Value, coordSpace, ctx, deltaX, deltaY);
            rect = new RectBox(sx - 2, sy - 2, 4, 4);
        }

        return Input.TypeText(targetHwnd, text, uiaEl, rect, clearFirst, pressEnter, mode ?? _defaultMode, bgLock);
    }

    public ActionResult Hotkey(string keys, string? window = null, string? mode = null, bool allowSystemShortcut = false)
    {
        if (TryGetGuardFailure("hotkey", out var blocked, out bool bgLock)) return blocked;
        IntPtr targetHwnd = ResolveTargetHwnd(window, _latestEntry);
        return Input.Hotkey(targetHwnd, keys, mode ?? _defaultMode, bgLock, allowSystemShortcut);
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
    {
        if (TryGetGuardFailure("scroll", out var blocked, out bool bgLock)) return blocked;

        if (!TryResolveSnapshotContext(snapshotId, window, out var ctx, out var deltaX, out var deltaY, out var staleErr))
            return Fail("scroll", staleErr!.Value.code, staleErr.Value.message);

        IntPtr targetHwnd = ResolveTargetHwnd(window, ctx);
        AutomationElement? uiaEl = null;
        int screenX, screenY;

        if (!string.IsNullOrWhiteSpace(refId) && ctx != null && ctx.ElementsByRef.TryGetValue(refId.Trim(), out var info))
        {
            var adjusted = info.BoundsScreen.Offset(deltaX, deltaY);
            screenX = adjusted.CenterX;
            screenY = adjusted.CenterY;
            uiaEl = ResolveLiveUia(ctx, info, adjusted);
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
        else
        {
            var vs = DpiHelper.GetVirtualScreenBounds();
            screenX = vs.CenterX;
            screenY = vs.CenterY;
        }

        return Input.Scroll(targetHwnd, screenX, screenY, direction, amount, uiaEl, mode ?? _defaultMode, bgLock);
    }

    public ActionResult Drag(
        int fromX, int fromY,
        int toX, int toY,
        string coordSpace = "snapshot",
        string? window = null,
        string? mode = null,
        string? snapshotId = null)
    {
        if (TryGetGuardFailure("drag", out var blocked, out bool bgLock)) return blocked;

        if (!TryResolveSnapshotContext(snapshotId, window, out var ctx, out var deltaX, out var deltaY, out var staleErr))
            return Fail("drag", staleErr!.Value.code, staleErr.Value.message);

        IntPtr targetHwnd = ResolveTargetHwnd(window, ctx);
        var (fx, fy) = MapToScreen(fromX, fromY, coordSpace, ctx, deltaX, deltaY);
        var (tx, ty) = MapToScreen(toX, toY, coordSpace, ctx, deltaX, deltaY);
        return Input.Drag(targetHwnd, fx, fy, tx, ty, mode ?? _defaultMode, bgLock);
    }

    public async Task<ActionResult> WaitAsync(string? waitForText = null, int timeoutMs = 6000, string? window = null)
    {
        var sw = Stopwatch.StartNew();
        IntPtr targetHwnd = ResolveTargetHwnd(window, _latestEntry);
        var ui = WinPilotStrings.Current;
        Hud.NotifyAction(
            string.IsNullOrWhiteSpace(waitForText) ? ui.ActionWaitStable : ui.FormatWaitText(waitForText),
            _defaultMode);

        CaptureFrame? prev = null;
        int stableStreak = 0;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (TryGetGuardFailure("wait", out var blocked, out _)) return blocked;

            if (!string.IsNullOrWhiteSpace(waitForText))
            {
                if (targetHwnd != IntPtr.Zero)
                {
                    var rect = Win32.GetAccurateWindowRect(targetHwnd);
                    var bounds = new RectBox(rect.Left, rect.Top, Math.Max(1, rect.Width), Math.Max(1, rect.Height));
                    var walk = Uia.InspectWindow(targetHwnd, bounds, 80, 12, waitForText, 1200);
                    if (walk.Elements.Count > 0)
                    {
                        return new ActionResult
                        {
                            Success = true,
                            Action = "wait",
                            Delivery = "background_uia",
                            Message = $"Found matching UI text '{waitForText}' after {sw.ElapsedMilliseconds}ms.",
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }
                }
            }
            else
            {
                CaptureFrame curr = targetHwnd != IntPtr.Zero
                    ? Capture.CaptureWindow(targetHwnd)
                    : Capture.CaptureMonitor(null);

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
                                Message = $"Screen stabilized after {sw.ElapsedMilliseconds}ms (diff={diff:F5}).",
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
        string? snapshotId = null)
    {
        var sw = Stopwatch.StartNew();
        var batch = new BatchResult { TotalSteps = steps.Count };

        foreach (var step in steps)
        {
            ActionResult res = step.Action.ToLowerInvariant() switch
            {
                "click" => Click(step.RefId, step.X, step.Y, "snapshot", step.Button ?? "left", window, mode, snapshotId),
                "type" => TypeText(step.Text ?? "", step.RefId, step.X, step.Y, "snapshot", step.ClearFirst, step.PressEnter, window, mode, snapshotId),
                "hotkey" => Hotkey(step.Keys ?? "", window, mode, step.AllowSystemShortcut),
                "scroll" => Scroll(step.Direction ?? "down", step.Amount, step.RefId, step.X, step.Y, "snapshot", window, mode, snapshotId),
                "drag" => Drag(step.X ?? 0, step.Y ?? 0, step.ToX ?? 0, step.ToY ?? 0, "snapshot", window, mode, snapshotId),
                "wait" => await WaitAsync(step.WaitForText, step.TimeoutMs, window),
                "focus" => FocusTarget(window),
                _ => Fail(step.Action, "unknown_action", $"Unknown batch action '{step.Action}'.")
            };

            batch.StepResults.Add(res);
            if (!res.Success)
            {
                batch.Success = false;
                batch.ElapsedMs = sw.ElapsedMilliseconds;
                return batch;
            }

            batch.CompletedSteps++;
            if (step.DelayAfterMs > 0)
            {
                await Task.Delay(Math.Min(step.DelayAfterMs, 5000));
            }
        }

        batch.Success = true;
        if (snapshotAfter)
        {
            var opts = finalSnapshotOptions ?? new SnapshotOptions { Window = window ?? _latestEntry?.Snapshot.TargetWindow?.HwndHex };
            batch.FinalSnapshot = await SnapshotAsync(opts);
        }
        batch.ElapsedMs = sw.ElapsedMilliseconds;
        return batch;
    }

    // --- Snapshot Ring Buffer, Drift Compensation, Crop Mapping & CLI UIA Rehydration ---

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

        // If source snapshot matches the same capture bounds and was scaled down, convert crop from snapshot image px -> raw capture px
        if (src != null && src.Snapshot.CaptureBoundsScreen == fullFrame.BoundsScreen)
        {
            x = (int)Math.Round(x * src.Snapshot.ScaleToScreenX);
            y = (int)Math.Round(y * src.Snapshot.ScaleToScreenY);
            w = (int)Math.Round(w * src.Snapshot.ScaleToScreenX);
            h = (int)Math.Round(h * src.Snapshot.ScaleToScreenY);
        }

        return new RectBox(x, y, w, h);
    }

    private bool TryResolveSnapshotContext(
        string? snapshotId,
        string? window,
        out SnapshotCacheEntry? ctx,
        out int deltaX,
        out int deltaY,
        out (string code, string message)? error)
    {
        ctx = null;
        deltaX = 0;
        deltaY = 0;
        error = null;

        if (!string.IsNullOrWhiteSpace(snapshotId))
        {
            if (!_snapshotRing.TryGetValue(snapshotId.Trim(), out ctx))
            {
                error = ("snapshot_expired", $"Snapshot '{snapshotId}' is no longer in cache (last {MaxCachedSnapshots} kept). Take a fresh snapshot.");
                return false;
            }
        }
        else
        {
            ctx = _latestEntry;
        }

        if (ctx == null || ctx.TargetHwnd == IntPtr.Zero) return true;

        // Verify window still exists and check for move/resize drift since snapshot!
        if (!Win32.IsWindow(ctx.TargetHwnd))
        {
            if (!string.IsNullOrWhiteSpace(snapshotId))
            {
                error = ("window_closed", "The window from this snapshot has been closed. Take a fresh snapshot.");
                return false;
            }
            return true;
        }

        if (ctx.Snapshot.TargetWindowBoundsAtCapture is RectBox oldBounds)
        {
            var curRect = Win32.GetAccurateWindowRect(ctx.TargetHwnd);
            if (curRect.Width > 0 && curRect.Height > 0)
            {
                int dw = Math.Abs(curRect.Width - oldBounds.Width);
                int dh = Math.Abs(curRect.Height - oldBounds.Height);
                if (dw > 28 || dh > 28)
                {
                    error = ("window_resized", $"Target window resized from {oldBounds.Width}x{oldBounds.Height} to {curRect.Width}x{curRect.Height} since snapshot '{ctx.Snapshot.SnapshotId}'. Take a fresh snapshot.");
                    return false;
                }
                // Automatic move compensation! Even if user dragged the window, clicks still hit exact targets.
                deltaX = curRect.Left - oldBounds.X;
                deltaY = curRect.Top - oldBounds.Y;
            }
        }

        return true;
    }

    private static AutomationElement? ResolveLiveUia(SnapshotCacheEntry ctx, UiElementInfo info, RectBox adjustedScreenBox)
    {
        if (ctx.LiveUiaByRef.TryGetValue(info.RefId, out var live))
            return live;

        if (!string.Equals(info.Source, "uia", StringComparison.OrdinalIgnoreCase))
            return null;

        // Cross-process CLI rehydration: recover live AutomationElement from screen point!
        try
        {
            return StaRunner.Run(() =>
            {
                var pt = new Point(adjustedScreenBox.CenterX, adjustedScreenBox.CenterY);
                var el = AutomationElement.FromPoint(pt);
                if (el == null) return null;
                string ctName = el.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                if (ctName.Equals(info.ControlType, StringComparison.OrdinalIgnoreCase))
                    return el;
                return null;
            });
        }
        catch
        {
            return null;
        }
    }

    private ActionResult FocusTarget(string? window)
    {
        IntPtr hwnd = ResolveTargetHwnd(window, _latestEntry);
        if (hwnd == IntPtr.Zero) return Fail("focus", "window_not_found", "No target window to focus.");
        bool ok = Windows.FocusWindow(hwnd);
        return new ActionResult
        {
            Success = ok,
            Action = "focus",
            Delivery = "foreground_direct",
            Message = ok ? "Focused target window." : "Failed to focus target window."
        };
    }

    private bool TryGetGuardFailure(string action, out ActionResult failure, out bool backgroundOnlyLock)
    {
        backgroundOnlyLock = false;
        failure = default!;
        var status = Hud.GetStatus();
        if (status == null) return false;

        backgroundOnlyLock = status.BackgroundOnlyLock;
        if (status.Stopped)
        {
            failure = new ActionResult
            {
                Success = false,
                Action = action,
                Delivery = "paused",
                ErrorCode = "stopped_by_user",
                Message = "User stopped WinPilot via HUD / Emergency Hotkey (Ctrl+Alt+Esc). Do not continue until user asks you to resume."
            };
            return true;
        }
        if (status.Paused)
        {
            failure = new ActionResult
            {
                Success = false,
                Action = action,
                Delivery = "paused",
                ErrorCode = "paused_by_user",
                Message = "User paused WinPilot on the HUD. Wait for the user to click Resume before sending further actions."
            };
            return true;
        }
        return false;
    }

    private IntPtr ResolveTargetHwnd(string? window, SnapshotCacheEntry? ctx)
    {
        if (!string.IsNullOrWhiteSpace(window))
        {
            var w = Windows.ResolveWindow(window);
            if (w != null)
            {
                _activeTargetHwnd = w.Hwnd;
                return w.Hwnd;
            }
        }
        if (ctx != null && ctx.TargetHwnd != IntPtr.Zero && Win32.IsWindow(ctx.TargetHwnd))
            return ctx.TargetHwnd;
        if (_activeTargetHwnd != IntPtr.Zero && Win32.IsWindow(_activeTargetHwnd))
            return _activeTargetHwnd;

        return Win32.GetForegroundWindow();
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
        // Detect repeated inherited Qt QGroupBox titles across >=4 Edit fields to eliminate massive token bloat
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

            // Only emit non-obvious patterns (omit default Invoke/Value boilerplate on standard controls to save tokens)
            var notablePats = el.Patterns.Where(p => p is not ("Invoke" or "Value")).ToList();
            string patPart = notablePats.Count > 0 ? $" ({string.Join(",", notablePats)})" : "";

            sb.AppendLine($"[{el.RefId}] {el.ControlType}{namePart}{valPart}{statePart}{patPart} @{ix},{iy}");
        }
        return sb.ToString().TrimEnd();
    }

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
