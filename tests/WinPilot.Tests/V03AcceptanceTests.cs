using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Ipc;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Tests;

/// <summary>
/// Full v0.3.0 Fault-Injection Acceptance Suite covering all 16 Codex-aligned scenarios:
/// A01-A06 (TypeText recovery, exact diff, safe multiline, move->click interrupt, Unicode chunk interrupt, owner-chain focus),
/// B01-B04 (CaptureSessionPool race-free teardown, resize generation isolation, HWND reuse isolation, after_action freshness),
/// C01-C06 (Orphan lease revocation on Pipe EOF / process exit, expired suspended token rejection, dual-agent lease contention,
///          broker restart invalidation, user emergency-stop immutability, strict whitelist audit redaction),
/// plus FocusPolicy conditional restore and dual-theme cursor resolution.
/// </summary>
internal static class V03AcceptanceTests
{
    private sealed class MockCaptureProducer : ICaptureProducer
    {
        private readonly object _lock = new();
        private readonly Queue<(byte tagByte, int w, int h, long qpc)> _frames = new();
        private int _width;
        private int _height;
        private int _pendingResizeW;
        private int _pendingResizeH;
        private bool _hasResize;
        public bool Disposed { get; private set; }
        public int RecreateCount { get; private set; }

        public MockCaptureProducer(int w, int h)
        {
            _width = w;
            _height = h;
        }

        public int Width => _width;
        public int Height => _height;
        public event Action? FrameArrived;
        public event Action? SourceClosed;

        public void Start() { }

        public void PushFrame(byte tagByte, int w, int h, long? qpcTicks = null)
        {
            lock (_lock)
            {
                if (Disposed) return;
                _frames.Enqueue((tagByte, w, h, qpcTicks ?? Stopwatch.GetTimestamp()));
            }
            FrameArrived?.Invoke();
        }

        public void TriggerResize(int newW, int newH)
        {
            lock (_lock)
            {
                if (Disposed) return;
                _pendingResizeW = newW;
                _pendingResizeH = newH;
                _hasResize = true;
            }
            FrameArrived?.Invoke();
        }

        public void TriggerClosed() => SourceClosed?.Invoke();

        public bool TryAcquireNextFrame(out CaptureFrame? frame, out long capturedQpcTicks, out bool resized, out int newWidth, out int newHeight, out double gpuCopyMs)
        {
            frame = null;
            capturedQpcTicks = Stopwatch.GetTimestamp();
            resized = false;
            newWidth = _width;
            newHeight = _height;
            gpuCopyMs = 0.4;

            lock (_lock)
            {
                if (Disposed) return false;
                if (_hasResize)
                {
                    _hasResize = false;
                    resized = true;
                    newWidth = _pendingResizeW;
                    newHeight = _pendingResizeH;
                    return false;
                }
                if (_frames.Count == 0) return false;
                var (tag, w, h, qpc) = _frames.Dequeue();
                capturedQpcTicks = qpc;
                byte[] bgra = new byte[w * h * 4];
                bgra[0] = tag; bgra[1] = tag; bgra[2] = tag; bgra[3] = 255;
                var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
                bmp.Freeze();
                frame = new CaptureFrame
                {
                    Bitmap = bmp,
                    BoundsScreen = new RectBox(0, 0, w, h),
                    Method = "wgc",
                    RawBgra = bgra,
                    RawWidth = w,
                    RawHeight = h,
                    CapturedQpcTicks = qpc
                };
                return true;
            }
        }

        public bool Recreate(int width, int height)
        {
            lock (_lock)
            {
                if (Disposed) return false;
                _width = width;
                _height = height;
                RecreateCount++;
                return true;
            }
        }

        public void Dispose()
        {
            lock (_lock) { Disposed = true; }
        }
    }

    private sealed class FakeOwnershipSource : IInputOwnershipSource
    {
        public IntPtr InputTag { get; set; } = new IntPtr(0x57501234);
        public long Epoch = 100;
        public long UserInputEpoch => Volatile.Read(ref Epoch);
        public bool IsHealthy { get; set; } = true;
        public bool HasUserIntervenedSince(long baselineEpoch) => Volatile.Read(ref Epoch) != baselineEpoch;
        public void TriggerExternalInput() => Interlocked.Increment(ref Epoch);
    }

    private sealed class SimpleFocusWindowBackend : IWindowBackend
    {
        public readonly Dictionary<IntPtr, WindowInfoModel> Windows = new();
        public IntPtr ForegroundHwnd;
        public readonly List<IntPtr> FocusHistory = new();

        public WindowInfoModel Add(int hwndVal, int pid, string proc, string title, bool fg = false)
        {
            var h = new IntPtr(hwndVal);
            var w = new WindowInfoModel { Hwnd = h, HwndHex = WindowManager.FormatHwnd(h), ProcessId = pid, ProcessName = proc, Title = title, Bounds = new RectBox(0, 0, 800, 600), IsForeground = fg };
            Windows[h] = w;
            if (fg) ForegroundHwnd = h;
            return w;
        }

        public List<WindowInfoModel> ListWindows(bool includeMinimized = true, string? filter = null) => Windows.Values.ToList();
        public WindowInfoModel? ResolveWindow(string? selector) => Windows.Values.FirstOrDefault(w => w.ProcessName.Equals(selector, StringComparison.OrdinalIgnoreCase) || w.HwndHex.Equals(selector, StringComparison.OrdinalIgnoreCase));
        public WindowInfoModel? BuildWindowInfo(IntPtr hWnd) => Windows.TryGetValue(hWnd, out var w) ? w : null;
        public WindowInfoModel? GetForegroundWindowInfo() => Windows.TryGetValue(ForegroundHwnd, out var w) ? w : null;
        public bool IsWindowAlive(IntPtr hWnd, int expectedProcessId = 0) => Windows.TryGetValue(hWnd, out var w) && (expectedProcessId <= 0 || w.ProcessId == expectedProcessId);
        public bool FocusWindow(IntPtr hWnd)
        {
            if (!Windows.ContainsKey(hWnd)) return false;
            ForegroundHwnd = hWnd;
            FocusHistory.Add(hWnd);
            foreach (var w in Windows.Values) w.IsForeground = w.Hwnd == hWnd;
            return true;
        }
        public bool SetWindowState(IntPtr hWnd, string state) => Windows.ContainsKey(hWnd);
        public bool MoveResizeWindow(IntPtr hWnd, int x, int y, int width, int height) => Windows.ContainsKey(hWnd);
        public (bool ok, int pid, string message) LaunchApp(string target, string? arguments = null, bool background = false) => (true, 1, "ok");
    }

