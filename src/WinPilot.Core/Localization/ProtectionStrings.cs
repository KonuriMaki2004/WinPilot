namespace WinPilot.Core.Localization;

/// <summary>Short, fixed status text for a single bound window. No document data.</summary>
public sealed record ProtectionStrings(
    string Banner, string Ready, string Reading, string Preparing, string Invoke, string Value,
    string Busy, string UserControl, string Minimized, string Dialog, string Closed,
    string Expired, string Blocked, string Unknown, string Refresh)
{
    public string ForState(string? state) => state switch
    {
        "ready" => Ready,
        "observing" => Reading,
        "writing" => Preparing,
        "uia_invoke" => Invoke,
        "uia_value" => Value,
        "target_busy" => Busy,
        "target_in_use" or "foreground_changed" => UserControl,
        "window_minimized" => Minimized,
        "target_dialog" => Dialog,
        "target_closed" => Closed,
        "lease_expired" => Expired,
        "denied" => Blocked,
        "delivery_unknown" => Unknown,
        _ => Refresh
    };
}
