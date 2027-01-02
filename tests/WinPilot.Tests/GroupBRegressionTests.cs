using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinPilot.Core.Automation;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Tests;

/// <summary>
/// Standalone synthetic offline regression suite for Group B checkpoints:
/// V02 (phase-agnostic ComputeFrameDiff), W01 (pool-lifetime monotonic WGC FrameSequence across recreation),
/// T01 (surrogate-pair-safe Unicode chunking), and T04 (standalone CR/LF/CRLF logical newlines).
/// </summary>
internal static class GroupBRegressionTests
{
    private sealed class SyntheticCaptureProducer : ICaptureProducer
    {
        private readonly object _lock = new();
        private readonly Queue<(byte tag, int w, int h, long qpc)> _frames = new();
        private int _width;
        private int _height;

        public SyntheticCaptureProducer(int w, int h)
        {
            _width = w;
            _height = h;
        }

        public bool Disposed { get; private set; }
        public int Width => _width;
        public int Height => _height;
        public event Action? FrameArrived;
        public event Action? SourceClosed;

        public void Start() { }

        public void PushFrame(byte tag, int w, int h, long? qpcTicks = null)
        {
            lock (_lock)
            {
                if (Disposed) return;
                _frames.Enqueue((tag, w, h, qpcTicks ?? Stopwatch.GetTimestamp()));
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
            gpuCopyMs = 0.2;

            lock (_lock)
            {
                if (Disposed || _frames.Count == 0) return false;
                var (tag, w, h, qpc) = _frames.Dequeue();
                capturedQpcTicks = qpc;
                byte[] bgra = new byte[w * h * 4];
                bgra[0] = tag;
                bgra[1] = tag;
                bgra[2] = tag;
                bgra[3] = 255;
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
                return true;
            }
        }

        public void Dispose()
        {
            lock (_lock) { Disposed = true; }
        }
    }

