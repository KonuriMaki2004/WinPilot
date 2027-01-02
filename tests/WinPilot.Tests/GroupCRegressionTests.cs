using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Models;
using WinPilot.Core.Native;
using WinPilot.Mcp;

namespace WinPilot.Tests;

/// <summary>
/// Standalone synthetic offline regression suite for Group C checkpoints and related boundaries:
/// P02-P06 (nested/scaled/moved crops, sourceSnapshotId pre-binding & conflict/identity/resize checks, CropFrame metadata),
/// M01 (post-step final snapshot exception handling & lease release),
/// M03/M04 (explicit expect:null, null fields, ambiguous text+equals, CLI JSON parsing parity),
/// M05 (empty batch with snapshotAfter=true on minimized window),
/// and Win32.PostMessageW Unicode P/Invoke binding.
/// </summary>
internal static class GroupCRegressionTests
{
    private sealed class SyntheticWindowBackend : IWindowBackend
    {
        public readonly Dictionary<IntPtr, WindowInfoModel> Windows = new();
        public readonly Dictionary<IntPtr, (long Created, uint ThreadId, string ClassName)> IdentityMeta = new();
        public IntPtr ForegroundHwnd;
        public readonly List<string> Calls = new();

        public WindowInfoModel AddWindow(int hwndVal, int pid, string proc, string title, RectBox bounds, bool fg = false, long created = 100, uint threadId = 10, string className = "SyntheticWnd")
        {
            var hwnd = new IntPtr(hwndVal);
            var w = new WindowInfoModel
            {
                Hwnd = hwnd,
                HwndHex = WindowManager.FormatHwnd(hwnd),
                ProcessId = pid,
                ProcessName = proc,
                Title = title,
                Bounds = bounds,
                IsForeground = fg
            };
            Windows[hwnd] = w;
            IdentityMeta[hwnd] = (created, threadId, className);
            if (fg) SetForeground(hwnd);
            return w;
        }

        public void SetForeground(IntPtr hwnd)
        {
            ForegroundHwnd = hwnd;
            foreach (var w in Windows.Values) w.IsForeground = w.Hwnd == hwnd;
        }

        public WindowIdentity? ReadIdentity(IntPtr hwnd)
        {
            if (!Windows.TryGetValue(hwnd, out var w)) return null;
            var meta = IdentityMeta.TryGetValue(hwnd, out var m) ? m : (100L, 10u, "SyntheticWnd");
            return new WindowIdentity(w.HwndHex, w.ProcessId, meta.Item1, 1, meta.Item2, meta.Item3);
        }

        public List<WindowInfoModel> ListWindows(bool includeMinimized = true, string? filter = null) => Windows.Values.ToList();

        public WindowInfoModel? ResolveWindow(string? selector)
        {
            if (string.IsNullOrWhiteSpace(selector)) return GetForegroundWindowInfo();
            if (WindowManager.TryParseHwnd(selector, out IntPtr parsed) && Windows.TryGetValue(parsed, out var exact)) return exact;
            return Windows.Values.FirstOrDefault(w =>
                w.ProcessName.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
                w.Title.Contains(selector, StringComparison.OrdinalIgnoreCase));
        }

        public WindowInfoModel? BuildWindowInfo(IntPtr hWnd) => Windows.TryGetValue(hWnd, out var w) ? w : null;
        public WindowInfoModel? GetForegroundWindowInfo() => Windows.TryGetValue(ForegroundHwnd, out var w) ? w : null;
        public bool IsWindowAlive(IntPtr hWnd, int expectedProcessId = 0) => Windows.TryGetValue(hWnd, out var w) && (expectedProcessId <= 0 || w.ProcessId == expectedProcessId);
        public bool FocusWindow(IntPtr hWnd) { Calls.Add($"focus:{WindowManager.FormatHwnd(hWnd)}"); if (!Windows.ContainsKey(hWnd)) return false; SetForeground(hWnd); return true; }
        public bool SetWindowState(IntPtr hWnd, string state)
        {
            Calls.Add($"state:{state}:{WindowManager.FormatHwnd(hWnd)}");
            if (!Windows.TryGetValue(hWnd, out var w)) return false;
            if (state == "restore") w.IsMinimized = false;
            return true;
        }
        public bool MoveResizeWindow(IntPtr hWnd, int x, int y, int width, int height) { Calls.Add($"move_resize:{WindowManager.FormatHwnd(hWnd)}"); return Windows.ContainsKey(hWnd); }
        public (bool ok, int pid, string message) LaunchApp(string target, string? arguments = null, bool background = false) => (true, 4242, "ok");
    }

    private sealed class SizedCaptureBackend(SyntheticWindowBackend wins) : ICaptureBackend
    {
        public bool IsWgcSupported => true;
        public readonly List<IntPtr> WindowCaptures = new();
        public readonly List<int?> MonitorCaptures = new();
        public bool CaptureFail;
        public string FailMessage = "SECRET_PROVIDER_PATH_C:\\private\\internal_token";
        public RectBox MonitorBounds = new(0, 0, 800, 600);
        public Dictionary<int, RectBox>? MonitorBoundsByIndex;
        public Action<IntPtr>? OnCaptureWindow;
        public long SeqCounter = 10;

        public CaptureFrame CaptureWindow(IntPtr hWnd, string preferredMethod = "auto", string? processName = null)
            => CaptureWindow(hWnd, new CaptureRequestOptions(preferredMethod, processName));

        public CaptureFrame CaptureWindow(IntPtr hWnd, CaptureRequestOptions options)
        {
            if (CaptureFail) throw new InvalidOperationException(FailMessage);
            WindowCaptures.Add(hWnd);
            var box = wins.BuildWindowInfo(hWnd)?.Bounds ?? new RectBox(0, 0, 400, 240);
            OnCaptureWindow?.Invoke(hWnd);
            return MakeFrame(box, ++SeqCounter);
        }

        public CaptureFrame CaptureMonitor(int? monitorIndex = null)
        {
            if (CaptureFail) throw new InvalidOperationException(FailMessage);
            MonitorCaptures.Add(monitorIndex);
            RectBox bounds = MonitorBounds;
            if (MonitorBoundsByIndex != null)
            {
                int idx = monitorIndex ?? 0;
                if (MonitorBoundsByIndex.TryGetValue(idx, out var specific))
                    bounds = specific;
            }
            return MakeFrame(bounds, ++SeqCounter, "screen_bitblt");
        }

        public static CaptureFrame MakeFrame(RectBox box, long seq = 7, string method = "wgc", long? qpc = null)
        {
            int w = Math.Max(1, box.Width);
            int h = Math.Max(1, box.Height);
            byte[] bgra = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                byte v = (byte)(i % 200);
                bgra[i * 4] = v;
                bgra[i * 4 + 1] = v;
                bgra[i * 4 + 2] = v;
                bgra[i * 4 + 3] = 255;
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
            bmp.Freeze();
            return new CaptureFrame
            {
                Bitmap = bmp,
                BoundsScreen = box,
                Method = method,
                RawBgra = bgra,
                RawWidth = w,
                RawHeight = h,
                FrameSequence = seq,
                CapturedQpcTicks = qpc ?? Stopwatch.GetTimestamp()
            };
        }
    }

    private sealed class SyntheticUiaBackend : IUiaBackend
    {
        public readonly Dictionary<IntPtr, List<UiElementInfo>> ByWindow = new();
        public UiaWalkResult InspectWindow(IntPtr hWnd, RectBox captureBoundsScreen, int maxElements = 120, int maxDepth = 24, string? query = null, int timeoutMs = 3500)
        {
            var res = new UiaWalkResult();
            if (ByWindow.TryGetValue(hWnd, out var els)) res.Elements.AddRange(els);
            return res;
        }
    }

