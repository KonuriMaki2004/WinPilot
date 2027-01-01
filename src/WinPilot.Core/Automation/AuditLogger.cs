using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinPilot.Core.Automation;

/// <summary>
/// Strictly whitelisted redacted audit event.
/// NEVER records typed text, full window titles, clipboard data, screenshots,
/// UIA readback values, expectation text, or arbitrary exception messages.
/// </summary>
public sealed record AuditEvent
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public required string ActionId { get; init; }
    public required string Agent { get; init; }
    public string? SessionId { get; init; }
    public string? BrokerInstanceId { get; init; }
    public long LeaseEpoch { get; init; }
    public long UserInputEpoch { get; init; }
    public string? TargetHwnd { get; init; }
    public string? TargetProcess { get; init; }
    public required string Action { get; init; }
    public required string Delivery { get; init; }
    public required string VerificationStatus { get; init; }
    public string? ForegroundImpact { get; init; }
    public bool? MayHaveApplied { get; init; }
    public long? BackgroundEpoch { get; init; }
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public long ElapsedMs { get; init; }
}

/// <summary>
/// Thread-safe, whitelist-only JSONL audit logger writing to %LOCALAPPDATA%\WinPilot\audit.jsonl.
/// Redaction happens BEFORE serialization by accepting only sanitized AuditEvent metadata.
/// </summary>
public sealed class AuditLogger
{
    private const long MaxLogBytes = 10 * 1024 * 1024; // 10 MB rotation threshold

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static long _actionSeq;
    private static readonly string WriterId = Guid.NewGuid().ToString("N")[..14];
    private readonly string _logPath;

    public AuditLogger(string? logPath = null)
    {
        _logPath = string.IsNullOrWhiteSpace(logPath)
            ? GetDefaultAuditLogPath()
            : logPath;
    }

    public string LogPath => _logPath;
    public bool Enabled { get; set; } = true;

    public static string GetDefaultAuditLogPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "WinPilot", "audit.jsonl");
    }

    public static string NextActionId()
        => $"act_{WriterId}_{Interlocked.Increment(ref _actionSeq):D6}";

    public void Record(AuditEvent evt)
    {
        if (!Enabled) return;

        // Enforce strict whitelist sanitization on all string fields prior to serialization
        var clean = evt with
        {
            ActionId = SanitizeToken(evt.ActionId, 32) ?? NextActionId(),
            Agent = SanitizeToken(evt.Agent, 32) ?? "Unknown",
            SessionId = SanitizeToken(evt.SessionId, 48),
            BrokerInstanceId = SanitizeToken(evt.BrokerInstanceId, 32),
            TargetHwnd = SanitizeToken(evt.TargetHwnd, 24),
            TargetProcess = SanitizeToken(evt.TargetProcess, 64),
            Action = SanitizeToken(evt.Action, 32) ?? "unknown",
            Delivery = SanitizeToken(evt.Delivery, 48) ?? "unknown",
            ForegroundImpact = SanitizeToken(evt.ForegroundImpact, 32),
            VerificationStatus = SanitizeToken(evt.VerificationStatus, 24) ?? "not_requested",
            ErrorCode = SanitizeToken(evt.ErrorCode, 48)
        };

        string line = JsonSerializer.Serialize(clean, JsonOpts) + "\n";

        // MCP servers are different processes. Cover rotation and append in
        // the same critical section, including after a writer crashes.
        try
        {
            using var gate = new Mutex(false, @"Local\WinPilot.Audit.v1");
            try { if (!gate.WaitOne(500)) return; }
            catch (AbandonedMutexException) { /* This thread now owns it. */ }
            try
            {
                string? dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (File.Exists(_logPath))
                {
                    var fi = new FileInfo(_logPath);
                    if (fi.Length >= MaxLogBytes)
                    {
                        string rotated = _logPath + ".1";
                        if (File.Exists(rotated)) File.Delete(rotated);
                        File.Move(_logPath, rotated);
                    }
                }

                File.AppendAllText(_logPath, line, new UTF8Encoding(false));
            }
            finally { gate.ReleaseMutex(); }
        }
        catch { /* Storage errors must not cause a replay of the action. */ }
    }

    private static string? SanitizeToken(string? input, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string trimmed = input.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, maxLen));
        foreach (char c in trimmed)
        {
            if (sb.Length >= maxLen) break;
            if (c is '\r' or '\n' or '\t') continue;
            sb.Append(c);
        }
        return sb.Length == 0 ? null : sb.ToString();
    }
}
