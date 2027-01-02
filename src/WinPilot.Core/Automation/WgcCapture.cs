using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinPilot.Core.Models;
using WinPilot.Core.Native;
using WinRT;

namespace WinPilot.Core.Automation;

public readonly record struct CaptureKey(IntPtr Hwnd, int ProcessId, long ProcessCreationTicks);

public enum CaptureSessionState
{
    Creating,
    Active,
    Recreating,
    Idle,
    Faulted,
    Closing,
    Disposed
}

public sealed class PooledFrameSnapshot
{
    public required CaptureKey Key { get; init; }
    public required long Generation { get; init; }
    public required long FrameSequence { get; init; }
    public required long CapturedQpcTicks { get; init; }
    public required DateTime CapturedUtc { get; init; }
    public required int ContentWidth { get; init; }
    public required int ContentHeight { get; init; }
    public required CaptureFrame Frame { get; init; }
}

public sealed record WgcCaptureMetrics(
    long ColdStarts,
    long WarmHits,
    long FreshWaits,
    long ResizesHandled,
    long IdleEvictions,
    double LastCaptureMs,
    double LastGpuCopyMs);

/// <summary>
/// Abstraction of a live per-window capture producer so the single-owner CaptureSessionPool
/// state machine (B01-B04) can run identically on real WinRT WGC and deterministic fault-injection tests.
/// </summary>
public interface ICaptureProducer : IDisposable
{
    int Width { get; }
    int Height { get; }
    event Action? FrameArrived;
    event Action? SourceClosed;
    void Start();
    /// <summary>
    /// Pulls next available frame from producer. Returns (resized=true, newW, newH) if content size changed,
    /// or returns an independently owned CaptureFrame snapshot + capture QPC timestamp.
    /// </summary>
    bool TryAcquireNextFrame(out CaptureFrame? frame, out long capturedQpcTicks, out bool resized, out int newWidth, out int newHeight, out double gpuCopyMs);
    bool Recreate(int width, int height);
}

/// <summary>
/// Single-owner WGC CaptureSessionPool engine (v0.3.0):
/// - Keyed by CaptureKey(HWND + PID + ProcessCreationTicks) so recycled HWNDs NEVER leak old frames (B03)
/// - Explicit state machine (Creating -> Active <-> Recreating | Idle -> Closing -> Disposed)
/// - Single Capture Worker owns ALL creation, recreation, frame consumption, idle eviction, and disposal (B01)
/// - Safe 8-step teardown drains InFlightCallbacks outside any global lock before disposing Session & FramePool (B01)
/// - Generation isolation drops stale frames across rapid window resizes (B02)
/// - Freshness API: "latest" | "fresh" | "after_action" with monotonic QPC + FrameSequence checks (B04)
/// - Idle eviction strictly uses LastConsumerAccessUtc (30s default), never FrameArrived time.
/// </summary>
public sealed class CaptureSessionPool : IDisposable
{
    private sealed class SessionEntry
    {
        private int _state = (int)CaptureSessionState.Creating;
        public required CaptureKey Key { get; init; }
        public required ICaptureProducer Producer { get; init; }
        public Action? FrameHandler { get; set; }
        public Action? ClosedHandler { get; set; }
        public CaptureSessionState State
        {
            get => (CaptureSessionState)Volatile.Read(ref _state);
            set => Volatile.Write(ref _state, (int)value);
        }
        public long Generation = 1;
        public long FrameSequence;
        public int ExpectedWidth;
        public int ExpectedHeight;
        public DateTime LastConsumerAccessUtc;
        public int FramePending;
        public int InFlightCallbacks;
        public readonly ManualResetEventSlim CallbacksDrained = new(true);
        public PooledFrameSnapshot? LatestFrame;
        public readonly List<FrameWaiter> Waiters = new();
    }

    private sealed class FrameWaiter
    {
        public required long MinSequence { get; init; }
        public required long MinQpcTicks { get; init; }
        public required long MinGeneration { get; init; }
        public int? RequiredWidth { get; init; }
        public int? RequiredHeight { get; init; }
        public required DateTime DeadlineUtc { get; init; }
        public required TaskCompletionSource<PooledFrameSnapshot?> Tcs { get; init; }
    }

    private abstract record PoolOp;
    private sealed record GetFrameOp(
        CaptureKey Key,
        string Freshness,
        long MinQpcTicks,
        long MinSequence,
        int MaxFrameAgeMs,
        int TimeoutMs,
        int? ExpectedWidth,
        int? ExpectedHeight,
        TaskCompletionSource<PooledFrameSnapshot?> Reply) : PoolOp;

