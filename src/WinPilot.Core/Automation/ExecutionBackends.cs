using System.Windows.Automation;
using WinPilot.Core.Ipc;
using WinPilot.Core.Models;

namespace WinPilot.Core.Automation;

/// <summary>
/// Injectable execution abstractions enabling both live Windows execution and deterministic
/// offline routing/failsafe/verification regression tests without touching the user's desktop.
/// </summary>
public interface IWindowBackend
{
    List<WindowInfoModel> ListWindows(bool includeMinimized = true, string? filter = null);
    WindowInfoModel? ResolveWindow(string? selector);
    WindowInfoModel? BuildWindowInfo(IntPtr hWnd);
    WindowInfoModel? GetForegroundWindowInfo();
    bool IsWindowAlive(IntPtr hWnd, int expectedProcessId = 0);
    bool FocusWindow(IntPtr hWnd);
    bool SetWindowState(IntPtr hWnd, string state);
    bool MoveResizeWindow(IntPtr hWnd, int x, int y, int width, int height);
    (bool ok, int pid, string message) LaunchApp(string target, string? arguments = null, bool background = false);
}

public interface ICaptureBackend
{
    bool IsWgcSupported { get; }
    CaptureFrame CaptureWindow(IntPtr hWnd, string preferredMethod = "auto", string? processName = null);
    CaptureFrame CaptureMonitor(int? monitorIndex = null);
}

public interface IUiaBackend
{
    UiaWalkResult InspectWindow(IntPtr hWnd, RectBox captureBoundsScreen, int maxElements = 120, int maxDepth = 24, string? query = null, int timeoutMs = 3500);
}

public interface IInputBackend
{
    ActionResult Click(IntPtr targetHwnd, int screenX, int screenY, string button = "left", AutomationElement? uiaElement = null, RectBox? highlightRect = null, string mode = "auto", bool backgroundOnlyLock = false, string? label = null);
    ActionResult TypeText(IntPtr targetHwnd, string text, AutomationElement? uiaElement = null, RectBox? targetRect = null, bool clearFirst = false, bool pressEnter = false, string mode = "auto", bool backgroundOnlyLock = false);
    ActionResult Hotkey(IntPtr targetHwnd, string keys, string mode = "auto", bool backgroundOnlyLock = false, bool allowSystemShortcut = false);
    ActionResult Scroll(IntPtr targetHwnd, int screenX, int screenY, string direction = "down", int amount = 3, AutomationElement? uiaElement = null, string mode = "auto", bool backgroundOnlyLock = false);
    ActionResult Drag(IntPtr targetHwnd, int fromX, int fromY, int toX, int toY, string mode = "auto", bool backgroundOnlyLock = false);
}

public interface IHudBackend
{
    string AgentName { get; set; }
    string? LanguageOverride { get; set; }
    bool Enabled { get; set; }
    HudStatusResponse? GetStatus();
    HudStatusResponse? GetGuardStatus();
    HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300);
    void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null);
    void NotifyCursorVisual(string actionText, string modeLabel, int screenX, int screenY, RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null);
    void NotifyClickVisual(string actionText, string modeLabel, int screenX, int screenY, string button = "left", RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null);
    void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null);
    void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null);
}
