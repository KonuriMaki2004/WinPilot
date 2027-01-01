using System.Windows.Automation;
using WinPilot.Core.Broker;
using WinPilot.Core.Ipc;
using WinPilot.Core.Models;

namespace WinPilot.Core.Automation;

/// <summary>
/// Injectable execution abstractions enabling both live Windows execution and deterministic
/// offline routing/failsafe/verification regression tests without touching the user's desktop.
/// </summary>
public interface IWindowBackend
{
    WindowIdentity? ReadIdentity(IntPtr hwnd) => null;
    IWindowActivity? ObserveWindow(WindowIdentity target) => null;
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

public sealed record CaptureRequestOptions(
    string PreferredMethod = "auto",
    string? ProcessName = null,
    string Freshness = "latest",
    long? AfterQpcTicks = null,
    long? AfterFrameSequence = null,
    int FreshnessTimeoutMs = 350,
    bool WindowOnly = false);

public interface ICaptureBackend
{
    bool IsWgcSupported { get; }
    CaptureFrame CaptureWindow(IntPtr hWnd, string preferredMethod = "auto", string? processName = null);
    CaptureFrame CaptureWindow(IntPtr hWnd, CaptureRequestOptions options)
        => options.WindowOnly ? throw new InvalidOperationException("Window-only capture unsupported.")
            : CaptureWindow(hWnd, options.PreferredMethod, options.ProcessName);
    CaptureFrame CaptureMonitor(int? monitorIndex = null);
}

public interface IUiaBackend
{
    bool UsesNativeReferences => false;
    UiaWalkResult InspectWindow(IntPtr hWnd, RectBox captureBoundsScreen, int maxElements = 120, int maxDepth = 24, string? query = null, int timeoutMs = 3500);
}

public sealed record TypeInputOptions(
    bool ClearFirst = false,
    bool PressEnter = false,
    string TextMode = "insert",
    string NewlinePolicy = "preserve",
    bool AllowSubmit = false,
    string Mode = "auto",
    bool BackgroundOnlyLock = false,
    long? BaselineUserInputEpoch = null,
    bool AbortOnUserInput = true,
    bool RestoreCursor = true,
    ExecutionAuthorityToken? BrokerToken = null,
    Func<string?>? MidActionAbortCheck = null);

public sealed record ForegroundExecutionContext(
    long? BaselineUserInputEpoch = null,
    bool AbortOnUserInput = true,
    bool RestoreCursor = true,
    bool SkipFocusIfAlreadyTarget = false,
    ExecutionAuthorityToken? BrokerToken = null,
    Func<string?>? MidActionAbortCheck = null);

public interface IInputBackend
{
    ActionResult Click(IntPtr targetHwnd, int screenX, int screenY, string button = "left", AutomationElement? uiaElement = null, RectBox? highlightRect = null, string mode = "auto", bool backgroundOnlyLock = false, string? label = null, ForegroundExecutionContext? fgCtx = null);
    ActionResult TypeText(IntPtr targetHwnd, string text, AutomationElement? uiaElement = null, RectBox? targetRect = null, bool clearFirst = false, bool pressEnter = false, string mode = "auto", bool backgroundOnlyLock = false, TypeInputOptions? typeOptions = null);
    ActionResult Hotkey(IntPtr targetHwnd, string keys, string mode = "auto", bool backgroundOnlyLock = false, bool allowSystemShortcut = false, ForegroundExecutionContext? fgCtx = null);
    ActionResult Scroll(IntPtr targetHwnd, int screenX, int screenY, string direction = "down", int amount = 3, AutomationElement? uiaElement = null, string mode = "auto", bool backgroundOnlyLock = false, ForegroundExecutionContext? fgCtx = null);
    ActionResult Drag(IntPtr targetHwnd, int fromX, int fromY, int toX, int toY, string mode = "auto", bool backgroundOnlyLock = false, ForegroundExecutionContext? fgCtx = null);
}

public interface IHudBackend
{
    string AgentName { get; set; }
    string CursorTheme { get; set; }
    string? LanguageOverride { get; set; }
    bool Enabled { get; set; }
    string? SessionId { get; }
    string? BrokerInstanceId { get; }
    long LastKnownLeaseEpoch { get; }
    long LastKnownUserInputEpoch { get; }
    HudStatusResponse? GetStatus();
    HudStatusResponse? GetGuardStatus();
    HudStatusResponse? Send(HudCommand cmd, int timeoutMs = 300);
    BrokerResponse? AcquireDesktopLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = BrokerIpcConstants.HardMaxDesktopLeaseMs);
    void ReleaseDesktopLease(string? leaseId);
    BrokerResponse? ExecuteForegroundThroughBroker(BrokerRequest request, int timeoutMs = 10000);
    BrokerResponse? SendBackground(BrokerRequest request) => null;
    bool RequiresBackgroundWriter => false;
    bool SupportsBrokerWindowActions => false;
    void NotifyAction(string actionText, string modeLabel, RectBox? monitorBounds = null, double? dpiScale = null);
    void NotifyCursorVisual(string actionText, string modeLabel, int screenX, int screenY, RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null);
    void NotifyClickVisual(string actionText, string modeLabel, int screenX, int screenY, string button = "left", RectBox? highlight = null, RectBox? monitorBounds = null, double? dpiScale = null);
    void AnimateVirtualCursor(int screenX, int screenY, RectBox? highlight = null);
    void PlayClickRipple(int screenX, int screenY, string button = "left", RectBox? highlight = null);
}
