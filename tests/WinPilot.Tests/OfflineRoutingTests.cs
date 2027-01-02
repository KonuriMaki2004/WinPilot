using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Ipc;
using WinPilot.Core.Models;
using WinPilot.Mcp;

namespace WinPilot.Tests;

/// <summary>
/// Deterministic offline test harness that runs real PilotSession routing, failsafe guards,
/// TargetBinding pinning, and L0/L2 verification with zero interaction against the real desktop.
/// </summary>
internal static class OfflineRoutingTests
{
    private sealed class TestCache : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetTempFileName();
        public void Dispose() => File.Delete(Path);
    }

    private sealed class FakeWindowBackend : IWindowBackend, IWindowActivity
    {
        public long Created = 23;
        public long Visits;
        public string? Block;
        public WindowIdentity? ReadIdentity(nint hwnd) => Windows.TryGetValue(hwnd, out var w)
            ? new WindowIdentity(w.HwndHex, w.ProcessId, Created, 1, 2, "form") : null;
        public IWindowActivity ObserveWindow(WindowIdentity target) => this;
        public Func<WindowActivity>? Sample;
        public WindowActivity Read() => Sample?.Invoke() ?? new(Block, Visits, ForegroundHwnd, ForegroundHwnd, 1);
        public void Dispose() { }
        public readonly Dictionary<IntPtr, WindowInfoModel> Windows = new();
        public IntPtr ForegroundHwnd;
        public readonly List<string> Calls = new();

        public WindowInfoModel AddWindow(int hwndVal, int pid, string proc, string title, RectBox bounds, bool fg = false)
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
            if (fg) SetForeground(hwnd);
            return w;
        }

        public void SetForeground(IntPtr hwnd)
        {
            ForegroundHwnd = hwnd;
            foreach (var w in Windows.Values) w.IsForeground = w.Hwnd == hwnd;
        }

        public List<WindowInfoModel> ListWindows(bool includeMinimized = true, string? filter = null) => Windows.Values.ToList();

        public WindowInfoModel? ResolveWindow(string? selector)
        {
            if (string.IsNullOrWhiteSpace(selector))
                return GetForegroundWindowInfo();

            if (WindowManager.TryParseHwnd(selector, out IntPtr parsed) && Windows.TryGetValue(parsed, out var exact))
                return exact;

            return Windows.Values.FirstOrDefault(w =>
                w.ProcessName.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
                w.Title.Contains(selector, StringComparison.OrdinalIgnoreCase));
        }

        public WindowInfoModel? BuildWindowInfo(IntPtr hWnd) => Windows.TryGetValue(hWnd, out var w) ? w : null;
        public WindowInfoModel? GetForegroundWindowInfo() => Windows.TryGetValue(ForegroundHwnd, out var w) ? w : null;

        public bool IsWindowAlive(IntPtr hWnd, int expectedProcessId = 0)
        {
            if (!Windows.TryGetValue(hWnd, out var w)) return false;
            return expectedProcessId <= 0 || w.ProcessId == expectedProcessId;
        }

        public bool FocusWindow(IntPtr hWnd)
        {
            Calls.Add($"focus:{WindowManager.FormatHwnd(hWnd)}");
            if (!Windows.ContainsKey(hWnd)) return false;
            SetForeground(hWnd);
            return true;
        }

        public bool SetWindowState(IntPtr hWnd, string state)
        {
            Calls.Add($"state:{state}:{WindowManager.FormatHwnd(hWnd)}");
            return Windows.ContainsKey(hWnd);
        }

        public bool MoveResizeWindow(IntPtr hWnd, int x, int y, int width, int height)
        {
            Calls.Add($"move_resize:{WindowManager.FormatHwnd(hWnd)}");
            return Windows.ContainsKey(hWnd);
        }

        public (bool ok, int pid, string message) LaunchApp(string target, string? arguments = null, bool background = false)
        {
            Calls.Add($"launch:{target}:bg={background}");
            return (true, 4242, $"Mock launched {target}");
        }
    }

    private sealed class FakeCaptureBackend : ICaptureBackend
    {
        public bool IsWgcSupported => true;
        public readonly List<string> Calls = new();
        private readonly FakeWindowBackend _wins;

        public FakeCaptureBackend(FakeWindowBackend wins) => _wins = wins;
        public bool UnsafeFrame;
        public bool CaptureFail;
        public bool? LastWindowOnly;
        public CaptureFrame CaptureWindow(nint hwnd, CaptureRequestOptions options)
        {
            LastWindowOnly = options.WindowOnly;
            if (CaptureFail) throw new InvalidOperationException("No provider.");
            if (UnsafeFrame) return MakeDummyFrame(new RectBox(0, 0, 16, 16), "screen_bitblt");
            return CaptureWindow(hwnd);
        }

        public CaptureFrame CaptureWindow(IntPtr hWnd, string preferredMethod = "auto", string? processName = null)
        {
            Calls.Add($"capture_window:{WindowManager.FormatHwnd(hWnd)}");
            var b = _wins.BuildWindowInfo(hWnd)?.Bounds ?? new RectBox(0, 0, 800, 600);
            return MakeDummyFrame(b, "printwindow");
        }

        public CaptureFrame CaptureMonitor(int? monitorIndex = null)
        {
            Calls.Add("capture_monitor");
            return MakeDummyFrame(new RectBox(0, 0, 1920, 1080), "screen_bitblt");
        }

        private static CaptureFrame MakeDummyFrame(RectBox b, string method)
        {
            byte[] bgra = new byte[16 * 16 * 4];
            var bmp = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, bgra, 16 * 4);
            bmp.Freeze();
            return new CaptureFrame { Bitmap = bmp, BoundsScreen = b, Method = method, RawBgra = bgra, RawWidth = 16, RawHeight = 16 };
        }
    }

    private sealed class FakeUiaBackend : IUiaBackend
    {
        public readonly Dictionary<IntPtr, List<UiElementInfo>> ByWindow = new();
        public bool Timeout, Unavailable;
        public Action? OnObservation;

        public UiaWalkResult InspectWindow(IntPtr hWnd, RectBox captureBoundsScreen, int maxElements = 120, int maxDepth = 24, string? query = null, int timeoutMs = 3500)
        {
            OnObservation?.Invoke();
            var res = new UiaWalkResult { TimedOut = Timeout, ClientUnavailable = Unavailable };
            if (!ByWindow.TryGetValue(hWnd, out var list)) return res;
            foreach (var el in list)
            {
                if (!string.IsNullOrWhiteSpace(query) && !el.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                res.Elements.Add(el);
            }
            return res;
        }
    }

    private sealed class FakeInputBackend : IInputBackend
    {
        public readonly List<string> Calls = new();
        public readonly List<(IntPtr Hwnd, int FromX, int FromY, int ToX, int ToY)> DragCalls = new();
        public Action<IntPtr, string>? OnAction;

        public ActionResult Click(IntPtr targetHwnd, int screenX, int screenY, string button = "left", AutomationElement? uiaElement = null, RectBox? highlightRect = null, string mode = "auto", bool backgroundOnlyLock = false, string? label = null, ForegroundExecutionContext? fgCtx = null)
        {
            Calls.Add($"click:{WindowManager.FormatHwnd(targetHwnd)}:{screenX},{screenY}:{button}");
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
        {
            Calls.Add($"scroll:{WindowManager.FormatHwnd(targetHwnd)}:{direction}");
            return new ActionResult { Success = true, Action = "scroll", Delivery = "mock", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) };
        }

        public ActionResult Drag(IntPtr targetHwnd, int fromX, int fromY, int toX, int toY, string mode = "auto", bool backgroundOnlyLock = false, ForegroundExecutionContext? fgCtx = null)
        {
            Calls.Add($"drag:{WindowManager.FormatHwnd(targetHwnd)}");
            DragCalls.Add((targetHwnd, fromX, fromY, toX, toY));
            OnAction?.Invoke(targetHwnd, "drag");
            return new ActionResult { Success = true, Action = "drag", Delivery = "mock", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) };
        }
    }

    private sealed class FakeHudBackend : IHudBackend
    {
        public string AgentName { get; set; } = "Gemini";
        public string CursorTheme { get; set; } = "gemini";
        public string? LanguageOverride { get; set; }
        public bool Enabled { get; set; } = true;
        public string? SessionId => "sess_mock";
        public string? BrokerInstanceId => "hud_inst_1";
        public bool Disconnected;
        public long Revision;
        public Action<BrokerRequest>? OnRequest;
        public BrokerResponse? SendBackground(BrokerRequest req)
        {
            OnRequest?.Invoke(req);
            return Disconnected ? null : new BrokerResponse
            {
                Ok = true, SessionId = SessionId, BrokerInstanceId = BrokerInstanceId,
                BackgroundEpoch = 1, LeaseId = "writer", BackgroundRevision = Revision
            };
        }
        public long LastKnownLeaseEpoch => 1;
        public long LastKnownUserInputEpoch => 1;
        public int LeaseAcquireCount { get; private set; }
        private DesktopLeaseSummary? _activeLease;
        private string? _leaseInstanceId;
        public Func<HudStatusResponse?> GuardProvider { get; set; } = () => new HudStatusResponse
        {
            Ok = true,
            InstanceId = "hud_inst_1",
            SupportsBackgroundProtection = true,
            StateEpoch = 1
        };

        private HudStatusResponse? AttachLease(HudStatusResponse? st)
        {
            if (st != null && st.Ok && st.ActiveLease == null && _activeLease != null &&
                !st.Stopped && !st.UserStopped && !st.Paused && !st.UserPaused &&
                !st.BackgroundOnlyLock && !st.UserBackgroundOnlyLock &&
                string.Equals(st.InstanceId, _leaseInstanceId, StringComparison.Ordinal))
            {
                st.ActiveLease = _activeLease;
            }
            return st;
        }

        public HudStatusResponse? GetStatus() => AttachLease(GuardProvider());
        public HudStatusResponse? GetGuardStatus() => AttachLease(GuardProvider());
        public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300) => AttachLease(GuardProvider());
        public BrokerResponse? AcquireDesktopLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = 3000)
        {
            LeaseAcquireCount++;
            var st = GuardProvider();
            if (st == null || !st.Ok) return null;
            if (st.Stopped || st.UserStopped) return new BrokerResponse { Ok = false, BrokerInstanceId = st.InstanceId, ErrorCode = "stopped_by_user" };
            if (st.Paused || st.UserPaused) return new BrokerResponse { Ok = false, BrokerInstanceId = st.InstanceId, ErrorCode = "paused_by_user" };
            if (st.BackgroundOnlyLock || st.UserBackgroundOnlyLock) return new BrokerResponse { Ok = false, BrokerInstanceId = st.InstanceId, ErrorCode = "background_only_locked" };
            _leaseInstanceId = st.InstanceId ?? "hud_inst_1";
            _activeLease = new DesktopLeaseSummary
            {
                LeaseId = "lease_mock_1",
                SessionId = SessionId!,
                AgentName = AgentName,
                LeaseEpoch = 1,
                AcquiredUserInputEpoch = 1,
                TargetHwndHex = targetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(targetHwnd) : null
            };
            return new BrokerResponse
            {
                Ok = true,
                BrokerInstanceId = _leaseInstanceId,
                SessionId = SessionId,
                LeaseId = "lease_mock_1",
                LeaseEpoch = 1,
                UserInputEpoch = 1
            };
        }
        public void ReleaseDesktopLease(string? leaseId)
        {
            if (string.IsNullOrWhiteSpace(leaseId) || _activeLease?.LeaseId == leaseId)
            {
                _activeLease = null;
                _leaseInstanceId = null;
            }
        }
        public BrokerResponse? ExecuteForegroundThroughBroker(BrokerRequest request, int timeoutMs = 10000) => null;
        public void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyCursorVisual(string actionText, string modeLabel, int screenX, int screenY, RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyClickVisual(string actionText, string modeLabel, int screenX, int screenY, string button = "left", RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null) { }
        public void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null) { }
    }

    private static (PilotSession session, FakeWindowBackend wins, FakeCaptureBackend cap, FakeUiaBackend uia, FakeInputBackend input, FakeHudBackend hud) CreateHarness()
    {
        var wins = new FakeWindowBackend();
        var cap = new FakeCaptureBackend(wins);
        var uia = new FakeUiaBackend();
        var input = new FakeInputBackend();
        var hud = new FakeHudBackend();

        var winA = wins.AddWindow(0x1001, 101, "AppA", "Project A", new RectBox(0, 0, 800, 600), fg: false);
        var winB = wins.AddWindow(0x2002, 202, "AppB", "Project B", new RectBox(100, 100, 800, 600), fg: true);

        uia.ByWindow[winA.Hwnd] =
        [
            new UiElementInfo { RefId = "e1", Source = "uia", ControlType = "Button", Name = "Save A", BoundsScreen = new RectBox(100, 100, 80, 30), BoundsLocal = new RectBox(100, 100, 80, 30), IsInteractive = true }
        ];
        uia.ByWindow[winB.Hwnd] =
        [
            new UiElementInfo { RefId = "e1", Source = "uia", ControlType = "Button", Name = "Save B", BoundsScreen = new RectBox(200, 200, 80, 30), BoundsLocal = new RectBox(100, 100, 80, 30), IsInteractive = true }
        ];

        var session = new PilotSession(wins, cap, uia, input, hud);
        return (session, wins, cap, uia, input, hud);
    }

    public static async Task RunAllAsync(Action<string, Action> run, Func<string, Func<Task>, Task> runAsync, Action<bool, string> assert)
    {
        await runAsync("BG17: an unrelated foreground transition does not cancel a bound observation or wait", async () =>
        {
            var (s, w, cap, _, input, _) = CreateHarness();
            assert(s.ProtectForeground("0x1001") == null, "Bind.");
            int gaps = 2;
            w.Sample = () => gaps-- > 0 ? new("foreground_unknown", 0, 0, 0, 1) : new(null, 0, 0x3003, 0x3003, 1);
            var snap = await s.SnapshotAsync(new() { IncludeScreenshot = false, IncludeOcr = "never" });
            assert(snap.Success && snap.TargetWindow?.ProcessId == 101 && snap.Elements.Count == 1,
                $"Short transition dropped observation: {snap.ErrorCode}");
            gaps = 1;
            var wait = await s.WaitAsync("Save A", 500);
            assert(wait.Success && wait.Verification?.Status == "verified" && input.Calls.Count == 0 &&
                cap.Calls.Count == 0 && w.Calls.Count == 0, $"Lost wait or took foreground: {wait.ErrorCode}");
        });

        run("BG18: foreground recovery cannot hide takeover, pause, a stale visit or a persistent gap", () =>
        {
            foreach (string fault in new[] { "target_in_use", "target_dialog", "window_identity_changed",
                "observer_unavailable", "paused_by_user", "stopped_by_user", "foreground_changed", "foreground_unknown" })
            {
                var (s, w, _, _, input, hud) = CreateHarness();
                assert(s.ProtectForeground("0x1001") == null, "Bind.");
                int reads = 0;
                w.Sample = () =>
                {
                    if (++reads == 1 || fault == "foreground_unknown")
                        return new("foreground_unknown", 0, 0, 0, 1);
                    if (fault == "foreground_changed") return new(null, 1, 0x3003, 0x3003, 1, fault);
                    if (fault is "paused_by_user" or "stopped_by_user")
                    {
                        hud.GuardProvider = () => new HudStatusResponse { Ok = true, InstanceId = hud.BrokerInstanceId,
                            UserPaused = fault == "paused_by_user", UserStopped = fault == "stopped_by_user" };
                        return new(null, 0, 0x3003, 0x3003, 1);
                    }
                    return new(fault, 0, 0x1001, 0x1001, 1);
                };
                var info = s.GetProtectedWindowInfo(out var error);
                assert(info == null && error == fault && reads is > 1 and < 20 && input.Calls.Count == 0,
                    $"{fault} must block the observation, got {error}, {reads} samples.");
            }
        });

        await runAsync("BG19: a gap immediately after grant requires live authority before the step", async () =>
        {
            foreach (string fault in new[] { "none", "revision", "disconnect", "visit", "dialog" })
            {
                var (s, w, _, _, input, hud) = CreateHarness();
                assert(s.ProtectForeground("0x1001") == null, "Bind.");
                var snap = await s.SnapshotAsync(new() { IncludeScreenshot = false, IncludeOcr = "never" });
                bool gap = false;
                hud.OnRequest = req =>
                {
                    if (req.Type != "check_background" || gap) return;
                    gap = true;
                    int count = 0;
                    w.Sample = () =>
                    {
                        if (++count == 1) return new("foreground_unknown", 0, 0, 0, 1);
                        if (fault == "revision") hud.Revision = 1;
                        if (fault == "disconnect") hud.Disconnected = true;
                        if (fault == "visit") return new(null, 1, 0x3003, 0x3003, 1, "foreground_changed");
                        if (fault == "dialog") return new("target_dialog", 1, 0x3003, 0x3003, 1);
                        return new(null, 0, 0x3003, 0x3003, 1);
                    };
                };
                var batch = await s.ExecuteBatchAsync(
                    [new() { Action = "wait", WaitForText = "Save A", TimeoutMs = 500, DelayAfterMs = 0 }],
                    snapshotId: snap.SnapshotId, snapshotAfter: false);
                string? expected = fault switch { "revision" => "needs_observation", "disconnect" => "broker_unavailable",
                    "visit" => "foreground_changed", "dialog" => "target_dialog", _ => null };
                assert(gap && batch.Success == (fault == "none") && batch.ErrorCode == expected &&
                    batch.CompletedSteps == (fault == "none" ? 1 : 0) && input.Calls.Count == 0,
                    $"{fault}: completed {batch.CompletedSteps}, error {batch.ErrorCode}.");
            }
        });

        run("BG21: a target visit during the recovery HUD check invalidates the sampled foreground", () =>
        {
            var (s, w, _, _, _, hud) = CreateHarness();
            assert(s.ProtectForeground("0x1001") == null, "Bind.");
            var original = hud.GuardProvider;
            int calls = 0;
            hud.GuardProvider = () =>
            {
                if (++calls == 2) w.Sample = () => new(null, 1, 0x3003, 0x3003, 1, "foreground_changed");
                return original();
            };
            int reads = 0;
            w.Sample = () => ++reads == 1 ? new("foreground_unknown", 0, 0, 0, 1) : new(null, 0, 0x3003, 0x3003, 1);
            assert(s.GetProtectedWindowInfo(out var reason) == null && reason == "foreground_changed",
                $"Returned an observation from before the HUD check: {reason}");
        });

        await runAsync("BG22: unresolved foreground invalidates the previous observation even before a grant", async () =>
        {
            var (s, w, _, _, input, hud) = CreateHarness();
            assert(s.ProtectForeground("0x1001") == null, "Bind.");
            var snap = await s.SnapshotAsync(new() { IncludeScreenshot = false, IncludeOcr = "never" });
            bool acquired = false;
            hud.OnRequest = r => acquired |= r.Type == "acquire_background";
            w.Block = "foreground_unknown";
            assert(s.GetProtectedWindowInfo(out var error) == null && error == "foreground_unknown", "Lost foreground.");
            w.Block = null;
            var batch = await s.ExecuteBatchAsync(
                [new() { Action = "wait", WaitForText = "Save A", TimeoutMs = 500, DelayAfterMs = 0 }],
                snapshotId: snap.SnapshotId, snapshotAfter: false);
            assert(!batch.Success && batch.ErrorCode == "needs_observation" && !acquired && input.Calls.Count == 0,
                "A previous observation was accepted after foreground tracking failed.");
        });

        await runAsync("BG15: interrupted UIA observations never publish partial refs or matching wait results", async () =>
        {
            foreach (string reason in new[] { "uia_client_unavailable", "uia_timeout", "target_in_use", "paused_by_user" })
            {
                var (s, w, _, uia, input, h) = CreateHarness();
                assert(s.ProtectForeground("0x1001") == null, "Bind.");
                uia.ByWindow[0x1001] = [new UiElementInfo { RefId = "e1", ControlType = "Edit", Name = "sample", Source = "uia" }];
                uia.Unavailable = reason == "uia_client_unavailable";
                uia.Timeout = reason == "uia_timeout";
                uia.OnObservation = () =>
                {
                    if (reason == "target_in_use") w.Block = reason;
                    if (reason == "paused_by_user") h.GuardProvider = () => new HudStatusResponse
                        { Ok = true, InstanceId = h.BrokerInstanceId, UserPaused = true };
                };
                var wait = await s.WaitAsync("sample", 300);
                assert(!wait.Success && wait.ErrorCode == reason, $"Wait after {reason}: {wait.Success}, {wait.ErrorCode}");
                var snap = await s.SnapshotAsync(new SnapshotOptions { IncludeScreenshot = false, IncludeOcr = "never" });
                assert(!snap.Success && snap.ErrorCode == reason && snap.Elements.Count == 0 && input.Calls.Count == 0,
                    $"No partial observation after {reason}. Received {snap.ErrorCode}.");
            }
        });
        await runAsync("BG05: exact startup binding denies unpinned or foreground routes, including late batch steps", async () =>
        {
            var (s, w, cap, _, input, h) = CreateHarness();
            assert(s.ProtectForeground("AppA") != null, "Do not accept a title or app name.");
            h.Enabled = false;
            assert(s.ProtectForeground("0x1001") != null, "Headless protection must fail closed.");
            h.Enabled = true;
            assert(s.ProtectForeground("0x1001") == null && s.ProtectedWindow == "0x00001001", "Expected bound window.");
            assert(s.ProtectForeground("0x2002") != null, "Cannot rebind.");
            s.DefaultMode = "foreground";
            var snap = await s.SnapshotAsync(new SnapshotOptions { IncludeScreenshot = false, IncludeOcr = "never" });
            assert(s.DefaultMode == "background" && snap.TargetWindow?.ProcessId == 101, "Default to original binding.");
            var blocked = new[]
            {
                s.Click(x: 10, y: 20), s.Click("e1", button: "right", snapshotId: snap.SnapshotId),
                s.Click("e1", mode: "auto", snapshotId: snap.SnapshotId), s.Click("e1", window: "0x2002", snapshotId: snap.SnapshotId),
                s.Click("e1"), s.TypeText("x", "e1", pressEnter: true, snapshotId: snap.SnapshotId),
                s.TypeText("x", mode: "foreground"), s.Scroll(), s.Hotkey("Enter"), s.Drag(0,0,1,1),
                s.WindowControl("focus", "0x1001"), s.WindowControl("launch", target: "test", background: true)
            };
            assert(blocked.All(r => !r.Success && r.Retryable == false), "Raw paths must fail closed.");
            var batch = await s.ExecuteBatchAsync([new() { Action = "click", RefId = "e1" }, new() { Action = "focus" }],
                snapshotId: snap.SnapshotId, focusPolicy: new FocusPolicy { Scope = "batch" });
            assert(!batch.Success && batch.CompletedSteps == 0 && w.Calls.Count == 0 && input.Calls.Count == 0 &&
                cap.Calls.Count == 0, "A prohibited batch must have no side effects.");
        });

        await runAsync("BG06: protected snapshots, OCR and waits never restore or use a desktop frame", async () =>
        {
            var (s, w, cap, _, _, _) = CreateHarness();
            assert(s.ProtectForeground("0x1001") == null, "Bind.");
            foreach (var bad in new SnapshotOptions[] { new() { FullScreen = true }, new() { MonitorIndex = 1 },
                new() { Window = "0x2002" }, new() { Window = "Project" }, new() { CaptureMethod = "bitblt" } })
                assert(!(await s.SnapshotAsync(bad)).Success, "Denied capture selector.");
            w.Windows[0x1001].IsMinimized = true;
            assert(!(await s.SnapshotAsync(new())).Success && w.Calls.Count == 0 && cap.Calls.Count == 0, "No implicit restore.");
            w.Windows[0x1001].IsMinimized = false;
            cap.UnsafeFrame = true;
            var unsafeSnap = await s.SnapshotAsync(new() { IncludeOcr = "never" });
            assert(!unsafeSnap.Success && unsafeSnap.ImageBytes == null && cap.LastWindowOnly == true, "Reject screen pixels from a backend.");
            cap.CaptureFail = true;
            var failed = await s.SnapshotAsync(new() { IncludeOcr = "always" });
            assert(!failed.Success && failed.ImageBytes == null, "Report capture failure.");
            assert(!(await s.WaitAsync(timeoutMs: 100)).Success && cap.LastWindowOnly == true, "Visual waits do not capture the desktop.");
            assert(!cap.Calls.Contains("capture_monitor"), "Monitor path unreachable.");
        });

        await runAsync("BG07: stale target, transient visit, revoked observation and disconnected HUD stop writes", async () =>
        {
            foreach (string test in new[] { "recycle", "closed", "visit", "modal", "pause-resume", "eof" })
            {
                var (s, w, _, _, input, h) = CreateHarness();
                assert(s.ProtectForeground("0x1001") == null, "Bind.");
                var snap = await s.SnapshotAsync(new() { IncludeScreenshot = false, IncludeOcr = "never" });
                switch (test)
                {
                    case "recycle": w.Created++; break;
                    case "closed": w.Windows.Remove(0x1001); break;
                    case "visit": w.Visits++; break;
                    case "modal": w.Block = "target_dialog"; break;
                    case "pause-resume": h.Revision++; break;
                    case "eof": h.Disconnected = true; break;
                }
                var result = s.Click("e1", snapshotId: snap.SnapshotId);
                assert(!result.Success && result.Retryable == false && input.Calls.Count == 0 &&
                    result.ErrorCode is "window_identity_changed" or "window_closed" or "needs_observation" or "target_dialog" or "broker_unavailable",
                    $"Stop before any action for {test}, got {result.ErrorCode}.");
            }
        });

        await runAsync("CLI: cached UIA ref with no runtime identity cannot become a coordinate click", async () =>
        {
            var (s, w, c, u, input, h) = CreateHarness();
            var snap = await s.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
            using var cache = new TestCache();
            s.SaveCliCache(cache.Path);
            var restored = new PilotSession(w, c, u, input, h);
            restored.LoadCliCache(cache.Path);
            var click = restored.Click(refId: "e1", snapshotId: snap.SnapshotId);
            var type = restored.TypeText("test", refId: "e1", snapshotId: snap.SnapshotId);
            var scroll = restored.Scroll(refId: "e1", snapshotId: snap.SnapshotId);
            assert(new[] { click, type, scroll }.All(r => !r.Success && r.ErrorCode == "stale_element") &&
                input.Calls.Count == 0, "Missing CLI identity must fail before dispatch.");
        });

        await runAsync("CLI: expired disk snapshot is unusable even when the HWND and PID still match", async () =>
        {
            var (s, w, c, u, input, h) = CreateHarness();
            var snap = await s.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
            using var cache = new TestCache();
            s.SaveCliCache(cache.Path);
            File.SetLastWriteTimeUtc(cache.Path, DateTime.UtcNow.AddHours(-1));
            var restored = new PilotSession(w, c, u, input, h);
            restored.LoadCliCache(cache.Path);
            var click = restored.Click(refId: "e1", snapshotId: snap.SnapshotId);
            assert(!click.Success && click.ErrorCode == "snapshot_expired" && input.Calls.Count == 0, "Reject stale CLI cache.");
        });

        await runAsync("Offline: Multi-window batch pinned by snapshotId routes click, hotkey, focus, and snapshotAfter strictly to Window A", async () =>
        {
            var (session, wins, cap, _, input, _) = CreateHarness();
            var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
            var snapB = await session.SnapshotAsync(new SnapshotOptions { Window = "AppB", IncludeScreenshot = false, IncludeOcr = "never" });
            assert(snapA.Success && snapB.Success, "Both snapshots must succeed");

            cap.Calls.Clear();
            input.Calls.Clear();
            wins.Calls.Clear();

            var batch = await session.ExecuteBatchAsync(
                [
                    new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 },
                    new BatchStep { Action = "hotkey", Keys = "Ctrl+S", DelayAfterMs = 0 },
                    new BatchStep { Action = "focus", DelayAfterMs = 0 }
                ],
                snapshotId: snapA.SnapshotId,
                snapshotAfter: true,
                finalSnapshotOptions: new SnapshotOptions { IncludeScreenshot = false, IncludeOcr = "never" });

            assert(batch.Success, $"Batch failed: {batch.ErrorCode} {batch.Message}");
            assert(batch.BoundWindowHwndHex == "0x00001001", $"Expected bound window 0x00001001, got {batch.BoundWindowHwndHex}");
            assert(input.Calls.Contains("click:0x00001001:140,115:left"), $"Click must go to A, calls={string.Join(",", input.Calls)}");
            assert(input.Calls.Contains("hotkey:0x00001001:Ctrl+S"), $"Hotkey must go to A (not B!), calls={string.Join(",", input.Calls)}");
            assert(wins.Calls.Contains("focus:0x00001001"), $"Focus must go to A, calls={string.Join(",", wins.Calls)}");
            assert(batch.FinalSnapshot?.TargetWindow?.HwndHex == "0x00001001", $"Final snapshot must recapture A, got {batch.FinalSnapshot?.TargetWindow?.HwndHex}");
        });

        await runAsync("Offline: Conflicting snapshotId + explicit window selector is rejected with target_conflict", async () =>
        {
            var (session, _, _, _, input, _) = CreateHarness();
            var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
            var res = session.Click(refId: "e1", window: "AppB", snapshotId: snapA.SnapshotId);
            assert(!res.Success && res.ErrorCode == "target_conflict", $"Expected target_conflict, got {res.ErrorCode}");
            assert(input.Calls.Count == 0, "Zero input must be sent on target_conflict");
        });

        await runAsync("Offline: Explicit non-existent window returns window_not_found without falling back to monitor or foreground B", async () =>
        {
            var (session, _, cap, _, input, _) = CreateHarness();
            var snap = await session.SnapshotAsync(new SnapshotOptions { Window = "NoSuchWindowXYZ", IncludeScreenshot = true });
            assert(!snap.Success && snap.ErrorCode == "window_not_found", $"Expected snapshot window_not_found, got {snap.ErrorCode}");
            assert(cap.Calls.Count == 0, "Must NEVER capture monitor when explicit window is missing");

            var clickRes = session.Click(x: 50, y: 50, window: "NoSuchWindowXYZ");
            assert(!clickRes.Success && clickRes.ErrorCode == "window_not_found", $"Expected click window_not_found, got {clickRes.ErrorCode}");

            var typeRes = session.TypeText("secret", window: "NoSuchWindowXYZ");
            assert(!typeRes.Success && typeRes.ErrorCode == "window_not_found", $"Expected type window_not_found, got {typeRes.ErrorCode}");
            assert(input.Calls.Count == 0, "Must NEVER send input to foreground B when explicit window is missing");
        });

        await runAsync("Offline: Unified safety guard blocks WindowControl, batch focus, and fails closed when HUD is unavailable or restarted", async () =>
        {
            var (session, wins, _, _, input, hud) = CreateHarness();
            var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });

            // 1. UserStopped blocks click, hotkey, window_control(close), and launch
            hud.GuardProvider = () => new HudStatusResponse { Ok = true, InstanceId = "hud_1", Stopped = true, UserStopped = true };
            var closeRes = session.WindowControl("close", window: "AppA");
            assert(!closeRes.Success && closeRes.ErrorCode == "stopped_by_user", $"Stopped must block close, got {closeRes.ErrorCode}");
            var launchRes = session.WindowControl("launch", target: "notepad.exe");
            assert(!launchRes.Success && launchRes.ErrorCode == "stopped_by_user", $"Stopped must block launch, got {launchRes.ErrorCode}");
            assert(wins.Calls.Count == 0, "No window state call may reach backend when stopped");

            // 2. BackgroundOnlyLock blocks batch focus, window_control(focus), and foreground launch, while allowing background launch
            hud.GuardProvider = () => new HudStatusResponse { Ok = true, InstanceId = "hud_1", BackgroundOnlyLock = true, UserBackgroundOnlyLock = true };
            var batchFocus = await session.ExecuteBatchAsync([new BatchStep { Action = "focus" }], snapshotId: snapA.SnapshotId, snapshotAfter: false);
            assert(!batchFocus.Success && batchFocus.ErrorCode == "background_only_locked", $"Expected background_only_locked on batch focus, got {batchFocus.ErrorCode}");
            var wcFocus = session.WindowControl("focus", window: "AppA");
            assert(!wcFocus.Success && wcFocus.ErrorCode == "background_only_locked", $"Expected background_only_locked on window focus, got {wcFocus.ErrorCode}");
            var fgLaunch = session.WindowControl("launch", target: "notepad.exe", background: false);
            assert(!fgLaunch.Success && fgLaunch.ErrorCode == "background_only_locked", $"Expected background_only_locked on foreground launch, got {fgLaunch.ErrorCode}");
            var bgLaunch = session.WindowControl("launch", target: "notepad.exe", background: true);
            assert(bgLaunch.Success, "Background launch should remain permitted");

            // 3. HUD unreachable / null / Ok=false fails closed on ALL actions (including hotkey & window_control)
            hud.GuardProvider = () => null;
            var hkFail = session.Hotkey("Ctrl+S", window: "AppA");
            assert(!hkFail.Success && hkFail.ErrorCode == "hud_unavailable", $"Expected hud_unavailable on null HUD, got {hkFail.ErrorCode}");
            var wcFail = session.WindowControl("close", window: "AppA");
            assert(!wcFail.Success && wcFail.ErrorCode == "hud_unavailable", $"Expected hud_unavailable on close, got {wcFail.ErrorCode}");

            hud.GuardProvider = () => new HudStatusResponse { Ok = false, InstanceId = "hud_1" };
            var badOk = session.Click(refId: "e1", snapshotId: snapA.SnapshotId);
            assert(!badOk.Success && badOk.ErrorCode == "hud_unavailable", $"Expected hud_unavailable on Ok=false, got {badOk.ErrorCode}");

            // 4. HUD instance restart mid-batch aborts fail-closed
            string currentHudInst = "hud_old";
            hud.GuardProvider = () => new HudStatusResponse { Ok = true, InstanceId = currentHudInst };
            input.OnAction = (_, _) => currentHudInst = "hud_restarted";
            var restartBatch = await session.ExecuteBatchAsync(
                [new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }, new BatchStep { Action = "hotkey", Keys = "Ctrl+S", DelayAfterMs = 0 }],
                snapshotId: snapA.SnapshotId,
                snapshotAfter: false);
            input.OnAction = null;
            assert(!restartBatch.Success && restartBatch.ErrorCode is "hud_restarted" or "broker_restarted", $"Expected hud_restarted/broker_restarted mid-batch, got {restartBatch.ErrorCode}");
            assert(input.Calls.Count == 1, $"Expected only first step before HUD restart, got {input.Calls.Count}");
        });

        await runAsync("Offline: Recycled HWND (PID mismatch) is rejected with window_closed, and L2 expect verifies window title", async () =>
        {
            var (session, wins, _, _, input, _) = CreateHarness();
            var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });

            // L2 expect succeeds when action updates target window title
            input.OnAction = (hwnd, _) =>
            {
                if (wins.Windows.TryGetValue(hwnd, out var w)) w.Title = "Project A - Saved";
            };
            var okRes = session.Click(
                refId: "e1",
                snapshotId: snapA.SnapshotId,
                expect: new ExpectSpec { Kind = "window_title_contains", Text = "Saved", TimeoutMs = 400 });
            assert(okRes.Success && okRes.Verification?.Status == "verified", $"Expected L2 verified, got {okRes.Verification?.Status}");

            // L2 expect fails when title never matches
            var failExp = session.Click(
                refId: "e1",
                snapshotId: snapA.SnapshotId,
                expect: new ExpectSpec { Kind = "window_title_contains", Text = "NeverAppears", TimeoutMs = 150 });
            assert(!failExp.Success && failExp.ErrorCode == "expectation_failed" && failExp.Verification?.Status == "failed",
                $"Expected expectation_failed, got {failExp.ErrorCode} / {failExp.Verification?.Status}");

            // Simulate HWND 0x1001 recycled to a different process PID 999
            wins.Windows[new IntPtr(0x1001)].ProcessId = 999;
            var recycled = session.Click(refId: "e1", snapshotId: snapA.SnapshotId);
            assert(!recycled.Success && recycled.ErrorCode == "window_closed", $"Expected window_closed on PID recycle, got {recycled.ErrorCode}");
        });

        await runAsync("Offline P0: Omitted snapshotId with refId=o1 rejects closed A and recycled HWND+PID with zero dispatch while preserving normal move compensation", async () =>
        {
            // Helper to seed a snapshot on Window A containing OCR element o1
            static async Task<(PilotSession session, FakeWindowBackend wins, FakeCaptureBackend cap, FakeUiaBackend uia, FakeInputBackend input, FakeHudBackend hud, SnapshotResult snapA)> SetupWithO1()
            {
                var (s, w, c, u, i, h) = CreateHarness();
                u.ByWindow[new IntPtr(0x1001)].Add(new UiElementInfo
                {
                    RefId = "o1",
                    Source = "ocr",
                    ControlType = "Text",
                    Name = "Confirm A",
                    BoundsScreen = new RectBox(150, 120, 60, 20),
                    BoundsLocal = new RectBox(150, 120, 60, 20),
                    IsInteractive = true
                });
                var snap = await s.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
                return (s, w, c, u, i, h, snap);
            }

            // 1. Normal window move (same HWND + same PID): click & type with omitted snapshotId compensate deltaX/deltaY cleanly
            {
                var (s, w, _, _, i, _, snapA) = await SetupWithO1();
                assert(snapA.Success && snapA.Elements.Any(e => e.RefId == "o1"), "Snapshot A must contain o1");
                w.Windows[new IntPtr(0x1001)].Bounds = new RectBox(40, 25, 800, 600);
                var movedClick = s.Click(refId: "o1");
                assert(movedClick.Success && i.Calls.Contains("click:0x00001001:220,155:left"),
                    $"Expected moved click at 180+40,130+25=220,155, got ok={movedClick.Success}, calls={string.Join(",", i.Calls)}");
                var movedType = s.TypeText("ok", refId: "o1");
                assert(movedType.Success && i.Calls.Contains("type:0x00001001:ok"),
                    $"Expected moved type to succeed on A, got ok={movedType.Success}");
            }

            // 2. Window A closed -> B becomes foreground -> omit snapshotId & pass refId=o1 -> MUST reject with window_closed, ZERO dispatches!
            {
                var (s, w, _, _, i, _, _) = await SetupWithO1();
                w.Windows.Remove(new IntPtr(0x1001));
                w.SetForeground(new IntPtr(0x2002));
                i.Calls.Clear();

                var cRes = s.Click(refId: "o1");
                var tRes = s.TypeText("secret", refId: "o1");
                var bRes = await s.ExecuteBatchAsync([new BatchStep { Action = "click", RefId = "o1", DelayAfterMs = 0 }], snapshotAfter: false);
                assert(!cRes.Success && cRes.ErrorCode == "window_closed", $"Closed A click(refId=o1) must fail window_closed, got {cRes.Success}/{cRes.ErrorCode}");
                assert(!tRes.Success && tRes.ErrorCode == "window_closed", $"Closed A type(refId=o1) must fail window_closed, got {tRes.Success}/{tRes.ErrorCode}");
                assert(!bRes.Success && bRes.ErrorCode == "window_closed", $"Closed A batch(refId=o1) must fail window_closed, got {bRes.Success}/{bRes.ErrorCode}");
                assert(i.Calls.Count == 0, $"Zero dispatches allowed when A closed, got {string.Join(",", i.Calls)}");
            }

            // 3. Same HWND 0x1001 recycled with new PID 999 -> omit snapshotId & pass refId=o1 (and explicit window 0x1001!) -> ZERO dispatches!
            {
                var (s, w, _, _, i, _, _) = await SetupWithO1();
                w.Windows[new IntPtr(0x1001)].ProcessId = 999;
                w.SetForeground(new IntPtr(0x1001));
                i.Calls.Clear();

                var cRes = s.Click(refId: "o1");
                var tRes = s.TypeText("secret", refId: "o1");
                var explicitRecycled = s.Click(refId: "o1", window: "0x00001001");
                assert(!cRes.Success && cRes.ErrorCode == "window_closed", $"Recycled PID click(refId=o1) must fail window_closed, got {cRes.Success}/{cRes.ErrorCode}");
                assert(!tRes.Success && tRes.ErrorCode == "window_closed", $"Recycled PID type(refId=o1) must fail window_closed, got {tRes.Success}/{tRes.ErrorCode}");
                assert(!explicitRecycled.Success && explicitRecycled.ErrorCode == "ref_not_found", $"Explicit recycled HWND must NOT reuse old ctx, got {explicitRecycled.Success}/{explicitRecycled.ErrorCode}");
                assert(i.Calls.Count == 0, $"Zero dispatches allowed on recycled PID, got {string.Join(",", i.Calls)}");
            }

            // 4. CLI cache round-trip: SaveCliCache -> fresh PilotSession.LoadCliCache -> close A -> B foreground -> click/type(refId=o1) -> ZERO dispatches!
            {
                var (s1, w, c, u, _, h, _) = await SetupWithO1();
                using var cache = new TestCache();
                s1.SaveCliCache(cache.Path);
                w.Windows.Remove(new IntPtr(0x1001));
                w.SetForeground(new IntPtr(0x2002));
                var freshInput = new FakeInputBackend();
                var s2 = new PilotSession(w, c, u, freshInput, h);
                s2.LoadCliCache(cache.Path);

                var cliClick = s2.Click(refId: "o1");
                var cliType = s2.TypeText("cli_secret", refId: "o1");
                assert(!cliClick.Success && cliClick.ErrorCode == "window_closed", $"CLI cache closed A click must fail window_closed, got {cliClick.Success}/{cliClick.ErrorCode}");
                assert(!cliType.Success && cliType.ErrorCode == "window_closed", $"CLI cache closed A type must fail window_closed, got {cliType.Success}/{cliType.ErrorCode}");
                assert(freshInput.Calls.Count == 0, $"CLI cache closed A must dispatch 0 actions, got {string.Join(",", freshInput.Calls)}");
            }
        });

        run("Strict HUD pipe parser rejects EOF, empty lines, empty JSON, and Ok=false", () =>
        {
            assert(HudClient.ParseStrictHudResponse(null) == null, "EOF null must fail-closed");
            assert(HudClient.ParseStrictHudResponse("") == null, "Empty line must fail-closed");
            assert(HudClient.ParseStrictHudResponse("   ") == null, "Whitespace must fail-closed");
            assert(HudClient.ParseStrictHudResponse("{}") == null, "Empty JSON object must fail-closed (Ok defaults false)");
            assert(HudClient.ParseStrictHudResponse("{\"ok\":true}") == null, "Missing instanceId must fail-closed");
            assert(HudClient.ParseStrictHudResponse("{\"ok\":false,\"instanceId\":\"x\"}") == null, "Ok=false must fail-closed");
            var valid = HudClient.ParseStrictHudResponse("{\"ok\":true,\"instanceId\":\"hud_abc\",\"userStopped\":true}");
            assert(valid != null && valid.Ok && valid.InstanceId == "hud_abc" && valid.UserStopped, "Valid HUD response must parse");
        });

        run("SendInput evaluator distinguishes input_injection_failed, suspected UIPI, and input_partial", () =>
        {
            var ok = InputEngine.EvaluateSendInputResult(4, 4, false);
            assert(ok.ok, "Full count must succeed");

            var failPlain = InputEngine.EvaluateSendInputResult(0, 2, false);
            assert(!failPlain.ok && failPlain.errorCode == "input_injection_failed" && failPlain.suspectedCause == null, "Zero without integrity gap -> input_injection_failed");

            var failUipi = InputEngine.EvaluateSendInputResult(0, 2, true);
            assert(!failUipi.ok && failUipi.errorCode == "input_injection_failed" && failUipi.suspectedCause == "uipi", "Zero with higher target integrity -> suspectedCause uipi");

            var partial = InputEngine.EvaluateSendInputResult(1, 4, false);
            assert(!partial.ok && partial.errorCode == "input_partial", "Partial delivery -> input_partial");
        });

        await runAsync("M04: Ordinary MCP & API batch pre-validates all steps (including later invalid/missing-kind expect) with zero side effects", async () =>
        {
            var (session, wins, _, _, input, hud) = CreateHarness();
            var mcp = new McpServer(session);
            var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
            assert(snapA.Success, "Snapshot A must succeed");

            string[] badExpectPayloads =
            [
                // Later step missing kind after earlier type+pressEnter
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","pressEnter":true,"delayAfterMs":0},{"action":"click","refId":"e1","expect":{"text":"Saved"},"delayAfterMs":0}]}""",
                // Later step empty expect {}
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","pressEnter":true,"delayAfterMs":0},{"action":"click","refId":"e1","expect":{},"delayAfterMs":0}]}""",
                // Later step unsupported expect kind
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","pressEnter":true,"delayAfterMs":0},{"action":"click","refId":"e1","expect":{"kind":"bogus_kind","text":"Saved"},"delayAfterMs":0}]}""",
                // Later step wrong-type timeoutMs
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"type","text":"draft","pressEnter":true,"delayAfterMs":0},{"action":"click","refId":"e1","expect":{"kind":"window_title_contains","text":"Saved","timeoutMs":"120"},"delayAfterMs":0}]}""",
                // Unsupported expect on hotkey step (must not silently drop expect and send Enter)
                $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"hotkey","keys":"Enter","expect":{"kind":"window_title_contains","text":"Saved"},"delayAfterMs":0}]}"""
            ];

            foreach (string argsJson in badExpectPayloads)
            {
                input.Calls.Clear();
                wins.Calls.Clear();
                int leasesBefore = hud.LeaseAcquireCount;
                var (isError, payload, rawText) = await CallMcpAsync(mcp, "winpilot_batch", argsJson);
                assert(isError && !payload.GetProperty("success").GetBoolean() &&
                    payload.GetProperty("errorCode").GetString() == "invalid_argument" &&
                    payload.GetProperty("completedSteps").GetInt32() == 0,
                    $"M04 MCP batch must fail invalid_argument with 0 completedSteps, got {rawText}");
                assert(input.Calls.Count == 0 && wins.Calls.Count == 0 && hud.LeaseAcquireCount == leasesBefore,
                    $"M04 MCP batch must have zero side effects before preflight failure, input={input.Calls.Count}, wins={wins.Calls.Count}, leases={hud.LeaseAcquireCount - leasesBefore}");
            }

            // Public API parity: later step with missing Kind blocks entire batch before step 0
            input.Calls.Clear();
            wins.Calls.Clear();
            int apiLeasesBefore = hud.LeaseAcquireCount;
            var apiBatch = await session.ExecuteBatchAsync(
                [
                    new BatchStep { Action = "type", Text = "draft", PressEnter = true, DelayAfterMs = 0 },
                    new BatchStep { Action = "click", RefId = "e1", Expect = new ExpectSpec { Text = "Saved" }, DelayAfterMs = 0 }
                ],
                snapshotId: snapA.SnapshotId,
                snapshotAfter: false,
                focusPolicy: new FocusPolicy { Scope = "batch" });
            assert(!apiBatch.Success && apiBatch.ErrorCode == "invalid_argument" && apiBatch.CompletedSteps == 0 &&
                input.Calls.Count == 0 && wins.Calls.Count == 0 && hud.LeaseAcquireCount == apiLeasesBefore,
                $"M04 API batch must fail invalid_argument with zero side effects, got {apiBatch.ErrorCode}/{apiBatch.CompletedSteps}");
        });

        await runAsync("M03: Single-step expect rejects wrong types (e.g. timeoutMs='120') without downgrading while preserving valid numeric timeouts & assertions", async () =>
        {
            var (session, wins, _, _, input, _) = CreateHarness();
            var mcp = new McpServer(session);
            var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
            assert(snapA.Success, "Snapshot A must succeed");

            // Wrong-type timeoutMs="120" on click & type (with pressEnter=true) MUST reject with invalid_argument and zero dispatch
            var (cErr, cPayload, cText) = await CallMcpAsync(mcp, "winpilot_click",
                $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":{"kind":"window_title_contains","text":"Saved","timeoutMs":"120"}}""");
            assert(cErr && !cPayload.GetProperty("success").GetBoolean() && cPayload.GetProperty("errorCode").GetString() == "invalid_argument" && input.Calls.Count == 0,
                $"M03 click string timeoutMs must fail invalid_argument without dispatch, got {cText}");

            var (tErr, tPayload, tText) = await CallMcpAsync(mcp, "winpilot_type",
                $$$"""{"text":"hello","refId":"e1","pressEnter":true,"snapshotId":"{{{snapA.SnapshotId}}}","expect":{"kind":"window_title_contains","text":"Saved","timeoutMs":"120"}}""");
            assert(tErr && !tPayload.GetProperty("success").GetBoolean() && tPayload.GetProperty("errorCode").GetString() == "invalid_argument" && input.Calls.Count == 0,
                $"M03 type string timeoutMs must fail invalid_argument without sending Enter, got {tText}");

            // Non-object expect, missing kind, non-positive timeoutMs -> invalid_argument, zero dispatch
            foreach (string badClick in new[]
            {
                $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":"window_title_contains"}""",
                $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":{"text":"Saved"}}""",
                $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":{"kind":"window_title_contains","text":"Saved","timeoutMs":0}}"""
            })
            {
                var (err, p, txt) = await CallMcpAsync(mcp, "winpilot_click", badClick);
                assert(err && p.GetProperty("errorCode").GetString() == "invalid_argument" && input.Calls.Count == 0,
                    $"M03 invalid expect must fail invalid_argument with zero dispatch, got {txt}");
            }

            // Public API rejects invalid ExpectSpec before dispatch
            var apiBad = session.Click(refId: "e1", snapshotId: snapA.SnapshotId, expect: new ExpectSpec { Kind = "", Text = "Saved" });
            assert(!apiBad.Success && apiBad.ErrorCode == "invalid_argument" && input.Calls.Count == 0,
                $"M03 API missing kind must fail invalid_argument, got {apiBad.ErrorCode}");

            // Valid numeric timeoutMs=120 and supported assertions remain fully functional
            input.OnAction = (hwnd, _) =>
            {
                if (wins.Windows.TryGetValue(hwnd, out var w)) w.Title = "Project A - Saved";
                wins.SetForeground(hwnd);
            };
            var (okTitleErr, okTitle, okTitleTxt) = await CallMcpAsync(mcp, "winpilot_click",
                $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":{"kind":"window_title_contains","text":"Saved","timeoutMs":120}}""");
            assert(!okTitleErr && okTitle.GetProperty("success").GetBoolean() &&
                okTitle.GetProperty("verification").GetProperty("status").GetString() == "verified",
                $"M03 valid numeric timeoutMs=120 window_title_contains must succeed, got {okTitleTxt}");

            var (okFocusErr, okFocus, okFocusTxt) = await CallMcpAsync(mcp, "winpilot_click",
                $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":{"kind":"focus_gained","timeoutMs":120}}""");
            assert(!okFocusErr && okFocus.GetProperty("success").GetBoolean() &&
                okFocus.GetProperty("verification").GetProperty("status").GetString() == "verified",
                $"M03 valid focus_gained expect must succeed, got {okFocusTxt}");

            var (okTextErr, okText, okTextTxt) = await CallMcpAsync(mcp, "winpilot_click",
                $$$"""{"refId":"e1","snapshotId":"{{{snapA.SnapshotId}}}","expect":{"kind":"text_appears","text":"Save A","timeoutMs":120}}""");
            assert(!okTextErr && okText.GetProperty("success").GetBoolean() &&
                okText.GetProperty("verification").GetProperty("status").GetString() == "verified",
                $"M03 valid text_appears expect must succeed, got {okTextTxt}");
        });

        await runAsync("M05: Empty steps with focusPolicy.scope='batch' makes zero focus and zero lease calls", async () =>
        {
            var (session, wins, _, _, input, hud) = CreateHarness();
            var mcp = new McpServer(session);

            // Public API: AppB is foreground, target is AppA
            var apiEmpty = await session.ExecuteBatchAsync(
                [],
                window: "AppA",
                snapshotAfter: false,
                focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 2000 });
            assert(apiEmpty.Success && apiEmpty.CompletedSteps == 0 && apiEmpty.TotalSteps == 0 &&
                wins.Calls.Count == 0 && hud.LeaseAcquireCount == 0 && input.Calls.Count == 0 &&
                wins.ForegroundHwnd == new IntPtr(0x2002),
                $"M05 API empty batch must make 0 focus/lease calls, wins={wins.Calls.Count}, leases={hud.LeaseAcquireCount}");

            // MCP winpilot_batch with snapshotAfter=false and snapshotAfter=true
            var (err1, p1, txt1) = await CallMcpAsync(mcp, "winpilot_batch",
                """{"steps":[],"window":"AppA","snapshotAfter":false,"focusPolicy":{"scope":"batch","restore":"if_safe"}}""");
            assert(!err1 && p1.GetProperty("success").GetBoolean() && p1.GetProperty("completedSteps").GetInt32() == 0 &&
                wins.Calls.Count == 0 && hud.LeaseAcquireCount == 0,
                $"M05 MCP empty batch (snapshotAfter=false) must make 0 focus/lease calls, got {txt1}");

            var (err2, p2, txt2) = await CallMcpAsync(mcp, "winpilot_batch",
                """{"steps":[],"window":"AppA","snapshotAfter":true,"focusPolicy":{"scope":"batch"}}""");
            assert(!err2 && p2.GetProperty("success").GetBoolean() && p2.GetProperty("completedSteps").GetInt32() == 0 &&
                wins.Calls.Count == 0 && hud.LeaseAcquireCount == 0 && wins.ForegroundHwnd == new IntPtr(0x2002),
                $"M05 MCP empty batch (snapshotAfter=true) must make 0 focus/lease calls, got {txt2}");
        });

        await runAsync("M01: Last step closing Window A propagates final snapshot window_not_found to MCP text and isError while preserving completedSteps and no-replay signal", async () =>
        {
            // 1. Public API check
            {
                var (session, wins, _, _, input, _) = CreateHarness();
                var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
                input.OnAction = (hwnd, _) => wins.Windows.Remove(hwnd);

                var batch = await session.ExecuteBatchAsync(
                    [new BatchStep { Action = "click", RefId = "e1", DelayAfterMs = 0 }],
                    snapshotId: snapA.SnapshotId,
                    snapshotAfter: true,
                    finalSnapshotOptions: new SnapshotOptions { IncludeScreenshot = false, IncludeOcr = "never" });

                assert(!batch.Success && batch.ErrorCode == "window_not_found" &&
                    batch.CompletedSteps == 1 && batch.TotalSteps == 1 &&
                    batch.MayHaveApplied == true && batch.Retryable == false &&
                    batch.StepResults.Count == 1 && batch.StepResults[0].Success &&
                    batch.FinalSnapshot is { Success: false, ErrorCode: "window_not_found" },
                    $"M01 API must fail window_not_found while preserving completedSteps=1 & no-replay, got ok={batch.Success}, code={batch.ErrorCode}, done={batch.CompletedSteps}, mayApply={batch.MayHaveApplied}");
            }

            // 2. Real MCP winpilot_batch check
            {
                var (session, wins, _, _, input, _) = CreateHarness();
                var mcp = new McpServer(session);
                var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
                input.OnAction = (hwnd, _) => wins.Windows.Remove(hwnd);

                var (isError, payload, rawText) = await CallMcpAsync(mcp, "winpilot_batch",
                    $$$"""{"snapshotId":"{{{snapA.SnapshotId}}}","snapshotAfter":true,"steps":[{"action":"click","refId":"e1","delayAfterMs":0}]}""");

                assert(isError, $"M01 MCP isError must be true, got {rawText}");
                assert(!payload.GetProperty("success").GetBoolean(), "M01 MCP success must be false");
                assert(payload.GetProperty("errorCode").GetString() == "window_not_found", $"M01 MCP errorCode must be window_not_found, got {rawText}");
                assert(payload.GetProperty("completedSteps").GetInt32() == 1 && payload.GetProperty("totalSteps").GetInt32() == 1,
                    $"M01 MCP must preserve completedSteps=1/1, got {rawText}");
                assert(payload.GetProperty("mayHaveApplied").GetBoolean() && !payload.GetProperty("retryable").GetBoolean(),
                    $"M01 MCP must mark mayHaveApplied=true and retryable=false, got {rawText}");
                assert(payload.GetProperty("steps")[0].GetProperty("success").GetBoolean(),
                    $"M01 MCP must keep delivered step success=true, got {rawText}");
                assert(!payload.GetProperty("finalSnapshot").GetProperty("success").GetBoolean() &&
                    payload.GetProperty("finalSnapshot").GetProperty("errorCode").GetString() == "window_not_found",
                    $"M01 MCP must expose finalSnapshot window_not_found error, got {rawText}");
                string msg = payload.GetProperty("message").GetString() ?? "";
                assert(msg.Contains("Do not replay", StringComparison.OrdinalIgnoreCase) && msg.Contains("snapshot", StringComparison.OrdinalIgnoreCase),
                    $"M01 MCP message must distinguish delivered steps vs snapshot error and forbid replay, got '{msg}'");
            }
        });

        await runAsync("M06 & R08: Ordinary drag rejects refs, missing coords, and alias conflicts; aligns fromX/fromY with batch x/y; preserves explicit 0; protected mode blocks drag", async () =>
        {
            var (session, wins, _, _, input, hud) = CreateHarness();
            var mcp = new McpServer(session);

            // 1. Single-step MCP winpilot_drag rejections (missing coords, refs, conflicting x/y)
            string[] badDrags =
            [
                """{}""",
                """{"fromX":10,"fromY":20,"toX":30}""",
                """{"refId":"e1","toRefId":"e2"}""",
                """{"fromX":0,"fromY":0,"toX":10,"toY":10,"refId":"e1"}""",
                """{"fromX":0,"fromY":0,"x":5,"y":5,"toX":10,"toY":10}""",
                """{"x":0,"y":0,"toX":10,"toY":10}"""
            ];
            foreach (string badJson in badDrags)
            {
                input.Calls.Clear();
                input.DragCalls.Clear();
                var (err, p, txt) = await CallMcpAsync(mcp, "winpilot_drag", badJson);
                assert(err && p.GetProperty("errorCode").GetString() == "invalid_argument" && input.DragCalls.Count == 0,
                    $"M06/R08 winpilot_drag must reject {badJson}, got {txt}");
            }

            // 2. Single-step MCP winpilot_drag preserves legal explicit 0 in screen space
            input.DragCalls.Clear();
            var (okDragErr, okDrag, okDragTxt) = await CallMcpAsync(mcp, "winpilot_drag",
                """{"fromX":0,"fromY":0,"toX":100,"toY":0,"coordSpace":"screen"}""");
            assert(!okDragErr && okDrag.GetProperty("success").GetBoolean() &&
                input.DragCalls.Count == 1 && input.DragCalls[0] is { FromX: 0, FromY: 0, ToX: 100, ToY: 0 },
                $"M06/R08 winpilot_drag explicit 0 must succeed with (0,0)->(100,0), got {okDragTxt}");

            // 3. Batch MCP drag rejections (later step invalid blocks earlier step 0 with zero side effects!)
            string[] badBatchDrags =
            [
                """{"snapshotAfter":false,"steps":[{"action":"hotkey","keys":"Enter","delayAfterMs":0},{"action":"drag","refId":"e1","toRefId":"e2"}]}""",
                """{"snapshotAfter":false,"steps":[{"action":"hotkey","keys":"Enter","delayAfterMs":0},{"action":"drag","x":10,"y":20}]}""",
                """{"snapshotAfter":false,"steps":[{"action":"hotkey","keys":"Enter","delayAfterMs":0},{"action":"drag","fromX":10,"fromY":20,"x":30,"y":40,"toX":50,"toY":60}]}""",
                """{"snapshotAfter":false,"steps":[{"action":"hotkey","keys":"Enter","delayAfterMs":0},{"action":"drag","fromX":10,"y":20,"toX":50,"toY":60}]}"""
            ];
            foreach (string badBatchJson in badBatchDrags)
            {
                input.Calls.Clear();
                input.DragCalls.Clear();
                wins.Calls.Clear();
                int leasesBefore = hud.LeaseAcquireCount;
                var (err, p, txt) = await CallMcpAsync(mcp, "winpilot_batch", badBatchJson);
                assert(err && p.GetProperty("errorCode").GetString() == "invalid_argument" &&
                    p.GetProperty("completedSteps").GetInt32() == 0 &&
                    input.Calls.Count == 0 && input.DragCalls.Count == 0 && hud.LeaseAcquireCount == leasesBefore,
                    $"M06/R08 batch drag must reject entire batch with zero side effects, got {txt}");
            }

            // 4. Batch MCP drag accepts aligned fromX/fromY/toX/toY AND batch x/y/toX/toY with explicit 0
            input.DragCalls.Clear();
            var (bFromErr, bFrom, bFromTxt) = await CallMcpAsync(mcp, "winpilot_batch",
                """{"snapshotAfter":false,"steps":[{"action":"drag","fromX":0,"fromY":0,"toX":80,"toY":0,"coordSpace":"screen","delayAfterMs":0}]}""");
            assert(!bFromErr && bFrom.GetProperty("success").GetBoolean() &&
                input.DragCalls.Count == 1 && input.DragCalls[0] is { FromX: 0, FromY: 0, ToX: 80, ToY: 0 },
                $"M06/R08 batch drag fromX/fromY with explicit 0 must succeed, got {bFromTxt}");

            input.DragCalls.Clear();
            var (bXyErr, bXy, bXyTxt) = await CallMcpAsync(mcp, "winpilot_batch",
                """{"snapshotAfter":false,"steps":[{"action":"drag","x":0,"y":0,"toX":0,"toY":60,"coordSpace":"screen","delayAfterMs":0}]}""");
            assert(!bXyErr && bXy.GetProperty("success").GetBoolean() &&
                input.DragCalls.Count == 1 && input.DragCalls[0] is { FromX: 0, FromY: 0, ToX: 0, ToY: 60 },
                $"M06/R08 batch drag x/y with explicit 0 must succeed, got {bXyTxt}");

            // 5. Public API batch drag parity (valid aligned + rejected conflict/ref)
            input.DragCalls.Clear();
            var apiDragOk = await session.ExecuteBatchAsync(
                [new BatchStep { Action = "drag", FromX = 0, FromY = 0, ToX = 40, ToY = 0, CoordSpace = "screen", DelayAfterMs = 0 }],
                snapshotAfter: false);
            assert(apiDragOk.Success && input.DragCalls.Count == 1 && input.DragCalls[0] is { FromX: 0, FromY: 0, ToX: 40, ToY: 0 },
                $"M06/R08 API batch drag must succeed with explicit 0, got {apiDragOk.ErrorCode}");

            input.DragCalls.Clear();
            var apiDragConflict = await session.ExecuteBatchAsync(
                [new BatchStep { Action = "drag", FromX = 0, FromY = 0, X = 5, Y = 5, ToX = 40, ToY = 40, CoordSpace = "screen" }],
                snapshotAfter: false);
            assert(!apiDragConflict.Success && apiDragConflict.ErrorCode == "invalid_argument" && input.DragCalls.Count == 0,
                $"M06/R08 API batch drag conflict must fail invalid_argument, got {apiDragConflict.ErrorCode}");

            // 6. Protected mode continues to forbid drag (both MCP and public API)
            var (ps, _, _, _, pInput, _) = CreateHarness();
            assert(ps.ProtectForeground("0x1001") == null, "Bind protected window");
            var pMcp = new McpServer(ps);
            var (pDragErr, pDrag, pDragTxt) = await CallMcpAsync(pMcp, "winpilot_drag",
                """{"fromX":0,"fromY":0,"toX":10,"toY":10,"coordSpace":"screen"}""");
            assert(pDragErr && pDrag.GetProperty("errorCode").GetString() == "protected_background" && pInput.Calls.Count == 0,
                $"Protected MCP winpilot_drag must remain blocked, got {pDragTxt}");

            var (pBatchErr, pBatch, pBatchTxt) = await CallMcpAsync(pMcp, "winpilot_batch",
                """{"snapshotId":"snap_1","steps":[{"action":"drag","x":0,"y":0,"toX":10,"toY":10}]}""");
            assert(pBatchErr && pBatch.GetProperty("errorCode").GetString() == "protected_background" && pInput.Calls.Count == 0,
                $"Protected MCP batch drag must remain blocked, got {pBatchTxt}");

            var pApiDrag = ps.Drag(0, 0, 10, 10, coordSpace: "screen");
            assert(!pApiDrag.Success && pApiDrag.ErrorCode == "protected_background" && pInput.Calls.Count == 0,
                $"Protected API Drag must remain blocked, got {pApiDrag.ErrorCode}");
        });

        await runAsync("M09: Explicit coordSpace='snapshot' without a snapshot is rejected instead of falling back to screen; legal screen/window/default usages remain compatible", async () =>
        {
            var (session, wins, _, _, input, hud) = CreateHarness();
            var mcp = new McpServer(session);

            // 1. No snapshot yet: explicit coordSpace="snapshot" click(20,10) MUST be rejected via MCP and public API
            var (snapClickErr, snapClick, snapClickTxt) = await CallMcpAsync(mcp, "winpilot_click",
                """{"x":20,"y":10,"coordSpace":"snapshot"}""");
            assert(snapClickErr && !snapClick.GetProperty("success").GetBoolean() &&
                snapClick.GetProperty("errorCode").GetString() == "snapshot_required" && input.Calls.Count == 0,
                $"M09 MCP explicit snapshot click without snapshot must fail snapshot_required, got {snapClickTxt}");

            var apiSnapClick = session.Click(x: 20, y: 10, coordSpace: "snapshot");
            assert(!apiSnapClick.Success && apiSnapClick.ErrorCode == "snapshot_required" && input.Calls.Count == 0,
                $"M09 API explicit snapshot click without snapshot must fail snapshot_required, got {apiSnapClick.ErrorCode}");

            // Explicit coordSpace="snapshot" drag without snapshot also rejected
            var (snapDragErr, snapDrag, snapDragTxt) = await CallMcpAsync(mcp, "winpilot_drag",
                """{"fromX":0,"fromY":0,"toX":20,"toY":10,"coordSpace":"snapshot"}""");
            assert(snapDragErr && snapDrag.GetProperty("errorCode").GetString() == "snapshot_required" && input.Calls.Count == 0,
                $"M09 MCP explicit snapshot drag without snapshot must fail snapshot_required, got {snapDragTxt}");

            // Batch with step 1 explicit coordSpace="snapshot" and no snapshot blocks entire batch BEFORE step 0!
            wins.Calls.Clear();
            int leasesBefore = hud.LeaseAcquireCount;
            var (snapBatchErr, snapBatch, snapBatchTxt) = await CallMcpAsync(mcp, "winpilot_batch",
                """{"snapshotAfter":false,"focusPolicy":{"scope":"batch"},"steps":[{"action":"hotkey","keys":"Enter","delayAfterMs":0},{"action":"click","x":20,"y":10,"coordSpace":"snapshot","delayAfterMs":0}]}""");
            assert(snapBatchErr && snapBatch.GetProperty("errorCode").GetString() == "snapshot_required" &&
                snapBatch.GetProperty("completedSteps").GetInt32() == 0 &&
                input.Calls.Count == 0 && wins.Calls.Count == 0 && hud.LeaseAcquireCount == leasesBefore,
                $"M09 batch missing snapshot frame must block entire batch with zero side effects, got {snapBatchTxt}");

            // 2. Legal coordSpace="screen" (including explicit 0,0) works with no snapshot
            input.Calls.Clear();
            var (scrErr, scr, scrTxt) = await CallMcpAsync(mcp, "winpilot_click",
                """{"x":0,"y":0,"coordSpace":"screen"}""");
            assert(!scrErr && scr.GetProperty("success").GetBoolean() && input.Calls.Contains("click:0x00002002:0,0:left"),
                $"M09 screen (0,0) click must succeed, got {scrTxt}, calls={string.Join(",", input.Calls)}");

            // 3. Legal coordSpace="window" works with no snapshot (Window B bounds start at 100,100)
            input.Calls.Clear();
            var (winErr, winRes, winTxt) = await CallMcpAsync(mcp, "winpilot_click",
                """{"x":20,"y":10,"coordSpace":"window","window":"AppB"}""");
            assert(!winErr && winRes.GetProperty("success").GetBoolean() && input.Calls.Contains("click:0x00002002:120,110:left"),
                $"M09 window-relative (20,10) on AppB(100,100) must map to 120,110, got {winTxt}, calls={string.Join(",", input.Calls)}");

            // 4. Historical default usage (omitted coordSpace, no snapshot) remains compatible
            input.Calls.Clear();
            var defApi = session.Click(x: 20, y: 10);
            assert(defApi.Success && input.Calls.Contains("click:0x00002002:20,10:left"),
                $"M09 historical default click(20,10) must remain compatible, got ok={defApi.Success}, calls={string.Join(",", input.Calls)}");

            input.Calls.Clear();
            var (defMcpErr, defMcp, defMcpTxt) = await CallMcpAsync(mcp, "winpilot_click", """{"x":20,"y":10}""");
            assert(!defMcpErr && defMcp.GetProperty("success").GetBoolean() && input.Calls.Contains("click:0x00002002:20,10:left"),
                $"M09 MCP omitted coordSpace click(20,10) must remain compatible, got {defMcpTxt}");

            // 5. After taking snapA (AppA), explicit coordSpace="snapshot" succeeds on AppA, while targeting AppB (no snapshot for B) is still rejected
            var snapA = await session.SnapshotAsync(new SnapshotOptions { Window = "AppA", IncludeScreenshot = false, IncludeOcr = "never" });
            input.Calls.Clear();
            var (crossErr, crossRes, crossTxt) = await CallMcpAsync(mcp, "winpilot_click",
                """{"x":20,"y":10,"coordSpace":"snapshot","window":"AppB"}""");
            assert(crossErr && crossRes.GetProperty("errorCode").GetString() == "snapshot_required" && input.Calls.Count == 0,
                $"M09 explicit snapshot click on AppB with only snapA must fail snapshot_required, got {crossTxt}");

            var (validSnapErr, validSnap, validSnapTxt) = await CallMcpAsync(mcp, "winpilot_click",
                $$$"""{"x":20,"y":10,"coordSpace":"snapshot","snapshotId":"{{{snapA.SnapshotId}}}"}""");
            assert(!validSnapErr && validSnap.GetProperty("success").GetBoolean() && input.Calls.Contains("click:0x00001001:20,10:left"),
                $"M09 explicit snapshot click with matching snapA must succeed, got {validSnapTxt}");
        });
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
}
