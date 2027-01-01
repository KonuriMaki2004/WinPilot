using System.IO;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Ipc;
using WinPilot.Core.Models;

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
    }
}
