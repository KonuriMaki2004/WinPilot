using System.Runtime.InteropServices;

namespace WinPilot.BackgroundTests;

internal static partial class Program
{
    // A second independent observer in the test process. Count events only;
    // no user text, keystrokes, screenshots, titles or coordinates are stored.
    private sealed class FocusEvents : IDisposable
    {
        private const uint SystemForeground = 3, ObjectFocus = 0x8005;
        private readonly nint _initial = DesktopState.Read().Focus;
        private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _thread;
        private readonly WinEventProc _callback;
        private readonly InputProc _mouse, _keyboard;
        private uint _tid;
        public int Foreground, FocusChanges, InjectedMouse, MouseEvents, TestMoves, InjectedKeyboard;

        public FocusEvents()
        {
            _callback = OnEvent;
            _mouse = OnMouse;
            _keyboard = CountInjectedKeys;
            _thread = new Thread(Run) { IsBackground = true };
            _thread.Start();
            if (!_started.Task.Wait(2000) || !_started.Task.Result) throw new Exception("Event observer unavailable.");
        }

        private void Run()
        {
            _tid = GetCurrentThreadId();
            nint foreground = SetWinEventHook(SystemForeground, SystemForeground, 0, _callback, 0, 0, 0);
            nint focus = SetWinEventHook(ObjectFocus, ObjectFocus, 0, _callback, 0, 0, 0);
            nint mouse = SetWindowsHookExW(14, _mouse, GetModuleHandleW(null), 0);
            nint keyboard = SetWindowsHookExW(13, _keyboard, GetModuleHandleW(null), 0);
            bool valid = foreground != 0 && focus != 0 && mouse != 0 && keyboard != 0;
            _started.TrySetResult(valid);
            try { if (valid) Application.Run(); }
            finally
            {
                if (foreground != 0) UnhookWinEvent(foreground);
                if (focus != 0) UnhookWinEvent(focus);
                if (mouse != 0) UnhookWindowsHookEx(mouse);
                if (keyboard != 0) UnhookWindowsHookEx(keyboard);
            }
        }

        private void OnEvent(nint hook, uint kind, nint hwnd, int id, int child, uint thread, uint time)
        {
            if (kind == SystemForeground) Interlocked.Increment(ref Foreground);
            else
            {
                try { if (DesktopState.Read().Focus == _initial) return; }
                catch { /* Failure to measure also fails the run. */ }
                Interlocked.Increment(ref FocusChanges);
            }
        }

        private nint CountInjectedKeys(int code, nint message, nint data)
        {
            // LLKHF_INJECTED only. Do not inspect the key codes.
            if (code >= 0 && (Marshal.ReadInt32(data, 8) & 0x10) != 0) Interlocked.Increment(ref InjectedKeyboard);
            return CallNextHookEx(0, code, message, data);
        }

        private nint OnMouse(int code, nint message, nint data)
        {
            if (code >= 0)
            {
                Interlocked.Increment(ref MouseEvents);
                if ((Marshal.ReadInt32(data, 12) & 1) != 0)
                {
                    if (Marshal.ReadIntPtr(data, IntPtr.Size == 8 ? 24 : 20) == EditorMotion.Marker)
                        Interlocked.Increment(ref TestMoves);
                    else Interlocked.Increment(ref InjectedMouse);
                }
            }
            return CallNextHookEx(0, code, message, data);
        }

        public void Dispose()
        {
            PostThreadMessageW(_tid, 0x0012, 0, 0);
            _thread.Join(1200);
        }

        private delegate void WinEventProc(nint hook, uint kind, nint hwnd, int id, int child, uint thread, uint time);
        private delegate nint InputProc(int code, nint message, nint data);
        [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module,
            WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
        [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint id, uint msg, nint w, nint l);
        [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int id, InputProc callback, nint module, uint thread);
        [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(string? name);
    }
}