    private sealed record FrameReadyOp(SessionEntry Entry, long Generation) : PoolOp;
    private sealed record SourceClosedOp(SessionEntry Entry) : PoolOp;
    private sealed record PruneWaitersOp(CaptureKey Key) : PoolOp;
    private sealed record SweepIdleOp() : PoolOp;
    private sealed record ShutdownOp(TaskCompletionSource<bool> Reply) : PoolOp;

    private readonly Func<CaptureKey, ICaptureProducer?> _producerFactory;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _idleTimeout;
    private readonly Channel<PoolOp> _channel;
    private readonly Dictionary<CaptureKey, SessionEntry> _entries = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<CaptureKey, byte> _knownWarmKeys = new();
    private readonly Task _workerTask;
    private readonly Timer? _idleTimer;

    private long _coldStarts;
    private long _warmHits;
    private long _freshWaits;
    private long _resizesHandled;
    private long _idleEvictions;
    private long _nextFrameSequence;
    private double _lastCaptureMs;
    private double _lastGpuCopyMs;
    private volatile bool _disposed;

    public CaptureSessionPool(
        Func<CaptureKey, ICaptureProducer?> producerFactory,
        TimeSpan? idleTimeout = null,
        Func<DateTime>? utcNowProvider = null,
        bool enableIdleTimer = true)
    {
        _producerFactory = producerFactory;
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(30);
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _channel = Channel.CreateUnbounded<PoolOp>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _workerTask = Task.Run(RunWorkerLoopAsync);
        if (enableIdleTimer)
        {
            _idleTimer = new Timer(_ => _channel.Writer.TryWrite(new SweepIdleOp()), null, 2000, 2000);
        }
    }

    public int ActiveSessionCount => Volatile.Read(ref _activeCount);
    private int _activeCount;
    public bool HasActiveKey(CaptureKey key) => _knownWarmKeys.ContainsKey(key);

    public WgcCaptureMetrics GetMetrics() => new(
        Volatile.Read(ref _coldStarts),
        Volatile.Read(ref _warmHits),
        Volatile.Read(ref _freshWaits),
        Volatile.Read(ref _resizesHandled),
        Volatile.Read(ref _idleEvictions),
        _lastCaptureMs,
        _lastGpuCopyMs);

    public PooledFrameSnapshot? Capture(
        CaptureKey key,
        string freshness = "latest",
        long? afterQpcTicks = null,
        long? afterFrameSequence = null,
        int timeoutMs = 900,
        int maxFrameAgeMs = 250,
        int? expectedWidth = null,
        int? expectedHeight = null,
        int? coldStartTimeoutMs = null)
    {
        if (_disposed || key.Hwnd == IntPtr.Zero) return null;

        var sw = Stopwatch.StartNew();
        string f = string.IsNullOrWhiteSpace(freshness) ? "latest" : freshness.Trim().ToLowerInvariant();
        long minQpc = f switch
        {
            "after_action" => afterQpcTicks ?? Stopwatch.GetTimestamp(),
            "fresh" => Stopwatch.GetTimestamp(),
            _ => 0
        };
        long minSeq = f == "after_action" ? (afterFrameSequence ?? 0) : 0;

        bool isCold = !HasActiveKey(key);
        int effectiveTimeoutMs = Math.Max(80, isCold ? Math.Max(timeoutMs, coldStartTimeoutMs ?? timeoutMs) : timeoutMs);

        var tcs = new TaskCompletionSource<PooledFrameSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_channel.Writer.TryWrite(new GetFrameOp(key, f, minQpc, minSeq, maxFrameAgeMs, effectiveTimeoutMs, expectedWidth, expectedHeight, tcs)))
            return null;

