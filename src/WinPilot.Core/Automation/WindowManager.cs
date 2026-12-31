using System.Diagnostics;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Automation;

public sealed class WindowManager : IWindowBackend
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow",
        "DummyDWMListenerWindow", "EdgeUiInputTopWndClass", "TaskListThumbnailWnd"
    };

    public List<WindowInfoModel> ListWindows(bool includeMinimized = true, string? filter = null)
    {
        DpiHelper.EnsurePerMonitorDpiAwareness();
        var results = new List<WindowInfoModel>();
        IntPtr fg = Win32.GetForegroundWindow();
        int selfPid = Environment.ProcessId;

        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd)) return true;
            if (Win32.IsWindowCloaked(hWnd)) return true;

            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0 || pid == (uint)selfPid) return true;

            string procName = TryGetProcessName((int)pid);
            if (string.Equals(procName, "WinPilot.Hud", StringComparison.OrdinalIgnoreCase))
                return true;

            string className = Win32.GetWindowClass(hWnd);
            if (IgnoredClasses.Contains(className)) return true;

            string title = Win32.GetWindowTitle(hWnd);
            bool isMinimized = Win32.IsIconic(hWnd);
            if (!includeMinimized && isMinimized) return true;

            var rect = Win32.GetAccurateWindowRect(hWnd);
            if (!isMinimized && (rect.Width < 24 || rect.Height < 24)) return true;

            IntPtr owner = Win32.GetWindow(hWnd, Win32.GW_OWNER);
            long style = Win32.GetWindowLongPtr(hWnd, Win32.GWL_STYLE).ToInt64();
            bool isDialog = owner != IntPtr.Zero || className == "#32770" || (style & Win32.WS_POPUP) != 0;

            // Skip untitled tool overlays unless they are owned dialogs with visible content
            if (string.IsNullOrWhiteSpace(title) && !isDialog) return true;

            if (!string.IsNullOrWhiteSpace(filter))
            {
                bool match = title.Contains(filter, StringComparison.OrdinalIgnoreCase)
                             || procName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                             || className.Contains(filter, StringComparison.OrdinalIgnoreCase)
                             || FormatHwnd(hWnd).Equals(filter, StringComparison.OrdinalIgnoreCase);
                if (!match) return true;
            }

            var mon = DpiHelper.GetMonitorForWindow(hWnd);
            results.Add(new WindowInfoModel
            {
                Hwnd = hWnd,
                HwndHex = FormatHwnd(hWnd),
                Title = title,
                ProcessName = procName,
                ProcessId = (int)pid,
                ClassName = className,
                Bounds = new RectBox(rect.Left, rect.Top, rect.Width, rect.Height),
                IsForeground = hWnd == fg,
                IsMinimized = isMinimized,
                IsMaximized = Win32.IsZoomed(hWnd),
                IsDialog = isDialog,
                OwnerHwndHex = owner != IntPtr.Zero ? FormatHwnd(owner) : null,
                MonitorIndex = mon.Index
            });
            return true;
        }, IntPtr.Zero);

        return results;
    }

    public WindowInfoModel? ResolveWindow(string? selector)
    {
        var all = ListWindows(includeMinimized: true);
        if (all.Count == 0) return null;

        if (string.IsNullOrWhiteSpace(selector))
        {
            return all.FirstOrDefault(w => w.IsForeground) ?? all[0];
        }

        string s = selector.Trim();

        // 1. Exact HWND match (hex or decimal)
        if (TryParseHwnd(s, out IntPtr parsedHwnd))
        {
            var byHwnd = all.FirstOrDefault(w => w.Hwnd == parsedHwnd);
            if (byHwnd != null) return byHwnd;
            if (Win32.IsWindow(parsedHwnd))
            {
                return BuildWindowInfo(parsedHwnd);
            }
        }

        // 2. Exact process name match (prefer foreground, then non-minimized, then dialogs on top)
        string cleanProc = s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;
        var procMatches = all.Where(w => w.ProcessName.Equals(cleanProc, StringComparison.OrdinalIgnoreCase)).ToList();
        if (procMatches.Count > 0)
        {
            return procMatches.FirstOrDefault(w => w.IsForeground)
                ?? procMatches.FirstOrDefault(w => w.IsDialog && !w.IsMinimized)
                ?? procMatches.FirstOrDefault(w => !w.IsMinimized)
                ?? procMatches[0];
        }

        // 3. Exact or substring title match
        var titleMatches = all.Where(w => w.Title.Contains(s, StringComparison.OrdinalIgnoreCase)).ToList();
        if (titleMatches.Count > 0)
        {
            return titleMatches.FirstOrDefault(w => w.IsForeground)
                ?? titleMatches.FirstOrDefault(w => !w.IsMinimized)
                ?? titleMatches[0];
        }

        // 4. Partial process name match
        var partialProc = all.Where(w => w.ProcessName.Contains(cleanProc, StringComparison.OrdinalIgnoreCase)).ToList();
        if (partialProc.Count > 0)
        {
            return partialProc.FirstOrDefault(w => !w.IsMinimized) ?? partialProc[0];
        }

        return null;
    }

    public WindowInfoModel? GetForegroundWindowInfo()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        return fg != IntPtr.Zero ? BuildWindowInfo(fg) : null;
    }

    public bool IsWindowAlive(IntPtr hWnd, int expectedProcessId = 0)
    {
        if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd)) return false;
        if (expectedProcessId > 0)
        {
            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            if ((int)pid != expectedProcessId) return false;
        }
        return true;
    }

    public WindowInfoModel? BuildWindowInfo(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd)) return null;
        Win32.GetWindowThreadProcessId(hWnd, out uint pid);
        var rect = Win32.GetAccurateWindowRect(hWnd);
        IntPtr owner = Win32.GetWindow(hWnd, Win32.GW_OWNER);
        var mon = DpiHelper.GetMonitorForWindow(hWnd);
        return new WindowInfoModel
        {
            Hwnd = hWnd,
            HwndHex = FormatHwnd(hWnd),
            Title = Win32.GetWindowTitle(hWnd),
            ProcessName = TryGetProcessName((int)pid),
            ProcessId = (int)pid,
            ClassName = Win32.GetWindowClass(hWnd),
            Bounds = new RectBox(rect.Left, rect.Top, rect.Width, rect.Height),
            IsForeground = hWnd == Win32.GetForegroundWindow(),
            IsMinimized = Win32.IsIconic(hWnd),
            IsMaximized = Win32.IsZoomed(hWnd),
            IsDialog = owner != IntPtr.Zero,
            OwnerHwndHex = owner != IntPtr.Zero ? FormatHwnd(owner) : null,
            MonitorIndex = mon.Index
        };
    }

    public bool FocusWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd)) return false;
        if (Win32.IsIconic(hWnd))
        {
            Win32.ShowWindow(hWnd, Win32.SW_RESTORE);
        }

        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == hWnd) return true;

        Win32.AllowSetForegroundWindow(Win32.ASFW_ANY);
        uint curThread = Win32.GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? Win32.GetWindowThreadProcessId(fg, out _) : 0;
        uint targetThread = Win32.GetWindowThreadProcessId(hWnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != curThread)
                attachedFg = Win32.AttachThreadInput(curThread, fgThread, true);
            if (targetThread != 0 && targetThread != curThread)
                attachedTarget = Win32.AttachThreadInput(curThread, targetThread, true);

            Win32.BringWindowToTop(hWnd);
            Win32.SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attachedTarget) Win32.AttachThreadInput(curThread, targetThread, false);
            if (attachedFg) Win32.AttachThreadInput(curThread, fgThread, false);
        }

        return Win32.GetForegroundWindow() == hWnd;
    }

    public bool SetWindowState(IntPtr hWnd, string state)
    {
        if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd)) return false;
        return state.ToLowerInvariant() switch
        {
            "restore" => Win32.ShowWindow(hWnd, Win32.SW_RESTORE),
            "maximize" => Win32.ShowWindow(hWnd, Win32.SW_SHOWMAXIMIZED),
            "minimize" => Win32.ShowWindow(hWnd, Win32.SW_MINIMIZE),
            "focus" => FocusWindow(hWnd),
            "close" => Win32.PostMessage(hWnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero),
            _ => false
        };
    }

    public bool MoveResizeWindow(IntPtr hWnd, int x, int y, int width, int height)
    {
        if (hWnd == IntPtr.Zero || !Win32.IsWindow(hWnd)) return false;
        if (Win32.IsIconic(hWnd)) Win32.ShowWindow(hWnd, Win32.SW_RESTORE);
        return Win32.SetWindowPos(hWnd, IntPtr.Zero, x, y, width, height, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    public (bool ok, int pid, string message) LaunchApp(string target, string? arguments = null, bool background = false)
    {
        try
        {
            // For local .exe targets in normal mode, break out of any MCP/shell Job Object
            // so launched user apps remain alive even if the MCP server restarts.
            if (!background && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(target))
            {
                string? workDir = System.IO.Path.GetDirectoryName(target);
                if (Win32.StartDetachedProcess(target, arguments ?? string.Empty, workDir))
                {
                    return (true, 0, $"Launched detached executable '{target}'.");
                }
            }

            var psi = new ProcessStartInfo
            {
                FileName = target,
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true,
                WindowStyle = background ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal
            };
            var proc = Process.Start(psi);
            return (true, proc?.Id ?? 0, $"Launched '{target}' (pid={proc?.Id ?? 0}).");
        }
        catch (Exception ex)
        {
            return (false, 0, $"Failed to launch '{target}': {ex.Message}");
        }
    }

    public static string FormatHwnd(IntPtr hWnd) => $"0x{hWnd.ToInt64():X8}";

    public static bool TryParseHwnd(string input, out IntPtr hwnd)
    {
        hwnd = IntPtr.Zero;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber, null, out long hexVal))
            {
                hwnd = new IntPtr(hexVal);
                return true;
            }
        }
        return false;
    }

    private static string TryGetProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return "unknown";
        }
    }
}
