using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WinPilot.Core.Automation;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Mcp;

/// <summary>
/// Zero-dependency JSON-RPC 2.0 MCP stdio server returning native MCP ImageContent + token-lean UTF-8 text.
/// Never writes logs to stdout; stderr is reserved for diagnostics.
/// </summary>
public sealed partial class McpServer
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly PilotSession _session;

    public McpServer(PilotSession session)
    {
        _session = session;
    }

    public async Task RunAsync()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);

        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(line);
            }
            catch (Exception ex)
            {
                await WriteErrorAsync(writer, null, -32700, $"Parse error: {ex.Message}");
                continue;
            }

            if (root is not JsonObject req) continue;

            JsonNode? id = req["id"]?.DeepClone();
            string method = req["method"]?.GetValue<string>() ?? string.Empty;
            JsonObject? @params = req["params"] as JsonObject;

            if (id == null)
            {
                continue;
            }

            try
            {
                JsonNode result = method switch
                {
                    "initialize" => HandleInitialize(@params),
                    "ping" => new JsonObject(),
                    "tools/list" => HandleToolsList(),
                    "tools/call" => await HandleToolCallAsync(@params),
                    _ => throw new NotSupportedException($"Method not found: {method}")
                };

                var response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result
                };
                await writer.WriteLineAsync(response.ToJsonString(JsonOpts));
            }
            catch (NotSupportedException ex)
            {
                await WriteErrorAsync(writer, id, -32601, ex.Message);
            }
            catch (Exception ex)
            {
                await WriteErrorAsync(writer, id, -32603, ex.Message);
            }
        }
    }

    private JsonNode HandleInitialize(JsonObject? @params)
    {
        string clientProtocol = @params?["protocolVersion"]?.GetValue<string>() ?? "2024-11-05";
        var result = new JsonObject
        {
            ["protocolVersion"] = clientProtocol,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "winpilot",
                ["version"] = typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion.Split('+')[0] ?? "unknown"
            }
        };
        if (_session.ProtectedWindow is string hwnd)
            result["instructions"] = $"Protected background session for {hwnd}. Use winpilot_snapshot, then snapshotId and a UIA refId. " +
                "Only Edit replace/append and Button invoke are enabled. Never replay an uncertain delivery.";
        return result;
    }

    private JsonNode HandleToolsList()
    {
        if (_session.ProtectedWindow != null) return ProtectedTools.DeepClone();
        var tools = new JsonArray
        {
            ToolDef("winpilot_list_windows",
                "List visible Windows apps, owned dialogs/popups, and monitors with DPI scales.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["filter"] = Prop("string", "Optional filter matching title, process, or HWND."),
                        ["includeMinimized"] = Prop("boolean", "Include minimized windows (default true).")
                    }
                }),

            ToolDef("winpilot_snapshot",
                "Capture a window (even when occluded via PrintWindow or Windows.Graphics.Capture WGC for 3D/DirectX/OpenGL/Unity) or monitor, inspect UIA controls (e*) + auto Windows OCR (o*), optionally crop/zoom a region 1:1, and return a Set-of-Mark annotated image + lean element list.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["window"] = Prop("string", "HWND hex, process name, or title substring. Omit for foreground window."),
                        ["fullScreen"] = Prop("boolean", "Capture an entire monitor instead of a single window."),
                        ["monitorIndex"] = Prop("integer", "0-based monitor index when fullScreen=true."),
                        ["captureMethod"] = Prop("string", "'auto' (default: WGC for 3D/Unity or blank PrintWindow), 'wgc', 'printwindow', or 'bitblt'."),
                        ["includeUia"] = Prop("boolean", "Inspect UIA controls (default true)."),
                        ["includeOcr"] = Prop("string", "'auto' (default, runs if <8 interactive UIA controls), 'always', or 'never'."),
                        ["annotate"] = Prop("boolean", "Draw Set-of-Mark boxes & badges (default true)."),
                        ["showGrid"] = Prop("boolean", "Draw coordinate ruler along top/left edges (default true)."),
                        ["includeScreenshot"] = Prop("boolean", "Return rendered image (default true). Set false for ultra-fast ~70ms UIA-only read."),
                        ["maxEdge"] = Prop("integer", "Max image width/height in pixels (default 1280)."),
                        ["maxElements"] = Prop("integer", "Max UIA elements (default 120)."),
                        ["query"] = Prop("string", "Filter elements containing substring."),
                        ["sourceSnapshotId"] = Prop("string", "Optional prior snapshotId whose pixel space cropX/Y/Width/Height refer to."),
                        ["cropX"] = Prop("integer", "Optional 1:1 zoom crop left X (in prior snapshot or window pixels)."),
                        ["cropY"] = Prop("integer", "Optional 1:1 zoom crop top Y."),
                        ["cropWidth"] = Prop("integer", "Optional 1:1 zoom crop width."),
                        ["cropHeight"] = Prop("integer", "Optional 1:1 zoom crop height."),
                        ["freshness"] = Prop("string", "WGC CaptureSessionPool freshness: 'latest' (default, fastest warm hit), 'fresh' (wait for frame after request start), or 'after_action'."),
                        ["freshnessTimeoutMs"] = Prop("integer", "Max wait ms for 'fresh'/'after_action' warm WGC frame (default 350; cold WGC session startup allows up to 900ms).")
                    }
                }),

            ToolDef("winpilot_click",
                "Click a UI element by refId (e*/o*) or snapshot/screen (x,y). Automatically compensates if the window moved since snapshotId and guards against resizes.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["refId"] = Prop("string", "Element ref ID (e.g. 'e4', 'o2')."),
                        ["x"] = Prop("integer", "X coordinate (snapshot image px by default)."),
                        ["y"] = Prop("integer", "Y coordinate (snapshot image px by default)."),
                        ["coordSpace"] = Prop("string", "'snapshot' (default when a snapshot exists), 'window', or 'screen'."),
                        ["button"] = Prop("string", "'left' (default), 'right', 'middle', or 'double'."),
                        ["window"] = Prop("string", "Optional target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId (keeps last 6 snapshots for multi-window workflows)."),
                        ["mode"] = Prop("string", "'auto' (default), 'background', or 'foreground'."),
                        ["verify"] = Prop("string", "Verification level: 'l0' (default delivery check), 'auto'/'l1' (single-element UIA readback), or 'none'."),
                        ["expect"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Optional L2 post-action assertion: { kind: 'toggle_state'|'value_equals'|'value_contains'|'text_appears'|'window_title_contains'|'focus_gained', equals, text, timeoutMs }."
                        }
                    }
                }),

            ToolDef("winpilot_type",
                "Type text cleanly (Chinese/Unicode IME-safe) via UIA ValuePattern, background WM_CHAR, or atomic Unicode injection.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("text"),
                    ["properties"] = new JsonObject
                    {
                        ["text"] = Prop("string", "Text to input."),
                        ["refId"] = Prop("string", "Optional target element ref ID."),
                        ["x"] = Prop("integer", "Optional X coordinate."),
                        ["y"] = Prop("integer", "Optional Y coordinate."),
                        ["coordSpace"] = Prop("string", "'snapshot' (default when a snapshot exists), 'window', or 'screen'."),
                        ["clearFirst"] = Prop("boolean", "Clear existing content first (default false)."),
                        ["pressEnter"] = Prop("boolean", "Press Enter after typing (default false)."),
                        ["textMode"] = Prop("string", "Write verification semantics: 'insert' (default), 'replace', or 'append'."),
                        ["newlinePolicy"] = Prop("string", "Multiline '\\n' handling: 'preserve' (default: Shift+Enter on chat/modern editors to prevent accidental submit), 'shift_enter', 'enter', or 'reject'."),
                        ["allowSubmit"] = Prop("boolean", "Allow raw Enter newlines when newlinePolicy='enter' (default false)."),
                        ["window"] = Prop("string", "Optional target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId."),
                        ["mode"] = Prop("string", "'auto' (default), 'background', or 'foreground'."),
                        ["verify"] = Prop("string", "Verification level: 'l0' (default), 'auto'/'l1' (UIA ValuePattern readback), or 'none'."),
                        ["expect"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Optional L2 post-action assertion."
                        }
                    }
                }),

            ToolDef("winpilot_hotkey",
                "Send a key or shortcut chord (e.g. 'Enter', 'Ctrl+S', 'Ctrl+Shift+P'). Sensitive system chords (Alt+F4, Win+L) blocked unless allowSystemShortcut=true.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("keys"),
                    ["properties"] = new JsonObject
                    {
                        ["keys"] = Prop("string", "Key or chord."),
                        ["window"] = Prop("string", "Optional target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId to bind the exact target window."),
                        ["mode"] = Prop("string", "'auto' (default), 'background', or 'foreground'."),
                        ["allowSystemShortcut"] = Prop("boolean", "Allow sensitive system chords (default false).")
                    }
                }),

            ToolDef("winpilot_scroll",
                "Scroll up/down/left/right via UIA ScrollPattern or background WM_MOUSEWHEEL without hijacking user mouse.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["direction"] = Prop("string", "'down' (default), 'up', 'left', or 'right'."),
                        ["amount"] = Prop("integer", "Scroll steps (default 3, max 20)."),
                        ["refId"] = Prop("string", "Optional scrollable ref ID."),
                        ["x"] = Prop("integer", "Optional X coordinate."),
                        ["y"] = Prop("integer", "Optional Y coordinate."),
                        ["coordSpace"] = Prop("string", "'snapshot' (default when a snapshot exists), 'window', or 'screen'."),
                        ["window"] = Prop("string", "Optional target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId."),
                        ["mode"] = Prop("string", "'auto' (default), 'background', or 'foreground'.")
                    }
                }),

            ToolDef("winpilot_drag",
                "Smoothly drag from (fromX,fromY) to (toX,toY) and restore the user's physical cursor immediately.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("fromX", "fromY", "toX", "toY"),
                    ["properties"] = new JsonObject
                    {
                        ["fromX"] = Prop("integer", "Start X."),
                        ["fromY"] = Prop("integer", "Start Y."),
                        ["toX"] = Prop("integer", "End X."),
                        ["toY"] = Prop("integer", "End Y."),
                        ["coordSpace"] = Prop("string", "'snapshot' (default when a snapshot exists), 'window', or 'screen'."),
                        ["window"] = Prop("string", "Optional target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId."),
                        ["mode"] = Prop("string", "'auto' (default) or 'foreground'.")
                    }
                }),

            ToolDef("winpilot_batch",
                "Execute ordered UI steps (click, type, hotkey, scroll, drag, wait, focus) in ONE tool call, optionally returning a fresh annotated snapshot.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("steps"),
                    ["properties"] = new JsonObject
                    {
                        ["steps"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "Ordered action steps.",
                            ["items"] = new JsonObject { ["type"] = "object" }
                        },
                        ["window"] = Prop("string", "Optional target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId for step refs/coordinates."),
                        ["mode"] = Prop("string", "'auto' (default), 'background', or 'foreground'."),
                        ["snapshotAfter"] = Prop("boolean", "Capture fresh post-action snapshot after all steps (default true, uses freshness='after_action')."),
                        ["focusPolicy"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Optional batch focus lease policy: { scope: 'step'|'batch', restore: 'if_safe'|'never', maxLeaseMs: 250..3000, abortOnUserInput: true }."
                        }
                    }
                }),

            ToolDef("winpilot_wait",
                "Wait until UI text appears, or omit waitForText to wait until pixels stabilize.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["waitForText"] = Prop("string", "Optional UI text substring."),
                        ["timeoutMs"] = Prop("integer", "Timeout in ms (default 6000)."),
                        ["window"] = Prop("string", "Optional target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId to bind target window.")
                    }
                }),

            ToolDef("winpilot_window_control",
                "Launch an app (detached from MCP job) or manage a window (focus, restore, maximize, minimize, close, move_resize). Enforces user pause/stop/background-only safety locks.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("operation"),
                    ["properties"] = new JsonObject
                    {
                        ["operation"] = Prop("string", "'launch', 'focus', 'restore', 'maximize', 'minimize', 'close', or 'move_resize'."),
                        ["window"] = Prop("string", "Target window selector."),
                        ["snapshotId"] = Prop("string", "Optional snapshotId to bind target window."),
                        ["target"] = Prop("string", "Executable/URL to launch."),
                        ["arguments"] = Prop("string", "Optional launch arguments."),
                        ["background"] = Prop("boolean", "Start minimized (default false)."),
                        ["x"] = Prop("integer", "X for move_resize."),
                        ["y"] = Prop("integer", "Y for move_resize."),
                        ["width"] = Prop("integer", "Width for move_resize."),
                        ["height"] = Prop("integer", "Height for move_resize.")
                    }
                }),

            ToolDef("winpilot_hud",
                "Control the translucent glass HUD (automatically localized to Antigravity's display language), glowing border aura, independent virtual cursor, and background-only lock.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("command"),
                    ["properties"] = new JsonObject
                    {
                        ["command"] = Prop("string", "'show', 'hide', 'status', 'pause', 'resume', 'stop', 'pause_agent', 'resume_agent', 'set_agent', 'set_mode', 'set_language', or 'demo'."),
                        ["agentName"] = Prop("string", "HUD display name (default 'Gemini'; '白序'/'BaiXu'/'Codex' auto-selects dragon theme)."),
                        ["cursorTheme"] = Prop("string", "Virtual cursor & aura theme: 'gemini' (blue-violet-pink star-wing) or 'dragon' (moon-white & ice-blue petite dragon wing)."),
                        ["sessionId"] = Prop("string", "Optional target agent sessionId for pause_agent/resume_agent."),
                        ["actionText"] = Prop("string", "Optional status subtitle."),
                        ["mode"] = Prop("string", "'auto', 'background', or 'foreground'."),
                        ["backgroundOnlyLock"] = Prop("boolean", "Lock strict background-only execution."),
                        ["language"] = Prop("string", "Optional display language override (e.g. 'en', 'zh-CN', 'zh-TW', 'ja', 'ko') or 'auto' to follow Antigravity's language setting.")
                    }
                })
        };

        return new JsonObject { ["tools"] = tools };
    }

    public async Task<JsonNode> HandleToolCallAsync(JsonObject? @params)
    {
        string name = @params?["name"]?.GetValue<string>() ?? string.Empty;
        JsonObject args = @params?["arguments"] as JsonObject ?? new JsonObject();
        if (_session.ProtectedWindow != null)
        {
            if (@params?["arguments"] is not (null or JsonObject)) return ProtectedError();
            if (ProtectedArgumentError(name, args) is { } error) return ProtectedError(error);
        }

        return name switch
        {
            "winpilot_list_windows" => CallListWindows(args),
            "winpilot_snapshot" => await CallSnapshotAsync(args),
            "winpilot_click" => CallClick(args),
            "winpilot_type" => CallType(args),
            "winpilot_hotkey" => CallHotkey(args),
            "winpilot_scroll" => CallScroll(args),
            "winpilot_drag" => CallDrag(args),
            "winpilot_batch" => await CallBatchAsync(args),
            "winpilot_wait" => await CallWaitAsync(args),
            "winpilot_window_control" => CallWindowControl(args),
            "winpilot_hud" => await CallHudAsync(args),
            _ => ErrorResult($"Unknown tool: {name}")
        };
    }

    private JsonNode CallListWindows(JsonObject args)
    {
        if (_session.ProtectedWindow != null)
        {
            var bound = _session.GetProtectedWindowInfo(out string? error);
            if (bound == null) return ProtectedError(error ?? "window_identity_changed");
            return TextResult(JsonSerializer.Serialize(new { windows = new[] { bound } }, JsonOpts));
        }
        string? filter = Str(args, "filter");
        bool includeMin = Bool(args, "includeMinimized", true);
        var payload = new
        {
            wgcSupported = _session.Capture.IsWgcSupported,
            monitors = DpiHelper.GetMonitors(),
            windows = _session.Windows.ListWindows(includeMin, filter)
        };
        return TextResult(JsonSerializer.Serialize(payload, JsonOpts));
    }

    private async Task<JsonNode> CallSnapshotAsync(JsonObject args)
    {
        var opts = new SnapshotOptions
        {
            Window = Str(args, "window"),
            FullScreen = Bool(args, "fullScreen", false),
            MonitorIndex = IntOpt(args, "monitorIndex"),
            CaptureMethod = Str(args, "captureMethod") ?? "auto",
            IncludeUia = Bool(args, "includeUia", true),
            IncludeOcr = Str(args, "includeOcr") ?? "auto",
            Annotate = Bool(args, "annotate", true),
            ShowGrid = Bool(args, "showGrid", true),
            IncludeScreenshot = Bool(args, "includeScreenshot", true),
            MaxEdge = Int(args, "maxEdge", 1280),
            MaxElements = Int(args, "maxElements", 120),
            Query = Str(args, "query"),
            SourceSnapshotId = Str(args, "sourceSnapshotId"),
            CropX = IntOpt(args, "cropX"),
            CropY = IntOpt(args, "cropY"),
            CropWidth = IntOpt(args, "cropWidth"),
            CropHeight = IntOpt(args, "cropHeight"),
            Freshness = Str(args, "freshness") ?? "latest",
            FreshnessTimeoutMs = Int(args, "freshnessTimeoutMs", 350)
        };

        var snap = await _session.SnapshotAsync(opts);
        return BuildSnapshotMcpResult(snap);
    }

    private JsonNode CallClick(JsonObject args)
    {
        if (!TryGetOptionalInt(args, "x", out int? x, out string? xErr))
            return InvalidArgumentToolResult("click", xErr!);
        if (!TryGetOptionalInt(args, "y", out int? y, out string? yErr))
            return InvalidArgumentToolResult("click", yErr!);
        if (!TryGetOptionalString(args, "coordSpace", out string? coordSpace, out string? csErr))
            return InvalidArgumentToolResult("click", csErr!);
        if (!TryParseExpect(args, out ExpectSpec? expect, out string? expErr, validateSemantics: _session.ProtectedWindow == null))
            return InvalidArgumentToolResult("click", expErr!);

        var res = _session.Click(
            refId: Str(args, "refId"),
            x: x,
            y: y,
            coordSpace: coordSpace,
            button: Str(args, "button") ?? "left",
            window: Str(args, "window"),
            mode: Str(args, "mode"),
            snapshotId: Str(args, "snapshotId"),
            verify: Str(args, "verify"),
            expect: expect);
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: !res.Success);
    }

    private JsonNode CallType(JsonObject args)
    {
        if (!TryGetOptionalInt(args, "x", out int? x, out string? xErr))
            return InvalidArgumentToolResult("type", xErr!);
        if (!TryGetOptionalInt(args, "y", out int? y, out string? yErr))
            return InvalidArgumentToolResult("type", yErr!);
        if (!TryGetOptionalString(args, "coordSpace", out string? coordSpace, out string? csErr))
            return InvalidArgumentToolResult("type", csErr!);
        if (!TryParseExpect(args, out ExpectSpec? expect, out string? expErr, validateSemantics: _session.ProtectedWindow == null))
            return InvalidArgumentToolResult("type", expErr!);

        var res = _session.TypeText(
            text: Str(args, "text") ?? "",
            refId: Str(args, "refId"),
            x: x,
            y: y,
            coordSpace: coordSpace,
            clearFirst: Bool(args, "clearFirst", false),
            pressEnter: Bool(args, "pressEnter", false),
            window: Str(args, "window"),
            mode: Str(args, "mode"),
            snapshotId: Str(args, "snapshotId"),
            verify: Str(args, "verify"),
            expect: expect,
            textMode: Str(args, "textMode"),
            newlinePolicy: Str(args, "newlinePolicy"),
            allowSubmit: Bool(args, "allowSubmit", false));
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: !res.Success);
    }

    private JsonNode CallHotkey(JsonObject args)
    {
        var res = _session.Hotkey(
            keys: Str(args, "keys") ?? "",
            window: Str(args, "window"),
            mode: Str(args, "mode"),
            allowSystemShortcut: Bool(args, "allowSystemShortcut", false),
            snapshotId: Str(args, "snapshotId"));
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: !res.Success);
    }

    private JsonNode CallScroll(JsonObject args)
    {
        if (!TryGetOptionalInt(args, "x", out int? x, out string? xErr))
            return InvalidArgumentToolResult("scroll", xErr!);
        if (!TryGetOptionalInt(args, "y", out int? y, out string? yErr))
            return InvalidArgumentToolResult("scroll", yErr!);
        if (!TryGetOptionalString(args, "coordSpace", out string? coordSpace, out string? csErr))
            return InvalidArgumentToolResult("scroll", csErr!);

        var res = _session.Scroll(
            direction: Str(args, "direction") ?? "down",
            amount: Int(args, "amount", 3),
            refId: Str(args, "refId"),
            x: x,
            y: y,
            coordSpace: coordSpace,
            window: Str(args, "window"),
            mode: Str(args, "mode"),
            snapshotId: Str(args, "snapshotId"));
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: !res.Success);
    }

    private JsonNode CallDrag(JsonObject args)
    {
        if (HasNonNullProperty(args, "refId") || HasNonNullProperty(args, "fromRefId") || HasNonNullProperty(args, "toRefId"))
            return InvalidArgumentToolResult("drag", "Drag does not support element references (refId/fromRefId/toRefId); specify explicit fromX, fromY, toX, toY.");
        if (HasNonNullProperty(args, "x") || HasNonNullProperty(args, "y"))
            return InvalidArgumentToolResult("drag", "winpilot_drag requires fromX, fromY, toX, toY; do not pass conflicting x/y aliases.");
        if (!TryGetRequiredInt(args, "fromX", out int fromX, out string? fxErr))
            return InvalidArgumentToolResult("drag", fxErr!);
        if (!TryGetRequiredInt(args, "fromY", out int fromY, out string? fyErr))
            return InvalidArgumentToolResult("drag", fyErr!);
        if (!TryGetRequiredInt(args, "toX", out int toX, out string? txErr))
            return InvalidArgumentToolResult("drag", txErr!);
        if (!TryGetRequiredInt(args, "toY", out int toY, out string? tyErr))
            return InvalidArgumentToolResult("drag", tyErr!);
        if (!TryGetOptionalString(args, "coordSpace", out string? coordSpace, out string? csErr))
            return InvalidArgumentToolResult("drag", csErr!);

        var res = _session.Drag(
            fromX: fromX,
            fromY: fromY,
            toX: toX,
            toY: toY,
            coordSpace: coordSpace,
            window: Str(args, "window"),
            mode: Str(args, "mode"),
            snapshotId: Str(args, "snapshotId"));
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: !res.Success);
    }

    private async Task<JsonNode> CallBatchAsync(JsonObject args)
    {
        if (!args.TryGetPropertyValue("steps", out JsonNode? rawSteps) || rawSteps is not JsonArray stepsNode)
        {
            return BuildBatchMcpResult(BatchValidationError("invalid_argument", "Argument 'steps' is required and must be an array.", 0));
        }

        if (!TryParseFocusPolicy(args, out FocusPolicy? focusPolicy, out string? fpErr))
        {
            return BuildBatchMcpResult(BatchValidationError("invalid_argument", fpErr!, stepsNode.Count));
        }

        bool ordinaryMode = _session.ProtectedWindow == null;
        if (!TryParseBatchStepsArray(stepsNode, ordinaryMode, out var steps, out string? parseErr, out int totalSteps))
        {
            return BuildBatchMcpResult(BatchValidationError("invalid_argument", parseErr!, totalSteps));
        }

        var result = await _session.ExecuteBatchAsync(
            steps,
            window: Str(args, "window"),
            mode: Str(args, "mode"),
            snapshotAfter: Bool(args, "snapshotAfter", true),
            snapshotId: Str(args, "snapshotId"),
            focusPolicy: focusPolicy);

        return BuildBatchMcpResult(result);
    }

    private static JsonNode BuildBatchMcpResult(BatchResult result)
    {
        var content = new JsonArray();
        var sb = new StringBuilder();
        var finalSnapshotError = result.FinalSnapshot is { Success: false } snapFail
            ? new
            {
                success = false,
                errorCode = snapFail.ErrorCode ?? "snapshot_failed",
                message = snapFail.ErrorMessage ?? "Snapshot failed.",
                ms = snapFail.ElapsedMs
            }
            : null;

        var header = new
        {
            result.Success,
            result.CompletedSteps,
            result.TotalSteps,
            result.MayHaveApplied,
            result.ForegroundImpact,
            result.ErrorCode,
            result.Message,
            result.Retryable,
            result.FocusRestored,
            result.CursorRestored,
            result.BoundWindowHwndHex,
            result.LeaseEpoch,
            result.ElapsedMs,
            steps = result.StepResults.Select(s => new { s.Action, s.Success, s.Delivery, s.ErrorCode, s.SuspectedCause, s.Retryable, s.FocusRestored, s.CursorRestored, s.TargetHwndHex, s.Verification, s.ElapsedMs, s.Message, s.ForegroundImpact, s.MayHaveApplied, s.BackgroundEpoch }),
            finalSnapshot = finalSnapshotError
        };
        sb.AppendLine(JsonSerializer.Serialize(header, JsonOpts));

        if (result.FinalSnapshot is { Success: true })
        {
            sb.AppendLine(FormatSnapshotTextBlock(result.FinalSnapshot));
        }

        content.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = sb.ToString().TrimEnd()
        });

        if (result.FinalSnapshot?.ImageBytes != null)
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(result.FinalSnapshot.ImageBytes),
                ["mimeType"] = result.FinalSnapshot.ImageMimeType ?? "image/jpeg"
            });
        }

        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = !result.Success
        };
    }

    private async Task<JsonNode> CallWaitAsync(JsonObject args)
    {
        var res = await _session.WaitAsync(
            waitForText: Str(args, "waitForText"),
            timeoutMs: Int(args, "timeoutMs", 6000),
            window: Str(args, "window"),
            snapshotId: Str(args, "snapshotId"));
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: !res.Success);
    }

    private JsonNode CallWindowControl(JsonObject args)
    {
        var res = _session.WindowControl(
            operation: Str(args, "operation") ?? "",
            window: Str(args, "window"),
            target: Str(args, "target"),
            arguments: Str(args, "arguments"),
            background: Bool(args, "background", false),
            x: IntOpt(args, "x"),
            y: IntOpt(args, "y"),
            width: IntOpt(args, "width"),
            height: IntOpt(args, "height"),
            snapshotId: Str(args, "snapshotId"));
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: !res.Success);
    }

    private async Task<JsonNode> CallHudAsync(JsonObject args)
    {
        string cmd = (Str(args, "command") ?? "status").ToLowerInvariant();
        if (_session.ProtectedWindow != null)
        {
            if (cmd is not ("status" or "pause" or "stop") || args.Any(arg => arg.Key != "command")) return ProtectedError();
            var status = cmd == "status" ? _session.Hud.GetGuardStatus() : _session.Hud.Send(new HudCommand { Type = cmd });
            if (status?.Ok != true) return ProtectedError("hud_unavailable");
            var self = status.Sessions?.FirstOrDefault(s => s.SessionId == _session.Hud.SessionId);
            if (self?.ProtectedWindow != _session.ProtectedWindow) return ProtectedError("session_mismatch");
            return TextResult(JsonSerializer.Serialize(new
            {
                protectedWindow = self.ProtectedWindow, self.BackgroundState, self.Paused, status.Stopped, backgroundOnlyLock = true
            }, JsonOpts));
        }
        string? agent = Str(args, "agentName");
        if (!string.IsNullOrWhiteSpace(agent)) _session.Hud.AgentName = agent;

        string? cursorTheme = Str(args, "cursorTheme");
        if (!string.IsNullOrWhiteSpace(cursorTheme)) _session.Hud.CursorTheme = cursorTheme;

        string? mode = Str(args, "mode");
        if (!string.IsNullOrWhiteSpace(mode)) _session.DefaultMode = mode;

        string? language = Str(args, "language");
        if (!string.IsNullOrWhiteSpace(language))
        {
            AppLocaleResolver.OverrideLanguage = language;
            _session.Hud.LanguageOverride = AppLocaleResolver.OverrideLanguage;
        }

        if (cmd == "demo")
        {
            var mon = DpiHelper.GetMonitors().FirstOrDefault(m => m.IsPrimary) ?? new MonitorInfoModel { Bounds = new RectBox(0, 0, 1920, 1080), DpiScale = 1.0 };
            _session.Hud.Send(new HudCommand
            {
                Type = "show",
                AgentName = _session.Hud.AgentName,
                CursorTheme = _session.Hud.CursorTheme,
                ActionText = WinPilotStrings.Current.DemoRunning,
                ModeLabel = _session.DefaultMode,
                Language = language,
                MonitorBounds = mon.Bounds,
                MonitorDpiScale = mon.DpiScale
            });
            int cx = mon.Bounds.CenterX, cy = mon.Bounds.CenterY;
            _session.Hud.AnimateVirtualCursor(cx - 220, cy - 80, new RectBox(cx - 280, cy - 110, 120, 60));
            await Task.Delay(350);
            _session.Hud.PlayClickRipple(cx - 220, cy - 80, "left");
            await Task.Delay(450);
            _session.Hud.AnimateVirtualCursor(cx + 180, cy + 40, new RectBox(cx + 120, cy + 10, 120, 60));
            await Task.Delay(350);
            _session.Hud.PlayClickRipple(cx + 180, cy + 40, "right");
            return TextResult(JsonSerializer.Serialize(_session.Hud.GetStatus(), JsonOpts));
        }

        string ipcType = cmd switch
        {
            "status" => "get_status",
            "set_agent" => "status_update",
            _ => cmd
        };

        bool? bgLock = args.ContainsKey("backgroundOnlyLock") ? Bool(args, "backgroundOnlyLock", false) : null;
        var resp = _session.Hud.Send(new HudCommand
        {
            Type = ipcType,
            SessionId = Str(args, "sessionId"),
            AgentName = _session.Hud.AgentName,
            CursorTheme = _session.Hud.CursorTheme,
            ActionText = Str(args, "actionText"),
            ModeLabel = mode,
            BackgroundOnlyLock = bgLock,
            Language = language
        }, 500);

        return TextResult(
            JsonSerializer.Serialize(resp ?? new HudStatusResponse { Ok = false, ErrorCode = "hud_unavailable" }, JsonOpts),
            isError: resp == null || !resp.Ok || !string.IsNullOrEmpty(resp.ErrorCode));
    }

    private static JsonNode BuildSnapshotMcpResult(SnapshotResult snap)
    {
        if (!snap.Success)
        {
            var errPayload = new
            {
                success = false,
                errorCode = snap.ErrorCode ?? "snapshot_failed",
                message = snap.ErrorMessage ?? "Snapshot failed.",
                ms = snap.ElapsedMs
            };
            return TextResult(JsonSerializer.Serialize(errPayload, JsonOpts), isError: true);
        }

        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = FormatSnapshotTextBlock(snap)
            }
        };

        if (snap.ImageBytes != null)
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(snap.ImageBytes),
                ["mimeType"] = snap.ImageMimeType ?? "image/jpeg"
            });
        }

        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = false
        };
    }

    private static bool HasNonNullProperty(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out JsonNode? node) && node != null;

    private static bool TryGetStrictInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue val) return false;
        if (val.TryGetValue<int>(out value)) return true;
        if (val.TryGetValue<long>(out long l) && l >= int.MinValue && l <= int.MaxValue)
        {
            value = (int)l;
            return true;
        }
        return false;
    }

    private static bool TryGetOptionalInt(JsonObject obj, string key, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node == null) return true;
        if (TryGetStrictInt(node, out int parsed))
        {
            value = parsed;
            return true;
        }
        error = $"Argument '{key}' must be an integer.";
        return false;
    }

    private static bool TryGetRequiredInt(JsonObject obj, string key, out int value, out string? error)
    {
        value = 0;
        error = null;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node == null)
        {
            error = $"Missing required integer argument '{key}'.";
            return false;
        }
        if (TryGetStrictInt(node, out value)) return true;
        error = $"Argument '{key}' must be an integer.";
        return false;
    }

    private static bool TryGetOptionalString(JsonObject obj, string key, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node == null) return true;
        if (node is JsonValue val && val.TryGetValue<string>(out value)) return true;
        error = $"Argument '{key}' must be a string.";
        return false;
    }

    public static bool TryParseStandaloneExpectJson(string rawJson, out ExpectSpec? expect, out string? error)
    {
        expect = null;
        error = null;
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            error = $"Invalid expect JSON: {ex.Message}";
            return false;
        }

        var wrapper = new JsonObject { ["expect"] = parsed };
        return TryParseExpect(wrapper, out expect, out error, validateSemantics: true, fieldPath: "expect");
    }

    public static bool TryParseBatchStepsJson(
        string rawJson,
        bool validateSemantics,
        out List<BatchStep> steps,
        out string? error,
        out int totalSteps)
    {
        steps = new List<BatchStep>();
        error = null;
        totalSteps = 0;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            error = $"Invalid batch steps JSON: {ex.Message}";
            return false;
        }

        if (root is not JsonArray stepsNode)
        {
            error = "Argument 'steps' must be a JSON array.";
            return false;
        }

        return TryParseBatchStepsArray(stepsNode, validateSemantics, out steps, out error, out totalSteps);
    }

    private static bool TryParseBatchStepsArray(
        JsonArray stepsNode,
        bool validateSemantics,
        out List<BatchStep> steps,
        out string? error,
        out int totalSteps)
    {
        steps = new List<BatchStep>(stepsNode.Count);
        error = null;
        totalSteps = stepsNode.Count;

        for (int i = 0; i < stepsNode.Count; i++)
        {
            if (stepsNode[i] is not JsonObject stepObj)
            {
                error = $"steps[{i}] must be an object.";
                return false;
            }

            if (!TryParseExpect(stepObj, out ExpectSpec? parsedExpect, out string? expErr, validateSemantics: validateSemantics, fieldPath: $"steps[{i}].expect"))
            {
                error = expErr;
                return false;
            }

            if (validateSemantics && !TryValidateRawBatchStep(stepObj, i, out string? stepErr))
            {
                error = stepErr;
                return false;
            }

            BatchStep? step;
            try
            {
                step = JsonSerializer.Deserialize<BatchStep>(stepObj.ToJsonString(), JsonOpts);
            }
            catch (JsonException ex)
            {
                error = $"steps[{i}] has invalid field types: {ex.Message}";
                return false;
            }

            if (step == null)
            {
                error = $"steps[{i}] could not be parsed.";
                return false;
            }

            step.Expect = parsedExpect;
            steps.Add(step);
        }

        return true;
    }

    internal static bool TryParseExpect(
        JsonObject args,
        out ExpectSpec? expect,
        out string? error,
        bool validateSemantics = true,
        string fieldPath = "expect")
    {
        expect = null;
        error = null;
        if (!args.TryGetPropertyValue("expect", out JsonNode? node))
            return true;

        if (node is not JsonObject expObj)
        {
            error = $"{fieldPath} must be an object (omit '{fieldPath}' if no expectation is needed).";
            return false;
        }

        foreach (var kv in expObj)
        {
            if (kv.Key is not ("kind" or "equals" or "text" or "timeoutMs"))
            {
                error = $"{fieldPath} contains unsupported property '{kv.Key}'.";
                return false;
            }
        }

        if (!expObj.TryGetPropertyValue("kind", out JsonNode? kindNode) || kindNode == null ||
            kindNode is not JsonValue kindVal || !kindVal.TryGetValue<string>(out string? kind) ||
            string.IsNullOrWhiteSpace(kind))
        {
            error = $"{fieldPath}.kind is required and must be a non-empty string.";
            return false;
        }

        string? equalsValue = null;
        if (expObj.TryGetPropertyValue("equals", out JsonNode? eqNode))
        {
            if (eqNode is not JsonValue eqVal || !eqVal.TryGetValue<string>(out equalsValue))
            {
                error = $"{fieldPath}.equals must be a string.";
                return false;
            }
        }

        string? textValue = null;
        if (expObj.TryGetPropertyValue("text", out JsonNode? txtNode))
        {
            if (txtNode is not JsonValue txtVal || !txtVal.TryGetValue<string>(out textValue))
            {
                error = $"{fieldPath}.text must be a string.";
                return false;
            }
        }

        int timeoutMs = 1200;
        if (expObj.TryGetPropertyValue("timeoutMs", out JsonNode? toNode))
        {
            if (toNode == null || !TryGetStrictInt(toNode, out timeoutMs) || (validateSemantics && timeoutMs <= 0))
            {
                error = $"{fieldPath}.timeoutMs must be a positive integer.";
                return false;
            }
        }

        var candidate = new ExpectSpec
        {
            Kind = kind,
            EqualsValue = equalsValue,
            Text = textValue,
            TimeoutMs = timeoutMs
        };

        if (validateSemantics && !PilotSession.TryValidateExpect(candidate, out string? semanticErr))
        {
            error = $"{fieldPath}: {semanticErr}";
            return false;
        }

        expect = candidate;
        return true;
    }

    private static bool TryParseFocusPolicy(JsonObject args, out FocusPolicy? policy, out string? error)
    {
        policy = null;
        error = null;
        if (!args.TryGetPropertyValue("focusPolicy", out JsonNode? node) || node == null)
            return true;

        if (node is not JsonObject fpObj)
        {
            error = "Argument 'focusPolicy' must be an object.";
            return false;
        }

        try
        {
            policy = JsonSerializer.Deserialize<FocusPolicy>(fpObj.ToJsonString(), JsonOpts);
            if (policy == null)
            {
                error = "Argument 'focusPolicy' could not be parsed.";
                return false;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Argument 'focusPolicy' is invalid: {ex.Message}";
            return false;
        }
    }

    private static bool TryValidateRawBatchStep(JsonObject stepObj, int index, out string? error)
    {
        error = null;
        if (!stepObj.TryGetPropertyValue("action", out JsonNode? actNode) || actNode == null ||
            actNode is not JsonValue actVal || !actVal.TryGetValue<string>(out string? actionRaw) ||
            string.IsNullOrWhiteSpace(actionRaw))
        {
            error = $"steps[{index}].action is required and must be a non-empty string.";
            return false;
        }

        string action = actionRaw.Trim().ToLowerInvariant();
        if (!TryGetOptionalString(stepObj, "coordSpace", out string? coordSpace, out string? csTypeErr))
        {
            error = $"steps[{index}]: {csTypeErr}";
            return false;
        }
        if (!PilotSession.TryValidateCoordSpace(coordSpace, out _, out string? csValErr))
        {
            error = $"steps[{index}]: {csValErr}";
            return false;
        }

        foreach (string coordKey in new[] { "x", "y", "fromX", "fromY", "toX", "toY" })
        {
            if (!TryGetOptionalInt(stepObj, coordKey, out _, out string? cErr))
            {
                error = $"steps[{index}]: {cErr}";
                return false;
            }
        }

        if (action == "drag")
        {
            if (HasNonNullProperty(stepObj, "refId") || HasNonNullProperty(stepObj, "fromRefId") || HasNonNullProperty(stepObj, "toRefId"))
            {
                error = $"steps[{index}]: Drag does not support element references (refId/fromRefId/toRefId); specify explicit coordinates (fromX/fromY or x/y, plus toX/toY).";
                return false;
            }
        }

        return true;
    }

    private static JsonNode InvalidArgumentToolResult(string action, string message)
    {
        var res = new ActionResult
        {
            Success = false,
            Action = action,
            Delivery = "error",
            ErrorCode = "invalid_argument",
            Retryable = false,
            MayHaveApplied = false,
            ForegroundImpact = "not_attempted",
            Message = message
        };
        return TextResult(JsonSerializer.Serialize(res, JsonOpts), isError: true);
    }

    public static BatchResult BatchValidationError(string errorCode, string message, int totalSteps) => new()
    {
        Success = false,
        CompletedSteps = 0,
        TotalSteps = totalSteps,
        ErrorCode = errorCode,
        Message = message,
        Retryable = false,
        MayHaveApplied = false,
        ForegroundImpact = "not_attempted",
        StepResults =
        [
            new ActionResult
            {
                Success = false,
                Action = "batch",
                Delivery = "error",
                ErrorCode = errorCode,
                Retryable = false,
                MayHaveApplied = false,
                ForegroundImpact = "not_attempted",
                Message = message
            }
        ]
    };

    private static string FormatSnapshotTextBlock(SnapshotResult snap)
    {
        var meta = new
        {
            snap.SnapshotId,
            capture = snap.CaptureMethod,
            window = snap.TargetWindow == null ? null : new
            {
                hwnd = snap.TargetWindow.HwndHex,
                proc = snap.TargetWindow.ProcessName,
                title = snap.TargetWindow.Title,
                fg = snap.TargetWindow.IsForeground
            },
            cropped = snap.IsCropped ? true : (bool?)null,
            bounds = $"{snap.CaptureBoundsScreen.X},{snap.CaptureBoundsScreen.Y},{snap.CaptureBoundsScreen.Width}x{snap.CaptureBoundsScreen.Height}",
            img = $"{snap.ImageWidth}x{snap.ImageHeight}",
            ocr = snap.OcrUsed ? snap.OcrNote : null,
            elements = snap.Elements.Count,
            ms = snap.ElapsedMs
        };

        return $"{JsonSerializer.Serialize(meta, JsonOpts)}\n{snap.ElementsSummary}";
    }

    private static JsonObject ToolDef(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema
    };

    private static JsonObject Prop(string type, string desc) => new()
    {
        ["type"] = type,
        ["description"] = desc
    };

    private static JsonNode TextResult(string text, bool isError = false) => new JsonObject
    {
        ["content"] = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = text }
        },
        ["isError"] = isError
    };

    private static JsonNode ErrorResult(string msg) => TextResult(msg, isError: true);
    private static JsonNode ProtectedError(string errorCode = "protected_background")
        => ErrorResult(JsonSerializer.Serialize(new { success = false, delivery = "blocked", errorCode, retryable = false,
            foregroundImpact = "not_attempted", mayHaveApplied = false }, JsonOpts));

    private static async Task WriteErrorAsync(StreamWriter writer, JsonNode? id, int code, string message)
    {
        var resp = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        await writer.WriteLineAsync(resp.ToJsonString(JsonOpts));
    }

    private static string? Str(JsonObject obj, string key) => obj[key]?.GetValue<string>();
    private static bool Bool(JsonObject obj, string key, bool def) => obj[key]?.GetValue<bool>() ?? def;
    private static int Int(JsonObject obj, string key, int def) => obj[key]?.GetValue<int>() ?? def;
    private static int? IntOpt(JsonObject obj, string key) => obj[key]?.GetValue<int>();
}
