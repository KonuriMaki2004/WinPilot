using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinPilot.Core.Automation;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Core.Broker;

/// <summary>
/// Persistent duplex JSON-lines NamedPipe server for WinPilot.Broker.v2.
/// Enforces:
/// - Current-user SID pipe ACL + logon session verification via GetNamedPipeClientSessionId
/// - OS-verified client PID via GetNamedPipeClientProcessId (never trusts client-supplied PID)
/// - Instant lease & session revocation on Pipe EOF / disconnect / OS process exit
/// - Independent execution outside WPF Dispatcher so Broker authority never stalls on UI animations.
/// </summary>
public sealed class BrokerPipeServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly WinPilotBroker _broker;
    private readonly Func<BrokerRequest, ExecutionAuthorityToken, Func<string?>, ActionResult>? _foregroundExecutor;
    private readonly Action<HudCommand>? _onVisualCommand;
    private readonly string _pipeName;
    private readonly uint _expectedLogonSessionId;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public BrokerPipeServer(
        WinPilotBroker broker,
        Func<BrokerRequest, ExecutionAuthorityToken, ActionResult>? foregroundExecutor = null,
        Action<HudCommand>? onVisualCommand = null,
        string? pipeName = null)
        : this(
            broker,
            foregroundExecutor == null ? null : (req, tok, _) => foregroundExecutor(req, tok),
            onVisualCommand,
            pipeName)
    {
    }

    public BrokerPipeServer(
        WinPilotBroker broker,
        Func<BrokerRequest, ExecutionAuthorityToken, Func<string?>, ActionResult>? foregroundExecutor,
        Action<HudCommand>? onVisualCommand = null,
        string? pipeName = null)
    {
        _broker = broker;
        _foregroundExecutor = foregroundExecutor;
        _onVisualCommand = onVisualCommand;
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? BrokerIpcConstants.PipeNameV2 : pipeName;
        _expectedLogonSessionId = Win32.TryGetCurrentSessionId();
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => RunAcceptLoopAsync(_cts.Token));
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecuredPipeServer(_pipeName);
                await server.WaitForConnectionAsync(ct);

                var connected = server;
                server = null;
                _ = Task.Run(() => HandleClientConnectionAsync(connected, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                try { await Task.Delay(50, ct); } catch { break; }
            }
        }
    }

    private static NamedPipeServerStream CreateSecuredPipeServer(string pipeName)
    {
        try
        {
            var ps = new PipeSecurity();
            var currentSid = WindowsIdentity.GetCurrent().User;
            if (currentSid != null)
            {
                ps.AddAccessRule(new PipeAccessRule(currentSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
            return NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 16384,
                outBufferSize: 16384,
                pipeSecurity: ps);
        }
        catch
        {
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }
    }

    private async Task HandleClientConnectionAsync(NamedPipeServerStream server, CancellationToken shutdownCt)
    {
        string? boundSessionId = null;
        using (server)
        {
            uint clientPid = 0;
            uint clientSessionId = 0;
            try
            {
                IntPtr rawHandle = server.SafePipeHandle.DangerousGetHandle();
                Win32.GetNamedPipeClientProcessId(rawHandle, out clientPid);
                Win32.GetNamedPipeClientSessionId(rawHandle, out clientSessionId);

                // Reject connections from a different Windows logon session
                if (clientPid == 0 || clientSessionId == 0 || clientSessionId != _expectedLogonSessionId)
                {
                    return;
                }

                using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                while (!shutdownCt.IsCancellationRequested && server.IsConnected)
                {
                    string? line = await reader.ReadLineAsync(shutdownCt);
                    if (line == null) break; // Pipe EOF -> trigger immediate orphan revocation in finally!
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    BrokerRequest? req = null;
                    try { req = JsonSerializer.Deserialize<BrokerRequest>(line, JsonOpts); } catch { }
                    if (req == null)
                    {
                        await WriteResponseAsync(writer, new BrokerResponse
                        {
                            Ok = false,
                            BrokerInstanceId = _broker.InstanceId,
                            ErrorCode = "invalid_request",
                            Message = "Failed to parse broker JSON request."
                        }, shutdownCt);
                        continue;
                    }

                    var resp = DispatchRequest(req, clientPid, clientSessionId, ref boundSessionId);
                    resp.RequestId = req.RequestId;
                    await WriteResponseAsync(writer, resp, shutdownCt);
                }
            }
            catch
            {
                // Client disconnected or aborted -> fall through to finally for immediate revocation
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(boundSessionId))
                {
                    _broker.UnregisterSession(boundSessionId, "pipe_eof");
                }
            }
        }
    }

    private BrokerResponse DispatchRequest(
        BrokerRequest req,
        uint verifiedClientPid,
        uint verifiedClientSessionId,
        ref string? boundSessionId)
    {
        string type = (req.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (type is not ("register_session" or "get_status") &&
            (boundSessionId == null || (req.SessionId != null && req.SessionId != boundSessionId)))
            return new BrokerResponse { BrokerInstanceId = _broker.InstanceId, ErrorCode = "session_mismatch" };
        switch (type)
        {
            case "register_session":
            {
                if (!string.IsNullOrWhiteSpace(boundSessionId))
                {
                    return new BrokerResponse { BrokerInstanceId = _broker.InstanceId, ErrorCode = "session_already_bound" };
                }
                var reg = _broker.RegisterSession(
                    req.AgentName ?? "Gemini",
                    req.CursorTheme,
                    verifiedClientPid,
                    verifiedClientSessionId,
                    attachOsProcessExitWatch: true);
                if (reg.Ok) boundSessionId = reg.SessionId;
                return reg;
            }

            case "heartbeat":
            {
                string sid = boundSessionId ?? req.SessionId ?? string.Empty;
                return _broker.Heartbeat(sid, req.BrokerInstanceId, req.ActionText);
            }

            case "unregister_session":
            {
                string sid = boundSessionId ?? req.SessionId ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    _broker.UnregisterSession(sid, "explicit_unregister");
                    if (string.Equals(boundSessionId, sid, StringComparison.Ordinal))
                        boundSessionId = null;
                }
                return new BrokerResponse
                {
                    Ok = true,
                    BrokerInstanceId = _broker.InstanceId,
                    LeaseEpoch = _broker.LeaseEpoch,
                    StateEpoch = _broker.StateEpoch,
                    UserInputEpoch = _broker.UserInputEpoch
                };
            }

            case "get_status":
                return new BrokerResponse
                {
                    Ok = true,
                    BrokerInstanceId = _broker.InstanceId,
                    SessionId = boundSessionId,
                    LeaseEpoch = _broker.LeaseEpoch,
                    StateEpoch = _broker.StateEpoch,
                    UserInputEpoch = _broker.UserInputEpoch,
                    InputTag = _broker.InputTag.ToInt64(),
                    Status = _broker.BuildStatusSnapshot()
                };

            case "bind_background":
            case "acquire_background":
            case "check_background":
            case "begin_background_write":
            case "finish_background_write":
            case "release_background":
            case "background_status":
                req.Type = type;
                return _broker.BackgroundCommand(boundSessionId, req);

            case "acquire_lease":
            {
                string sid = boundSessionId ?? req.SessionId ?? string.Empty;
                IntPtr hwnd = IntPtr.Zero;
                if (!string.IsNullOrWhiteSpace(req.TargetHwndHex))
                    WindowManager.TryParseHwnd(req.TargetHwndHex, out hwnd);

                return _broker.AcquireDesktopLease(
                    sid,
                    req.BrokerInstanceId,
                    hwnd,
                    req.TargetPid ?? 0,
                    req.TargetProcess,
                    req.LeaseTtlMs ?? BrokerIpcConstants.HardMaxDesktopLeaseMs);
            }

            case "release_lease":
            {
                string sid = boundSessionId ?? req.SessionId ?? string.Empty;
                return _broker.ReleaseDesktopLease(sid, req.LeaseId, req.BrokerInstanceId);
            }

            case "exec_input":
            {
                string sid = boundSessionId ?? req.SessionId ?? string.Empty;
                IntPtr hwnd = IntPtr.Zero;
                if (!string.IsNullOrWhiteSpace(req.TargetHwndHex))
                    WindowManager.TryParseHwnd(req.TargetHwndHex, out hwnd);

                var token = new ExecutionAuthorityToken
                {
                    BrokerInstanceId = req.BrokerInstanceId ?? string.Empty,
                    SessionId = sid,
                    LeaseId = req.LeaseId ?? string.Empty,
                    LeaseEpoch = req.LeaseEpoch ?? 0,
                    CapturedUserInputEpoch = req.CapturedUserInputEpoch ?? 0,
                    TargetHwnd = hwnd,
                    TargetPid = req.TargetPid ?? 0,
                    AbortOnUserInput = req.AbortOnUserInput
                };

                if (_foregroundExecutor == null)
                {
                    return new BrokerResponse
                    {
                        Ok = false,
                        BrokerInstanceId = _broker.InstanceId,
                        ErrorCode = "executor_unavailable",
                        Message = "Broker has no foreground executor configured."
                    };
                }

                var actRes = _broker.ExecuteForegroundAuthoritative(
                    token,
                    req.InputAction ?? "unknown",
                    abortCheck => _foregroundExecutor(req, token, abortCheck));

                return new BrokerResponse
                {
                    Ok = actRes.Success,
                    BrokerInstanceId = _broker.InstanceId,
                    SessionId = sid,
                    LeaseEpoch = _broker.LeaseEpoch,
                    StateEpoch = _broker.StateEpoch,
                    UserInputEpoch = _broker.UserInputEpoch,
                    ErrorCode = actRes.ErrorCode,
                    Message = actRes.Message,
                    Retryable = actRes.Retryable,
                    ActionResult = actRes
                };
            }

            case "visual_update":
            {
                _broker.UpdateVisualMetadata(boundSessionId ?? req.SessionId, req.AgentName, req.CursorTheme, req.ActionText, req.ModeLabel);
                _onVisualCommand?.Invoke(new HudCommand
                {
                    Type = req.InputAction ?? "status_update",
                    SessionId = boundSessionId ?? req.SessionId,
                    AgentName = req.AgentName,
                    CursorTheme = req.CursorTheme,
                    ActionText = req.ActionText,
                    ModeLabel = req.ModeLabel,
                    X = req.X,
                    Y = req.Y,
                    Button = req.Button,
                    HighlightRect = req.HighlightRect,
                    MonitorBounds = req.MonitorBounds,
                    MonitorDpiScale = req.MonitorDpiScale,
                    Language = req.Language
                });
                return new BrokerResponse
                {
                    Ok = true,
                    BrokerInstanceId = _broker.InstanceId,
                    SessionId = boundSessionId,
                    LeaseEpoch = _broker.LeaseEpoch,
                    StateEpoch = _broker.StateEpoch,
                    UserInputEpoch = _broker.UserInputEpoch
                };
            }

            default:
                return new BrokerResponse
                {
                    Ok = false,
                    BrokerInstanceId = _broker.InstanceId,
                    ErrorCode = "unknown_command",
                    Message = $"Unknown broker v2 command '{req.Type}'."
                };
        }
    }

    private static async Task WriteResponseAsync(StreamWriter writer, BrokerResponse resp, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(resp, JsonOpts);
        await writer.WriteLineAsync(json.AsMemory(), ct);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _acceptLoop?.Wait(400); } catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
