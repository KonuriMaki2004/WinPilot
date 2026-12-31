using System.Runtime.InteropServices;
using WinPilot.Core.Models;

namespace WinPilot.Core.Native;

public static class DpiHelper
{
    private static bool _initialized;

    public static void EnsurePerMonitorDpiAwareness()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch
        {
            // Manifest may already have set PerMonitorV2.
        }
    }

    public static RectBox GetVirtualScreenBounds()
    {
        int x = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        int y = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        int w = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        int h = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
        return new RectBox(x, y, w, h);
    }

    public static List<MonitorInfoModel> GetMonitors()
    {
        var list = new List<MonitorInfoModel>();
        int idx = 0;
        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Win32.RECT _, IntPtr _) =>
        {
            var info = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfo(hMon, ref info))
            {
                double scale = 1.0;
                if (Win32.GetDpiForMonitor(hMon, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                {
                    scale = dpiX / 96.0;
                }
                list.Add(new MonitorInfoModel
                {
                    Index = idx++,
                    DeviceName = info.szDevice,
                    IsPrimary = (info.dwFlags & Win32.MONITORINFOF_PRIMARY) != 0,
                    DpiScale = Math.Round(scale, 3),
                    Bounds = new RectBox(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Width, info.rcMonitor.Height),
                    WorkArea = new RectBox(info.rcWork.Left, info.rcWork.Top, info.rcWork.Width, info.rcWork.Height)
                });
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public static MonitorInfoModel GetMonitorForWindow(IntPtr hWnd)
    {
        var monitors = GetMonitors();
        if (monitors.Count == 0)
        {
            var v = GetVirtualScreenBounds();
            return new MonitorInfoModel { Index = 0, DeviceName = "DISPLAY", IsPrimary = true, DpiScale = 1.0, Bounds = v, WorkArea = v };
        }

        IntPtr hMon = hWnd != IntPtr.Zero
            ? Win32.MonitorFromWindow(hWnd, Win32.MONITOR_DEFAULTTONEAREST)
            : IntPtr.Zero;

        if (hMon != IntPtr.Zero)
        {
            var info = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfo(hMon, ref info))
            {
                var matched = monitors.FirstOrDefault(m => m.DeviceName == info.szDevice);
                if (matched != null) return matched;
            }
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    public static MonitorInfoModel GetMonitorForPoint(int x, int y)
    {
        var monitors = GetMonitors();
        if (monitors.Count == 0)
        {
            var v = GetVirtualScreenBounds();
            return new MonitorInfoModel { Index = 0, DeviceName = "DISPLAY", IsPrimary = true, DpiScale = 1.0, Bounds = v, WorkArea = v };
        }

        var pt = new Win32.POINT { X = x, Y = y };
        IntPtr hMon = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);
        var info = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
        if (Win32.GetMonitorInfo(hMon, ref info))
        {
            var matched = monitors.FirstOrDefault(m => m.DeviceName == info.szDevice);
            if (matched != null) return matched;
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    /// <summary>
    /// Converts physical virtual-screen pixel coordinates to normalized [0..65535] coordinates
    /// for SendInput with MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK.
    /// </summary>
    public static (int dx, int dy) ToSendInputVirtualCoords(int physicalX, int physicalY)
    {
        var vs = GetVirtualScreenBounds();
        int width = Math.Max(1, vs.Width);
        int height = Math.Max(1, vs.Height);
        // Add +0.5 before rounding so coordinates map cleanly back to exact pixel center.
        int dx = (int)Math.Round(((physicalX - vs.X + 0.5) * 65535.0) / width);
        int dy = (int)Math.Round(((physicalY - vs.Y + 0.5) * 65535.0) / height);
        return (Math.Clamp(dx, 0, 65535), Math.Clamp(dy, 0, 65535));
    }
}