    private sealed class SyntheticInputBackend : IInputBackend
    {
        public readonly List<string> Calls = new();
        public Action<IntPtr, string>? OnAction;
        public ActionResult Click(IntPtr targetHwnd, int screenX, int screenY, string button = "left", AutomationElement? uiaElement = null, RectBox? highlightRect = null, string mode = "auto", bool backgroundOnlyLock = false, string? label = null, ForegroundExecutionContext? fgCtx = null)
        {
            Calls.Add($"click:{WindowManager.FormatHwnd(targetHwnd)}:{screenX},{screenY}");
            OnAction?.Invoke(targetHwnd, "click");
            return new ActionResult { Success = true, Action = "click", Delivery = "mock", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) };
        }
        public ActionResult TypeText(IntPtr targetHwnd, string text, AutomationElement? uiaElement = null, RectBox? targetRect = null, bool clearFirst = false, bool pressEnter = false, string mode = "auto", bool backgroundOnlyLock = false, TypeInputOptions? typeOptions = null)
        {
            Calls.Add($"type:{WindowManager.FormatHwnd(targetHwnd)}:{text}");
            OnAction?.Invoke(targetHwnd, "type");
            return new ActionResult { Success = true, Action = "type", Delivery = "mock", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) };
        }
        public ActionResult Hotkey(IntPtr targetHwnd, string keys, string mode = "auto", bool backgroundOnlyLock = false, bool allowSystemShortcut = false, ForegroundExecutionContext? fgCtx = null)
        {
            Calls.Add($"hotkey:{WindowManager.FormatHwnd(targetHwnd)}:{keys}");
            OnAction?.Invoke(targetHwnd, "hotkey");
            return new ActionResult { Success = true, Action = "hotkey", Delivery = "mock", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) };
        }
        public ActionResult Scroll(IntPtr targetHwnd, int screenX, int screenY, string direction = "down", int amount = 3, AutomationElement? uiaElement = null, string mode = "auto", bool backgroundOnlyLock = false, ForegroundExecutionContext? fgCtx = null)
            => new() { Success = true, Action = "scroll", Delivery = "mock" };
        public ActionResult Drag(IntPtr targetHwnd, int fromX, int fromY, int toX, int toY, string mode = "auto", bool backgroundOnlyLock = false, ForegroundExecutionContext? fgCtx = null)
            => new() { Success = true, Action = "drag", Delivery = "mock" };
    }

    private sealed class SyntheticHudBackend : IHudBackend
    {
        public string AgentName { get; set; } = "Gemini";
        public string CursorTheme { get; set; } = "gemini";
        public string? LanguageOverride { get; set; }
        public bool Enabled { get; set; } = true;
        public string? SessionId => "sess_c";
        public string? BrokerInstanceId => "brk_c";
        public long LastKnownLeaseEpoch => 1;
        public long LastKnownUserInputEpoch => 1;
        public int AcquireCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public DesktopLeaseSummary? ActiveLease { get; private set; }

        public HudStatusResponse? GetStatus() => new() { Ok = true, InstanceId = "brk_c", StateEpoch = 1, ActiveLease = ActiveLease };
        public HudStatusResponse? GetGuardStatus() => GetStatus();
        public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300) => GetStatus();
        public BrokerResponse? AcquireDesktopLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = 3000)
        {
            AcquireCount++;
            ActiveLease = new DesktopLeaseSummary
            {
                LeaseId = $"lease_c_{AcquireCount}",
                SessionId = SessionId!,
                AgentName = AgentName,
                LeaseEpoch = AcquireCount,
                AcquiredUserInputEpoch = 1,
                TargetHwndHex = targetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(targetHwnd) : null
            };
            return new BrokerResponse
            {
                Ok = true,
                BrokerInstanceId = "brk_c",
                SessionId = SessionId,
                LeaseId = ActiveLease.LeaseId,
                LeaseEpoch = ActiveLease.LeaseEpoch,
                UserInputEpoch = 1
            };
        }
        public void ReleaseDesktopLease(string? leaseId)
        {
            ReleaseCount++;
            if (string.IsNullOrWhiteSpace(leaseId) || ActiveLease?.LeaseId == leaseId)
                ActiveLease = null;
        }
        public BrokerResponse? ExecuteForegroundThroughBroker(BrokerRequest request, int timeoutMs = 10000) => null;
        public void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyCursorVisual(string actionText, string modeLabel, int screenX, int screenY, RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyClickVisual(string actionText, string modeLabel, int screenX, int screenY, string button = "left", RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null) { }
        public void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null) { }
    }

    private static (PilotSession s, SyntheticWindowBackend w, SizedCaptureBackend c, SyntheticUiaBackend u, SyntheticInputBackend i, SyntheticHudBackend h) CreateLab()
    {
        var w = new SyntheticWindowBackend();
        var winA = w.AddWindow(0x1001, 101, "Alpha", "Project Alpha", new RectBox(320, 100, 400, 240), fg: true);
        w.AddWindow(0x2002, 202, "Beta", "Project Beta", new RectBox(50, 30, 400, 240), fg: false);
        var u = new SyntheticUiaBackend();
        u.ByWindow[winA.Hwnd] =
        [
            new UiElementInfo { RefId = "e1", Source = "uia", ControlType = "Button", Name = "Save A", BoundsScreen = new RectBox(350, 120, 60, 24), BoundsLocal = new RectBox(30, 20, 60, 24), IsInteractive = true }
        ];
        var c = new SizedCaptureBackend(w);
        var i = new SyntheticInputBackend();
        var h = new SyntheticHudBackend();
        return (new PilotSession(w, c, u, i, h), w, c, u, i, h);
    }

    private static async Task<(bool isError, JsonElement payload, string rawText)> CallMcpAsync(McpServer mcp, string toolName, string argsJson)
    {
        var reqParams = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = JsonNode.Parse(argsJson)
        };
        var resNode = await mcp.HandleToolCallAsync(reqParams);
        bool isError = resNode["isError"]?.GetValue<bool>() ?? false;
        string rawText = resNode["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;
        string firstLine = rawText.Split('\n')[0];
        var payload = JsonSerializer.Deserialize<JsonElement>(firstLine);
        return (isError, payload, rawText);
    }

    public static async Task RunAllAsync(Action<string, Action> run, Func<string, Func<Task>, Task> runAsync, Action<bool, string> assert)
    {
        run("P06: ScreenCapture.CropFrame preserves source FrameSequence and CapturedQpcTicks verbatim", () =>
        {
            long stamp = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
            var frame = SizedCaptureBackend.MakeFrame(new RectBox(100, 50, 64, 64), seq: 77, qpc: stamp);
            var crop = ScreenCapture.CropFrame(frame, new RectBox(10, 12, 20, 24));
            assert(crop.FrameSequence == 77 && crop.CapturedQpcTicks == stamp,
                $"Expected seq=77 and exact stamp={stamp}, got seq={crop.FrameSequence}, qpc={crop.CapturedQpcTicks}");
            assert(crop.BoundsScreen == new RectBox(110, 62, 20, 24), $"Unexpected crop bounds: {crop.BoundsScreen}");
        });

        await runAsync("P02/P03: Multi-level nested crops preserve cumulative offset, re-scaling, window translation, and reject out-of-bounds/resizes", async () =>
        {
            var (s, w, c, _, _, _) = CreateLab();
            var whole = await s.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 200 });
            assert(whole.Success && whole.ImageWidth == 200 && whole.ScaleToScreenX == 2.0, "Downscale 2x baseline");

            // Level 1 crop from downscaled whole
            var level1 = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = whole.SnapshotId, CropX = 20, CropY = 15, CropWidth = 100, CropHeight = 70,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(level1.Success && level1.CaptureBoundsScreen == new RectBox(360, 130, 200, 140),
                $"Level 1 crop expected (360,130,200x140), got {level1.CaptureBoundsScreen}");

            // Level 2 nested crop from level 1
            var level2 = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = level1.SnapshotId, CropX = 10, CropY = 8, CropWidth = 60, CropHeight = 40,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(level2.Success && level2.CaptureBoundsScreen == new RectBox(370, 138, 60, 40),
                $"Level 2 nested crop expected (370,138,60x40), got {level2.CaptureBoundsScreen}");

            // Multi-level re-downscaled nested crop (level1Down at MaxEdge=100 -> 2x scale -> nested -> level 3)
            var level1Down = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = whole.SnapshotId, CropX = 20, CropY = 15, CropWidth = 100, CropHeight = 70,
                MaxEdge = 100, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(level1Down.Success && level1Down.ImageWidth == 100 && level1Down.ScaleToScreenX == 2.0, "Re-downscaled crop 2x");
            var level2FromDown = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = level1Down.SnapshotId, CropX = 5, CropY = 4, CropWidth = 30, CropHeight = 20,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(level2FromDown.Success && level2FromDown.CaptureBoundsScreen == new RectBox(370, 138, 60, 40),
                $"Re-downscaled level 2 crop expected (370,138,60x40), got {level2FromDown.CaptureBoundsScreen}");
            var level3 = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = level2FromDown.SnapshotId, CropX = 5, CropY = 5, CropWidth = 20, CropHeight = 10,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(level3.Success && level3.CaptureBoundsScreen == new RectBox(375, 143, 20, 10),
                $"Level 3 nested crop expected (375,143,20x10), got {level3.CaptureBoundsScreen}");

            // Out-of-bounds crop exceeding source bounds must be rejected with zero captures
            c.WindowCaptures.Clear();
            var oob = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = level2.SnapshotId, CropX = 10, CropY = 8, CropWidth = 60, CropHeight = 40,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(!oob.Success && oob.ErrorCode == "invalid_argument" && c.WindowCaptures.Count == 0,
                $"Out-of-bounds crop must fail invalid_argument with 0 captures, got {oob.Success}/{oob.ErrorCode}, caps={c.WindowCaptures.Count}");

            // P03: Window translated without resizing preserves scale & cumulative offset
            w.Windows[new IntPtr(0x1001)].Bounds = new RectBox(420, 140, 400, 240);
            var movedFirst = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = whole.SnapshotId, CropX = 20, CropY = 15, CropWidth = 100, CropHeight = 70,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(movedFirst.Success && movedFirst.CaptureBoundsScreen == new RectBox(460, 170, 200, 140),
                $"Moved window first crop expected (460,170,200x140), got {movedFirst.CaptureBoundsScreen}");

            var movedNested = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = level1.SnapshotId, CropX = 10, CropY = 8, CropWidth = 60, CropHeight = 40,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(movedNested.Success && movedNested.CaptureBoundsScreen == new RectBox(470, 178, 60, 40),
                $"Moved window nested crop expected (470,178,60x40), got {movedNested.CaptureBoundsScreen}");

            // Resized window with valid cached sourceSnapshotId (movedFirst is still inside 6-slot cache) must fail window_resized with zero captures
            c.WindowCaptures.Clear();
            w.Windows[new IntPtr(0x1001)].Bounds = new RectBox(420, 140, 360, 240);
            var resized = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = movedFirst.SnapshotId, CropX = 10, CropY = 10, CropWidth = 50, CropHeight = 40,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(!resized.Success && resized.ErrorCode == "window_resized" && c.WindowCaptures.Count == 0,
                $"Resized source crop must fail window_resized with 0 captures, got {resized.ErrorCode}, caps={c.WindowCaptures.Count}");
        });

        await runAsync("P04/P05: sourceSnapshotId binds original target before capture, rejects conflicts & identity drift with zero captures, and preserves desktop crops", async () =>
        {
            var (s, w, c, _, _, _) = CreateLab();
            var snapA = await s.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false });
            assert(snapA.Success, "Baseline snapA");

            // P04: Foreground switched to B, window omitted -> captures ONLY A
            w.SetForeground(new IntPtr(0x2002));
            c.WindowCaptures.Clear();
            c.MonitorCaptures.Clear();
            var onlyA = await s.SnapshotAsync(new SnapshotOptions
            {
                SourceSnapshotId = snapA.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40,
                IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(onlyA.Success && onlyA.TargetWindow?.Hwnd == new IntPtr(0x1001) &&
                c.WindowCaptures.Count == 1 && c.WindowCaptures[0] == new IntPtr(0x1001) && c.MonitorCaptures.Count == 0,
                $"P04 sourceOnly must capture ONLY A, caps={string.Join(",", c.WindowCaptures)}");

            // P05: Conflicts with explicit Beta, fullScreen=true, or monitorIndex=0 -> target_conflict with 0 captures
            foreach (var conflictOpts in new[]
            {
                new SnapshotOptions { Window = "Beta", SourceSnapshotId = snapA.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { FullScreen = true, SourceSnapshotId = snapA.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { MonitorIndex = 0, SourceSnapshotId = snapA.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40, IncludeUia = false, IncludeOcr = "never" }
            })
            {
                c.WindowCaptures.Clear();
                c.MonitorCaptures.Clear();
                var res = await s.SnapshotAsync(conflictOpts);
                assert(!res.Success && res.ErrorCode == "target_conflict" && c.WindowCaptures.Count == 0 && c.MonitorCaptures.Count == 0,
                    $"P05 conflict must fail target_conflict with 0 captures, got {res.ErrorCode}, winCaps={c.WindowCaptures.Count}, monCaps={c.MonitorCaptures.Count}");
            }

            // P04 identity drift (process creation ticks changed, threadId changed, PID recycled, or closed) -> window_closed with 0 captures
            foreach (string drift in new[] { "creation", "thread", "pid", "closed" })
            {
                var (sd, wd, cd, _, _, _) = CreateLab();
                var src = await sd.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false });
                wd.SetForeground(new IntPtr(0x2002));
                if (drift == "creation") wd.IdentityMeta[new IntPtr(0x1001)] = (999, 10, "SyntheticWnd");
                else if (drift == "thread") wd.IdentityMeta[new IntPtr(0x1001)] = (100, 77, "SyntheticWnd");
                else if (drift == "pid") wd.Windows[new IntPtr(0x1001)].ProcessId = 999;
                else wd.Windows.Remove(new IntPtr(0x1001));
                cd.WindowCaptures.Clear();
                cd.MonitorCaptures.Clear();
                var res = await sd.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = src.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40,
                    IncludeUia = false, IncludeOcr = "never"
                });
                assert(!res.Success && res.ErrorCode == "window_closed" && cd.WindowCaptures.Count == 0 && cd.MonitorCaptures.Count == 0,
                    $"P04 drift={drift} must fail window_closed with 0 captures, got {res.ErrorCode}");
            }

            // Legitimate desktop-source crop succeeds and rejects conflicting window selector
            c.WindowCaptures.Clear();
            c.MonitorCaptures.Clear();
            var desktop = await s.SnapshotAsync(new SnapshotOptions { FullScreen = true, MonitorIndex = 0, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 400 });
            assert(desktop.Success && desktop.TargetWindow == null && desktop.ScaleToScreenX == 2.0, "Desktop baseline 2x");
            c.WindowCaptures.Clear();
            c.MonitorCaptures.Clear();
            var desktopCrop = await s.SnapshotAsync(new SnapshotOptions
            {
                SourceSnapshotId = desktop.SnapshotId, CropX = 25, CropY = 15, CropWidth = 100, CropHeight = 50,
                IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 800
            });
            assert(desktopCrop.Success && desktopCrop.TargetWindow == null && desktopCrop.CaptureBoundsScreen == new RectBox(50, 30, 200, 100) &&
                c.WindowCaptures.Count == 0 && c.MonitorCaptures.Count == 1 && c.MonitorCaptures[0] == 0,
                $"Desktop source crop failed: ok={desktopCrop.Success}, bounds={desktopCrop.CaptureBoundsScreen}");

            c.MonitorCaptures.Clear();
            var desktopConflict = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Beta", SourceSnapshotId = desktop.SnapshotId, CropX = 10, CropY = 10, CropWidth = 50, CropHeight = 50,
                IncludeUia = false, IncludeOcr = "never"
            });
            assert(!desktopConflict.Success && desktopConflict.ErrorCode == "target_conflict" && c.WindowCaptures.Count == 0 && c.MonitorCaptures.Count == 0,
                $"Desktop source + explicit Beta must fail target_conflict with 0 captures, got {desktopConflict.ErrorCode}");
        });

        await runAsync("M03/M04: Explicit expect:null, null fields, ambiguous text+equals rejected across MCP/API/CLI with zero side effects; legal empty value_equals preserved", async () =>
        {
            var (s, w, _, _, i, h) = CreateLab();
            var mcp = new McpServer(s);
            var snapA = await s.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeScreenshot = false, IncludeOcr = "never" });

            // Batch with earlier type + click(expect:null) + Enter -> MUST fail invalid_argument with 0 inputs, 0 focus, 0 leases
            string[] badBatches =
            [
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","pressEnter":true,"delayAfterMs":0},{"action":"click","refId":"e1","expect":null,"delayAfterMs":0},{"action":"hotkey","keys":"Enter","delayAfterMs":0}]}""",
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","delayAfterMs":0},{"action":"click","refId":"e1","expect":{"kind":"window_title_contains","text":"Saved","timeoutMs":null},"delayAfterMs":0}]}""",
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","expect":{"kind":"value_contains","text":"","equals":"abc"},"delayAfterMs":0}]}""",
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","expect":{"kind":"value_equals","text":"","equals":"abc"},"delayAfterMs":0}]}""",
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","expect":{"kind":"value_contains","text":""},"delayAfterMs":0}]}""",
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"click","refId":"e1","expect":{"kind":"window_title_contains","text":null},"delayAfterMs":0}]}""",
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"click","refId":"e1","expect":{"kind":"toggle_state","equals":null},"delayAfterMs":0}]}"""
            ];

            foreach (string payload in badBatches)
            {
                i.Calls.Clear();
                w.Calls.Clear();
                int leasesBefore = h.AcquireCount;
                var (isErr, json, raw) = await CallMcpAsync(mcp, "winpilot_batch", payload);
                assert(isErr && json.GetProperty("errorCode").GetString() == "invalid_argument" &&
                    json.GetProperty("completedSteps").GetInt32() == 0 &&
                    i.Calls.Count == 0 && w.Calls.Count == 0 && h.AcquireCount == leasesBefore,
                    $"M04 bad batch expect must reject with 0 side effects, got {raw}");
            }

            // Single-step click & type with explicit expect:null, null fields, and ambiguous text+equals
            foreach (string badExpectJson in new[]
            {
                "null",
                """{"kind":"window_title_contains","text":"Saved","timeoutMs":null}""",
                """{"kind":"value_contains","text":"","equals":"abc"}""",
                """{"kind":"value_equals","text":"a","equals":"b"}"""
            })
            {
                i.Calls.Clear();
                string clickPayload = $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":{{{badExpectJson}}} }""";
                var (cErr, cJson, cRaw) = await CallMcpAsync(mcp, "winpilot_click", clickPayload);
                assert(cErr && cJson.GetProperty("errorCode").GetString() == "invalid_argument" && i.Calls.Count == 0,
                    $"M03 click must reject {clickPayload}, got {cRaw}");

                string typePayload = $$$"""{"text":"draft","refId":"e1","pressEnter":true,"snapshotId":"{{{snapA.SnapshotId}}}","expect":{{{badExpectJson}}} }""";
                var (tErr, tJson, tRaw) = await CallMcpAsync(mcp, "winpilot_type", typePayload);
                assert(tErr && tJson.GetProperty("errorCode").GetString() == "invalid_argument" && i.Calls.Count == 0,
                    $"M03 type must reject {typePayload} without Enter, got {tRaw}");
            }

            // Legal value_equals with single empty string remains valid (for clearing checks); ambiguous forms rejected
            assert(PilotSession.TryValidateExpect(new ExpectSpec { Kind = "value_equals", EqualsValue = "" }, out _),
                "Single empty equals on value_equals must remain valid");
            assert(!PilotSession.TryValidateExpect(new ExpectSpec { Kind = "value_contains", Text = "" }, out _),
                "Empty value_contains must be rejected");
            assert(!PilotSession.TryValidateExpect(new ExpectSpec { Kind = "value_contains", Text = "", EqualsValue = "x" }, out _),
                "Ambiguous value_contains(text='', equals='x') must be rejected");
            assert(!PilotSession.TryValidateExpect(new ExpectSpec { Kind = "value_equals", Text = "", EqualsValue = "x" }, out _),
                "Ambiguous value_equals(text='', equals='x') must be rejected");

            // CLI JSON parser parity
            assert(!McpServer.TryParseStandaloneExpectJson("null", out _, out _), "CLI standalone expect:null must fail");
            assert(!McpServer.TryParseStandaloneExpectJson("""{"kind":"value_contains","text":"","equals":"x"}""", out _, out _), "CLI ambiguous expect must fail");
            assert(McpServer.TryParseStandaloneExpectJson("""{"kind":"value_equals","equals":""}""", out var emptyEq, out _) && emptyEq?.EqualsValue == "",
                "CLI standalone value_equals with single empty string must succeed");
            assert(!McpServer.TryParseBatchStepsJson("""[{"action":"type","text":"a"},{"action":"click","refId":"e1","expect":null}]""", true, out _, out _, out _),
                "CLI batch parser must reject explicit expect:null");
            assert(!McpServer.TryParseBatchStepsJson("""[{"action":"click","refId":"e1","expect":{"kind":"window_title_contains","text":"x","timeoutMs":null}}]""", true, out _, out _, out _),
                "CLI batch parser must reject explicit timeoutMs:null");

            // Omitted expect still succeeds normally
            i.Calls.Clear();
            var (okErr, okJson, okRaw) = await CallMcpAsync(mcp, "winpilot_click", $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}"}""");
            assert(!okErr && okJson.GetProperty("success").GetBoolean() && i.Calls.Count == 1, $"Omitted expect must still succeed, got {okRaw}");
        });

        await runAsync("M05: Empty batch with snapshotAfter=true on minimized window makes zero window, lease, and capture calls", async () =>
        {
            var (s, w, c, _, i, h) = CreateLab();
            w.Windows[new IntPtr(0x1001)].IsMinimized = true;
            w.SetForeground(new IntPtr(0x2002));
            var mcp = new McpServer(s);

            var apiRes = await s.ExecuteBatchAsync([], window: "Alpha", snapshotAfter: true, focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe" });
            assert(apiRes.Success && apiRes.CompletedSteps == 0 && apiRes.TotalSteps == 0 && apiRes.FinalSnapshot == null &&
                w.Calls.Count == 0 && h.AcquireCount == 0 && c.WindowCaptures.Count == 0 && c.MonitorCaptures.Count == 0 && i.Calls.Count == 0 &&
                w.Windows[new IntPtr(0x1001)].IsMinimized,
                $"M05 API empty batch must have zero side effects, wins={w.Calls.Count}, leases={h.AcquireCount}, caps={c.WindowCaptures.Count}");

            var (isErr, json, raw) = await CallMcpAsync(mcp, "winpilot_batch",
                """{"steps":[],"window":"Alpha","snapshotAfter":true,"focusPolicy":{"scope":"batch","restore":"if_safe"}}""");
            assert(!isErr && json.GetProperty("success").GetBoolean() && json.GetProperty("completedSteps").GetInt32() == 0 &&
                w.Calls.Count == 0 && h.AcquireCount == 0 && c.WindowCaptures.Count == 0 && c.MonitorCaptures.Count == 0 &&
                w.Windows[new IntPtr(0x1001)].IsMinimized,
                $"M05 MCP empty batch on minimized window must have zero side effects, got {raw}");
        });

        await runAsync("M01: Capture exception during final snapshotAfter returns structured non-replayable MCP failure, redacts raw exception, and releases lease", async () =>
        {
            var (s, _, c, _, i, h) = CreateLab();
            var mcp = new McpServer(s);
            var snapA = await s.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeScreenshot = false, IncludeOcr = "never" });
            i.OnAction = (_, _) => c.CaptureFail = true;

            var (isErr, json, raw) = await CallMcpAsync(mcp, "winpilot_batch",
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":true,"focusPolicy":{"scope":"batch"},"steps":[{"action":"click","refId":"e1","delayAfterMs":0}]}""");

            assert(isErr && !json.GetProperty("success").GetBoolean(), $"M01 capture throw must set isError=true and success=false, got {raw}");
            assert(json.GetProperty("completedSteps").GetInt32() == 1 && json.GetProperty("totalSteps").GetInt32() == 1,
                $"M01 must preserve completedSteps=1/1, got {raw}");
            assert(json.GetProperty("steps")[0].GetProperty("success").GetBoolean(),
                $"M01 must keep step[0].success=true, got {raw}");
            assert(json.GetProperty("mayHaveApplied").GetBoolean() && !json.GetProperty("retryable").GetBoolean(),
                $"M01 must mark mayHaveApplied=true and retryable=false, got {raw}");
            assert(!json.GetProperty("finalSnapshot").GetProperty("success").GetBoolean(),
                $"M01 must expose failed finalSnapshot, got {raw}");
            assert((json.GetProperty("message").GetString() ?? "").Contains("Do not replay", StringComparison.OrdinalIgnoreCase),
                $"M01 message must explicitly forbid replay, got {raw}");
            assert(!raw.Contains("SECRET_PROVIDER_PATH", StringComparison.OrdinalIgnoreCase),
                $"M01 must not leak raw exception internals, got {raw}");
            assert(h.AcquireCount > 0 && h.ReleaseCount == h.AcquireCount && h.ActiveLease == null,
                $"M01 finally must release desktop lease cleanly, acquires={h.AcquireCount}, releases={h.ReleaseCount}");
        });

        run("Win32.PostMessage explicitly binds PostMessageW with CharSet.Unicode and ExactSpelling=true", () =>
        {
            var mi = typeof(Win32).GetMethod(nameof(Win32.PostMessage), BindingFlags.Public | BindingFlags.Static);
            assert(mi != null, "Win32.PostMessage method must exist");
            var attr = mi!.GetCustomAttribute<DllImportAttribute>();
            assert(attr != null, "Win32.PostMessage must have DllImportAttribute");
            assert(string.Equals(attr!.Value, "user32.dll", StringComparison.OrdinalIgnoreCase) &&
                attr.EntryPoint == "PostMessageW" &&
                attr.ExactSpelling &&
                attr.CharSet == CharSet.Unicode,
                $"Expected user32.dll PostMessageW ExactSpelling=true CharSet.Unicode, got dll={attr.Value}, entry={attr.EntryPoint}, exact={attr.ExactSpelling}, charset={attr.CharSet}");
        });

        await runAsync("D1: Batch final observation rejects PID recycle and WindowIdentity drift with zero captures, distinguishes closed window_not_found, and allows moved same-identity window", async () =>
        {
            // 1. With & without snapshotId: PID recycle (909), Created drift (same PID), and closed window
            foreach (bool withSnap in new[] { true, false })
            {
                foreach (string fault in new[] { "pid_recycle", "created_drift", "closed" })
                {
                    var (s, w, c, _, i, h) = CreateLab();
                    string? snapId = null;
                    if (withSnap)
                    {
                        var snapA = await s.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeScreenshot = false, IncludeOcr = "never" });
                        snapId = snapA.SnapshotId;
                    }

                    i.OnAction = (hwnd, _) =>
                    {
                        if (fault == "pid_recycle") w.Windows[hwnd].ProcessId = 909;
                        else if (fault == "created_drift") w.IdentityMeta[hwnd] = (999, 10, "SyntheticWnd");
                        else w.Windows.Remove(hwnd);
                    };

                    c.WindowCaptures.Clear();
                    c.MonitorCaptures.Clear();
                    var step = withSnap
                        ? new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }
                        : new BatchStep { Action = "hotkey", Keys = "Ctrl+S", DelayAfterMs = 0 };
                    var batch = await s.ExecuteBatchAsync(
                        [step],
                        window: withSnap ? null : "Project Alpha",
                        snapshotId: snapId,
                        snapshotAfter: true,
                        finalSnapshotOptions: new SnapshotOptions { IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false },
                        focusPolicy: new FocusPolicy { Scope = "batch" });

                    string expectedCode = fault == "closed" ? "window_not_found" : "window_identity_changed";
                    assert(!batch.Success && batch.ErrorCode == expectedCode &&
                        batch.CompletedSteps == 1 && batch.TotalSteps == 1 &&
                        batch.StepResults.Count == 1 && batch.StepResults[0].Success &&
                        batch.MayHaveApplied == true && batch.Retryable == false &&
                        batch.FinalSnapshot is { Success: false } fin && fin.ErrorCode == expectedCode &&
                        c.WindowCaptures.Count == 0 && c.MonitorCaptures.Count == 0 &&
                        h.ReleaseCount == h.AcquireCount && h.ActiveLease == null,
                        $"D1 withSnap={withSnap} fault={fault}: expected {expectedCode} with 0 final captures, got ok={batch.Success}, code={batch.ErrorCode}, finCode={batch.FinalSnapshot?.ErrorCode}, caps={c.WindowCaptures.Count}");
                }
            }

            // 2. Mid-batch Created drift between step 0 and step 1 stops before step 1
            {
                var (s, w, _, _, i, _) = CreateLab();
                i.OnAction = (hwnd, _) => w.IdentityMeta[hwnd] = (777, 10, "SyntheticWnd");
                var batch = await s.ExecuteBatchAsync(
                    [
                        new BatchStep { Action = "hotkey", Keys = "Ctrl+S", DelayAfterMs = 0 },
                        new BatchStep { Action = "hotkey", Keys = "Enter", DelayAfterMs = 0 }
                    ],
                    window: "Project Alpha",
                    snapshotAfter: false);
                assert(!batch.Success && batch.ErrorCode == "window_identity_changed" &&
                    batch.CompletedSteps == 1 && batch.MayHaveApplied == true && batch.Retryable == false &&
                    i.Calls.Count == 1,
                    $"D1 mid-batch identity drift must halt before step 1, got code={batch.ErrorCode}, done={batch.CompletedSteps}, calls={i.Calls.Count}");
            }

            // 3. Control: translated window with same identity & changed title (while decoy window steals old title) still captures ONLY original A
            {
                var (s, w, c, _, i, _) = CreateLab();
                i.OnAction = (hwnd, _) =>
                {
                    w.Windows[hwnd].Bounds = new RectBox(420, 140, 400, 240);
                    w.Windows[hwnd].Title = "Project Alpha - Saved";
                    w.AddWindow(0x3003, 303, "Decoy", "Project Alpha", new RectBox(0, 0, 400, 240));
                };
                c.WindowCaptures.Clear();
                var batch = await s.ExecuteBatchAsync(
                    [new BatchStep { Action = "hotkey", Keys = "Ctrl+S", DelayAfterMs = 0 }],
                    window: "Project Alpha",
                    snapshotAfter: true,
                    finalSnapshotOptions: new SnapshotOptions { IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false });
                assert(batch.Success && batch.CompletedSteps == 1 &&
                    batch.FinalSnapshot is { Success: true } okSnap &&
                    okSnap.TargetWindow?.Hwnd == new IntPtr(0x1001) &&
                    c.WindowCaptures.Count == 1 && c.WindowCaptures[0] == new IntPtr(0x1001),
                    $"D1 moved same-identity window must still capture original A, got ok={batch.Success}, err={batch.ErrorCode}, hwnd={batch.FinalSnapshot?.TargetWindow?.HwndHex}");
            }
        });

        await runAsync("D2: Conflicting finalSnapshotOptions rejected before lease/focus/input/capture; valid options accepted without mutating caller object", async () =>
        {
            var (s, w, c, _, i, h) = CreateLab();
            var snapA = await s.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeScreenshot = false, IncludeOcr = "never" });
            var snapB = await s.SnapshotAsync(new SnapshotOptions { Window = "Beta", IncludeScreenshot = false, IncludeOcr = "never" });
            var deskSnap = await s.SnapshotAsync(new SnapshotOptions { FullScreen = true, MonitorIndex = 0, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false });
            w.SetForeground(new IntPtr(0x2002));

            SnapshotOptions[] conflicting =
            [
                new SnapshotOptions { Window = "Beta", IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { FullScreen = true, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { MonitorIndex = 0, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { SourceSnapshotId = snapB.SnapshotId, CropX = 0, CropY = 0, CropWidth = 50, CropHeight = 50, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { SourceSnapshotId = deskSnap.SnapshotId, CropX = 0, CropY = 0, CropWidth = 50, CropHeight = 50, IncludeUia = false, IncludeOcr = "never" }
            ];

            foreach (var badFin in conflicting)
            {
                i.Calls.Clear();
                w.Calls.Clear();
                c.WindowCaptures.Clear();
                c.MonitorCaptures.Clear();
                int leasesBefore = h.AcquireCount;

                var batch = await s.ExecuteBatchAsync(
                    [new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }],
                    snapshotId: snapA.SnapshotId,
                    snapshotAfter: true,
                    finalSnapshotOptions: badFin,
                    focusPolicy: new FocusPolicy { Scope = "batch" });

                assert(!batch.Success && batch.ErrorCode == "target_conflict" &&
                    batch.CompletedSteps == 0 && batch.MayHaveApplied == false &&
                    i.Calls.Count == 0 && w.Calls.Count == 0 && h.AcquireCount == leasesBefore &&
                    c.WindowCaptures.Count == 0 && c.MonitorCaptures.Count == 0,
                    $"D2 conflicting finalSnapshotOptions must reject target_conflict with zero side effects, got {batch.ErrorCode}, leases={h.AcquireCount - leasesBefore}, inputs={i.Calls.Count}");
            }

            // Valid same-window selector and empty options both succeed AND never mutate caller's SnapshotOptions
            var callerSameWin = new SnapshotOptions { Window = "Alpha", IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, Freshness = "latest" };
            c.WindowCaptures.Clear();
            var okSame = await s.ExecuteBatchAsync(
                [new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }],
                snapshotId: snapA.SnapshotId,
                snapshotAfter: true,
                finalSnapshotOptions: callerSameWin);
            assert(okSame.Success && okSame.FinalSnapshot?.TargetWindow?.Hwnd == new IntPtr(0x1001) &&
                callerSameWin.Window == "Alpha" && callerSameWin.Freshness == "latest" &&
                callerSameWin.AfterQpcTicks == null && callerSameWin.AfterFrameSequence == null,
                $"D2 legal same-window finalSnapshotOptions must succeed without mutating caller options, win={callerSameWin.Window}, fresh={callerSameWin.Freshness}");

            var callerEmpty = new SnapshotOptions { IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false };
            var okEmpty = await s.ExecuteBatchAsync(
                [new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }],
                snapshotId: snapA.SnapshotId,
                snapshotAfter: true,
                finalSnapshotOptions: callerEmpty);
            assert(okEmpty.Success && okEmpty.FinalSnapshot?.TargetWindow?.Hwnd == new IntPtr(0x1001) &&
                callerEmpty.Window == null && callerEmpty.Freshness == "latest" && callerEmpty.AfterQpcTicks == null,
                "D2 empty finalSnapshotOptions must succeed without mutating caller options");

            // snapshotAfter=false does not reject unused finalSnapshotOptions
            var okNoSnap = await s.ExecuteBatchAsync(
                [new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }],
                snapshotId: snapA.SnapshotId,
                snapshotAfter: false,
                finalSnapshotOptions: new SnapshotOptions { Window = "Beta" });
            assert(okNoSnap.Success && okNoSnap.CompletedSteps == 1, "D2 snapshotAfter=false must ignore finalSnapshotOptions");
        });

        await runAsync("D3: DiskCache preserves dual-monitor SourceMonitorIndex and nested desktop crop metadata without saving images, and rejects legacy/incomplete desktop caches", async () =>
        {
            string cache1 = Path.Combine(Path.GetTempPath(), $"winpilot_d3_1_{Guid.NewGuid():N}.json");
            string cache2 = Path.Combine(Path.GetTempPath(), $"winpilot_d3_2_{Guid.NewGuid():N}.json");
            string cacheLegacyDesk = Path.Combine(Path.GetTempPath(), $"winpilot_d3_legdesk_{Guid.NewGuid():N}.json");
            string cacheTamperedDesk = Path.Combine(Path.GetTempPath(), $"winpilot_d3_tampdesk_{Guid.NewGuid():N}.json");
            string cacheLegacyWin = Path.Combine(Path.GetTempPath(), $"winpilot_d3_legwin_{Guid.NewGuid():N}.json");

            try
            {
                static (PilotSession s, SyntheticWindowBackend w, SizedCaptureBackend c) CreateDualMonitorSession()
                {
                    var (s, w, c, _, _, _) = CreateLab();
                    c.MonitorBoundsByIndex = new Dictionary<int, RectBox>
                    {
                        [0] = new RectBox(0, 0, 800, 600),
                        [1] = new RectBox(800, 0, 800, 600)
                    };
                    return (s, w, c);
                }

                // 1. Monitor 1 downscaled capture -> SaveCliCache (no image bytes persisted!)
                var (s1, _, c1) = CreateDualMonitorSession();
                var mon1Snap = await s1.SnapshotAsync(new SnapshotOptions
                {
                    FullScreen = true, MonitorIndex = 1, MaxEdge = 400,
                    IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(mon1Snap.Success && mon1Snap.CaptureBoundsScreen == new RectBox(800, 0, 800, 600) && mon1Snap.ScaleToScreenX == 2.0,
                    "D3 Monitor 1 baseline 2x");
                s1.SaveCliCache(cache1);
                string savedJson1 = File.ReadAllText(cache1);
                assert(!savedJson1.Contains("imageBytes", StringComparison.OrdinalIgnoreCase), "DiskCache must never persist image bytes");

                // 2. Fresh session loads cache1: omitting MonitorIndex captures ONLY monitor 1; explicit MonitorIndex=0 fails target_conflict with 0 captures
                var (s2, _, c2) = CreateDualMonitorSession();
                s2.LoadCliCache(cache1);
                c2.MonitorCaptures.Clear();
                var conflictMon0 = await s2.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = mon1Snap.SnapshotId, MonitorIndex = 0,
                    CropX = 25, CropY = 15, CropWidth = 100, CropHeight = 50,
                    MaxEdge = 800, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(!conflictMon0.Success && conflictMon0.ErrorCode == "target_conflict" && c2.MonitorCaptures.Count == 0,
                    $"D3 explicit MonitorIndex=0 against cached Monitor 1 must fail target_conflict with 0 captures, got {conflictMon0.ErrorCode}, caps={c2.MonitorCaptures.Count}");

                var crop1 = await s2.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = mon1Snap.SnapshotId,
                    CropX = 25, CropY = 15, CropWidth = 100, CropHeight = 50,
                    MaxEdge = 800, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(crop1.Success && crop1.CaptureBoundsScreen == new RectBox(850, 30, 200, 100) &&
                    c2.MonitorCaptures.Count == 1 && c2.MonitorCaptures[0] == 1,
                    $"D3 cached Monitor 1 crop must capture ONLY monitor 1 and yield (850,30,200x100), got ok={crop1.Success}, bounds={crop1.CaptureBoundsScreen}, mon={string.Join(",", c2.MonitorCaptures)}");

                // 3. Save 1st cropped desktop snapshot -> fresh session 3 -> 2nd nested crop succeeds on monitor 1 (no false window_resized!)
                s2.SaveCliCache(cache2);
                var (s3, _, c3) = CreateDualMonitorSession();
                s3.LoadCliCache(cache2);
                c3.MonitorCaptures.Clear();
                var crop2 = await s3.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = crop1.SnapshotId,
                    CropX = 10, CropY = 8, CropWidth = 60, CropHeight = 40,
                    MaxEdge = 800, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(crop2.Success && crop2.CaptureBoundsScreen == new RectBox(860, 38, 60, 40) &&
                    c3.MonitorCaptures.Count == 1 && c3.MonitorCaptures[0] == 1,
                    $"D3 2nd nested desktop crop across CLI cache must capture monitor 1 with (860,38,60x40), got ok={crop2.Success}, err={crop2.ErrorCode}, bounds={crop2.CaptureBoundsScreen}");

                // 4. Legacy desktop cache (missing new metadata fields) AND tampered cache missing sourceMonitorIndex must fail closed with 0 captures
                var legacyNode = JsonNode.Parse(savedJson1)!.AsObject();
                legacyNode.Remove("sourceMonitorIndex");
                legacyNode.Remove("sourceBaseBoundsAtCapture");
                legacyNode.Remove("cropOffsetFromBaseX");
                legacyNode.Remove("cropOffsetFromBaseY");
                legacyNode.Remove("exactScaleToScreenX");
                legacyNode.Remove("exactScaleToScreenY");
                legacyNode.Remove("hasDesktopSourceMetadata");
                legacyNode.Remove("desktopMonitorSpecified");
                File.WriteAllText(cacheLegacyDesk, legacyNode.ToJsonString());

                var (sLeg, _, cLeg) = CreateDualMonitorSession();
                sLeg.LoadCliCache(cacheLegacyDesk);
                var legRes = await sLeg.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = mon1Snap.SnapshotId,
                    CropX = 10, CropY = 10, CropWidth = 50, CropHeight = 50,
                    IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(!legRes.Success && cLeg.MonitorCaptures.Count == 0,
                    $"D3 legacy desktop cache without monitor metadata must fail closed with 0 captures, got ok={legRes.Success}, caps={cLeg.MonitorCaptures.Count}");

                var tamperedNode = JsonNode.Parse(savedJson1)!.AsObject();
                tamperedNode.Remove("sourceMonitorIndex");
                File.WriteAllText(cacheTamperedDesk, tamperedNode.ToJsonString());
                var (sTamp, _, cTamp) = CreateDualMonitorSession();
                sTamp.LoadCliCache(cacheTamperedDesk);
                var tampRes = await sTamp.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = mon1Snap.SnapshotId,
                    CropX = 10, CropY = 10, CropWidth = 50, CropHeight = 50,
                    IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(!tampRes.Success && cTamp.MonitorCaptures.Count == 0,
                    $"D3 desktop cache missing sourceMonitorIndex must fail closed with 0 captures, got ok={tampRes.Success}, caps={cTamp.MonitorCaptures.Count}");

                // 5. Existing legacy window-source cache remains usable
                var (sWin1, _, _) = CreateDualMonitorSession();
                var winSnap = await sWin1.SnapshotAsync(new SnapshotOptions
                {
                    Window = "Alpha", MaxEdge = 200,
                    IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                sWin1.SaveCliCache(cacheLegacyWin);
                var legWinNode = JsonNode.Parse(File.ReadAllText(cacheLegacyWin))!.AsObject();
                legWinNode.Remove("sourceMonitorIndex");
                legWinNode.Remove("sourceBaseBoundsAtCapture");
                legWinNode.Remove("cropOffsetFromBaseX");
                legWinNode.Remove("cropOffsetFromBaseY");
                legWinNode.Remove("exactScaleToScreenX");
                legWinNode.Remove("exactScaleToScreenY");
                legWinNode.Remove("hasDesktopSourceMetadata");
                legWinNode.Remove("desktopMonitorSpecified");
                File.WriteAllText(cacheLegacyWin, legWinNode.ToJsonString());

                var (sWin2, _, _) = CreateDualMonitorSession();
                sWin2.LoadCliCache(cacheLegacyWin);
                var winCrop = await sWin2.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = winSnap.SnapshotId,
                    CropX = 20, CropY = 15, CropWidth = 100, CropHeight = 70,
                    MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(winCrop.Success && winCrop.CaptureBoundsScreen == new RectBox(360, 130, 200, 140),
                    $"D3 legacy window cache must remain usable, got ok={winCrop.Success}, err={winCrop.ErrorCode}, bounds={winCrop.CaptureBoundsScreen}");
            }
            finally
            {
                foreach (string p in new[] { cache1, cache2, cacheLegacyDesk, cacheTamperedDesk, cacheLegacyWin })
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }
        });

        await runAsync("D4: Partial crop coordinates without dimensions and int.MaxValue overflow are rejected; full-frame and last-pixel crops remain valid", async () =>
        {
            var (s, _, c, _, _, _) = CreateLab();
            var whole = await s.SnapshotAsync(new SnapshotOptions { Window = "Alpha", IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 500 });

            // Partial crop params (coordinates without width/height, or only one dimension) must fail invalid_argument with 0 captures
            foreach (var partial in new[]
            {
                new SnapshotOptions { Window = "Alpha", CropX = 13, CropY = 0, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { Window = "Alpha", CropX = 13, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { Window = "Alpha", CropY = 0, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { Window = "Alpha", CropWidth = 50, IncludeUia = false, IncludeOcr = "never" },
                new SnapshotOptions { Window = "Alpha", SourceSnapshotId = whole.SnapshotId, CropX = 13, CropY = 0, IncludeUia = false, IncludeOcr = "never" }
            })
            {
                c.WindowCaptures.Clear();
                var res = await s.SnapshotAsync(partial);
                assert(!res.Success && res.ErrorCode == "invalid_argument" && c.WindowCaptures.Count == 0,
                    $"D4 partial crop must fail invalid_argument with 0 captures, got ok={res.Success}, err={res.ErrorCode}, caps={c.WindowCaptures.Count}");
            }

            // Integer overflow (CropX=13 + CropWidth=int.MaxValue) must fail invalid_argument both unsourced and sourced (never silently clamp to 387!)
            var unsourcedOverflowX = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", CropX = 13, CropY = 0, CropWidth = int.MaxValue, CropHeight = 10,
                IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(!unsourcedOverflowX.Success && unsourcedOverflowX.ErrorCode == "invalid_argument",
                $"D4 unsourced int.MaxValue width overflow must fail invalid_argument, got ok={unsourcedOverflowX.Success}, bounds={unsourcedOverflowX.CaptureBoundsScreen}");

            var unsourcedOverflowY = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", CropX = 0, CropY = 13, CropWidth = 10, CropHeight = int.MaxValue,
                IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(!unsourcedOverflowY.Success && unsourcedOverflowY.ErrorCode == "invalid_argument",
                $"D4 unsourced int.MaxValue height overflow must fail invalid_argument, got ok={unsourcedOverflowY.Success}");

            c.WindowCaptures.Clear();
            var sourcedOverflow = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", SourceSnapshotId = whole.SnapshotId, CropX = 13, CropY = 0, CropWidth = int.MaxValue, CropHeight = 10,
                IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(!sourcedOverflow.Success && sourcedOverflow.ErrorCode == "invalid_argument" && c.WindowCaptures.Count == 0,
                $"D4 sourced int.MaxValue overflow must fail invalid_argument with 0 captures, got ok={sourcedOverflow.Success}, caps={c.WindowCaptures.Count}");

            // Legal full-frame crop (0,0,400,240) and legal last-pixel crop (399,239,1,1) remain supported
            var fullCrop = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", CropX = 0, CropY = 0, CropWidth = 400, CropHeight = 240,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(fullCrop.Success && fullCrop.CaptureBoundsScreen == new RectBox(320, 100, 400, 240),
                $"D4 legal full-frame crop must succeed with (320,100,400x240), got ok={fullCrop.Success}, bounds={fullCrop.CaptureBoundsScreen}");

            var lastPixel = await s.SnapshotAsync(new SnapshotOptions
            {
                Window = "Alpha", CropX = 399, CropY = 239, CropWidth = 1, CropHeight = 1,
                MaxEdge = 500, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
            });
            assert(lastPixel.Success && lastPixel.CaptureBoundsScreen == new RectBox(719, 339, 1, 1),
                $"D4 legal last-pixel crop must succeed with (719,339,1x1), got ok={lastPixel.Success}, bounds={lastPixel.CaptureBoundsScreen}");
        });

        await runAsync("E1: Deferred SaveToPath preserves sentinel file on mid-capture PID/Created drift across source crop and batch, and still saves valid and translated captures", async () =>
        {
            byte[] sentinelBytes = [0x53, 0x45, 0x4E, 0x54, 0x31];
            string sentinelPath = Path.Combine(Path.GetTempPath(), $"winpilot_e1_sentinel_{Guid.NewGuid():N}.png");
            string movedPath = Path.Combine(Path.GetTempPath(), $"winpilot_e1_moved_{Guid.NewGuid():N}.png");

            try
            {
                // 1. Source crop where CaptureWindow mutates 0x1001 PID -> 909
                {
                    var (s, w, c, _, _, _) = CreateLab();
                    var whole = await s.SnapshotAsync(new SnapshotOptions
                    {
                        Window = "Alpha", IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 500
                    });
                    File.WriteAllBytes(sentinelPath, sentinelBytes);
                    c.OnCaptureWindow = hwnd => w.Windows[hwnd].ProcessId = 909;

                    var res = await s.SnapshotAsync(new SnapshotOptions
                    {
                        SourceSnapshotId = whole.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40,
                        SaveToPath = sentinelPath, IncludeScreenshot = true, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                    });
                    assert(!res.Success && res.ErrorCode == "window_closed" &&
                        res.ImageBytes == null && res.SavedPath == null &&
                        s.LastSnapshot?.SnapshotId == whole.SnapshotId &&
                        File.ReadAllBytes(sentinelPath).SequenceEqual(sentinelBytes),
                        $"E1 source crop mid-capture PID drift must fail without overwriting sentinel or caching, got ok={res.Success}, err={res.ErrorCode}, saved={res.SavedPath}");
                }

                // 2. Source crop where CaptureWindow keeps PID=101 but mutates Created
                {
                    var (s, w, c, _, _, _) = CreateLab();
                    var whole = await s.SnapshotAsync(new SnapshotOptions
                    {
                        Window = "Alpha", IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 500
                    });
                    File.WriteAllBytes(sentinelPath, sentinelBytes);
                    c.OnCaptureWindow = hwnd => w.IdentityMeta[hwnd] = (999, 10, "SyntheticWnd");

                    var res = await s.SnapshotAsync(new SnapshotOptions
                    {
                        SourceSnapshotId = whole.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40,
                        SaveToPath = sentinelPath, IncludeScreenshot = true, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                    });
                    assert(!res.Success && res.ErrorCode == "window_closed" &&
                        res.ImageBytes == null && res.SavedPath == null &&
                        s.LastSnapshot?.SnapshotId == whole.SnapshotId &&
                        File.ReadAllBytes(sentinelPath).SequenceEqual(sentinelBytes),
                        $"E1 source crop mid-capture Created drift must fail without overwriting sentinel or caching, got ok={res.Success}, err={res.ErrorCode}, saved={res.SavedPath}");
                }

                // 3. Batch final snapshot where CaptureWindow mutates 0x1001 PID -> 909
                {
                    var (s, w, c, _, _, h) = CreateLab();
                    var snapA = await s.SnapshotAsync(new SnapshotOptions
                    {
                        Window = "Alpha", IncludeScreenshot = false, IncludeOcr = "never"
                    });
                    File.WriteAllBytes(sentinelPath, sentinelBytes);
                    c.OnCaptureWindow = hwnd => w.Windows[hwnd].ProcessId = 909;

                    var batch = await s.ExecuteBatchAsync(
                        [new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }],
                        snapshotId: snapA.SnapshotId,
                        snapshotAfter: true,
                        finalSnapshotOptions: new SnapshotOptions
                        {
                            SaveToPath = sentinelPath, IncludeScreenshot = true, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                        },
                        focusPolicy: new FocusPolicy { Scope = "batch" });

                    assert(!batch.Success && batch.ErrorCode == "window_identity_changed" &&
                        batch.CompletedSteps == 1 && batch.TotalSteps == 1 &&
                        batch.StepResults.Count == 1 && batch.StepResults[0].Success &&
                        batch.MayHaveApplied == true && batch.Retryable == false &&
                        (batch.Message ?? "").Contains("Do not replay", StringComparison.OrdinalIgnoreCase) &&
                        batch.FinalSnapshot is { Success: false } fin &&
                        fin.ErrorCode == "window_identity_changed" && fin.ImageBytes == null && fin.SavedPath == null &&
                        s.LastSnapshot?.SnapshotId == snapA.SnapshotId &&
                        File.ReadAllBytes(sentinelPath).SequenceEqual(sentinelBytes) &&
                        h.ReleaseCount == h.AcquireCount && h.ActiveLease == null,
                        $"E1 batch final snapshot mid-capture PID drift must preserve sentinel, completedSteps=1, non-replayable, and release lease, got ok={batch.Success}, err={batch.ErrorCode}, saved={batch.FinalSnapshot?.SavedPath}");
                }

                // 4. Control: valid window save and legitimate translated same-window crop save still write image cleanly
                {
                    var (s, w, _, _, _, _) = CreateLab();
                    File.WriteAllBytes(sentinelPath, sentinelBytes);
                    var whole = await s.SnapshotAsync(new SnapshotOptions
                    {
                        Window = "Alpha", SaveToPath = sentinelPath, IncludeScreenshot = true, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 500
                    });
                    assert(whole.Success && whole.SavedPath == Path.GetFullPath(sentinelPath) &&
                        whole.ImageBytes is { Length: > 5 } &&
                        File.ReadAllBytes(sentinelPath).SequenceEqual(whole.ImageBytes),
                        $"E1 normal save must succeed and write image bytes, got ok={whole.Success}, saved={whole.SavedPath}");

                    w.Windows[new IntPtr(0x1001)].Bounds = new RectBox(420, 140, 400, 240);
                    var movedCrop = await s.SnapshotAsync(new SnapshotOptions
                    {
                        SourceSnapshotId = whole.SnapshotId, CropX = 10, CropY = 10, CropWidth = 60, CropHeight = 40,
                        SaveToPath = movedPath, IncludeScreenshot = true, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false, MaxEdge = 500
                    });
                    assert(movedCrop.Success && movedCrop.CaptureBoundsScreen == new RectBox(430, 150, 60, 40) &&
                        movedCrop.SavedPath == Path.GetFullPath(movedPath) &&
                        movedCrop.ImageBytes is { Length: > 5 } &&
                        File.ReadAllBytes(movedPath).SequenceEqual(movedCrop.ImageBytes),
                        $"E1 translated same-window crop save must succeed, got ok={movedCrop.Success}, bounds={movedCrop.CaptureBoundsScreen}, saved={movedCrop.SavedPath}");
                }
            }
            finally
            {
                foreach (string p in new[] { sentinelPath, movedPath })
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }
        });

        await runAsync("E2: Pre-capture rejection for default-monitor source with explicit MonitorIndex and re-saved legacy desktop CLI cache", async () =>
        {
            string cacheLegacy = Path.Combine(Path.GetTempPath(), $"winpilot_e2_leg_{Guid.NewGuid():N}.json");
            string cacheResaved = Path.Combine(Path.GetTempPath(), $"winpilot_e2_resaved_{Guid.NewGuid():N}.json");

            try
            {
                static (PilotSession s, SizedCaptureBackend c) CreateDual400Session()
                {
                    var (s, _, c, _, _, _) = CreateLab();
                    c.MonitorBoundsByIndex = new Dictionary<int, RectBox>
                    {
                        [0] = new RectBox(0, 0, 400, 240),
                        [1] = new RectBox(400, 0, 400, 240)
                    };
                    return (s, c);
                }

                // 1. Default desktop source (FullScreen=true, omitted MonitorIndex) rejects explicit MonitorIndex=1 with 0 captures, while omitted MonitorIndex still succeeds
                var (s, c) = CreateDual400Session();
                var defaultDesk = await s.SnapshotAsync(new SnapshotOptions
                {
                    FullScreen = true, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(defaultDesk.Success && defaultDesk.CaptureBoundsScreen == new RectBox(0, 0, 400, 240),
                    $"E2 default desktop baseline expected (0,0,400x240), got {defaultDesk.CaptureBoundsScreen}");

                c.MonitorCaptures.Clear();
                c.WindowCaptures.Clear();
                var explicitSwitch = await s.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = defaultDesk.SnapshotId, MonitorIndex = 1,
                    CropX = 10, CropY = 10, CropWidth = 50, CropHeight = 40,
                    IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(!explicitSwitch.Success && explicitSwitch.ErrorCode == "target_conflict" &&
                    explicitSwitch.ImageBytes == null &&
                    c.MonitorCaptures.Count == 0 && c.WindowCaptures.Count == 0,
                    $"E2 default source + explicit MonitorIndex=1 must fail target_conflict with 0 captures, got ok={explicitSwitch.Success}, err={explicitSwitch.ErrorCode}, monCaps={c.MonitorCaptures.Count}");

                var sameDefault = await s.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = defaultDesk.SnapshotId,
                    CropX = 10, CropY = 10, CropWidth = 50, CropHeight = 40,
                    IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(sameDefault.Success && sameDefault.CaptureBoundsScreen == new RectBox(10, 10, 50, 40) &&
                    c.MonitorCaptures.Count == 1 && c.MonitorCaptures[0] == null,
                    $"E2 default source with omitted MonitorIndex must still succeed, got ok={sameDefault.Success}, err={sameDefault.ErrorCode}, bounds={sameDefault.CaptureBoundsScreen}");

                // 2. Legacy desktop cache loaded then re-saved via SaveCliCache without new capture stays invalid across reload with 0 captures
                var (s1, _) = CreateDual400Session();
                var mon1Snap = await s1.SnapshotAsync(new SnapshotOptions
                {
                    FullScreen = true, MonitorIndex = 1, IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(mon1Snap.Success && mon1Snap.CaptureBoundsScreen == new RectBox(400, 0, 400, 240), "E2 monitor 1 baseline");
                s1.SaveCliCache(cacheLegacy);

                var legacyNode = JsonNode.Parse(File.ReadAllText(cacheLegacy))!.AsObject();
                legacyNode.Remove("sourceMonitorIndex");
                legacyNode.Remove("sourceBaseBoundsAtCapture");
                legacyNode.Remove("cropOffsetFromBaseX");
                legacyNode.Remove("cropOffsetFromBaseY");
                legacyNode.Remove("exactScaleToScreenX");
                legacyNode.Remove("exactScaleToScreenY");
                legacyNode.Remove("hasDesktopSourceMetadata");
                legacyNode.Remove("desktopMonitorSpecified");
                File.WriteAllText(cacheLegacy, legacyNode.ToJsonString());

                var (s2, _) = CreateDual400Session();
                s2.LoadCliCache(cacheLegacy);
                s2.SaveCliCache(cacheResaved);

                var (s3, c3) = CreateDual400Session();
                s3.LoadCliCache(cacheResaved);
                c3.MonitorCaptures.Clear();
                c3.WindowCaptures.Clear();
                var resavedRes = await s3.SnapshotAsync(new SnapshotOptions
                {
                    SourceSnapshotId = mon1Snap.SnapshotId,
                    CropX = 10, CropY = 10, CropWidth = 50, CropHeight = 40,
                    IncludeUia = false, IncludeOcr = "never", Annotate = false, ShowGrid = false
                });
                assert(!resavedRes.Success && resavedRes.ErrorCode == "snapshot_expired" &&
                    resavedRes.ImageBytes == null &&
                    c3.MonitorCaptures.Count == 0 && c3.WindowCaptures.Count == 0,
                    $"E2 re-saved legacy desktop cache must stay invalid with 0 captures, got ok={resavedRes.Success}, err={resavedRes.ErrorCode}, monCaps={c3.MonitorCaptures.Count}");
            }
            finally
            {
                foreach (string p in new[] { cacheLegacy, cacheResaved })
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }
        });
    }
}
