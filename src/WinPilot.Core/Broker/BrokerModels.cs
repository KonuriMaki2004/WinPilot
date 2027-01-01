using WinPilot.Core.Automation;
using WinPilot.Core.Models;

namespace WinPilot.Core.Broker;

public static class BrokerIpcConstants
{
    public const string PipeNameV2 = "WinPilot.Broker.v2";
    public const int DefaultHeartbeatIntervalMs = 1000;
    public const int DefaultSessionTtlMs = 5000;
    public const int HardMaxDesktopLeaseMs = 3000;
}

public static class CursorThemeResolver
{
    public static string Resolve(string? agentName, string? explicitTheme = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitTheme))
        {
            string t = explicitTheme.Trim().ToLowerInvariant();
            if (t is "dragon" or "baixu" or "codex") return "dragon";
            if (t is "gemini" or "hagemi" or "star") return "gemini";
        }

        if (!string.IsNullOrWhiteSpace(agentName))
        {
            string a = agentName.Trim();
            if (a.Contains("白序", StringComparison.OrdinalIgnoreCase)
                || a.Contains("baixu", StringComparison.OrdinalIgnoreCase)
                || a.Contains("codex", StringComparison.OrdinalIgnoreCase)
                || a.Contains("dragon", StringComparison.OrdinalIgnoreCase))
            {
                return "dragon";
            }
        }

        return "gemini";
    }
}

public sealed class ExecutionAuthorityToken
{
    public required string BrokerInstanceId { get; init; }
    public required string SessionId { get; init; }
    public required string LeaseId { get; init; }
    public long LeaseEpoch { get; init; }
    public long CapturedUserInputEpoch { get; init; }
    public IntPtr TargetHwnd { get; init; }
    public int TargetPid { get; init; }
    public bool AbortOnUserInput { get; init; } = true;
}

public sealed class BrokerRequest
{
    public string RequestId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    // Session / Agent fields
    public string? BrokerInstanceId { get; set; }
    public string? SessionId { get; set; }
    public string? AgentName { get; set; }
    public string? CursorTheme { get; set; }
    public string? ActionText { get; set; }
    public string? ModeLabel { get; set; }
    // Lease fields
    public string? LeaseId { get; set; }
    public long? LeaseEpoch { get; set; }
    public WindowIdentity? BackgroundTarget { get; set; }
    public long? BackgroundEpoch { get; set; }
    public long? CapturedUserInputEpoch { get; set; }
    public string? TargetHwndHex { get; set; }
    public int? TargetPid { get; set; }
    public string? TargetProcess { get; set; }
    public int? LeaseTtlMs { get; set; }
    public bool AbortOnUserInput { get; set; } = true;
    // Foreground Broker-Executed Action Payload (when Broker executes foreground input authoritatively)
    public string? InputAction { get; set; } // click, type, hotkey, scroll, drag, focus, restore_focus, restore_window
    public string? RestoreHwndHex { get; set; }
    public int? RestorePid { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? ToX { get; set; }
    public int? ToY { get; set; }
    public string? Button { get; set; }
    public string? Text { get; set; }
    public bool ClearFirst { get; set; }
    public bool PressEnter { get; set; }
    public string? TextMode { get; set; }
    public string? NewlinePolicy { get; set; }
    public bool AllowSubmit { get; set; }
    public string? Keys { get; set; }
    public bool AllowSystemShortcut { get; set; }
    public string? Direction { get; set; }
    public int Amount { get; set; } = 3;
    public RectBox? HighlightRect { get; set; }
    public RectBox? MonitorBounds { get; set; }
    public double? MonitorDpiScale { get; set; }
    public string? Mode { get; set; }
    public string? Label { get; set; }
    public bool? BackgroundOnlyLock { get; set; }
    public string? Language { get; set; }
}

public sealed class BrokerResponse
{
    public bool Ok { get; set; } = false;
    public string? RequestId { get; set; }
    public string? BrokerInstanceId { get; set; }
    public string? SessionId { get; set; }
    public string? LeaseId { get; set; }
    public long LeaseEpoch { get; set; }
    public long? BackgroundEpoch { get; set; }
    public long BackgroundRevision { get; set; }
    public long StateEpoch { get; set; }
    public long UserInputEpoch { get; set; }
    public long InputTag { get; set; }
    public string? ErrorCode { get; set; }
    public string? Message { get; set; }
    public bool? Retryable { get; set; }
    public HudStatusResponse? Status { get; set; }
    public ActionResult? ActionResult { get; set; }
}
