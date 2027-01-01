using System.Text.Json.Serialization;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public readonly record struct WindowActivity(string? Block, long Visits, nint Foreground, nint Focus, uint ClipboardSequence,
    string? LastInterruption = null);

public interface IWindowActivity : IDisposable
{
    void TrackControls() { }
    WindowActivity Read();
}

/// <summary>Identity at observation time. A title, PID or HWND alone can be reused.</summary>
public sealed record WindowIdentity(
    string HwndHex, int ProcessId, long ProcessCreationTicks, uint SessionId, uint ThreadId, string ClassName)
{
    [JsonIgnore]
    public nint Hwnd => WindowManager.TryParseHwnd(HwndHex, out var hwnd) ? hwnd : 0;

    public static WindowIdentity? Read(nint hwnd)
    {
        uint thread = Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (hwnd == 0 || pid == 0 || thread == 0 ||
            !Win32.ProcessIdToSessionId(pid, out uint sid) || sid == 0 || sid != Win32.TryGetCurrentSessionId())
            return null;
        long created = Win32.TryGetProcessCreationTicks(pid);
        string cls = Win32.GetWindowClass(hwnd);
        if (created <= 0 || string.IsNullOrEmpty(cls) ||
            Win32.GetWindowThreadProcessId(hwnd, out uint currentPid) != thread || currentPid != pid)
            return null;
        return new(WindowManager.FormatHwnd(hwnd), (int)pid, created, sid, thread, cls);
    }
}
