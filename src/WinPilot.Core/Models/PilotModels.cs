using System.Text.Json.Serialization;

namespace WinPilot.Core.Models;

public readonly record struct RectBox(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
    [JsonIgnore]
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int px, int py) => px >= X && px < Right && py >= Y && py < Bottom;

    public RectBox Offset(int dx, int dy) => new(X + dx, Y + dy, Width, Height);
}

public sealed record TargetBinding(
    IntPtr Hwnd,
    string HwndHex,
    int ProcessId,
    string ProcessName,
    string Title
);

public sealed class MonitorInfoModel
{
    public int Index { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }
    public double DpiScale { get; set; } = 1.0;
    public RectBox Bounds { get; set; }
    public RectBox WorkArea { get; set; }
}

public sealed class WindowInfoModel
{
    public string HwndHex { get; set; } = string.Empty;
    [JsonIgnore]
    public IntPtr Hwnd { get; set; }
    public string Title { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public string ClassName { get; set; } = string.Empty;
    public RectBox Bounds { get; set; }
    public bool IsForeground { get; set; }
    public bool IsMinimized { get; set; }
    public bool IsMaximized { get; set; }
    public bool IsDialog { get; set; }
    public string? OwnerHwndHex { get; set; }
    public int MonitorIndex { get; set; }

    public TargetBinding ToBinding() => new(Hwnd, HwndHex, ProcessId, ProcessName, Title);
}

public sealed class UiElementInfo
{
    public string RefId { get; set; } = string.Empty;
    public string Source { get; set; } = "uia"; // "uia" | "ocr"
    public string ControlType { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AutomationId { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public RectBox BoundsScreen { get; set; }
    public RectBox BoundsLocal { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool IsFocused { get; set; }
    public bool IsInteractive { get; set; }
    public List<string> Patterns { get; set; } = new();
    public int Depth { get; set; }
}

public sealed class SnapshotOptions
{
    public string? Window { get; set; } // HWND hex, process name, or title substring
    public bool FullScreen { get; set; }
    public int? MonitorIndex { get; set; }
    public string CaptureMethod { get; set; } = "auto"; // "auto" | "wgc" | "printwindow" | "bitblt"
    public bool IncludeUia { get; set; } = true;
    public string IncludeOcr { get; set; } = "auto"; // "auto" | "always" | "never"
    public bool Annotate { get; set; } = true;
    public bool ShowGrid { get; set; } = true;
    public bool IncludeScreenshot { get; set; } = true;
    public string Format { get; set; } = "jpeg"; // "jpeg" | "png"
    public int Quality { get; set; } = 82;
    public int MaxEdge { get; set; } = 1280;
    public int MaxElements { get; set; } = 120;
    public int MaxDepth { get; set; } = 24;
    public string? Query { get; set; }
    public string? SaveToPath { get; set; }
    // Optional 1:1 region zoom crop (in source snapshot image pixels, or capture-local pixels)
    public string? SourceSnapshotId { get; set; }
    public int? CropX { get; set; }
    public int? CropY { get; set; }
    public int? CropWidth { get; set; }
    public int? CropHeight { get; set; }
    // Frame freshness control for WGC CaptureSessionPool: "latest" | "fresh" | "after_action"
    public string Freshness { get; set; } = "latest";
    public long? AfterQpcTicks { get; set; }
    public long? AfterFrameSequence { get; set; }
    public int FreshnessTimeoutMs { get; set; } = 350;
}

public sealed class SnapshotResult
{
    public bool Success { get; set; } = true;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string SnapshotId { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string CaptureMethod { get; set; } = string.Empty; // "wgc" | "printwindow" | "screen_bitblt" | "none"
    public WindowInfoModel? TargetWindow { get; set; }
    public RectBox? TargetWindowBoundsAtCapture { get; set; }
    public RectBox CaptureBoundsScreen { get; set; }
    public bool IsCropped { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public double ScaleToScreenX { get; set; } = 1.0;
    public double ScaleToScreenY { get; set; } = 1.0;
    [JsonIgnore]
    public byte[]? ImageBytes { get; set; }
    public string? ImageMimeType { get; set; }
    public string? SavedPath { get; set; }
    public bool OcrUsed { get; set; }
    public string? OcrNote { get; set; }
    public List<UiElementInfo> Elements { get; set; } = new();
    public string ElementsSummary { get; set; } = string.Empty;
    public long FrameSequence { get; set; }
    public long FrameCapturedQpcTicks { get; set; }
    public long ElapsedMs { get; set; }
}

public sealed class ExpectSpec
{
    public string Kind { get; set; } = string.Empty; // "toggle_state" | "value_equals" | "value_contains" | "text_appears" | "window_title_contains" | "focus_gained"
    [JsonPropertyName("equals")]
    public string? EqualsValue { get; set; }
    public string? Text { get; set; }
    public int TimeoutMs { get; set; } = 1200;
}

public sealed class VerificationResult
{
    public string Status { get; set; } = "not_requested"; // "not_requested" | "verified" | "failed" | "unknown" | "unsupported"
    public string? Method { get; set; }
    public string? Detail { get; set; }
    public long ElapsedMs { get; set; }
}

public sealed class ActionResult
{
    public bool Success { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Delivery { get; set; } = string.Empty; // "background_uia" | "background_postmessage" | "foreground_micro_takeover" | "foreground_direct" | "blocked" | "paused" | "error"
    public string Message { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string? SuspectedCause { get; set; }
    public string? ForegroundImpact { get; set; }
    public bool? MayHaveApplied { get; set; }
    public long? BackgroundEpoch { get; set; }
    public bool? Retryable { get; set; }
    public bool? FocusRestored { get; set; }
    public bool? CursorRestored { get; set; }
    public string? TargetHwndHex { get; set; }
    public int? TargetScreenX { get; set; }
    public int? TargetScreenY { get; set; }
    public RectBox? HighlightRectScreen { get; set; }
    public VerificationResult? Verification { get; set; }
    public long ElapsedMs { get; set; }
}

public sealed class FocusPolicy
{
    public string Scope { get; set; } = "step"; // "step" | "batch"
    public string Restore { get; set; } = "if_safe"; // "if_safe" | "never"
    public int MaxLeaseMs { get; set; } = 3000;
    public bool AbortOnUserInput { get; set; } = true;
}

public sealed class BatchStep
{
    public string Action { get; set; } = string.Empty; // click, type, hotkey, scroll, drag, wait, focus
    public string? RefId { get; set; }
    public string? FromRefId { get; set; }
    public int? FromX { get; set; }
    public int? FromY { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? ToX { get; set; }
    public int? ToY { get; set; }
    public string? ToRefId { get; set; }
    public string? CoordSpace { get; set; } // null (default) | "snapshot" | "window" | "screen"
    public string? Button { get; set; } // left, right, middle, double
    public string? Text { get; set; }
    public bool ClearFirst { get; set; }
    public bool PressEnter { get; set; }
    public string? TextMode { get; set; } // "insert" | "replace" | "append"
    public string? NewlinePolicy { get; set; } // "preserve" | "shift_enter" | "enter" | "reject"
    public bool AllowSubmit { get; set; }
    public string? Keys { get; set; } // e.g. "Ctrl+S", "Enter"
    public string? Direction { get; set; } // up, down, left, right
    public int Amount { get; set; } = 3;
    public int DelayAfterMs { get; set; } = 80;
    public int TimeoutMs { get; set; } = 5000;
    public string? WaitForText { get; set; }
    public bool AllowSystemShortcut { get; set; }
    public string? Verify { get; set; } // "auto" | "l0" | "l1" | "none"
    public ExpectSpec? Expect { get; set; }
}

public sealed class BatchResult
{
    public bool Success { get; set; }
    public bool? MayHaveApplied { get; set; }
    public string? ForegroundImpact { get; set; }
    public int CompletedSteps { get; set; }
    public int TotalSteps { get; set; }
    public string? ErrorCode { get; set; }
    public string? Message { get; set; }
    public bool? Retryable { get; set; }
    public bool? FocusRestored { get; set; }
    public bool? CursorRestored { get; set; }
    public string? BoundWindowHwndHex { get; set; }
    public long LeaseEpoch { get; set; }
    public List<ActionResult> StepResults { get; set; } = new();
    public SnapshotResult? FinalSnapshot { get; set; }
    public long ElapsedMs { get; set; }
}

public sealed class AgentSessionSummary
{
    public string SessionId { get; set; } = string.Empty;
    public string AgentName { get; set; } = "Gemini";
    public string CursorTheme { get; set; } = "gemini"; // "gemini" | "dragon"
    public int ClientPid { get; set; }
    public bool Paused { get; set; }
    public bool UserPaused { get; set; }
    public bool HoldsLease { get; set; }
    public string? ProtectedWindow { get; set; }
    public string? BackgroundState { get; set; }
    public long BackgroundRevision { get; set; }
    public string ActionText { get; set; } = string.Empty;
    public DateTime LastSeenUtc { get; set; }
}

public sealed class DesktopLeaseSummary
{
    public string LeaseId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string AgentName { get; set; } = string.Empty;
    public long LeaseEpoch { get; set; }
    public long AcquiredUserInputEpoch { get; set; }
    public string? TargetHwndHex { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public DateTime HardDeadlineUtc { get; set; }
}

public sealed class HudCommand
{
    public string Type { get; set; } = string.Empty; // show, hide, status_update, cursor_move, click_ripple, highlight, pause, resume, stop, set_agent, set_mode, set_language, get_status, shutdown, pause_agent, resume_agent
    public string? SessionId { get; set; }
    public string? AgentName { get; set; }
    public string? CursorTheme { get; set; } // "gemini" | "dragon"
    public string? ActionText { get; set; }
    public string? ModeLabel { get; set; } // "background" | "auto" | "foreground"
    public int? X { get; set; }
    public int? Y { get; set; }
    public string? Button { get; set; }
    public RectBox? HighlightRect { get; set; }
    public RectBox? MonitorBounds { get; set; }
    public double? MonitorDpiScale { get; set; }
    public bool? BackgroundOnlyLock { get; set; }
    public bool? StayVisible { get; set; }
    public string? Language { get; set; } // BCP-47 tag (e.g. "en", "zh-CN", "ja") or "auto" to follow Antigravity
}

public sealed class HudStatusResponse
{
    // Fail-closed default: MUST be explicitly set to true by a live HUD response!
    public bool Ok { get; set; } = false;
    public string? InstanceId { get; set; }
    public long StateEpoch { get; set; }
    public long LeaseEpoch { get; set; }
    public long UserInputEpoch { get; set; }
    public long InputTag { get; set; }
    public string? ErrorCode { get; set; }
    public string? Message { get; set; }
    public bool Visible { get; set; }
    public bool Paused { get; set; }
    public bool Stopped { get; set; }
    public bool BackgroundOnlyLock { get; set; }
    public bool UserPaused { get; set; }
    public bool UserStopped { get; set; }
    public bool UserBackgroundOnlyLock { get; set; }
    public string AgentName { get; set; } = "Gemini";
    public string CursorTheme { get; set; } = "gemini";
    public string ActionText { get; set; } = string.Empty;
    public string ModeLabel { get; set; } = "auto";
    public string Language { get; set; } = "en";
    public string? LanguageSource { get; set; }
    public DesktopLeaseSummary? ActiveLease { get; set; }
    public bool SupportsBackgroundProtection { get; set; }
    public List<AgentSessionSummary>? Sessions { get; set; }
}