        using var cts = new CancellationTokenSource(effectiveTimeoutMs);
        try
        {
            var snap = tcs.Task.WaitAsync(cts.Token).GetAwaiter().GetResult();
            _lastCaptureMs = sw.Elapsed.TotalMilliseconds;
            return snap;
        }
        catch
        {
            // CRITICAL (B01.timeout): Mark abandoned waiter completed & notify worker to prune it immediately
            // so timed-out requests NEVER block future idle eviction!
            tcs.TrySetResult(null);
            _channel.Writer.TryWrite(new PruneWaitersOp(key));
            return null;
        }
    }

    public void TriggerIdleSweep()
    {
        if (!_disposed)
            _channel.Writer.TryWrite(new SweepIdleOp());
    }

    private async Task RunWorkerLoopAsync()
    {
        try
        {
            await foreach (var op in _channel.Reader.ReadAllAsync())
            {
                switch (op)
                {
                    case GetFrameOp req:
                        HandleGetFrame(req);
                        break;

                    case FrameReadyOp ready:
                        HandleFrameReady(ready.Entry, ready.Generation);
                        break;

                    case SourceClosedOp closed:
                        CloseEntry(closed.Entry);
                        break;

                    case PruneWaitersOp prune:
                        if (_entries.TryGetValue(prune.Key, out var pe))
                        {
                            DateTime pruneNow = _utcNow();
                            pe.Waiters.RemoveAll(w => w.Tcs.Task.IsCompleted || pruneNow >= w.DeadlineUtc);
                        }
                        break;

                    case SweepIdleOp:
                        SweepIdleEntries();
                        break;

                    case ShutdownOp shut:
                        foreach (var e in _entries.Values.ToList())
                            CloseEntry(e);
                        shut.Reply.TrySetResult(true);
                        return;
                }
            }
        }
        catch
        {
            // Worker shutdown
        }
    }

    private void HandleGetFrame(GetFrameOp req)
    {
        DateTime now = _utcNow();

        // Evict any stale entry holding the SAME HWND with a DIFFERENT PID/CreationTime immediately (B03!)
        var recycledMatches = _entries.Values
            .Where(e => e.Key.Hwnd == req.Key.Hwnd && e.Key != req.Key)
            .ToList();
        foreach (var stale in recycledMatches)
        {
            CloseEntry(stale);
        }

        if (!_entries.TryGetValue(req.Key, out var entry) ||
            entry.State is CaptureSessionState.Closing or CaptureSessionState.Disposed or CaptureSessionState.Faulted)
        {
            entry = CreateEntry(req.Key, now);
            if (entry == null)
            {
                req.Reply.TrySetResult(null);
                return;
            }
            Interlocked.Increment(ref _coldStarts);
        }

        entry.LastConsumerAccessUtc = now;
        if (entry.State == CaptureSessionState.Idle)
            entry.State = CaptureSessionState.Active;

        // Prune any timed-out / completed waiters first
        entry.Waiters.RemoveAll(w => w.Tcs.Task.IsCompleted || now >= w.DeadlineUtc);

        // Check if cached LatestFrame satisfies the freshness & exact dimension constraints (B02.small, B04.age)
        var cached = entry.LatestFrame;
        if (cached != null && entry.State == CaptureSessionState.Active)
        {
            bool sizeOk = (!req.ExpectedWidth.HasValue || Math.Abs(cached.ContentWidth - req.ExpectedWidth.Value) <= 2)
                          && (!req.ExpectedHeight.HasValue || Math.Abs(cached.ContentHeight - req.ExpectedHeight.Value) <= 2);

            double wallAgeMs = Math.Max(0.0, (now - cached.CapturedUtc).TotalMilliseconds);
            double qpcAgeMs = cached.CapturedQpcTicks > 0
                ? Math.Max(0.0, (Stopwatch.GetTimestamp() - cached.CapturedQpcTicks) * 1000.0 / Stopwatch.Frequency)
                : 0.0;
            double effectiveAgeMs = Math.Max(wallAgeMs, qpcAgeMs);

            bool freshEnough = req.Freshness switch
            {
                "latest" => effectiveAgeMs <= req.MaxFrameAgeMs,
                "fresh" => cached.CapturedQpcTicks >= req.MinQpcTicks && cached.FrameSequence > req.MinSequence,
                "after_action" => cached.CapturedQpcTicks >= req.MinQpcTicks && cached.FrameSequence > req.MinSequence,
                _ => false
            };

            if (sizeOk && freshEnough)
            {
                Interlocked.Increment(ref _warmHits);
                req.Reply.TrySetResult(cached);
                return;
            }
        }

        // Wait for a genuinely newer/matching frame on this entry
        Interlocked.Increment(ref _freshWaits);
        long waitMinSeq = req.Freshness == "fresh"
            ? Math.Max(req.MinSequence, entry.FrameSequence)
            : req.MinSequence;

        entry.Waiters.Add(new FrameWaiter
        {
            MinSequence = waitMinSeq,
            MinQpcTicks = req.MinQpcTicks,
            MinGeneration = entry.Generation,
            RequiredWidth = req.ExpectedWidth,
            RequiredHeight = req.ExpectedHeight,
            DeadlineUtc = now.AddMilliseconds(Math.Max(80, req.TimeoutMs)),
            Tcs = req.Reply
        });
    }

    private SessionEntry? CreateEntry(CaptureKey key, DateTime now)
    {
        ICaptureProducer? producer;
        try
        {
            producer = _producerFactory(key);
        }
        catch
        {
            return null;
        }
        if (producer == null) return null;

        var entry = new SessionEntry
        {
            Key = key,
            Producer = producer,
            State = CaptureSessionState.Active,
            Generation = 1,
            ExpectedWidth = producer.Width,
            ExpectedHeight = producer.Height,
            LastConsumerAccessUtc = now
        };

        entry.FrameHandler = () =>
        {
            // Lock-free callback guard: track InFlightCallbacks before touching anything (B01!)
            if (entry.State is CaptureSessionState.Closing or CaptureSessionState.Disposed)
                return;

            entry.CallbacksDrained.Reset();
            Interlocked.Increment(ref entry.InFlightCallbacks);
            try
            {
                if (entry.State is CaptureSessionState.Closing or CaptureSessionState.Disposed)
                    return;

                // Coalesce burst notifications into a single pending worker item
                if (Interlocked.Exchange(ref entry.FramePending, 1) == 0)
                {
                    long gen = Volatile.Read(ref entry.Generation);
                    _channel.Writer.TryWrite(new FrameReadyOp(entry, gen));
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref entry.InFlightCallbacks) == 0)
                    entry.CallbacksDrained.Set();
            }
        };

        entry.ClosedHandler = () =>
        {
            if (entry.State is CaptureSessionState.Closing or CaptureSessionState.Disposed)
                return;
            _channel.Writer.TryWrite(new SourceClosedOp(entry));
        };

        producer.FrameArrived += entry.FrameHandler;
        producer.SourceClosed += entry.ClosedHandler;

        try
        {
            producer.Start();
            _entries[key] = entry;
            _knownWarmKeys[key] = 1;
            Volatile.Write(ref _activeCount, _entries.Count);
            return entry;
        }
        catch
        {
            CloseEntry(entry);
            return null;
        }
    }

    private void HandleFrameReady(SessionEntry entry, long notificationGeneration)
    {
        Interlocked.Exchange(ref entry.FramePending, 0);

        if (entry.State is CaptureSessionState.Closing or CaptureSessionState.Disposed)
            return;

        // Ignore notifications from superseded generations (B02)
        if (notificationGeneration < entry.Generation)
            return;

        try
        {
            // Drain producer on the single worker thread so frame buffers return to the pool immediately
            bool got = entry.Producer.TryAcquireNextFrame(
                out var frame,
                out long capturedQpc,
                out bool resized,
                out int newW,
                out int newH,
                out double gpuCopyMs);

            if (resized)
            {
                Interlocked.Increment(ref _resizesHandled);
                entry.State = CaptureSessionState.Recreating;
                entry.Generation++;
                entry.LatestFrame = null; // NEVER serve old-size frame after resize (B02)!
                entry.ExpectedWidth = newW;
                entry.ExpectedHeight = newH;

                if (!entry.Producer.Recreate(newW, newH))
                {
                    entry.State = CaptureSessionState.Faulted;
                    CloseEntry(entry);
                    return;
                }
                entry.State = CaptureSessionState.Active;
                return;
            }

            if (!got || frame == null) return;
            _lastGpuCopyMs = gpuCopyMs;

            // Drop stale old-dimension frame only if producer itself hasn't matched expected size (B02),
            // allowing valid DWM-shadow cropping where RawWidth <= ExpectedWidth by up to shadow thickness.
            if (entry.ExpectedWidth > 0 && entry.ExpectedHeight > 0 &&
                (frame.RawWidth > entry.ExpectedWidth + 8 || frame.RawHeight > entry.ExpectedHeight + 8 ||
                 (entry.Producer.Width != entry.ExpectedWidth || entry.Producer.Height != entry.ExpectedHeight)))
            {
                return;
            }

            // Pool-lifetime monotonic frame sequence: strictly increasing within a generation
            // and comparable across idle eviction + producer recreation (W01) while preserving QPC floor checks.
            long seq = Interlocked.Increment(ref _nextFrameSequence);
            entry.FrameSequence = seq;
            var snap = new PooledFrameSnapshot
            {
                Key = entry.Key,
                Generation = entry.Generation,
                FrameSequence = seq,
                CapturedQpcTicks = capturedQpc,
                CapturedUtc = _utcNow(),
                ContentWidth = frame.RawWidth,
                ContentHeight = frame.RawHeight,
                Frame = frame
            };
            entry.LatestFrame = snap;

            // Resolve any waiters whose freshness & generation criteria are satisfied
            for (int i = entry.Waiters.Count - 1; i >= 0; i--)
            {
                var w = entry.Waiters[i];
                if (w.Tcs.Task.IsCompleted)
                {
                    entry.Waiters.RemoveAt(i);
                    continue;
                }

                bool genOk = snap.Generation >= w.MinGeneration;
                bool seqOk = snap.FrameSequence > w.MinSequence;
                bool qpcOk = snap.CapturedQpcTicks >= w.MinQpcTicks;
                bool dimOk = (!w.RequiredWidth.HasValue || Math.Abs(snap.ContentWidth - w.RequiredWidth.Value) <= 2)
                             && (!w.RequiredHeight.HasValue || Math.Abs(snap.ContentHeight - w.RequiredHeight.Value) <= 2);

                if (genOk && seqOk && qpcOk && dimOk)
                {
                    w.Tcs.TrySetResult(snap);
                    entry.Waiters.RemoveAt(i);
                }
            }
        }
        catch
        {
            entry.State = CaptureSessionState.Faulted;
            CloseEntry(entry);
        }
    }

    private void SweepIdleEntries()
    {
        DateTime now = _utcNow();
        var toEvict = new List<SessionEntry>();
        foreach (var entry in _entries.Values)
        {
            // Prune timed-out / completed waiters BEFORE checking idle eligibility (B01.timeout!)
            for (int i = entry.Waiters.Count - 1; i >= 0; i--)
            {
                var w = entry.Waiters[i];
                if (w.Tcs.Task.IsCompleted || now >= w.DeadlineUtc)
                {
                    w.Tcs.TrySetResult(null);
                    entry.Waiters.RemoveAt(i);
                }
            }

            // Evict strictly based on LastConsumerAccessUtc (NOT last FrameArrived time!)
            if ((now - entry.LastConsumerAccessUtc) >= _idleTimeout && entry.Waiters.Count == 0)
            {
                entry.State = CaptureSessionState.Idle;
                toEvict.Add(entry);
            }
        }

        foreach (var e in toEvict)
        {
            Interlocked.Increment(ref _idleEvictions);
            CloseEntry(e);
        }
    }

    /// <summary>
    /// Strict 8-step safe teardown (B01):
    /// 1. Atomically mark Closing (blocks new callbacks/borrows)
    /// 2. Remove from active table
    /// 3. Cancel pending waiters
    /// 4. Unsubscribe FrameArrived & SourceClosed
    /// 5. Wait for in-flight callbacks to drain to 0 (never under any global lock!)
    /// 6. Dispose producer (Session then FramePool)
    /// 7. Clear LatestFrame cache
    /// 8. Mark Disposed
    /// </summary>
    private void CloseEntry(SessionEntry entry)
    {
        if (entry.State == CaptureSessionState.Disposed) return;

        // Step 1
        entry.State = CaptureSessionState.Closing;

        // Step 2
        if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
        {
            _entries.Remove(entry.Key);
            _knownWarmKeys.TryRemove(entry.Key, out _);
            Volatile.Write(ref _activeCount, _entries.Count);
        }

        // Step 3
        foreach (var w in entry.Waiters)
            w.Tcs.TrySetResult(null);
        entry.Waiters.Clear();

        // Step 4
        if (entry.FrameHandler != null)
        {
            try { entry.Producer.FrameArrived -= entry.FrameHandler; } catch { }
            entry.FrameHandler = null;
        }
        if (entry.ClosedHandler != null)
        {
            try { entry.Producer.SourceClosed -= entry.ClosedHandler; } catch { }
            entry.ClosedHandler = null;
        }

        // Step 5: Drain in-flight callbacks cleanly before disposing underlying WinRT/D3D11 resources
        if (Volatile.Read(ref entry.InFlightCallbacks) > 0)
        {
            entry.CallbacksDrained.Wait(500);
        }

        // Step 6
        try { entry.Producer.Dispose(); } catch { }

        // Step 7 & 8
        entry.LatestFrame = null;
        entry.State = CaptureSessionState.Disposed;
        try { entry.CallbacksDrained.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleTimer?.Dispose();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_channel.Writer.TryWrite(new ShutdownOp(tcs)))
        {
            try { tcs.Task.Wait(1500); } catch { }
        }
        _channel.Writer.TryComplete();
        try { _workerTask.Wait(500); } catch { }
    }
}