    private sealed class NoopCapture : ICaptureBackend
    {
        public bool IsWgcSupported => true;
        public CaptureFrame CaptureWindow(IntPtr hWnd, string preferredMethod = "auto", string? processName = null)
        {
            byte[] b = new byte[16 * 16 * 4];
            var bmp = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, b, 64);
            bmp.Freeze();
            return new CaptureFrame { Bitmap = bmp, BoundsScreen = new RectBox(0, 0, 800, 600), Method = "wgc", RawBgra = b, RawWidth = 16, RawHeight = 16 };
        }
        public CaptureFrame CaptureMonitor(int? monitorIndex = null) => CaptureWindow(IntPtr.Zero);
    }

    private sealed class NoopUia : IUiaBackend
    {
        public UiaWalkResult InspectWindow(IntPtr hWnd, RectBox captureBoundsScreen, int maxElements = 120, int maxDepth = 24, string? query = null, int timeoutMs = 3500) => new();
    }

    private sealed class NoopInput : IInputBackend
    {
        public Action? BeforeStep;
        public ActionResult Click(IntPtr targetHwnd, int screenX, int screenY, string button = "left", AutomationElement? uiaElement = null, RectBox? highlightRect = null, string mode = "auto", bool backgroundOnlyLock = false, string? label = null, ForegroundExecutionContext? fgCtx = null) { BeforeStep?.Invoke(); return new ActionResult { Success = true, Action = "click", Delivery = "mock", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) }; }
        public ActionResult TypeText(IntPtr targetHwnd, string text, AutomationElement? uiaElement = null, RectBox? targetRect = null, bool clearFirst = false, bool pressEnter = false, string mode = "auto", bool backgroundOnlyLock = false, TypeInputOptions? typeOptions = null) { BeforeStep?.Invoke(); return new ActionResult { Success = true, Action = "type", Delivery = "foreground_unicode", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) }; }
        public ActionResult Hotkey(IntPtr targetHwnd, string keys, string mode = "auto", bool backgroundOnlyLock = false, bool allowSystemShortcut = false, ForegroundExecutionContext? fgCtx = null) { BeforeStep?.Invoke(); return new ActionResult { Success = true, Action = "hotkey", Delivery = "mock", TargetHwndHex = WindowManager.FormatHwnd(targetHwnd) }; }
        public ActionResult Scroll(IntPtr targetHwnd, int screenX, int screenY, string direction = "down", int amount = 3, AutomationElement? uiaElement = null, string mode = "auto", bool backgroundOnlyLock = false, ForegroundExecutionContext? fgCtx = null) => new() { Success = true, Action = "scroll", Delivery = "mock" };
        public ActionResult Drag(IntPtr targetHwnd, int fromX, int fromY, int toX, int toY, string mode = "auto", bool backgroundOnlyLock = false, ForegroundExecutionContext? fgCtx = null) => new() { Success = true, Action = "drag", Delivery = "mock" };
    }

    private sealed class SimpleHud : IHudBackend
    {
        public string AgentName { get; set; } = "Gemini";
        public string CursorTheme { get; set; } = "gemini";
        public string? LanguageOverride { get; set; }
        public bool Enabled { get; set; } = true;
        public string? SessionId { get; set; } = "sess_test_01";
        public string? BrokerInstanceId => "brk_test_01";
        public long LastKnownLeaseEpoch => 7;
        public long LastKnownUserInputEpoch { get; set; } = 100;
        public Func<HudStatusResponse?>? StatusProvider { get; set; }
        public Func<IntPtr, int, string?, int, BrokerResponse?>? LeaseProvider { get; set; }
        public Action<string?>? OnReleaseLease { get; set; }
        public int AcquireRequests { get; private set; }
        private DesktopLeaseSummary? _activeLease;
        public HudStatusResponse? GetStatus() => StatusProvider != null
            ? StatusProvider()
            : new HudStatusResponse
            {
                Ok = true,
                InstanceId = "brk_test_01",
                StateEpoch = 1,
                UserInputEpoch = LastKnownUserInputEpoch,
                ActiveLease = _activeLease
            };
        public HudStatusResponse? GetGuardStatus() => GetStatus();
        public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300) => GetStatus();
        public BrokerResponse? AcquireDesktopLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = 3000)
        {
            AcquireRequests++;
            if (LeaseProvider != null)
            {
                var resp = LeaseProvider(targetHwnd, targetPid, targetProcess, ttlMs);
                if (resp != null && resp.Ok && !string.IsNullOrWhiteSpace(resp.LeaseId))
                {
                    _activeLease = new DesktopLeaseSummary
                    {
                        LeaseId = resp.LeaseId,
                        SessionId = resp.SessionId ?? SessionId ?? string.Empty,
                        AgentName = AgentName,
                        LeaseEpoch = resp.LeaseEpoch,
                        AcquiredUserInputEpoch = resp.UserInputEpoch
                    };
                }
                return resp;
            }
            _activeLease = new DesktopLeaseSummary
            {
                LeaseId = "lease_simple_1",
                SessionId = SessionId ?? string.Empty,
                AgentName = AgentName,
                LeaseEpoch = 7,
                AcquiredUserInputEpoch = LastKnownUserInputEpoch
            };
            return new BrokerResponse { Ok = true, BrokerInstanceId = "brk_test_01", SessionId = SessionId, LeaseId = "lease_simple_1", LeaseEpoch = 7, UserInputEpoch = LastKnownUserInputEpoch };
        }
        public void ReleaseDesktopLease(string? leaseId)
        {
            if (string.IsNullOrWhiteSpace(leaseId) || _activeLease?.LeaseId == leaseId)
                _activeLease = null;
            OnReleaseLease?.Invoke(leaseId);
        }
        public BrokerResponse? ExecuteForegroundThroughBroker(BrokerRequest request, int timeoutMs = 10000) => null;
        public void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyCursorVisual(string actionText, string modeLabel, int screenX, int screenY, RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyClickVisual(string actionText, string modeLabel, int screenX, int screenY, string button = "left", RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null) { }
        public void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null) { }
    }

    public static async Task RunAllAsync(Action<string, Action> run, Func<string, Func<Task>, Task> runAsync, Action<bool, string> assert)
    {
        // --- A01 ---
        run("A01: Staged UIA readback catches 80ms & 130ms delayed commits and returns Unreadable on null readbacks", () =>
        {
            int elapsed = 0;
            var res80 = TypeVerification.ProbeUiaValueStaged(
                readValue: () => elapsed >= 80 ? "Hello World" : "",
                beforeVal: "",
                typedText: "Hello World",
                textMode: "replace",
                probeIncrementsMs: [15, 35, 60, 70],
                sleep: ms => elapsed += ms);
            assert(res80.Verdict == ValueReadbackVerdict.Matched, $"Expected Matched after 80ms delayed commit, got {res80.Verdict}");

            // A01.130: 130ms delayed commit caught cleanly within 180ms default schedule
            int elapsed130 = 0;
            var res130 = TypeVerification.ProbeUiaValueStaged(
                readValue: () => elapsed130 >= 130 ? "DelayedOK" : "",
                beforeVal: "",
                typedText: "DelayedOK",
                textMode: "replace",
                sleep: ms => elapsed130 += ms);
            assert(res130.Verdict == ValueReadbackVerdict.Matched, $"A01.130: Expected Matched at 130ms, got {res130.Verdict}");

            // A01.null: all null readbacks MUST return Unreadable (NEVER Unchanged!)
            var resNull = TypeVerification.ProbeUiaValueStaged(
                readValue: () => null,
                beforeVal: "",
                typedText: "Hello",
                textMode: "replace",
                sleep: _ => { });
            assert(resNull.Verdict == ValueReadbackVerdict.Unreadable, $"A01.null: Expected Unreadable, got {resNull.Verdict}");

            // Partially changed value must return PartiallyChanged (never blind fallback!)
            var partial = TypeVerification.ProbeUiaValueStaged(
                readValue: () => "Hello Wo",
                beforeVal: "",
                typedText: "Hello World",
                textMode: "replace",
                sleep: _ => { });
            assert(partial.Verdict == ValueReadbackVerdict.PartiallyChanged && partial.ProbesRun == 1,
                $"Expected immediate PartiallyChanged stop, got {partial.Verdict} after {partial.ProbesRun}");
        });

        // --- A02 ---
        run("A02: Value readback strictly rejects no-ops AND corrupted/double inserts (AXC, AXXB, AXY)", () =>
        {
            var appendNoop = TypeVerification.EvaluateValueReadback("Hello", "Hello", "Hello", "append");
            assert(appendNoop == ValueReadbackVerdict.Unchanged, $"Append no-op must be Unchanged, got {appendNoop}");

            var insertNoop = TypeVerification.EvaluateValueReadback("Hello", "Hello", "Hello", "insert");
            assert(insertNoop == ValueReadbackVerdict.Unchanged, $"Insert no-op must be Unchanged, got {insertNoop}");

            // A02.AXC / A02.AXXB / A02.AXY: corrupted or double-inserted results MUST return PartiallyChanged!
            assert(TypeVerification.EvaluateValueReadback("AB", "AXC", "X", "insert") == ValueReadbackVerdict.PartiallyChanged, "AB+X->AXC must NOT match");
            assert(TypeVerification.EvaluateValueReadback("AB", "AXXB", "X", "insert") == ValueReadbackVerdict.PartiallyChanged, "AB+X->AXXB must NOT match");
            assert(TypeVerification.EvaluateValueReadback("AB", "AXY", "X", "insert") == ValueReadbackVerdict.PartiallyChanged, "AB+X->AXY must NOT match");

            var appendOk = TypeVerification.EvaluateValueReadback("Hello", "HelloHello", "Hello", "append");
            assert(appendOk == ValueReadbackVerdict.Matched, $"Append HelloHello must match, got {appendOk}");

            var insertMiddleOk = TypeVerification.EvaluateValueReadback("AB", "AXB", "X", "insert");
            assert(insertMiddleOk == ValueReadbackVerdict.Matched, $"Insert AB->AXB must match, got {insertMiddleOk}");
        });

        // --- A03 ---
        run("A03: Multiline chat draft uses Shift+Enter (zero raw Enter submit) and rejects unsafe raw-enter without allowSubmit", () =>
        {
            var plan = TypeVerification.PlanMultilineStrategy("Line 1\nLine 2", "Codex", "Chrome_WidgetWin_1", "preserve", pressEnter: false, allowSubmit: false, strictBackground: false);
            assert(plan.Strategy == MultilineDeliveryStrategy.ShiftEnter, $"Expected ShiftEnter on Chromium chat, got {plan.Strategy}");

            var sentInputs = new List<Win32.INPUT>();
            var tag = new IntPtr(0x5750ABCD);
            var outcome = InputEngine.RunCheckedUnicodePipeline(
                "A\nB",
                useShiftEnterForNewlines: true,
                chunkChars: 64,
                inputTag: tag,
                isUserInterrupted: () => false,
                sendChunk: arr => { sentInputs.AddRange(arr); return new InputEngine.InputSendOutcome(true); },
                sleep: _ => { });
            assert(outcome.ok, "Shift+Enter pipeline must succeed");

            // Verify VK_RETURN down is strictly bracketed by VK_SHIFT down before it and VK_SHIFT up after it, and every event carries InputTag!
            int shiftDown = sentInputs.FindIndex(i => i.u.ki.wVk == 0x10 && (i.u.ki.dwFlags & Win32.KEYEVENTF_KEYUP) == 0);
            int enterDown = sentInputs.FindIndex(i => i.u.ki.wVk == 0x0D && (i.u.ki.dwFlags & Win32.KEYEVENTF_KEYUP) == 0);
            int shiftUp = sentInputs.FindIndex(i => i.u.ki.wVk == 0x10 && (i.u.ki.dwFlags & Win32.KEYEVENTF_KEYUP) != 0);
            assert(shiftDown >= 0 && enterDown > shiftDown && shiftUp > enterDown, "Embedded \\n must be Shift+Enter");
            assert(sentInputs.All(i => i.u.ki.dwExtraInfo == tag), "Every synthesized key event must carry Broker InputTag");

            var unsafeRaw = TypeVerification.PlanMultilineStrategy("Line 1\nLine 2", "Codex", "Chrome_WidgetWin_1", "enter", pressEnter: false, allowSubmit: false, strictBackground: false);
            assert(unsafeRaw.Strategy == MultilineDeliveryStrategy.Unsupported && unsafeRaw.ErrorCode == "multiline_input_unsupported",
                $"Raw Enter without allowSubmit must be rejected, got {unsafeRaw.Strategy}/{unsafeRaw.ErrorCode}");

            // A03.unknown: unclassified custom chat editor with preserve + allowSubmit=false must NOT choose RawEnter!
            var unknownEditor = TypeVerification.PlanMultilineStrategy("Line 1\nLine 2", "CustomChatApp", "CustomCanvasWnd", "preserve", pressEnter: false, allowSubmit: false, strictBackground: false);
            assert(unknownEditor.Strategy == MultilineDeliveryStrategy.Unsupported && unknownEditor.ErrorCode == "multiline_input_unsupported",
                $"A03.unknown: unclassified custom editor must not select RawEnter, got {unknownEditor.Strategy}");
        });

        // --- A04 ---
        run("A04: User takeover after mouse move immediately aborts subsequent click with user_interrupted", () =>
        {
            var ownership = new FakeOwnershipSource();
            long baseline = ownership.UserInputEpoch;
            int moves = 0, clicks = 0;

            var res = InputEngine.RunCheckedClickPipeline(
                clicks: 1,
                isUserInterrupted: () => ownership.HasUserIntervenedSince(baseline),
                sendMove: () => { moves++; return new InputEngine.InputSendOutcome(true); },
                sendClickPair: () => { clicks++; return new InputEngine.InputSendOutcome(true); },
                sleep: _ => ownership.TriggerExternalInput()); // User moves mouse during the 8ms move->down gap!

            assert(!res.ok && res.errorCode == "user_interrupted", $"Expected user_interrupted, got {res.errorCode}");
            assert(moves == 1 && clicks == 0, $"Expected 1 move and 0 clicks after user interruption, got moves={moves}, clicks={clicks}");

            // Also verify hook event classifier distinguishes WinPilotOwn vs ExternalUser vs ExternalInjected (e.g. Codex native CU)
            var genTag = InputOwnershipMonitor.GenerateRandomInputTag();
            assert(genTag != IntPtr.Zero && (genTag.ToInt64() >> 32) == 0,
                $"InputTag must fit in low 32 bits to survive Windows x64 win32k mouse dwExtraInfo truncation, got 0x{genTag.ToInt64():X16}");
            var tag = new IntPtr(0x57509999);
            assert(InputOwnershipMonitor.ClassifyHookEvent(true, tag, tag) == InputEventOrigin.WinPilotOwn, "Matching tag -> WinPilotOwn");
            assert(InputOwnershipMonitor.ClassifyHookEvent(false, IntPtr.Zero, tag) == InputEventOrigin.ExternalUser, "Hardware input -> ExternalUser");
            assert(InputOwnershipMonitor.ClassifyHookEvent(true, new IntPtr(0x1111), tag) == InputEventOrigin.ExternalInjected, "Other tool injected input -> ExternalInjected");
        });

        // --- A05 ---
        run("A05: User takeover mid-Unicode chunking aborts immediately without sending remaining chunks", () =>
        {
            var ownership = new FakeOwnershipSource();
            long baseline = ownership.UserInputEpoch;
            int chunksSent = 0;

            var res = InputEngine.RunCheckedUnicodePipeline(
                new string('x', 30),
                useShiftEnterForNewlines: false,
                chunkChars: 10,
                inputTag: ownership.InputTag,
                isUserInterrupted: () => ownership.HasUserIntervenedSince(baseline),
                sendChunk: _ => { chunksSent++; return new InputEngine.InputSendOutcome(true); },
                sleep: _ => ownership.TriggerExternalInput()); // User hits a key right after chunk 1!

            assert(!res.ok && res.errorCode == "user_interrupted", $"Expected user_interrupted, got {res.errorCode}");
            assert(chunksSent == 1, $"Expected strictly 1 chunk before abort (not 3), got {chunksSent}");
        });

        // --- A06 ---
        run("A06: Same-PID sibling top-level window fails foreground focus check while verified owned popup passes", () =>
        {
            var target = new IntPtr(0x1001);
            var siblingSamePid = new IntPtr(0x1002); // Owner = 0, Parent = 0
            var ownedDialog = new IntPtr(0x1003);    // Owner = target

            var owners = new Dictionary<IntPtr, IntPtr> { [ownedDialog] = target };
            IntPtr GetOwner(IntPtr h) => owners.TryGetValue(h, out var o) ? o : IntPtr.Zero;
            IntPtr GetParent(IntPtr h) => IntPtr.Zero;

            assert(WindowOwnership.IsApprovedForegroundTarget(target, target, GetOwner, GetParent), "Exact target HWND passes");
            assert(WindowOwnership.IsApprovedForegroundTarget(target, ownedDialog, GetOwner, GetParent), "Owned popup dialog passes");
            assert(!WindowOwnership.IsApprovedForegroundTarget(target, siblingSamePid, GetOwner, GetParent), "Unrelated sibling window MUST be rejected even if same PID");
        });

        // --- B01 ---
        await runAsync("B01: CaptureSessionPool handles concurrent FrameArrived bursts + idle eviction without crash or deadlock", async () =>
        {
            var now = DateTime.UtcNow;
            MockCaptureProducer? createdProducer = null;
            using var pool = new CaptureSessionPool(
                _ => createdProducer = new MockCaptureProducer(320, 240),
                idleTimeout: TimeSpan.FromMilliseconds(50),
                utcNowProvider: () => now,
                enableIdleTimer: false);

            var key = new CaptureKey(new IntPtr(0x5001), 111, 9001);
            var capTask = Task.Run(() => pool.Capture(key, freshness: "latest", timeoutMs: 800));
            await Task.Delay(30);
            createdProducer!.PushFrame(42, 320, 240);
            var first = await capTask;
            assert(first != null && first.Frame.RawBgra[0] == 42, "Initial frame captured cleanly");

            // Hammer FrameArrived concurrently while advancing clock & triggering idle eviction
            now = now.AddSeconds(60);
            var burstTask = Task.Run(() =>
            {
                for (int i = 0; i < 40; i++)
                    createdProducer.PushFrame((byte)(i + 1), 320, 240);
            });
            pool.TriggerIdleSweep();
            await burstTask;
            await Task.Delay(60);

            assert(createdProducer.Disposed && pool.ActiveSessionCount == 0, "Idle session must drain & dispose cleanly without crash/deadlock");
        });

        // --- B02 ---
        await runAsync("B02: CaptureSessionPool discards old-size frames across continuous window resize via Generation isolation", async () =>
        {
            MockCaptureProducer? prod = null;
            using var pool = new CaptureSessionPool(_ => prod = new MockCaptureProducer(800, 600), enableIdleTimer: false);
            var key = new CaptureKey(new IntPtr(0x5002), 112, 9002);

            var t1 = Task.Run(() => pool.Capture(key, freshness: "latest", timeoutMs: 800, expectedWidth: 800, expectedHeight: 600));
            await Task.Delay(25);
            prod!.PushFrame(10, 800, 600);
            var f1 = await t1;
            assert(f1 != null && f1.ContentWidth == 800 && f1.Generation == 1, "Initial 800x600 frame captured at Gen 1");

            // Window resizes to 1024x768, stale 800x600 frame arrives late, then real 1024x768 arrives
            prod.TriggerResize(1024, 768);
            await Task.Delay(25);
            var t2 = Task.Run(() => pool.Capture(key, freshness: "latest", timeoutMs: 800, expectedWidth: 1024, expectedHeight: 768));
            await Task.Delay(25);
            prod.PushFrame(11, 800, 600);   // Stale old-size frame MUST be dropped!
            await Task.Delay(15);
            prod.PushFrame(99, 1024, 768);  // New-generation valid frame!
            var f2 = await t2;

            assert(f2 != null && f2.ContentWidth == 1024 && f2.ContentHeight == 768 && f2.Frame.RawBgra[0] == 99 && f2.Generation >= 2,
                $"Expected Gen>=2 1024x768 frame(99), got {f2?.ContentWidth}x{f2?.ContentHeight} gen={f2?.Generation} tag={f2?.Frame.RawBgra[0]}");
        });

        // --- B03 ---
        await runAsync("B03: Recycled HWND with new PID/CreationTime never leaks old window cached pixels", async () =>
        {
            var producers = new Dictionary<CaptureKey, MockCaptureProducer>();
            using var pool = new CaptureSessionPool(k =>
            {
                var p = new MockCaptureProducer(200, 200);
                producers[k] = p;
                return p;
            }, enableIdleTimer: false);

            var oldKey = new CaptureKey(new IntPtr(0x6060), 1001, 11111);
            var newKey = new CaptureKey(new IntPtr(0x6060), 2002, 22222);

            var tOld = Task.Run(() => pool.Capture(oldKey, freshness: "latest", timeoutMs: 600));
            await Task.Delay(25);
            producers[oldKey].PushFrame(77, 200, 200);
            var fOld = await tOld;
            assert(fOld != null && fOld.Frame.RawBgra[0] == 77, "Old window captured pixel 77");

            var tNew = Task.Run(() => pool.Capture(newKey, freshness: "latest", timeoutMs: 600));
            await Task.Delay(25);
            producers[newKey].PushFrame(88, 200, 200);
            var fNew = await tNew;
            assert(fNew != null && fNew.Frame.RawBgra[0] == 88, "New recycled HWND must NEVER receive old pixel 77");
            assert(producers[oldKey].Disposed, "Old HWND producer must be evicted and disposed");
        });

        // --- B04 ---
        await runAsync("B04: Freshness='after_action' rejects pre-action cached frame and waits for post-action frame", async () =>
        {
            MockCaptureProducer? prod = null;
            using var pool = new CaptureSessionPool(_ => prod = new MockCaptureProducer(200, 200), enableIdleTimer: false);
            var key = new CaptureKey(new IntPtr(0x7070), 3001, 33333);

            long beforeActionQpc = Stopwatch.GetTimestamp();
            var tPre = Task.Run(() => pool.Capture(key, freshness: "latest", timeoutMs: 600));
            await Task.Delay(20);
            prod!.PushFrame(11, 200, 200, beforeActionQpc);
            var fPre = await tPre;
            assert(fPre != null && fPre.Frame.RawBgra[0] == 11, "Pre-action frame 11 cached");

            // Action completes at actionDoneQpc > beforeActionQpc
            long actionDoneQpc = beforeActionQpc + 50_000;
            var tPost = Task.Run(() => pool.Capture(key, freshness: "after_action", afterQpcTicks: actionDoneQpc, afterFrameSequence: fPre!.FrameSequence, timeoutMs: 800));
            await Task.Delay(25);

            // Late-arriving frame whose capture timestamp was BEFORE actionDoneQpc MUST be ignored!
            prod.PushFrame(12, 200, 200, actionDoneQpc - 100);
            await Task.Delay(15);
            // Genuine post-action frame captured AFTER actionDoneQpc!
            prod.PushFrame(55, 200, 200, actionDoneQpc + 10_000);

            var fPost = await tPost;
            assert(fPost != null && fPost.Frame.RawBgra[0] == 55, $"after_action must return post-action frame 55, got {fPost?.Frame.RawBgra[0]}");
        });

        // --- C01 ---
        await runAsync("C01: Persistent WinPilot.Broker.v2 pipe EOF / client exit immediately revokes orphan desktop lease", async () =>
        {
            string pipeName = $"WinPilot.Broker.Test.{Guid.NewGuid():N}";
            using var broker = new WinPilotBroker(new FakeOwnershipSource(), enableWatchdog: false);
            using var server = new BrokerPipeServer(broker, pipeName: pipeName);
            server.Start();
            await Task.Delay(40);

            long epochBefore;
            using (var client = new BrokerClient(pipeName) { AgentName = "白序" })
            {
                assert(client.TryEnsureConnected(600), "Broker v2 client must connect");
                var lease = client.AcquireLease(new IntPtr(0x1001), 101, "Unity", 3000);
                assert(lease != null && lease.Ok && !string.IsNullOrWhiteSpace(lease.LeaseId), "Lease acquired");
                epochBefore = lease!.LeaseEpoch;
                assert(broker.BuildStatusSnapshot().ActiveLease?.AgentName == "白序", "ActiveLease should show 白序");
            } // Dispose triggers disconnect / pipe EOF!

            await Task.Delay(80);
            var afterStatus = broker.BuildStatusSnapshot();
            assert(afterStatus.ActiveLease == null, "Orphan lease MUST be immediately revoked on pipe EOF");
            assert(afterStatus.LeaseEpoch > epochBefore, $"LeaseEpoch must increment on revocation ({epochBefore} -> {afterStatus.LeaseEpoch})");
        });

        // --- C02, C03, C04, C05 ---
        run("C02-C05: Broker enforces expired lease rejection, dual-agent contention, restart invalidation & immutable user locks", () =>
        {
            var now = DateTime.UtcNow;
            long monoMs = 1000;
            var ownership = new FakeOwnershipSource();
            using var broker = new WinPilotBroker(ownership, () => now, enableWatchdog: false, monotonicMsProvider: () => monoMs);

            var regGemini = broker.RegisterSession("Gemini", "gemini", 0, 0, attachOsProcessExitWatch: false);
            var regBaiXu = broker.RegisterSession("白序", null, 0, 0, attachOsProcessExitWatch: false);
            assert(regGemini.Ok && regBaiXu.Ok, "Both agents register cleanly");
            assert(broker.BuildStatusSnapshot().Sessions!.First(s => s.AgentName == "白序").CursorTheme == "dragon", "白序 auto-maps to dragon theme");

            // C03: Dual-agent contention -> strictly one holder!
            var leaseA = broker.AcquireDesktopLease(regGemini.SessionId!, broker.InstanceId, new IntPtr(0x1001), 101, "AppA", 1000);
            assert(leaseA.Ok && leaseA.LeaseId != null, "Gemini gets lease");
            var leaseB = broker.AcquireDesktopLease(regBaiXu.SessionId!, broker.InstanceId, new IntPtr(0x2002), 202, "AppB", 1000);
            assert(!leaseB.Ok && leaseB.ErrorCode == "lease_busy" && leaseB.Retryable == true, $"Rival agent must receive retryable lease_busy, got {leaseB.ErrorCode}");

            var staleToken = new ExecutionAuthorityToken
            {
                BrokerInstanceId = broker.InstanceId,
                SessionId = regGemini.SessionId!,
                LeaseId = leaseA.LeaseId!,
                LeaseEpoch = leaseA.LeaseEpoch,
                CapturedUserInputEpoch = leaseA.UserInputEpoch,
                TargetHwnd = new IntPtr(0x1001),
                TargetPid = 101
            };

            // C02: Simulate MCP suspended past monotonic TTL (1000ms) -> old token hard-rejected by Broker executor!
            monoMs += 1500;
            now = now.AddMilliseconds(1500);
            int executed = 0;
            var execDenied = broker.ExecuteForegroundAuthoritative(staleToken, "click", () => { executed++; return new ActionResult { Success = true }; });
            assert(!execDenied.Success && execDenied.ErrorCode == "lease_expired" && executed == 0, $"Expired suspended token must be hard-rejected, got {execDenied.ErrorCode}");

            // Now 白序 can acquire cleanly!
            var leaseB2 = broker.AcquireDesktopLease(regBaiXu.SessionId!, broker.InstanceId, new IntPtr(0x2002), 202, "AppB", 2000);
            assert(leaseB2.Ok, "白序 acquires after Gemini lease expired");

            // C05: User Emergency Stop immediately revokes active lease & agent CANNOT resume!
            long preStopEpoch = broker.LeaseEpoch;
            broker.TriggerUserEmergencyStop();
            assert(broker.BuildStatusSnapshot().ActiveLease == null && broker.LeaseEpoch > preStopEpoch, "Emergency stop revokes active lease & bumps epoch");
            var resumeAttempt = broker.TryModelResume();
            assert(!resumeAttempt.ok && resumeAttempt.errorCode == "user_lock_active", $"IPC resume must be blocked by user lock, got {resumeAttempt.errorCode}");
            assert(broker.EffectiveStopped, "User stop lock remains active");

            // C04: Broker restart (new InstanceId) invalidates all old session/lease tokens!
            using var restartedBroker = new WinPilotBroker(ownership, () => now, enableWatchdog: false);
            var (validAfterRestart, restartCode, _) = restartedBroker.ValidateExecutionToken(staleToken);
            assert(!validAfterRestart && restartCode == "broker_restarted", $"Restarted broker must reject old token with broker_restarted, got {restartCode}");
        });

        // --- C06 & FocusPolicy ---
        await runAsync("C06 & FocusPolicy: Redacted audit JSONL never logs secrets; batch focus lease conditionally restores or aborts on user takeover", async () =>
        {
            string secret = "SUPER_SECRET_PASSWORD_999";
            string auditPath = Path.Combine(Path.GetTempPath(), $"winpilot_audit_test_{Guid.NewGuid():N}.jsonl");
            try
            {
                var wins = new SimpleFocusWindowBackend();
                var winOrig = wins.Add(0x1001, 101, "Editor", $"Notes - {secret}", fg: true);
                var winTarget = wins.Add(0x2002, 202, "VaultApp", $"Vault - {secret}", fg: false);
                var ownership = new FakeOwnershipSource();
                var audit = new AuditLogger(auditPath);
                var input = new NoopInput();
                var session = new PilotSession(wins, new NoopCapture(), new NoopUia(), input, new SimpleHud(), ownership, audit);

                // 1. Clean batch with FocusPolicy(scope=batch, restore=if_safe) focuses target once and restores original!
                var batchOk = await session.ExecuteBatchAsync(
                    [new BatchStep { Action = "type", Text = secret, DelayAfterMs = 0 }],
                    window: "VaultApp",
                    snapshotAfter: false,
                    focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 2000, AbortOnUserInput = true });

                assert(batchOk.Success && batchOk.FocusRestored == true, $"Expected clean FocusRestored=true, got success={batchOk.Success}, restored={batchOk.FocusRestored}");
                assert(wins.ForegroundHwnd == winOrig.Hwnd, "Original foreground window should be safely restored");

                // 2. Verify C06: audit JSONL written and contains ZERO occurrences of the secret!
                assert(File.Exists(auditPath), "Audit JSONL file must exist");
                string rawLog = await File.ReadAllTextAsync(auditPath);
                assert(rawLog.Contains("\"targetProcess\":\"VaultApp\""), "Audit log must contain whitelisted metadata");
                assert(!rawLog.Contains(secret, StringComparison.OrdinalIgnoreCase), "CRITICAL C06: Secret text or window title leaked into audit.jsonl!");

                // 3. Batch aborted mid-flight by user input -> returns user_interrupted and NEVER restores focus!
                input.BeforeStep = () => ownership.TriggerExternalInput();
                var batchAbort = await session.ExecuteBatchAsync(
                    [
                        new BatchStep { Action = "click", X = 10, Y = 10, DelayAfterMs = 0 },
                        new BatchStep { Action = "click", X = 20, Y = 20, DelayAfterMs = 0 }
                    ],
                    window: "VaultApp",
                    snapshotAfter: false,
                    focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 2000, AbortOnUserInput = true });

                assert(!batchAbort.Success && batchAbort.ErrorCode == "user_interrupted", $"Expected user_interrupted, got {batchAbort.ErrorCode}");
                assert(batchAbort.Retryable == false && batchAbort.FocusRestored == false && batchAbort.CursorRestored == false,
                    "Interrupted batch must report retryable=false, focusRestored=false, cursorRestored=false");
                assert(wins.ForegroundHwnd == winTarget.Hwnd, "Must NOT steal focus back to original window after user takeover");
            }
            finally
            {
                try { if (File.Exists(auditPath)) File.Delete(auditPath); } catch { }
            }
        });

        // --- P0-1, P0-2, P0-3 & Extended Audit Regression Suite ---
        await runAsync("P0-1/P0-3: Revocable Broker guard aborts click & Unicode chunks on Stop, Expiry, Unregister, AgentPause & Sibling Focus Drift", async () =>
        {
            var scenarios = new[] { "stop", "expire", "disconnect", "agentPause", "focusDrift" };
            foreach (var sc in scenarios)
            {
                var now = DateTime.UtcNow;
                long monoMs = 1000;
                var ownership = new FakeOwnershipSource();
                var wins = new SimpleFocusWindowBackend();
                var targetW = wins.Add(42, 71, "TargetApp", "Main", fg: true);
                var siblingW = wins.Add(43, 71, "TargetApp", "SiblingSamePid", fg: false);
                using var broker = new WinPilotBroker(ownership, () => now, enableWatchdog: false, monotonicMsProvider: () => monoMs);

                var reg = broker.RegisterSession("Gemini", "gemini", 0, 0, attachOsProcessExitWatch: false);
                var lease = broker.AcquireDesktopLease(reg.SessionId!, broker.InstanceId, targetW.Hwnd, 71, "TargetApp", 1000);
                assert(lease.Ok, $"{sc}: lease acquire");
                var tok = new ExecutionAuthorityToken
                {
                    BrokerInstanceId = broker.InstanceId,
                    SessionId = reg.SessionId!,
                    LeaseId = lease.LeaseId!,
                    LeaseEpoch = lease.LeaseEpoch,
                    CapturedUserInputEpoch = lease.UserInputEpoch,
                    TargetHwnd = targetW.Hwnd,
                    TargetPid = 71
                };
                var inputEng = new InputEngine(wins, new SimpleHud(), ownership, isBrokerExecutor: true);

                int clickPairs = 0;
                var clickOut = broker.ExecuteForegroundAuthoritative(tok, "click", abortCheck =>
                {
                    var pipeRes = InputEngine.RunCheckedClickPipeline(
                        clicks: 1,
                        getAbortCode: () => inputEng.GetMidActionAbortCode(tok.CapturedUserInputEpoch, true, abortCheck, targetW.Hwnd, checkForeground: true),
                        sendMove: () => new InputEngine.InputSendOutcome(true),
                        sendClickPair: () => { clickPairs++; return new InputEngine.InputSendOutcome(true); },
                        sleep: _ =>
                        {
                            switch (sc)
                            {
                                case "stop": broker.TriggerUserEmergencyStop(); break;
                                case "expire": monoMs += 1500; break;
                                case "disconnect": broker.UnregisterSession(reg.SessionId!, "pipe_eof"); break;
                                case "agentPause": broker.TriggerUserAgentPauseToggle(reg.SessionId!); break;
                                case "focusDrift": wins.FocusWindow(siblingW.Hwnd); break;
                            }
                        });
                    return new ActionResult { Success = pipeRes.ok, ErrorCode = pipeRes.errorCode };
                });

                assert(!clickOut.Success && clickPairs == 0, $"P0-1 ({sc}): click after gap MUST abort with 0 clicks, got success={clickOut.Success}, clicks={clickPairs}, code={clickOut.ErrorCode}");
            }

            // A05.stopGap: Emergency stop after Unicode chunk 1 aborts chunks 2 and 3
            using (var broker = new WinPilotBroker(new FakeOwnershipSource(), enableWatchdog: false))
            {
                var reg = broker.RegisterSession("Gemini", "gemini", 0, 0, attachOsProcessExitWatch: false);
                var lease = broker.AcquireDesktopLease(reg.SessionId!, broker.InstanceId, new IntPtr(42), 71, "TargetApp", 2000);
                var tok = new ExecutionAuthorityToken
                {
                    BrokerInstanceId = broker.InstanceId,
                    SessionId = reg.SessionId!,
                    LeaseId = lease.LeaseId!,
                    LeaseEpoch = lease.LeaseEpoch,
                    CapturedUserInputEpoch = lease.UserInputEpoch,
                    TargetHwnd = new IntPtr(42),
                    TargetPid = 71
                };
                int chunks = 0;
                var res = broker.ExecuteForegroundAuthoritative(tok, "type", abortCheck =>
                {
                    var o = InputEngine.RunCheckedUnicodePipeline(
                        new string('A', 240), false, 96, new IntPtr(0x57000001),
                        getAbortCode: abortCheck,
                        sendChunk: _ => { chunks++; return new InputEngine.InputSendOutcome(true); },
                        sleep: _ => broker.TriggerUserEmergencyStop());
                    return new ActionResult { Success = o.ok, ErrorCode = o.errorCode };
                });
                assert(!res.Success && chunks == 1 && res.ErrorCode == "stopped_by_user",
                    $"A05.stopGap: expected 1 chunk + stopped_by_user, got chunks={chunks}, code={res.ErrorCode}");
            }

            // P0-3 (C03.target & C03.pipePid): Broker rejects mismatched TargetPid even when HWND matches!
            string pipeName = $"WinPilot.Broker.P03.{Guid.NewGuid():N}";
            using (var broker = new WinPilotBroker(new FakeOwnershipSource(), enableWatchdog: false))
            {
                int mockExecs = 0;
                using var srv = new BrokerPipeServer(broker, (req, tok, _) => { mockExecs++; return new ActionResult { Success = true }; }, pipeName: pipeName);
                srv.Start();
                await Task.Delay(40);
                using var client = new BrokerClient(pipeName) { AgentName = "Gemini" };
                assert(client.TryEnsureConnected(500), "Connect P0-3 pipe");
                var lease = client.AcquireLease(new IntPtr(42), 71, "App", 2000);
                assert(lease != null && lease.Ok, "Acquire PID 71 lease");

                var okExec = client.ExecuteForegroundInput(new BrokerRequest
                {
                    LeaseId = lease!.LeaseId, LeaseEpoch = lease.LeaseEpoch, CapturedUserInputEpoch = lease.UserInputEpoch,
                    TargetHwndHex = WindowManager.FormatHwnd(new IntPtr(42)), TargetPid = 71, InputAction = "click"
                });
                assert(okExec != null && okExec.Ok && mockExecs == 1, "Matching PID 71 must execute");

                var badPidExec = client.ExecuteForegroundInput(new BrokerRequest
                {
                    LeaseId = lease.LeaseId, LeaseEpoch = lease.LeaseEpoch, CapturedUserInputEpoch = lease.UserInputEpoch,
                    TargetHwndHex = WindowManager.FormatHwnd(new IntPtr(42)), TargetPid = 72, InputAction = "click"
                });
                assert(badPidExec != null && !badPidExec.Ok && badPidExec.ErrorCode == "target_conflict" && mockExecs == 1,
                    $"C03.pipePid: mismatched PID 72 must be rejected with target_conflict, got ok={badPidExec?.Ok}, code={badPidExec?.ErrorCode}, execs={mockExecs}");
            }
        });

        await runAsync("P0-2, C02.rollback, A01.expect & B01/B02/B04 extended regressions all pass", async () =>
        {
            // 1. C02.rollback: UTC jumped -60s while real time advances -> monotonic lease STILL expires!
            var fakeUtc = DateTime.UtcNow;
            using (var broker = new WinPilotBroker(new FakeOwnershipSource(), () => fakeUtc, enableWatchdog: false))
            {
                var reg = broker.RegisterSession("Gemini", "gemini", 0, 0, attachOsProcessExitWatch: false);
                var lease = broker.AcquireDesktopLease(reg.SessionId!, broker.InstanceId, new IntPtr(42), 71, "App", 250);
                var tok = new ExecutionAuthorityToken
                {
                    BrokerInstanceId = broker.InstanceId, SessionId = reg.SessionId!,
                    LeaseId = lease.LeaseId!, LeaseEpoch = lease.LeaseEpoch,
                    CapturedUserInputEpoch = lease.UserInputEpoch, TargetHwnd = new IntPtr(42), TargetPid = 71
                };
                fakeUtc = fakeUtc.AddSeconds(-60);
                await Task.Delay(320);
                var (valid, code, _) = broker.ValidateExecutionToken(tok);
                assert(!valid && code == "lease_expired", $"C02.rollback: lease must expire monotonically even when UTC rolls back -60s, got valid={valid}, code={code}");
            }

            // 2. P0-2 (C03.noLease, C03.focus, C03.bgFocus, C03.restore, C05.agentPause, C05.restoreEpoch, A01.expect)
            var wins = new SimpleFocusWindowBackend();
            var wOrig = wins.Add(41, 70, "OrigApp", "Orig", fg: true);
            var wTarget = wins.Add(42, 71, "TargetApp", "Target", fg: false);
            var hud = new SimpleHud();
            var input = new NoopInput();
            var session = new PilotSession(wins, new NoopCapture(), new NoopUia(), input, hud);

            // C03.noLease: HUD enabled + AcquireDesktopLease returns null -> fail-closed broker_unavailable!
            hud.LeaseProvider = (_, _, _, _) => null;
            var noLeaseBatch = await session.ExecuteBatchAsync([new BatchStep { Action = "click", X = 5, Y = 5 }], window: "TargetApp", snapshotAfter: false);
            assert(!noLeaseBatch.Success && noLeaseBatch.ErrorCode == "broker_unavailable", $"C03.noLease must fail-closed, got {noLeaseBatch.ErrorCode}");

            // C03.focus: rival holds lease -> window_control focus gets lease_busy!
            hud.LeaseProvider = (_, _, _, _) => new BrokerResponse { Ok = false, BrokerInstanceId = "brk_test_01", ErrorCode = "lease_busy", Retryable = true };
            var rivalFocus = session.WindowControl("focus", window: "TargetApp");
            assert(!rivalFocus.Success && rivalFocus.ErrorCode == "lease_busy" && wins.ForegroundHwnd == wOrig.Hwnd,
                $"C03.focus: rival focus must be blocked with lease_busy, got {rivalFocus.ErrorCode}");

            // C03.bgFocus: mode=background batch with focus step -> blocked!
            hud.LeaseProvider = null;
            var bgFocusBatch = await session.ExecuteBatchAsync([new BatchStep { Action = "focus" }], window: "TargetApp", mode: "background", snapshotAfter: false);
            assert(!bgFocusBatch.Success && bgFocusBatch.ErrorCode == "background_only_locked" && wins.ForegroundHwnd == wOrig.Hwnd,
                $"C03.bgFocus: background batch focus step must be blocked, got {bgFocusBatch.ErrorCode}");

            // C05.agentPause: single-agent UserPaused blocks background action too!
            hud.StatusProvider = () => new HudStatusResponse
            {
                Ok = true, InstanceId = "brk_test_01", StateEpoch = 2,
                Sessions = [new AgentSessionSummary { SessionId = hud.SessionId!, AgentName = "Gemini", Paused = true, UserPaused = true }]
            };
            var pausedBg = session.TypeText("hi", window: "TargetApp", mode: "background");
            assert(!pausedBg.Success && pausedBg.ErrorCode == "paused_by_user", $"C05.agentPause must block background input, got {pausedBg.ErrorCode}");
            hud.StatusProvider = null;

            // C03.restore: focus restore MUST execute BEFORE ReleaseDesktopLease is called!
            var order = new List<string>();
            wins.FocusHistory.Clear();
            hud.OnReleaseLease = _ => order.Add($"release(fg={wins.ForegroundHwnd})");
            var restoreOrderBatch = await session.ExecuteBatchAsync(
                [new BatchStep { Action = "click", X = 5, Y = 5, DelayAfterMs = 0 }],
                window: "TargetApp",
                snapshotAfter: false,
                focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 2000 });
            assert(restoreOrderBatch.Success && restoreOrderBatch.FocusRestored == true, "Restore order batch succeeds");
            assert(order.Count == 1 && order[0] == $"release(fg={wOrig.Hwnd})", $"C03.restore: focus MUST restore BEFORE release, got {string.Join(",", order)}");

            // C05.restoreEpoch: Broker UserInputEpoch advances during last step (with Ownership==null) -> MUST NOT restore focus!
            hud.LastKnownUserInputEpoch = 100;
            input.BeforeStep = () => hud.LastKnownUserInputEpoch = 101;
            var epochRestoreBatch = await session.ExecuteBatchAsync(
                [new BatchStep { Action = "click", X = 5, Y = 5, DelayAfterMs = 0 }],
                window: "TargetApp",
                snapshotAfter: false,
                focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 2000 });
            input.BeforeStep = null;
            assert(epochRestoreBatch.FocusRestored == false && wins.ForegroundHwnd == wTarget.Hwnd,
                $"C05.restoreEpoch: focus must NOT restore when Broker UserInputEpoch advanced, restored={epochRestoreBatch.FocusRestored}");

            // A01.expect: explicit expect returning unsupported MUST fail step and stop batch!
            wins.FocusWindow(wOrig.Hwnd);
            var expectBatch = await session.ExecuteBatchAsync(
                [
                    new BatchStep { Action = "click", X = 5, Y = 5, DelayAfterMs = 0, Expect = new ExpectSpec { Kind = "value_equals", EqualsValue = "abc", TimeoutMs = 100 } },
                    new BatchStep { Action = "click", X = 10, Y = 10, DelayAfterMs = 0 }
                ],
                window: "TargetApp",
                snapshotAfter: false);
            assert(!expectBatch.Success && expectBatch.CompletedSteps == 0 && expectBatch.ErrorCode == "expectation_unsupported",
                $"A01.expect: unsupported explicit expect must fail step 1, got success={expectBatch.Success}, completed={expectBatch.CompletedSteps}, code={expectBatch.ErrorCode}");

            // 3. B01.timeout + B02.small + B04.age on CaptureSessionPool!
            var poolNow = DateTime.UtcNow;
            MockCaptureProducer? prod = null;
            using (var pool = new CaptureSessionPool(_ => prod = new MockCaptureProducer(64, 64), TimeSpan.FromSeconds(30), () => poolNow, enableIdleTimer: false))
            {
                var k = new CaptureKey(new IntPtr(0x9001), 501, 50001);
                // 4 consecutive timeouts with zero frames arriving -> advancing clock +120s MUST idle-evict!
                for (int i = 0; i < 4; i++)
                    assert(pool.Capture(k, freshness: "latest", timeoutMs: 85) == null, "Timeout returns null");

                poolNow = poolNow.AddSeconds(120);
                pool.TriggerIdleSweep();
                await Task.Delay(50);
                assert(pool.GetMetrics().IdleEvictions >= 1 && pool.ActiveSessionCount == 0,
                    $"B01.timeout: expected idle eviction after timeouts + 120s, evictions={pool.GetMetrics().IdleEvictions}, active={pool.ActiveSessionCount}");

                // B02.small (64x64 cached, request expects 72x64 -> MUST NOT return stale 64x64!) & B04.age (2s-old source QPC frame -> MUST NOT hit 250ms cache!)
                var k2 = new CaptureKey(new IntPtr(0x9002), 502, 50002);
                long twoSecAgoQpc = Stopwatch.GetTimestamp() - (long)(2.0 * Stopwatch.Frequency);
                var tFirst = Task.Run(() => pool.Capture(k2, freshness: "latest", timeoutMs: 500, expectedWidth: 64, expectedHeight: 64));
                await Task.Delay(25);
                prod!.PushFrame(33, 64, 64, twoSecAgoQpc);
                var fFirst = await tFirst;
                assert(fFirst != null, "Initial frame delivered");

                // Requesting latest with 250ms maxAge on a 2s-old source QPC frame MUST miss cache (times out if no newer frame pushed)
                var staleAge = pool.Capture(k2, freshness: "latest", timeoutMs: 90, maxFrameAgeMs: 250, expectedWidth: 64, expectedHeight: 64);
                assert(staleAge == null, "B04.age: 2s-old source frame must NOT hit 250ms latest cache");

                // Small 8px resize (expected 72x64 while cache holds 64x64) MUST NOT return stale 64x64!
                prod.PushFrame(44, 64, 64, Stopwatch.GetTimestamp());
                await Task.Delay(20);
                var smallResizeMiss = pool.Capture(k2, freshness: "latest", timeoutMs: 90, expectedWidth: 72, expectedHeight: 64);
                assert(smallResizeMiss == null, "B02.small: requesting 72x64 must NOT return stale 64x64 frame");
            }

            // 4. C03.engine: Real InputEngine with HUD enabled + AcquireDesktopLease=null MUST fail-closed (broker_unavailable), never bypassing locally!
            var engHud = new SimpleHud { Enabled = true, LeaseProvider = (_, _, _, _) => null };
            var engWins = new SimpleFocusWindowBackend();
            var engWin = engWins.Add(0x3333, 88, "ChromeApp", "Tab", fg: false);
            var realEngine = new InputEngine(engWins, engHud, new FakeOwnershipSource(), isBrokerExecutor: false);
            var engineRes = realEngine.Hotkey(engWin.Hwnd, "Ctrl+S", mode: "foreground");
            assert(!engineRes.Success && engineRes.ErrorCode == "broker_unavailable" && engWins.FocusHistory.Count == 0,
                $"C03.engine: real InputEngine must fail-closed with broker_unavailable when Broker v2 lease is null, got {engineRes.ErrorCode}");

            // 5. B04.binding: Cross-window batch pinned to Window A (seq=3) after Window B (seq=900) passes afterFrameSequence=3, NEVER 900!
            var seqCap = new RecordingSeqCapture();
            var seqWins = new SimpleFocusWindowBackend();
            var winA = seqWins.Add(0x4100, 91, "WinA", "Window A", fg: false);
            var winB = seqWins.Add(0x4200, 92, "WinB", "Window B", fg: true);
            seqCap.SeqByHwnd[winA.Hwnd] = 3;
            seqCap.SeqByHwnd[winB.Hwnd] = 900;
            var seqSession = new PilotSession(seqWins, seqCap, new NoopUia(), new NoopInput(), new SimpleHud());
            var snapA = await seqSession.SnapshotAsync(new SnapshotOptions { Window = "WinA", IncludeScreenshot = false, IncludeOcr = "always" });
            var snapB = await seqSession.SnapshotAsync(new SnapshotOptions { Window = "WinB", IncludeScreenshot = false, IncludeOcr = "always" });
            assert(snapA.FrameSequence == 3 && snapB.FrameSequence == 900, "Pre-batch sequences set");
            seqCap.LastAfterSeq = -1;
            var seqBatch = await seqSession.ExecuteBatchAsync(
                [new BatchStep { Action = "click", X = 10, Y = 10, DelayAfterMs = 0 }],
                snapshotId: snapA.SnapshotId,
                snapshotAfter: true,
                finalSnapshotOptions: new SnapshotOptions { IncludeScreenshot = true, IncludeOcr = "never" });
            assert(seqBatch.Success && seqCap.LastAfterSeq == 3,
                $"B04.binding: snapshotAfter for Window A must use Window A seq=3 (not Window B seq=900), got {seqCap.LastAfterSeq}");
        });

        await runAsync("Round-2 Boundary Regressions (X02-X07, X09, X12, X13 & Broker-Executed Focus/Restore)", async () =>
        {
            // 1. X02.clockCorrection & X13.clockWatchdog: UTC +5s before lease then -60s after lease -> monotonic lease STILL expires!
            foreach (bool enableWatchdog in new[] { false, true })
            {
                int utcOffsetMs = 0;
                using var clkBroker = new WinPilotBroker(
                    new FakeOwnershipSource(),
                    utcNowProvider: () => DateTime.UtcNow.AddMilliseconds(Volatile.Read(ref utcOffsetMs)),
                    enableWatchdog: enableWatchdog);
                var reg = clkBroker.RegisterSession("BaiXu", null, 0, 0, attachOsProcessExitWatch: false);
                Volatile.Write(ref utcOffsetMs, 5000);
                var lease = clkBroker.AcquireDesktopLease(reg.SessionId!, clkBroker.InstanceId, new IntPtr(42), 71, "Review", 300);
                assert(lease.Ok, $"Clock test (watchdog={enableWatchdog}) lease acquire");
                Volatile.Write(ref utcOffsetMs, -55000);
                await Task.Delay(420);
                var tok = new ExecutionAuthorityToken
                {
                    BrokerInstanceId = clkBroker.InstanceId, SessionId = reg.SessionId!,
                    LeaseId = lease.LeaseId!, LeaseEpoch = lease.LeaseEpoch,
                    CapturedUserInputEpoch = lease.UserInputEpoch, TargetHwnd = new IntPtr(42), TargetPid = 71
                };
                int calls = 0;
                var exec = clkBroker.ExecuteForegroundAuthoritative(tok, "click", () => { calls++; return new ActionResult { Success = true }; });
                assert(!exec.Success && calls == 0 && exec.ErrorCode == "lease_expired",
                    $"X02/X13 (watchdog={enableWatchdog}): +5s then -60s UTC must still expire monotonically, got ok={exec.Success}, code={exec.ErrorCode}");
            }

            // 2. X03.expiredRestore & X05.bgRestore: Expired batch lease or BG-lock during last step MUST NOT restore focus!
            using (var b = new WinPilotBroker(new FakeOwnershipSource(), enableWatchdog: false))
            {
                var wins = new SimpleFocusWindowBackend();
                wins.Add(41, 70, "Original", "Orig", fg: true);
                wins.Add(42, 71, "Review", "Rev", fg: false);
                var reg = b.RegisterSession("BaiXu", null, 0, 0, attachOsProcessExitWatch: false);
                var hud = new BrokerBackedHud(b, reg.SessionId!, "BaiXu");
                var input = new NoopInput();
                var s = new PilotSession(wins, new NoopCapture(), new NoopUia(), input, hud);

                // X03: TTL=250ms, step DelayAfterMs=400ms -> lease expired -> FocusRestored MUST be false!
                var x03 = await s.ExecuteBatchAsync(
                    [new BatchStep { Action = "click", X = 8, Y = 8, DelayAfterMs = 400 }],
                    window: "Review", snapshotAfter: false,
                    focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 250 });
                assert(x03.FocusRestored == false && wins.FocusHistory.Count == 1,
                    $"X03.expiredRestore: expected 1 focus call & FocusRestored=false, got calls={wins.FocusHistory.Count}, restored={x03.FocusRestored}");

                // X05: User toggles BackgroundOnlyLock during last step -> FocusRestored MUST be false!
                wins.FocusHistory.Clear();
                wins.FocusWindow(new IntPtr(41));
                wins.FocusHistory.Clear();
                input.BeforeStep = () => b.TriggerUserBackgroundLockToggle();
                var x05 = await s.ExecuteBatchAsync(
                    [new BatchStep { Action = "click", X = 8, Y = 8, DelayAfterMs = 0 }],
                    window: "Review", snapshotAfter: false,
                    focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 2000 });
                input.BeforeStep = null;
                assert(x05.FocusRestored == false && wins.FocusHistory.Count == 1,
                    $"X05.bgRestore: expected 1 focus call & FocusRestored=false, got calls={wins.FocusHistory.Count}, restored={x05.FocusRestored}");
            }

            // 3. X06.snapshotBusy, X07.snapshotPaused, X09.snapshotNormal: Minimized window SnapshotAsync enforces lease & single-agent pause!
            foreach (var sc in new[] { "otherAgent", "paused", "normal" })
            {
                using var b = new WinPilotBroker(new FakeOwnershipSource(), enableWatchdog: false);
                var wins = new SimpleFocusWindowBackend();
                wins.Add(41, 70, "Original", "Orig", fg: true);
                var wMin = wins.Add(42, 71, "Review", "Rev", fg: false);
                wMin.IsMinimized = true;
                var reg = b.RegisterSession("BaiXu", null, 0, 0, attachOsProcessExitWatch: false);
                var hud = new BrokerBackedHud(b, reg.SessionId!, "BaiXu");
                string? holderDuringRestore = null;
                int restoreCount = 0;
                var tracedWins = new InterceptingWindowBackend(wins, () =>
                {
                    restoreCount++;
                    holderDuringRestore = b.BuildStatusSnapshot().ActiveLease?.AgentName;
                });

                if (sc == "otherAgent")
                {
                    var rGem = b.RegisterSession("Gemini", "gemini", 0, 0, attachOsProcessExitWatch: false);
                    assert(b.AcquireDesktopLease(rGem.SessionId!, b.InstanceId, new IntPtr(41), 70, "Original", 3000).Ok, "Rival lease");
                }
                else if (sc == "paused")
                {
                    b.TriggerUserAgentPauseToggle(reg.SessionId!);
                }

                var s = new PilotSession(tracedWins, new NoopCapture(), new NoopUia(), new NoopInput(), hud);
                var snap = await s.SnapshotAsync(new SnapshotOptions { Window = "Review", IncludeUia = false, IncludeOcr = "never", IncludeScreenshot = true, Annotate = false });
                if (sc == "normal")
                {
                    assert(snap.Success && restoreCount == 1 && holderDuringRestore == "BaiXu" && b.BuildStatusSnapshot().ActiveLease == null,
                        $"X09.snapshotNormal: expected 1 leased restore by BaiXu then released, count={restoreCount}, holder={holderDuringRestore}");
                }
                else
                {
                    assert(!snap.Success && restoreCount == 0,
                        $"X06/X07 ({sc}): minimized restore MUST be blocked, got success={snap.Success}, restoreCount={restoreCount}, code={snap.ErrorCode}");
                }
            }

            // 4. X04.staleStep & X12.pipeHandoff + Broker-Executed Atomic Focus/Restore over real private v2 pipe!
            string pipe = $"WinPilot.Broker.X12.{Guid.NewGuid():N}";
            using (var b = new WinPilotBroker(new FakeOwnershipSource(), enableWatchdog: true))
            {
                var wins = new SimpleFocusWindowBackend();
                wins.Add(41, 70, "Original", "A", fg: true);
                wins.Add(42, 71, "Review", "B", fg: false);

                using var srv = new BrokerPipeServer(b, (req, tok, abortCheck) =>
                {
                    if (abortCheck() is string code) return new ActionResult { Success = false, Action = req.InputAction ?? "focus", ErrorCode = code };
                    if (req.InputAction == "focus")
                    {
                        bool ok = wins.FocusWindow(tok.TargetHwnd);
                        return new ActionResult { Success = ok, Action = "focus", Delivery = "broker_foreground" };
                    }
                    if (req.InputAction == "restore_focus" && !string.IsNullOrWhiteSpace(req.RestoreHwndHex) && WindowManager.TryParseHwnd(req.RestoreHwndHex, out var rh))
                    {
                        bool ok = wins.ForegroundHwnd == tok.TargetHwnd && wins.FocusWindow(rh);
                        return new ActionResult { Success = ok, Action = "restore_focus", Delivery = "broker_foreground", FocusRestored = ok };
                    }
                    return new ActionResult { Success = true, Action = req.InputAction ?? "noop" };
                }, pipeName: pipe);
                srv.Start();
                await Task.Delay(40);

                using var oldClient = new BrokerClient(pipe) { AgentName = "BaiXu" };
                using var nextClient = new BrokerClient(pipe) { AgentName = "Gemini" };
                assert(oldClient.TryEnsureConnected(1000) && nextClient.TryEnsureConnected(1000), "Both private v2 clients connected");

                var hud = new BrokerBackedHud(b, oldClient.SessionId!, "BaiXu", oldClient, supportsBrokerWindowActions: true);
                var s = new PilotSession(wins, new NoopCapture(), new NoopUia(), new NoopInput(), hud);

                var pending = s.ExecuteBatchAsync(
                    [new BatchStep { Action = "focus", DelayAfterMs = 600 }, new BatchStep { Action = "focus", DelayAfterMs = 0 }],
                    window: "Review", snapshotAfter: false,
                    focusPolicy: new FocusPolicy { Scope = "step", Restore = "never", MaxLeaseMs = 250 });

                await Task.Delay(50);
                assert(wins.FocusHistory.Count == 1 && wins.ForegroundHwnd == new IntPtr(42), "Step 1 focused 42 under live lease");
                assert(nextClient.AcquireLease(new IntPtr(41), 70, "Original", 3000)?.ErrorCode == "lease_busy", "Rival blocked before expiry");

                await Task.Delay(320); // > 250ms TTL
                var succ = nextClient.AcquireLease(new IntPtr(41), 70, "Original", 3000);
                assert(succ?.Ok == true, "Gemini acquires after BaiXu lease expired");
                wins.FocusWindow(new IntPtr(41));

                var oldResult = await pending;
                var liveSt = nextClient.Send(new BrokerRequest { Type = "get_status" })?.Status;
                assert(!oldResult.Success && wins.ForegroundHwnd == new IntPtr(41) && liveSt?.ActiveLease?.SessionId == nextClient.SessionId,
                    $"X12.pipeHandoff: old batch must fail without touching fg=41, success={oldResult.Success}, code={oldResult.ErrorCode}, fg={wins.ForegroundHwnd}, owner={liveSt?.ActiveLease?.AgentName}");
            }
        });

        await runAsync("Round-3 P0-B Regressions: Post-acquire pipe drop fails closed (Y06-Y08) without local fallback", async () =>
        {
            // 1. HudClient.SupportsBrokerWindowActions is static on Enabled (NEVER flips false when pipe drops!)
            using (var hudClient = new HudClient { Enabled = true })
            {
                assert(hudClient.SupportsBrokerWindowActions, "HudClient(Enabled=true) must keep SupportsBrokerWindowActions=true even when disconnected");
                var droppedExec = hudClient.ExecuteForegroundThroughBroker(new BrokerRequest
                {
                    Type = "exec_input", BrokerInstanceId = "dead_inst", LeaseId = "dead_lease", InputAction = "focus"
                }, 100);
                assert(droppedExec == null, "Disconnected HudClient with prior LeaseId/BrokerInstanceId must fail closed immediately");
            }
            using (var headlessClient = new HudClient { Enabled = false })
            {
                assert(!headlessClient.SupportsBrokerWindowActions, "HudClient(Enabled=false) must report SupportsBrokerWindowActions=false");
            }

            // 2. Y06.dropControl, Y07.dropSnapshot, Y08.dropBatch — tested BOTH with SupportsBrokerWindowActions=true AND false (defense-in-depth)!
            foreach (bool flipCapFalse in new[] { false, true })
            {
                foreach (var kind in new[] { "dropControl", "dropSnapshot", "dropBatch" })
                {
                    string dropPipe = $"WinPilot.Broker.Drop.{Guid.NewGuid():N}";
                    using var b = new WinPilotBroker(new FakeOwnershipSource(), enableWatchdog: false);
                    var localWins = new SimpleFocusWindowBackend();
                    localWins.Add(41, 70, "Original", "A", fg: true);
                    var wRev = localWins.Add(42, 71, "Review", "B", fg: false);
                    if (kind == "dropSnapshot") wRev.IsMinimized = true;

                    int restoreCalls = 0;
                    var tracedLocal = new InterceptingWindowBackend(localWins, () => restoreCalls++);
                    int brokerExecs = 0;
                    using var srv = new BrokerPipeServer(b, (req, tok, _) =>
                    {
                        Interlocked.Increment(ref brokerExecs);
                        return new ActionResult { Success = true, Action = req.InputAction ?? "focus" };
                    }, pipeName: dropPipe);
                    srv.Start();
                    await Task.Delay(35);

                    using var client = new BrokerClient(dropPipe) { AgentName = "BaiXu" };
                    assert(client.TryEnsureConnected(1000), $"{kind}: connect");
                    var hud = new BrokerBackedHud(b, client.SessionId!, "BaiXu", client, supportsBrokerWindowActions: true);
                    hud.AfterAcquire = () =>
                    {
                        srv.Dispose();
                        SpinWait.SpinUntil(() => b.BuildStatusSnapshot().ActiveLease == null, 1500);
                        _ = client.Send(new BrokerRequest { Type = "heartbeat" }, 150);
                        if (flipCapFalse) hud.MutableSupportsBrokerWindowActions = false;
                    };

                    var s = new PilotSession(tracedLocal, new NoopCapture(), new NoopUia(), new NoopInput(), hud);
                    if (kind == "dropControl")
                    {
                        var r = s.WindowControl("focus", window: "Review");
                        assert(!r.Success && localWins.FocusHistory.Count == 0 && brokerExecs == 0,
                            $"Y06.dropControl (flip={flipCapFalse}): must fail closed with 0 local/broker calls, ok={r.Success}, local={localWins.FocusHistory.Count}, broker={brokerExecs}");
                    }
                    else if (kind == "dropSnapshot")
                    {
                        var sn = await s.SnapshotAsync(new SnapshotOptions { Window = "Review", IncludeUia = false, IncludeOcr = "never", IncludeScreenshot = true, Annotate = false });
                        assert(!sn.Success && restoreCalls == 0 && brokerExecs == 0,
                            $"Y07.dropSnapshot (flip={flipCapFalse}): must fail closed with 0 local/broker restores, ok={sn.Success}, local={restoreCalls}, broker={brokerExecs}");
                    }
                    else
                    {
                        var br = await s.ExecuteBatchAsync(
                            [new BatchStep { Action = "click", X = 8, Y = 8, DelayAfterMs = 0 }],
                            window: "Review", snapshotAfter: false,
                            focusPolicy: new FocusPolicy { Scope = "batch", Restore = "if_safe", MaxLeaseMs = 3000 });
                        assert(!br.Success && localWins.FocusHistory.Count == 0 && brokerExecs == 0,
                            $"Y08.dropBatch (flip={flipCapFalse}): must fail closed with 0 local/broker focuses, ok={br.Success}, local={localWins.FocusHistory.Count}, broker={brokerExecs}");
                    }
                }
            }
        });
    }

    private sealed class InterceptingWindowBackend(SimpleFocusWindowBackend inner, Action onRestore) : IWindowBackend
    {
        public List<WindowInfoModel> ListWindows(bool includeMinimized = true, string? filter = null) => inner.ListWindows(includeMinimized, filter);
        public WindowInfoModel? ResolveWindow(string? selector) => inner.ResolveWindow(selector);
        public WindowInfoModel? BuildWindowInfo(IntPtr hWnd) => inner.BuildWindowInfo(hWnd);
        public WindowInfoModel? GetForegroundWindowInfo() => inner.GetForegroundWindowInfo();
        public bool IsWindowAlive(IntPtr hWnd, int expectedProcessId = 0) => inner.IsWindowAlive(hWnd, expectedProcessId);
        public bool FocusWindow(IntPtr hWnd) => inner.FocusWindow(hWnd);
        public bool SetWindowState(IntPtr hWnd, string state)
        {
            if (state == "restore") onRestore();
            return inner.SetWindowState(hWnd, state);
        }
        public bool MoveResizeWindow(IntPtr hWnd, int x, int y, int width, int height) => inner.MoveResizeWindow(hWnd, x, y, width, height);
        public (bool ok, int pid, string message) LaunchApp(string target, string? arguments = null, bool background = false) => inner.LaunchApp(target, arguments, background);
    }

    private sealed class BrokerBackedHud(WinPilotBroker broker, string sessionId, string agentName, BrokerClient? pipe = null, bool supportsBrokerWindowActions = false) : IHudBackend
    {
        public string AgentName { get; set; } = agentName;
        public string CursorTheme { get; set; } = CursorThemeResolver.Resolve(agentName);
        public string? LanguageOverride { get; set; }
        public bool Enabled { get; set; } = true;
        public string? SessionId => sessionId;
        public string? BrokerInstanceId => broker.InstanceId;
        public long LastKnownLeaseEpoch => broker.LeaseEpoch;
        public long LastKnownUserInputEpoch => broker.UserInputEpoch;
        public bool MutableSupportsBrokerWindowActions { get; set; } = supportsBrokerWindowActions;
        public bool SupportsBrokerWindowActions => MutableSupportsBrokerWindowActions;
        public Action? AfterAcquire { get; set; }
        public HudStatusResponse? GetStatus() => pipe != null ? pipe.Send(new BrokerRequest { Type = "get_status" })?.Status : broker.BuildStatusSnapshot();
        public HudStatusResponse? GetGuardStatus() => GetStatus();
        public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300) => GetStatus();
        public BrokerResponse? AcquireDesktopLease(IntPtr h, int pid, string? proc, int ttlMs = 3000)
        {
            var resp = pipe != null ? pipe.AcquireLease(h, pid, proc, ttlMs) : broker.AcquireDesktopLease(sessionId, broker.InstanceId, h, pid, proc, ttlMs);
            AfterAcquire?.Invoke();
            return resp;
        }
        public void ReleaseDesktopLease(string? leaseId)
        {
            if (pipe != null) pipe.ReleaseLease(leaseId);
            else broker.ReleaseDesktopLease(sessionId, leaseId, broker.InstanceId);
        }
        public BrokerResponse? ExecuteForegroundThroughBroker(BrokerRequest request, int timeoutMs = 10000)
            => pipe != null ? pipe.ExecuteForegroundInput(request, timeoutMs) : null;
        public void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyCursorVisual(string actionText, string modeLabel, int screenX, int screenY, RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void NotifyClickVisual(string actionText, string modeLabel, int screenX, int screenY, string button = "left", RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null) { }
        public void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null) { }
        public void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null) { }
    }

    private sealed class RecordingSeqCapture : ICaptureBackend
    {
        public bool IsWgcSupported => true;
        public readonly Dictionary<IntPtr, long> SeqByHwnd = new();
        public long? LastAfterSeq;
        public CaptureFrame CaptureWindow(IntPtr hWnd, string preferredMethod = "auto", string? processName = null)
            => CaptureWindow(hWnd, new CaptureRequestOptions(preferredMethod, processName));
        public CaptureFrame CaptureWindow(IntPtr hWnd, CaptureRequestOptions options)
        {
            LastAfterSeq = options.AfterFrameSequence;
            long seq = SeqByHwnd.TryGetValue(hWnd, out var s) ? s : 1;
            byte[] b = new byte[16 * 16 * 4];
            var bmp = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, b, 64);
            bmp.Freeze();
            return new CaptureFrame { Bitmap = bmp, BoundsScreen = new RectBox(0, 0, 800, 600), Method = "wgc", RawBgra = b, RawWidth = 16, RawHeight = 16, FrameSequence = seq };
        }
        public CaptureFrame CaptureMonitor(int? monitorIndex = null) => CaptureWindow(IntPtr.Zero);
    }
}
