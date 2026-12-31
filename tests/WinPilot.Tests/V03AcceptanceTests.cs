using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Automation;
using WinPilot.Core.Broker;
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
        public string? SessionId => "sess_test_01";
        public string? BrokerInstanceId => "brk_test_01";
        public long LastKnownLeaseEpoch => 7;
        public long LastKnownUserInputEpoch => 100;
        public HudStatusResponse? GetStatus() => new() { Ok = true, InstanceId = "brk_test_01", StateEpoch = 1 };
        public HudStatusResponse? GetGuardStatus() => GetStatus();
        public HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300) => GetStatus();
        public BrokerResponse? AcquireDesktopLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = 3000) => null;
        public void ReleaseDesktopLease(string? leaseId) { }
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
        run("A01: Staged UIA readback waits through 80ms delayed commit without triggering duplicate fallback", () =>
        {
            int elapsed = 0;
            var res = TypeVerification.ProbeUiaValueStaged(
                readValue: () => elapsed >= 80 ? "Hello World" : "",
                beforeVal: "",
                typedText: "Hello World",
                textMode: "replace",
                probeIncrementsMs: [15, 30, 55],
                sleep: ms => elapsed += ms);

            assert(res.Verdict == ValueReadbackVerdict.Matched, $"Expected Matched after 80ms delayed commit, got {res.Verdict}");
            assert(res.ProbesRun == 3 && res.TotalWaitMs == 100, $"Expected 3 probes (100ms), got {res.ProbesRun} ({res.TotalWaitMs}ms)");

            // Partially changed value must return PartiallyChanged (never blind fallback!)
            var partial = TypeVerification.ProbeUiaValueStaged(
                readValue: () => "Hello Wo",
                beforeVal: "",
                typedText: "Hello World",
                textMode: "replace",
                probeIncrementsMs: [15, 30, 55],
                sleep: _ => { });
            assert(partial.Verdict == ValueReadbackVerdict.PartiallyChanged && partial.ProbesRun == 1,
                $"Expected immediate PartiallyChanged stop, got {partial.Verdict} after {partial.ProbesRun}");
        });

        // --- A02 ---
        run("A02: Value readback rejects no-op write even when original field already contains target text", () =>
        {
            // Original is "Hello", requested append "Hello", field stays "Hello" -> MUST NOT verify!
            var appendNoop = TypeVerification.EvaluateValueReadback("Hello", "Hello", "Hello", "append");
            assert(appendNoop == ValueReadbackVerdict.Unchanged, $"Append no-op must be Unchanged, got {appendNoop}");

            var insertNoop = TypeVerification.EvaluateValueReadback("Hello", "Hello", "Hello", "insert");
            assert(insertNoop == ValueReadbackVerdict.Unchanged, $"Insert no-op must be Unchanged, got {insertNoop}");

            var appendOk = TypeVerification.EvaluateValueReadback("Hello", "HelloHello", "Hello", "append");
            assert(appendOk == ValueReadbackVerdict.Matched, $"Append HelloHello must match, got {appendOk}");

            var insertMiddleOk = TypeVerification.EvaluateValueReadback("AC", "ABC", "B", "insert");
            assert(insertMiddleOk == ValueReadbackVerdict.Matched, $"Insert middle must match, got {insertMiddleOk}");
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
            var ownership = new FakeOwnershipSource();
            using var broker = new WinPilotBroker(ownership, () => now, enableWatchdog: false);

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

            // C02: Simulate MCP suspended past TTL (1000ms) -> old token hard-rejected by Broker executor!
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
    }
}