/// <summary>
/// Native Windows.Graphics.Capture (WGC) pooled GPU window capture (v0.3.0).
/// Reuses active Direct3D11CaptureFramePool + GraphicsCaptureSession per (HWND, PID, CreationTime)
/// via CaptureSessionPool for ~20-50ms warm snapshots while guaranteeing zero COM races or stale post-action frames.
/// </summary>
public sealed class WgcCapture : IDisposable
{
    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const int D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private readonly object _deviceLock = new();
    private IntPtr _d3dDevicePtr;
    private IntPtr _d3dContextPtr;
    private IDirect3DDevice? _winrtDevice;
    private readonly CaptureSessionPool _sessionPool;

    [ComImport]
    [System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [System.Runtime.InteropServices.Guid("F2CDD966-22AE-5EA1-9596-39289448C705")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface IGraphicsCaptureSession3
    {
        [PreserveSig]
        int get_IsBorderRequired([MarshalAs(UnmanagedType.U1)] out bool value);

        [PreserveSig]
        int put_IsBorderRequired([MarshalAs(UnmanagedType.U1)] bool value);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);

    public WgcCapture()
    {
        _sessionPool = new CaptureSessionPool(CreateWinRtProducer, TimeSpan.FromSeconds(30));
    }

    public bool IsSupported
    {
        get
        {
            try { return GraphicsCaptureSession.IsSupported(); }
            catch { return false; }
        }
    }

    public WgcCaptureMetrics GetMetrics() => _sessionPool.GetMetrics();

    public CaptureFrame? TryCaptureWindow(
        IntPtr hWnd,
        int timeoutMs = 900,
        string freshness = "latest",
        long? afterQpcTicks = null,
        long? afterFrameSequence = null)
    {
        if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd) || Win32.IsIconic(hWnd))
            return null;

        try
        {
            if (!IsSupported) return null;

            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            long creationTicks = Win32.TryGetProcessCreationTicks(pid);
            var key = new CaptureKey(hWnd, (int)pid, creationTicks);
            var winRect = Win32.GetAccurateWindowRect(hWnd);

            var snap = _sessionPool.Capture(
                key,
                freshness: freshness,
                afterQpcTicks: afterQpcTicks,
                afterFrameSequence: afterFrameSequence,
                timeoutMs: timeoutMs,
                maxFrameAgeMs: 250,
                expectedWidth: winRect.Width > 0 ? winRect.Width : null,
                expectedHeight: winRect.Height > 0 ? winRect.Height : null,
                coldStartTimeoutMs: 900);

            if (snap == null) return null;
            return new CaptureFrame
            {
                Bitmap = snap.Frame.Bitmap,
                BoundsScreen = snap.Frame.BoundsScreen,
                Method = snap.Frame.Method,
                RawBgra = snap.Frame.RawBgra,
                RawWidth = snap.Frame.RawWidth,
                RawHeight = snap.Frame.RawHeight,
                FrameSequence = snap.FrameSequence,
                CapturedQpcTicks = snap.CapturedQpcTicks
            };
        }
        catch
        {
            return null;
        }
    }

