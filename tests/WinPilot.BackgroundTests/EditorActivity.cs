using System.Runtime.InteropServices;

namespace WinPilot.BackgroundTests;

internal static partial class Program
{
    private static class TestKeys
    {
        // x64 INPUT contains the 24-byte KEYBDINPUT in a 32-byte union.
        [StructLayout(LayoutKind.Sequential)]
        private struct Key { public ushort Vk, Scan; public uint Flags, Time; public nint Tag; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Input { public int Type; public Key Key; public long Padding; }

        public static bool Compose(nint owner, nint edit, char key)
        {
            if (IntPtr.Size != 8 || GetForegroundWindow() != owner || GetFocus() != edit ||
                (GetKeyboardLayout(0).ToInt64() & 0xffff) != 0x804) return false;
            foreach (var modifier in new[] { 16, 17, 18, 91, 92, 1, 2, 4 })
                if (GetAsyncKeyState(modifier) < 0) return false;
            var down = new Input { Type = 1, Key = new Key { Vk = key, Scan = (ushort)MapVirtualKeyW(key, 0), Tag = EditorMotion.Marker } };
            var up = down;
            up.Key.Flags = 2;
            return GetForegroundWindow() == owner && GetFocus() == edit &&
                SendInput(2, [down, up], Marshal.SizeOf<Input>()) == 2;
        }

        [DllImport("user32.dll")] private static extern nint GetKeyboardLayout(uint tid);
        [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint vk, uint mode);
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern nint GetFocus();
    }

    // Only the opt-in test driver can move the cursor. Unique tagged move-only
    // events model activity unrelated to either protected client.
    private static class EditorMotion
    {
        public const int Marker = 0x574C4254;
        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int X, Y;
            public uint Data, Flags, Time;
            public nint Tag;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Input { public int Type; public MouseInput Mouse; }

        public static void Move(Point point)
        {
            var input = new Input
            {
                Mouse = new MouseInput
                {
                    X = (int)((point.X - GetSystemMetrics(76) + 0.5) * 65536 / GetSystemMetrics(78)),
                    Y = (int)((point.Y - GetSystemMetrics(77) + 0.5) * 65536 / GetSystemMetrics(79)),
                    Flags = 0xC001, Tag = Marker // MOVE | VIRTUALDESK | ABSOLUTE. No buttons.
                }
            };
            if (SendInput(1, ref input, Marshal.SizeOf<Input>()) != 1)
                throw new Exception("Cannot simulate controlled mouse movement.");
        }
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref Input input, int size);
    }

    /// <summary>
    /// Install a synthetic 4x4 DIB only when the real clipboard is verifiably
    /// empty under the lock. Never copy, replace or read the user's data.
    /// Remove the DIB only if we still own that exact sequence.
    /// </summary>
    private sealed class TestImage : IDisposable
    {
        private readonly nint _hwnd;
        private readonly uint _sequence;
        private readonly byte[] _bitmap = new byte[40 + 4 * 4 * 4];
        private const int Dib = 8;
        public string Status { get; } = "skipped_busy_or_nonempty";

        public TestImage(nint hwnd)
        {
            _hwnd = hwnd;
            if (hwnd == 0 || GetForegroundWindow() != hwnd || !OpenClipboard(hwnd)) return;
            try
            {
                if (CountClipboardFormats() != 0 || Marshal.GetLastWin32Error() != 0 ||
                    EnumClipboardFormats(0) != 0 || Marshal.GetLastWin32Error() != 0) return;
                uint exclusion = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
                if (exclusion == 0 || !EmptyClipboard()) return;
                try
                {
                    Put(exclusion, [0, 0, 0, 0]);
                    BitConverter.GetBytes(40).CopyTo(_bitmap, 0);
                    BitConverter.GetBytes(4).CopyTo(_bitmap, 4);
                    BitConverter.GetBytes(4).CopyTo(_bitmap, 8);
                    _bitmap[12] = 1;
                    _bitmap[14] = 32;
                    for (int i = 40; i < _bitmap.Length; i += 4)
                    {
                        _bitmap[i] = 255; _bitmap[i + 1] = (byte)(110 + i); _bitmap[i + 2] = 93; _bitmap[i + 3] = 255;
                    }
                    Put(Dib, _bitmap);
                }
                catch { EmptyClipboard(); throw; }
            }
            finally { CloseClipboard(); }
            _sequence = GetClipboardSequenceNumber();
            Status = "installed";
        }

        private static void Put(uint format, byte[] data)
        {
            nint memory = GlobalAlloc(2, (nuint)data.Length);
            try
            {
                nint ptr = GlobalLock(memory);
                if (ptr == 0) throw new Exception("Clipboard fixture allocation failed.");
                try { Marshal.Copy(data, 0, ptr, data.Length); }
                finally { GlobalUnlock(memory); }
                if (SetClipboardData(format, memory) == 0) throw new Exception("Could not install test DIB.");
                memory = 0; // The system owns it now.
            }
            finally { if (memory != 0) GlobalFree(memory); }
        }

        private bool StillOurs => Status == "installed" && GetClipboardOwner() == _hwnd &&
            GetClipboardSequenceNumber() == _sequence;

        public bool Verify()
        {
            if (Status != "installed") return false;
            if (!OpenClipboard(_hwnd)) throw new Exception("Cannot verify clipboard fixture.");
            try
            {
                if (!StillOurs) throw new Exception("Clipboard changed. Not reading the new content.");
                var data = GetClipboardData(Dib);
                nint memory = GlobalLock(data);
                if (memory == 0) throw new Exception("Missing test image.");
                try
                {
                    byte[] copy = new byte[_bitmap.Length];
                    Marshal.Copy(memory, copy, 0, copy.Length);
                    if (!_bitmap.AsSpan().SequenceEqual(copy)) throw new Exception("Test DIB corrupted.");
                    return true;
                }
                finally { GlobalUnlock(data); }
            }
            finally { CloseClipboard(); }
        }

        public void Dispose()
        {
            if (!StillOurs) return;
            for (int i = 0; i < 30; i++)
            {
                if (OpenClipboard(_hwnd))
                {
                    try
                    {
                        if (StillOurs && !EmptyClipboard()) throw new Exception("Test image cleanup failed.");
                    }
                    finally { CloseClipboard(); }
                    return;
                }
                Thread.Sleep(10);
            }
            throw new Exception("Clipboard busy during test image cleanup.");
        }

        [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hwnd);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern int CountClipboardFormats();
        [DllImport("user32.dll", SetLastError = true)] private static extern uint EnumClipboardFormats(uint start);
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
        [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint data);
        [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
        [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
        [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
        [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
    }
}
