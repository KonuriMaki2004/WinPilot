using System.Runtime.InteropServices;
using System.Security.Cryptography;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public enum InputEventOrigin
{
    WinPilotOwn,
    ExternalUser,
    ExternalInjected,
    Unknown
}

public interface IInputOwnershipSource
{
    IntPtr InputTag { get; }
    long UserInputEpoch { get; }
    bool IsHealthy { get; }
    bool HasUserIntervenedSince(long baselineEpoch);
}

/// <summary>
/// Pure testable window-ownership verification helper.
/// Fixes the same-PID sibling-window trap (A06): two independent top-level windows belonging
/// to the same process MUST NOT pass foreground verification for each other; only the exact
/// target HWND or a verified owned popup / child dialog in its owner chain is accepted.
/// </summary>
public static class WindowOwnership
{
    public static bool IsApprovedForegroundTarget(IntPtr targetHwnd, IntPtr foregroundHwnd)
        => IsApprovedForegroundTarget(
            targetHwnd,
            foregroundHwnd,
            h => Win32.GetWindow(h, Win32.GW_OWNER),
            Win32.GetParent);

    public static bool IsApprovedForegroundTarget(
        IntPtr targetHwnd,
        IntPtr foregroundHwnd,
        Func<IntPtr, IntPtr> getOwner,
        Func<IntPtr, IntPtr> getParent)
    {
        if (targetHwnd == IntPtr.Zero) return true;
        if (foregroundHwnd == IntPtr.Zero) return false;
        if (foregroundHwnd == targetHwnd) return true;

        // Walk the explicit owner / parent chain upward from foregroundHwnd (max 16 hops)
        IntPtr cur = foregroundHwnd;
        for (int depth = 0; depth < 16 && cur != IntPtr.Zero; depth++)
        {
            IntPtr owner = getOwner(cur);
            if (owner == targetHwnd) return true;

            IntPtr parent = getParent(cur);
            if (parent == targetHwnd) return true;

            IntPtr next = owner != IntPtr.Zero ? owner : parent;
            if (next == IntPtr.Zero || next == cur) break;
            cur = next;
        }

        return false;
    }
}

/// <summary>
/// Lightweight dedicated-thread Win32 low-level input monitor (WH_KEYBOARD_LL + WH_MOUSE_LL).
/// Classifies every system input event solely by INJECTED flag + dwExtraInfo tag match, incrementing
/// a monotonic UserInputEpoch whenever real user or external-tool input occurs.
/// - Never runs on the WPF Dispatcher thread.
/// - Never records keystrokes, characters, clipboard data, or I/O.
/// </summary>
public sealed class InputOwnershipMonitor : IInputOwnershipSource, IDisposable
{
    private readonly IntPtr _inputTag;
    private long _userInputEpoch = 1;
    private volatile bool _running;
    private volatile bool _healthy;
    private uint _hookThreadId;
    private Thread? _hookThread;
    private readonly ManualResetEventSlim _ready = new(false);

    // Pin delegates for lifetime of hooks so GC never collects them
    private Win32.LowLevelHookProc? _kbProc;
    private Win32.LowLevelHookProc? _mouseProc;
    private IntPtr _kbHook;
    private IntPtr _mouseHook;

    public InputOwnershipMonitor(IntPtr? explicitInputTag = null, bool startHooks = true)
    {
        _inputTag = explicitInputTag is { } tag && tag != IntPtr.Zero
            ? tag
            : GenerateRandomInputTag();

        if (startHooks)
        {
            Start();
        }
        else
        {
            _healthy = true;
        }
    }

    public IntPtr InputTag => _inputTag;
    public long UserInputEpoch => Volatile.Read(ref _userInputEpoch);
    public bool IsHealthy => _healthy;

    public bool HasUserIntervenedSince(long baselineEpoch)
        => Volatile.Read(ref _userInputEpoch) != baselineEpoch;

    public void BumpExternalInputForTest()
        => Interlocked.Increment(ref _userInputEpoch);

    public static IntPtr GenerateRandomInputTag()
    {
        Span<byte> buf = stackalloc byte[8];
        RandomNumberGenerator.Fill(buf);
        // Set distinctive high-bit signature in 64-bit space while staying non-zero
        long raw = BitConverter.ToInt64(buf);
        long tagged = (raw & 0x00FF_FFFF_FFFF_FFFFL) | 0x5700_0000_0000_0000L; // 'W' prefix
        if (tagged == 0) tagged = 0x5750_0000_0000_0001L;
        return new IntPtr(IntPtr.Size == 8 ? tagged : (int)(tagged & 0x7FFF_FFFF));
    }

    /// <summary>
    /// Pure classification rule aligned with Win32 KBDLLHOOKSTRUCT / MSLLHOOKSTRUCT:
    /// - Injected + exact current Broker InputTag => WinPilotOwn (does not bump UserInputEpoch)
    /// - Not injected => ExternalUser (bumps UserInputEpoch)
    /// - Injected + different/zero tag => ExternalInjected (bumps UserInputEpoch so other tools / RDP / Codex win)
    /// - Invalid expected tag => Unknown (conservative interrupt)
    /// </summary>
    public static InputEventOrigin ClassifyHookEvent(bool isInjected, IntPtr extraInfo, IntPtr expectedTag)
    {
        if (expectedTag == IntPtr.Zero)
            return InputEventOrigin.Unknown;

        if (!isInjected)
            return InputEventOrigin.ExternalUser;

        if (extraInfo == expectedTag)
            return InputEventOrigin.WinPilotOwn;

        return InputEventOrigin.ExternalInjected;
    }

    private void Start()
    {
        if (_running) return;
        _running = true;
        _hookThread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "WinPilot.InputOwnershipHook",
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread.Start();
        _ready.Wait(1500);
    }

    private void HookThreadMain()
    {
        _hookThreadId = Win32.GetCurrentThreadId();
        _kbProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;

        IntPtr hMod = Win32.GetModuleHandleW(null);
        _kbHook = Win32.SetWindowsHookExW(Win32.WH_KEYBOARD_LL, _kbProc, hMod, 0);
        _mouseHook = Win32.SetWindowsHookExW(Win32.WH_MOUSE_LL, _mouseProc, hMod, 0);

        _healthy = _kbHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;
        _ready.Set();

        if (!_healthy)
        {
            CleanupHooks();
            return;
        }

        try
        {
            while (_running && Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            _healthy = false;
            CleanupHooks();
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            var data = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
            bool injected = (data.flags & Win32.LLKHF_INJECTED) != 0;
            if (ClassifyHookEvent(injected, data.dwExtraInfo, _inputTag) != InputEventOrigin.WinPilotOwn)
            {
                Interlocked.Increment(ref _userInputEpoch);
            }
        }
        return Win32.CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            var data = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
            bool injected = (data.flags & Win32.LLMHF_INJECTED) != 0;
            if (ClassifyHookEvent(injected, data.dwExtraInfo, _inputTag) != InputEventOrigin.WinPilotOwn)
            {
                Interlocked.Increment(ref _userInputEpoch);
            }
        }
        return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void CleanupHooks()
    {
        if (_kbHook != IntPtr.Zero) { Win32.UnhookWindowsHookEx(_kbHook); _kbHook = IntPtr.Zero; }
        if (_mouseHook != IntPtr.Zero) { Win32.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
    }

    public void Dispose()
    {
        _running = false;
        _healthy = false;
        if (_hookThreadId != 0)
        {
            Win32.PostThreadMessageW(_hookThreadId, Win32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        try { _hookThread?.Join(500); } catch { }
        _ready.Dispose();
    }
}