    private ICaptureProducer? CreateWinRtProducer(CaptureKey key)
    {
        if (key.Hwnd == IntPtr.Zero || !Win32.IsWindow(key.Hwnd) || Win32.IsIconic(key.Hwnd))
            return null;

        var device = EnsureDevice();
        if (device == null) return null;

        var item = CreateItemForWindow(key.Hwnd);
        if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
            return null;

        return new WinRtWgcProducer(key.Hwnd, device, item);
    }

    private sealed class WinRtWgcProducer : ICaptureProducer
    {
        private readonly IntPtr _hWnd;
        private readonly IDirect3DDevice _device;
        private readonly GraphicsCaptureItem _item;
        private readonly Direct3D11CaptureFramePool _pool;
        private readonly GraphicsCaptureSession _session;
        private SizeInt32 _poolSize;
        private bool _disposed;

        public event Action? FrameArrived;
        public event Action? SourceClosed;

        public int Width => _poolSize.Width;
        public int Height => _poolSize.Height;

        public WinRtWgcProducer(IntPtr hWnd, IDirect3DDevice device, GraphicsCaptureItem item)
        {
            _hWnd = hWnd;
            _device = device;
            _item = item;
            _poolSize = item.Size;

            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                1,
                _poolSize);

            _session = _pool.CreateCaptureSession(_item);
            TryDisableYellowBorderAndCursor(_session);

