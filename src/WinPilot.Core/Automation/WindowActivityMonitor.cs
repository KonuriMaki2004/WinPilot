using System.Runtime.InteropServices;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

/// <summary>
/// Per binding, without keyboard/mouse hooks or event payloads. Observe short
/// trips to the target even if foreground returns between two provider calls.
/// The event callback never attempts to restore a focus, cursor or selection.
/// </summary>
internal sealed class WindowActivityMonitor : IWindowActivity
{
    private const uint Foreground = 0x0003, Destroy = 0x8001, Show = 0x8002, Focus = 0x8005;
    private const uint EnabledPopup = 6;
    private readonly WindowIdentity _target;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private readonly WinEventProc _callback;
    private volatile bool _healthy, _destroyed, _stopping;
    private uint _threadId;
    private long _visits;
    private volatile HashSet<nint> _controls = [];
    private volatile string? _lastInterruption;

    private WindowActivityMonitor(WindowIdentity target)
    {
        _target = target;
        _callback = OnEvent;
        _thread = new Thread(Run) { IsBackground = true, Name = "WinPilot target activity" };
        _thread.Start();
    }

    public static IWindowActivity? Start(WindowIdentity target)
    {
        var observer = new WindowActivityMonitor(target);
        if (observer._ready.Task.Wait(1500) && observer._healthy) return observer;
        observer.Dispose();
        return null;
    }

    private void Run()
    {
        nint foreground = 0, controls = 0, focus = 0;
        try
        {
            _threadId = Win32.GetCurrentThreadId();
            PeekMessageW(out _, 0, 0, 0, 0);
            foreground = SetWinEventHook(Foreground, Foreground, 0, _callback, 0, 0, 0);
            controls = SetWinEventHook(Destroy, Show, 0, _callback, (uint)_target.ProcessId, 0, 0);
            focus = SetWinEventHook(Focus, Focus, 0, _callback, (uint)_target.ProcessId, 0, 0);
            _healthy = foreground != 0 && controls != 0 && focus != 0;
            _ready.TrySetResult(_healthy);
            while (_healthy && !_stopping && Win32.GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessageW(ref msg);
            }
        }
        catch { /* Unhealthy observers block the next operation. */ }
        finally
        {
            _healthy = false;
            _ready.TrySetResult(false);
            if (focus != 0) UnhookWinEvent(focus);
            if (controls != 0) UnhookWinEvent(controls);
            if (foreground != 0) UnhookWinEvent(foreground);
        }
    }

    private bool Related(nint hwnd)
    {
        if (hwnd == 0) return false;
        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == _target.ProcessId || Win32.GetAncestor(hwnd, Win32.GA_ROOTOWNER) == _target.Hwnd;
    }

    public void TrackControls()
    {
        // Timer/message-only HWNDs elsewhere in the app may be created and
        // destroyed on each write. Only the bound control tree matters.
        var children = new HashSet<nint>();
        Win32.EnumChildWindows(_target.Hwnd, (child, _) => { children.Add(child); return true; }, 0);
        _controls = children;
    }

    private void Mark(string reason)
    {
        _lastInterruption = reason;
        Interlocked.Increment(ref _visits);
    }

    private void OnEvent(nint hook, uint kind, nint hwnd, int id, int child, uint thread, uint time)
    {
        if (hwnd == 0) return;
        switch (kind)
        {
            case Destroy when id == 0 && child == 0:
                // A new HWND with the same numeric value is not the user's original choice.
                if (hwnd == _target.Hwnd) _destroyed = true;
                else if (_controls.Contains(hwnd)) Mark("control_changed");
                break;
            case Show when id == 0 && hwnd != _target.Hwnd &&
                Win32.GetAncestor(hwnd, Win32.GA_ROOT) == hwnd && Win32.IsWindowVisible(hwnd):
                Mark("target_dialog");
                break;
            case Foreground when Related(hwnd):
            case Focus when Related(Win32.GetForegroundWindow()):
                Mark("foreground_changed");
                break;
        }
    }

    public WindowActivity Read()
    {
        nint fg = 0;
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        var hwnd = _target.Hwnd;
        string? block = null;
        if (!_healthy || _stopping) block = "observer_unavailable";
        else if (_destroyed || WindowIdentity.Read(hwnd) != _target) block = "window_identity_changed";
        else if (Win32.IsIconic(hwnd)) block = "window_minimized";
        else if (!Win32.IsWindowVisible(hwnd) || Win32.IsWindowCloaked(hwnd)) block = "window_hidden";
        else if (!IsWindowEnabled(hwnd) || HasPopup(hwnd)) block = "target_dialog";
        else
        {
            // During activation the two APIs can refer to different foreground
            // queues. Never accept a mixed sample or hide a known target visit.
            fg = Win32.GetForegroundWindow();
            bool valid = GetGUIThreadInfo(0, ref info);
            var end = Win32.GetForegroundWindow();
            if (Related(fg) || (end != fg && Related(end)) ||
                (valid && (Related(info.Active) || Related(info.Focus) || Related(info.Capture))))
                block = "target_in_use";
            else if (!valid || fg == 0 || fg != end || info.Active != fg)
                block = "foreground_unknown";
        }
        return new(block, Interlocked.Read(ref _visits), fg, info.Focus, Win32.GetClipboardSequenceNumber(), _lastInterruption);
    }

    private static bool HasPopup(nint hwnd)
    {
        var popup = Win32.GetWindow(hwnd, EnabledPopup);
        return popup != 0 && popup != hwnd && Win32.IsWindowVisible(popup);
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        if (_thread.IsAlive && _threadId != 0)
        {
            Win32.PostThreadMessageW(_threadId, Win32.WM_QUIT, 0, 0);
            _thread.Join(750);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    private delegate void WinEventProc(nint hook, uint kind, nint hwnd, int id, int child, uint thread, uint time);

    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module,
        WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Win32.MSG msg, nint hwnd, uint min, uint max, uint flags);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint id, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
}
