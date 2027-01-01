using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinPilot.Core.Automation;
using WinPilot.Core.Models;

namespace WinPilot.Core.Broker;

/// <summary>
/// Persistent duplex NamedPipe client for WinPilot.Broker.v2.
/// Maintains a long-lived agent session with 1000ms background heartbeats so:
/// - Client crashes or disconnects trigger instant Pipe EOF + OS process exit lease revocation
/// - Foreground actions execute through the Broker's authoritative serialized gate with zero reconnect latency.
/// </summary>
public sealed class BrokerClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _ioLock = new();
    private readonly string _pipeName;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private Timer? _heartbeatTimer;
    private long _reqSeq;
    private bool _disposed;

    public string AgentName { get; set; } = Environment.GetEnvironmentVariable("WINPILOT_AGENT_NAME") ?? "Gemini";
    public string CursorTheme { get; set; } = CursorThemeResolver.Resolve(
        Environment.GetEnvironmentVariable("WINPILOT_AGENT_NAME"),
        Environment.GetEnvironmentVariable("WINPILOT_CURSOR_THEME"));

    public string? BrokerInstanceId { get; private set; }
    public string? SessionId { get; private set; }
    public long LastKnownLeaseEpoch { get; private set; }
    public long LastKnownUserInputEpoch { get; private set; }
    public IntPtr BrokerInputTag { get; private set; }
    public bool IsConnected => _pipe is { IsConnected: true } && !string.IsNullOrEmpty(SessionId);

    public BrokerClient(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? BrokerIpcConstants.PipeNameV2 : pipeName;
    }

    public bool TryEnsureConnected(int timeoutMs = 250)
    {
        lock (_ioLock)
        {
            if (_disposed) return false;
            if (IsConnected) return true;
            DisconnectLocked();

            try
            {
                using var cts = new CancellationTokenSource(Math.Max(60, timeoutMs));
                var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.ConnectAsync(cts.Token).GetAwaiter().GetResult();

                _pipe = pipe;
                _writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                _reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);

                var regResp = SendLocked(new BrokerRequest
                {
                    Type = "register_session",
                    AgentName = AgentName,
                    CursorTheme = CursorThemeResolver.Resolve(AgentName, CursorTheme)
                }, timeoutMs);

                if (regResp == null || !regResp.Ok || string.IsNullOrWhiteSpace(regResp.SessionId) || string.IsNullOrWhiteSpace(regResp.BrokerInstanceId))
                {
                    DisconnectLocked();
                    return false;
                }

                BrokerInstanceId = regResp.BrokerInstanceId;
                SessionId = regResp.SessionId;
                LastKnownLeaseEpoch = regResp.LeaseEpoch;
                LastKnownUserInputEpoch = regResp.UserInputEpoch;
                BrokerInputTag = new IntPtr(regResp.InputTag);

                _heartbeatTimer ??= new Timer(_ => SendHeartbeatQuietly(), null,
                    BrokerIpcConstants.DefaultHeartbeatIntervalMs,
                    BrokerIpcConstants.DefaultHeartbeatIntervalMs);
                return true;
            }
            catch
            {
                DisconnectLocked();
                return false;
            }
        }
    }

    public BrokerResponse? Send(BrokerRequest req, int timeoutMs = 1500)
    {
        lock (_ioLock)
        {
            if (_disposed) return null;
            if (!IsConnected && !TryEnsureConnected(Math.Min(timeoutMs, 300)))
                return null;

            req.BrokerInstanceId ??= BrokerInstanceId;
            req.SessionId ??= SessionId;
            req.AgentName ??= AgentName;
            req.CursorTheme ??= CursorThemeResolver.Resolve(AgentName, CursorTheme);

            var resp = SendLocked(req, timeoutMs);
            if (resp != null)
            {
                if (resp.LeaseEpoch > 0) LastKnownLeaseEpoch = resp.LeaseEpoch;
                if (resp.UserInputEpoch > 0) LastKnownUserInputEpoch = resp.UserInputEpoch;
                if (resp.InputTag != 0) BrokerInputTag = new IntPtr(resp.InputTag);
            }
            return resp;
        }
    }

    public BrokerResponse? AcquireLease(IntPtr targetHwnd, int targetPid, string? targetProcess, int ttlMs = BrokerIpcConstants.HardMaxDesktopLeaseMs, int timeoutMs = 400)
    {
        return Send(new BrokerRequest
        {
            Type = "acquire_lease",
            TargetHwndHex = targetHwnd != IntPtr.Zero ? WindowManager.FormatHwnd(targetHwnd) : null,
            TargetPid = targetPid,
            TargetProcess = targetProcess,
            LeaseTtlMs = ttlMs
        }, timeoutMs);
    }

    public void ReleaseLease(string? leaseId)
    {
        if (!IsConnected) return;
        Send(new BrokerRequest
        {
            Type = "release_lease",
            LeaseId = leaseId
        }, 250);
    }

    public BrokerResponse? ExecuteForegroundInput(BrokerRequest req, int timeoutMs = 10000)
    {
        req.Type = "exec_input";
        return Send(req, timeoutMs);
    }

    private void SendHeartbeatQuietly()
    {
        if (_disposed || !IsConnected) return;
        if (!Monitor.TryEnter(_ioLock, 10)) return;
        try
        {
            if (!IsConnected) return;
            SendLocked(new BrokerRequest
            {
                Type = "heartbeat",
                BrokerInstanceId = BrokerInstanceId,
                SessionId = SessionId
            }, 250);
        }
        catch { }
        finally
        {
            Monitor.Exit(_ioLock);
        }
    }

    private BrokerResponse? SendLocked(BrokerRequest req, int timeoutMs)
    {
        if (_pipe == null || !_pipe.IsConnected || _writer == null || _reader == null)
            return null;

        try
        {
            req.RequestId = $"req_{Interlocked.Increment(ref _reqSeq)}";
            using var cts = new CancellationTokenSource(Math.Max(80, timeoutMs));
            string json = JsonSerializer.Serialize(req, JsonOpts);
            _writer.WriteLineAsync(json.AsMemory(), cts.Token).GetAwaiter().GetResult();

            string? line = _reader.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(line))
            {
                DisconnectLocked();
                return null;
            }

            var resp = JsonSerializer.Deserialize<BrokerResponse>(line, JsonOpts);
            if (resp == null || string.IsNullOrWhiteSpace(resp.BrokerInstanceId) || resp.RequestId != req.RequestId)
            {
                DisconnectLocked();
                return null;
            }
            return resp;
        }
        catch
        {
            DisconnectLocked();
            return null;
        }
    }

    private void DisconnectLocked()
    {
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _writer = null;
        _reader = null;
        _pipe = null;
        SessionId = null;
        BrokerInstanceId = null;
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_disposed) return;
            _disposed = true;
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            if (IsConnected)
            {
                try
                {
                    SendLocked(new BrokerRequest
                    {
                        Type = "unregister_session",
                        BrokerInstanceId = BrokerInstanceId,
                        SessionId = SessionId
                    }, 150);
                }
                catch { }
            }
            DisconnectLocked();
        }
    }
}