            _pool.FrameArrived += OnPoolFrameArrived;
            _item.Closed += OnItemClosed;
        }

        public void Start() => _session.StartCapture();

        private void OnPoolFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            if (!_disposed) FrameArrived?.Invoke();
        }

        private void OnItemClosed(GraphicsCaptureItem sender, object args)
        {
            if (!_disposed) SourceClosed?.Invoke();
        }

        public bool Recreate(int width, int height)
        {
            if (_disposed || width <= 0 || height <= 0) return false;
            try
            {
                _poolSize = new SizeInt32 { Width = width, Height = height };
                _pool.Recreate(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, _poolSize);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool TryAcquireNextFrame(
            out CaptureFrame? frame,
            out long capturedQpcTicks,
            out bool resized,
            out int newWidth,
            out int newHeight,
            out double gpuCopyMs)
        {
            frame = null;
            capturedQpcTicks = Stopwatch.GetTimestamp();
            resized = false;
            newWidth = _poolSize.Width;
            newHeight = _poolSize.Height;
            gpuCopyMs = 0;

            if (_disposed) return false;

            using var wgcFrame = _pool.TryGetNextFrame();
            if (wgcFrame?.Surface == null) return false;

            // Convert WGC SystemRelativeTime (100ns ticks from QPC epoch) to Stopwatch QPC ticks cleanly
            // while conservatively never reporting a timestamp newer than current QPC.
            long nowQpc = Stopwatch.GetTimestamp();
            long wgcQpc = ConvertRelativeTimeToQpcTicks(wgcFrame.SystemRelativeTime);
            capturedQpcTicks = wgcQpc > 0 && wgcQpc <= nowQpc ? wgcQpc : nowQpc;

            var contentSize = wgcFrame.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
                return false;

            if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
            {
                resized = true;
                newWidth = contentSize.Width;
                newHeight = contentSize.Height;
                return false;
            }

            var copySw = Stopwatch.StartNew();
            using var rawSb = SoftwareBitmap.CreateCopyFromSurfaceAsync(wgcFrame.Surface).AsTask().GetAwaiter().GetResult();
            using var bgraSb = rawSb.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                ? rawSb
                : SoftwareBitmap.Convert(rawSb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            int surfW = bgraSb.PixelWidth;
            int surfH = bgraSb.PixelHeight;
            if (surfW <= 0 || surfH <= 0) return false;

            byte[] fullBuf = new byte[surfW * surfH * 4];
            bgraSb.CopyToBuffer(fullBuf.AsBuffer());
            gpuCopyMs = copySw.Elapsed.TotalMilliseconds;

            // Clip to valid ContentSize region (surface can exceed ContentSize right after window shrink!)
            int validW = Math.Min(surfW, contentSize.Width);
            int validH = Math.Min(surfH, contentSize.Height);
            byte[] validBuf = (validW == surfW && validH == surfH)
                ? fullBuf
                : ScreenCapture.CropBgra(fullBuf, surfW, surfH, 0, 0, validW, validH);

            for (int i = 3; i < validBuf.Length; i += 4) validBuf[i] = 255;

            var winRect = Win32.GetAccurateWindowRect(_hWnd);
            Win32.GetWindowRect(_hWnd, out var rawRect);

            int cropX = 0, cropY = 0, cropW = validW, cropH = validH;
            if (winRect.Width > 0 && winRect.Height > 0 && rawRect.Width > 0 && rawRect.Height > 0 &&
                Math.Abs(validW - rawRect.Width) <= 4 && Math.Abs(validH - rawRect.Height) <= 4 &&
                (winRect.Width < validW || winRect.Height < validH))
            {
                cropX = Math.Clamp(winRect.Left - rawRect.Left, 0, Math.Max(0, validW - 1));
                cropY = Math.Clamp(winRect.Top - rawRect.Top, 0, Math.Max(0, validH - 1));
                cropW = Math.Clamp(winRect.Width, 1, validW - cropX);
                cropH = Math.Clamp(winRect.Height, 1, validH - cropY);
                validBuf = ScreenCapture.CropBgra(validBuf, validW, validH, cropX, cropY, cropW, cropH);
            }

            var bounds = (winRect.Width > 0 && winRect.Height > 0)
                ? new RectBox(winRect.Left, winRect.Top, cropW, cropH)
                : new RectBox(rawRect.Left, rawRect.Top, cropW, cropH);

            var bmp = BitmapSource.Create(cropW, cropH, 96, 96, PixelFormats.Bgra32, null, validBuf, cropW * 4);
            bmp.Freeze();

            frame = new CaptureFrame
            {
                Bitmap = bmp,
                BoundsScreen = bounds,
                Method = "wgc",
                RawBgra = validBuf,
                RawWidth = cropW,
                RawHeight = cropH,
                CapturedQpcTicks = capturedQpcTicks
            };
            return true;
        }

        private static long ConvertRelativeTimeToQpcTicks(TimeSpan systemRelativeTime)
        {
            if (systemRelativeTime <= TimeSpan.Zero) return 0;
            // TimeSpan.Ticks uses 10,000,000 ticks/sec; Stopwatch.Frequency is typically 10,000,000 on modern Windows.
            if (Stopwatch.Frequency == TimeSpan.TicksPerSecond)
                return systemRelativeTime.Ticks;
            return (long)(systemRelativeTime.TotalSeconds * Stopwatch.Frequency);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _pool.FrameArrived -= OnPoolFrameArrived; } catch { }
            try { _item.Closed -= OnItemClosed; } catch { }
            // Strict disposal order: Session FIRST, then FramePool!
            try { _session.Dispose(); } catch { }
            try { _pool.Dispose(); } catch { }
        }
    }

    private IDirect3DDevice? EnsureDevice()
    {
        lock (_deviceLock)
        {
            if (_winrtDevice != null) return _winrtDevice;

            int hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                IntPtr.Zero, 0,
                D3D11_SDK_VERSION,
                out _d3dDevicePtr,
                out _,
                out _d3dContextPtr);

            if (hr < 0 || _d3dDevicePtr == IntPtr.Zero)
            {
                hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_WARP,
                    IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    IntPtr.Zero, 0,
                    D3D11_SDK_VERSION,
                    out _d3dDevicePtr,
                    out _,
                    out _d3dContextPtr);
                if (hr < 0 || _d3dDevicePtr == IntPtr.Zero) return null;
            }

            Guid dxgiIid = IidDxgiDevice;
            int qiHr = Marshal.QueryInterface(_d3dDevicePtr, in dxgiIid, out IntPtr dxgiDevicePtr);
            if (qiHr < 0 || dxgiDevicePtr == IntPtr.Zero) return null;

            try
            {
                int wrapHr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out IntPtr inspectablePtr);
                if (wrapHr < 0 || inspectablePtr == IntPtr.Zero) return null;
                try
                {
                    _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectablePtr);
                    return _winrtDevice;
                }
                finally
                {
                    Marshal.Release(inspectablePtr);
                }
            }
            finally
            {
                Marshal.Release(dxgiDevicePtr);
            }
        }
    }

    private static GraphicsCaptureItem? CreateItemForWindow(IntPtr hWnd)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        Guid itemIid = IidGraphicsCaptureItem;
        int hr = interop.CreateForWindow(hWnd, ref itemIid, out IntPtr itemPtr);
        if (hr < 0 || itemPtr == IntPtr.Zero) return null;
        try
        {
            return MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }

    private static void TryDisableYellowBorderAndCursor(GraphicsCaptureSession session)
    {
        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
                session.IsCursorCaptureEnabled = false;
        }
        catch { }

        try
        {
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                var session3 = session.As<IGraphicsCaptureSession3>();
                session3.put_IsBorderRequired(false);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _sessionPool.Dispose();
        lock (_deviceLock)
        {
            _winrtDevice?.Dispose();
            _winrtDevice = null;
            if (_d3dContextPtr != IntPtr.Zero) { Marshal.Release(_d3dContextPtr); _d3dContextPtr = IntPtr.Zero; }
            if (_d3dDevicePtr != IntPtr.Zero) { Marshal.Release(_d3dDevicePtr); _d3dDevicePtr = IntPtr.Zero; }
        }
    }
}