    private static CaptureFrame MakeStripeFrame(int width, int height, int stripeX, byte alpha = 255)
    {
        byte[] bgra = new byte[width * height * 4];
        for (int p = 0; p < width * height; p++)
        {
            int x = p % width;
            byte col = (byte)(stripeX < 0 ? x % 200 : (x >= stripeX && x < stripeX + 10 ? 255 : 0));
            bgra[p * 4] = col;
            bgra[p * 4 + 1] = col;
            bgra[p * 4 + 2] = col;
            bgra[p * 4 + 3] = alpha;
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
        bmp.Freeze();
        return new CaptureFrame
        {
            Bitmap = bmp,
            BoundsScreen = new RectBox(0, 0, width, height),
            Method = "wgc",
            RawBgra = bgra,
            RawWidth = width,
            RawHeight = height
        };
    }

    public static async Task RunAllAsync(Action<string, Action> run, Func<string, Func<Task>, Task> runAsync, Action<bool, string> assert)
    {
        run("V02: ComputeFrameDiff detects all 16 stripe phases without blindspots while preserving static, resize, and alpha semantics", () =>
        {
            for (int phase = 0; phase < 16; phase++)
            {
                var a = MakeStripeFrame(128, 96, phase);
                var b = MakeStripeFrame(128, 96, phase + 16);
                double diff = ScreenCapture.ComputeFrameDiff(a, b);
                assert(diff > 0.10, $"128x96 phase={phase} missed stripe shift: diff={diff:F5}");
            }

            // Also verify large-frame (>65536 px) row-staggered path across all 16 phases
            for (int phase = 0; phase < 16; phase++)
            {
                var a = MakeStripeFrame(512, 256, phase);
                var b = MakeStripeFrame(512, 256, phase + 16);
                double diff = ScreenCapture.ComputeFrameDiff(a, b);
                assert(diff > 0.02, $"512x256 phase={phase} missed stripe shift: diff={diff:F5}");
            }

            var staticA = MakeStripeFrame(128, 96, -1, alpha: 255);
            var staticDiffAlpha = MakeStripeFrame(128, 96, -1, alpha: 17);
            assert(ScreenCapture.ComputeFrameDiff(staticA, staticA) == 0.0, "Identical frames must report 0.0 diff");
            assert(ScreenCapture.ComputeFrameDiff(staticA, staticDiffAlpha) == 0.0, "Alpha-only differences must be ignored");

            var resized = MakeStripeFrame(120, 96, -1);
            assert(ScreenCapture.ComputeFrameDiff(staticA, resized) == 1.0, "Dimension mismatch must report 1.0 diff");
        });

        await runAsync("W01: CaptureSessionPool monotonic FrameSequence survives 45s idle eviction on wait & cache branches while honoring QPC floor & HWND isolation", async () =>
        {
            static async Task WaitFor(Func<bool> cond)
            {
                var sw = Stopwatch.StartNew();
                while (!cond())
                {
                    if (sw.ElapsedMilliseconds > 3000) throw new TimeoutException("W01 sync barrier timeout");
                    await Task.Delay(3);
                }
            }

            DateTime now = DateTime.UtcNow;
            var oldProd = new SyntheticCaptureProducer(64, 64);
            var freshProd = new SyntheticCaptureProducer(64, 64);
            var otherProd = new SyntheticCaptureProducer(64, 64);
            var keyA = new CaptureKey(new IntPtr(0x1001), 101, 100);
            var keyB = new CaptureKey(new IntPtr(0x2002), 202, 200);
            int keyAStarts = 0;

            using var pool = new CaptureSessionPool(
                k => k == keyB ? otherProd : (++keyAStarts == 1 ? oldProd : freshProd),
                TimeSpan.FromSeconds(30),
                () => now,
                enableIdleTimer: false);

            long priorSeq = 0;
            for (int n = 1; n <= 5; n++)
            {
                var req = Task.Run(() => pool.Capture(keyA, "fresh", timeoutMs: 1500));
                await WaitFor(() => pool.GetMetrics().FreshWaits == n);
                oldProd.PushFrame((byte)n, 64, 64);
                var f = await req;
                assert(f != null && f.FrameSequence > priorSeq, $"Initial frame {n} must advance monotonically");
                priorSeq = f!.FrameSequence;
            }

            now = now.AddSeconds(45);
            pool.TriggerIdleSweep();
            await WaitFor(() => oldProd.Disposed && pool.ActiveSessionCount == 0);

            long afterQpc = Stopwatch.GetTimestamp();
            var waitReq = Task.Run(() => pool.Capture(keyA, "after_action", afterQpc, priorSeq, timeoutMs: 1200));
            await WaitFor(() => pool.GetMetrics().FreshWaits == 6);

            // Stale frame below QPC floor must be rejected even with monotonic sequence > priorSeq
            freshProd.PushFrame(50, 64, 64, afterQpc - 10);
            await Task.Delay(30);
            assert(!waitReq.IsCompleted, "Frame before action QPC floor must not satisfy after_action waiter");

            // Frame on an unrelated HWND must not leak into keyA; use live timestamp after keyB's fresh waiter registers
            var otherReq = Task.Run(() => pool.Capture(keyB, "fresh", timeoutMs: 1200));
            await WaitFor(() => pool.GetMetrics().FreshWaits == 7);
            otherProd.PushFrame(99, 64, 64, Stopwatch.GetTimestamp());
            var otherSnap = await otherReq;
            assert(otherSnap != null && otherSnap.Key == keyB && !waitReq.IsCompleted, "Other HWND must stay isolated from keyA waiter");

            // Valid post-action frame on recreated keyA producer satisfies waiter
            long validQpc = Stopwatch.GetTimestamp();
            freshProd.PushFrame(71, 64, 64, validQpc);
            var answer = await waitReq;
            assert(answer != null && answer.Key == keyA && answer.Frame.RawBgra[0] == 71 && answer.FrameSequence > priorSeq && answer.CapturedQpcTicks >= afterQpc,
                $"Recreated producer first valid frame must satisfy waiter, got seq={answer?.FrameSequence}, prior={priorSeq}");

            // Cache-hit branch must also accept valid post-action frame with priorSeq, and reject higher QPC floor
            var cacheHit = pool.Capture(keyA, "after_action", afterQpc, priorSeq, timeoutMs: 200);
            assert(cacheHit != null && cacheHit.Frame.RawBgra[0] == 71 && cacheHit.FrameSequence == answer!.FrameSequence,
                "Cache-hit after_action branch must accept recreated monotonic frame");

            var futureMiss = pool.Capture(keyA, "after_action", validQpc + Stopwatch.Frequency, priorSeq, timeoutMs: 120);
            assert(futureMiss == null, "Cache-hit after_action branch must reject frames below requested QPC floor");
        });

        run("T01/T04: Unicode chunking preserves surrogate pairs across boundaries & short chunks and maps CR/LF/CRLF each to one logical newline", () =>
        {
            static (InputEngine.InputSendOutcome outcome, List<Win32.INPUT[]> chunks) RunPipeline(string text, int chunkChars, bool shiftEnter, bool interruptAfterFirst)
            {
                var chunks = new List<Win32.INPUT[]>();
                bool stop = false;
                var outcome = InputEngine.RunCheckedUnicodePipeline(
                    text,
                    useShiftEnterForNewlines: shiftEnter,
                    chunkChars: chunkChars,
                    inputTag: new IntPtr(0x57500017),
                    isUserInterrupted: () => stop,
                    sendChunk: part =>
                    {
                        chunks.Add(part);
                        return new InputEngine.InputSendOutcome(true);
                    },
                    sleep: _ =>
                    {
                        if (interruptAfterFirst) stop = true;
                    });
                return (outcome, chunks);
            }

            static string DecodeChunks(IEnumerable<Win32.INPUT[]> chunks) =>
                new(chunks.SelectMany(a => a)
                    .Where(v => v.u.ki.wVk == 0 && (v.u.ki.dwFlags & Win32.KEYEVENTF_KEYUP) == 0)
                    .Select(v => (char)v.u.ki.wScan)
                    .ToArray());

            static bool HasOrphanSurrogate(Win32.INPUT[] chunk)
            {
                var chars = chunk
                    .Where(v => v.u.ki.wVk == 0 && (v.u.ki.dwFlags & Win32.KEYEVENTF_KEYUP) == 0)
                    .Select(v => (char)v.u.ki.wScan)
                    .ToArray();
                for (int i = 0; i < chars.Length; i++)
                {
                    if (char.IsHighSurrogate(chars[i]))
                    {
                        if (i + 1 >= chars.Length || !char.IsLowSurrogate(chars[i + 1])) return true;
                        i++;
                    }
                    else if (char.IsLowSurrogate(chars[i]))
                    {
                        return true;
                    }
                }
                return false;
            }

            // T01: 95 ASCII + dragon emoji + ! at 96-unit limit interrupted after chunk 1
            string dragonSample = new string('x', 95) + "🐉!";
            var (interrupted, intrChunks) = RunPipeline(dragonSample, chunkChars: 96, shiftEnter: true, interruptAfterFirst: true);
            assert(!interrupted.ok && interrupted.errorCode == "user_interrupted" && intrChunks.Count == 1,
                $"Expected user_interrupted after 1 chunk, got ok={interrupted.ok}, code={interrupted.errorCode}, chunks={intrChunks.Count}");
            assert(!HasOrphanSurrogate(intrChunks[0]), "First chunk must not leave an orphan high surrogate");
            assert(intrChunks[0].All(v => v.u.ki.dwExtraInfo == new IntPtr(0x57500017)), "All events must keep inputTag");

            // Complete delivery across multiple chunk limits including extreme limit=1 and limit=2 (no infinite loop, no split surrogate)
            foreach (int limit in new[] { 96, 2, 1, 0 })
            {
                var (okRes, allChunks) = RunPipeline(dragonSample, chunkChars: limit, shiftEnter: true, interruptAfterFirst: false);
                assert(okRes.ok, $"Uninterrupted delivery with chunkChars={limit} must succeed");
                assert(allChunks.All(c => !HasOrphanSurrogate(c)), $"No chunk may split a surrogate pair (limit={limit})");
                assert(allChunks.SelectMany(c => c).All(v => v.u.ki.dwExtraInfo == new IntPtr(0x57500017)), $"All events tagged (limit={limit})");
                assert(DecodeChunks(allChunks) == dragonSample, $"Reconstructed UTF-16 stream must match exactly (limit={limit})");
            }

            // T03/T04: Standalone CR, LF, and CRLF each produce exactly 1 logical Shift+Enter with zero bare Enter
            foreach (string nl in new[] { "\r", "\n", "\r\n" })
            {
                var (res, chunks) = RunPipeline("a" + nl + "b", chunkChars: 96, shiftEnter: true, interruptAfterFirst: false);
                var seq = chunks.SelectMany(c => c).ToList();
                int shiftedEnter = 0, bareEnter = 0;
                bool shiftDown = false;
                foreach (var ev in seq)
                {
                    var k = ev.u.ki;
                    bool down = (k.dwFlags & Win32.KEYEVENTF_KEYUP) == 0;
                    if (k.wVk == 0x10) shiftDown = down;
                    if (k.wVk == 0x0D && down)
                    {
                        if (shiftDown) shiftedEnter++; else bareEnter++;
                    }
                }
                assert(res.ok && shiftedEnter == 1 && bareEnter == 0 && !shiftDown,
                    $"Single logical newline failed: shifted={shiftedEnter}, bare={bareEnter}, shiftDown={shiftDown}");
                assert(seq.All(v => v.u.ki.dwExtraInfo == new IntPtr(0x57500017)), "Newline events must carry inputTag");
            }

            // Double newlines ("\r\r", "\n\r", "\r\n\r\n") each produce exactly 2 logical newlines
            foreach (string dbl in new[] { "\r\r", "\n\r", "\r\n\r\n" })
            {
                var (res, chunks) = RunPipeline("a" + dbl + "b", chunkChars: 2, shiftEnter: true, interruptAfterFirst: false);
                int enters = chunks.SelectMany(c => c).Count(v => v.u.ki.wVk == 0x0D && (v.u.ki.dwFlags & Win32.KEYEVENTF_KEYUP) == 0);
                assert(res.ok && enters == 2, $"Expected 2 logical newlines, got {enters}");
            }

            // Chat Shift+Enter & no-auto-submit policy also holds for standalone CR
            var chatCr = TypeVerification.PlanMultilineStrategy("a\rb", "Codex", "Chrome_WidgetWin_1", "preserve", false, false, false);
            assert(chatCr.Strategy == MultilineDeliveryStrategy.ShiftEnter, $"Expected ShiftEnter for CR in chat, got {chatCr.Strategy}");
            var unknownCr = TypeVerification.PlanMultilineStrategy("a\rb", "UnknownChat", "CustomWnd", "preserve", false, false, false);
            assert(unknownCr.Strategy == MultilineDeliveryStrategy.Unsupported && unknownCr.ErrorCode == "multiline_input_unsupported",
                $"Unclassified editor with CR and allowSubmit=false must be rejected, got {unknownCr.Strategy}");
        });
    }
}
