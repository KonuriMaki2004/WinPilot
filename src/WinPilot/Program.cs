using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinPilot.Core.Automation;
using WinPilot.Core.Ipc;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;
using WinPilot.Mcp;

namespace WinPilot;

internal static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        DpiHelper.EnsurePerMonitorDpiAwareness();
        Console.OutputEncoding = new UTF8Encoding(false);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        var opts = ParseOptions(args.Skip(1).ToArray());

        using var session = new PilotSession();
        if (opts.TryGetValue("agent-name", out var agentName) && !string.IsNullOrWhiteSpace(agentName))
            session.Hud.AgentName = agentName;
        if (opts.TryGetValue("cursor-theme", out var cursorTheme) && !string.IsNullOrWhiteSpace(cursorTheme))
            session.Hud.CursorTheme = cursorTheme;
        if (opts.TryGetValue("lang", out var langOpt) && !string.IsNullOrWhiteSpace(langOpt))
        {
            AppLocaleResolver.OverrideLanguage = langOpt;
            session.Hud.LanguageOverride = langOpt;
        }
        if (opts.ContainsKey("no-hud"))
            session.Hud.Enabled = false;
        if (opts.TryGetValue("mode", out var defaultMode) && !string.IsNullOrWhiteSpace(defaultMode))
            session.DefaultMode = defaultMode;

        try
        {
            // Protection is fixed by the launching user, never by MCP arguments.
            // Do not silently ignore duplicates, misspelled options or "=" syntax.
            if (cmd == "mcp" && !ValidMcpOptions(args))
            {
                Console.Error.WriteLine("Invalid, incomplete or duplicate MCP option. See winpilot --help.");
                return 2;
            }
            if (opts.TryGetValue("background-window", out var backgroundWindow))
            {
                string? error = cmd != "mcp" || (opts.ContainsKey("mode") && defaultMode != "background")
                        ? "invalid_background_options" : session.ProtectForeground(backgroundWindow);
                if (error != null)
                {
                    Console.Error.WriteLine($"Protected background session was not started ({error}).");
                    return 2;
                }
            }
            switch (cmd)
            {
                case "mcp":
                {
                    var server = new McpServer(session);
                    await server.RunAsync();
                    return 0;
                }

                case "monitors":
                    PrintJson(DpiHelper.GetMonitors());
                    return 0;

                case "windows":
                {
                    opts.TryGetValue("filter", out var filter);
                    bool includeMin = !opts.ContainsKey("visible-only");
                    PrintJson(session.Windows.ListWindows(includeMin, filter));
                    return 0;
                }

                case "snapshot":
                {
                    if (opts.ContainsKey("crop-w") || opts.ContainsKey("source-snapshot"))
                        session.LoadCliCache();

                    var snapOpts = new SnapshotOptions
                    {
                        Window = Opt(opts, "window"),
                        FullScreen = opts.ContainsKey("full-screen"),
                        MonitorIndex = IntOpt(opts, "monitor"),
                        CaptureMethod = Opt(opts, "capture") ?? "auto",
                        IncludeUia = !opts.ContainsKey("no-uia"),
                        IncludeOcr = Opt(opts, "ocr") ?? "auto",
                        Annotate = !opts.ContainsKey("no-annotate"),
                        ShowGrid = !opts.ContainsKey("no-grid"),
                        IncludeScreenshot = !opts.ContainsKey("no-screenshot"),
                        Format = Opt(opts, "format") ?? "jpeg",
                        Quality = IntOpt(opts, "quality") ?? 82,
                        MaxEdge = IntOpt(opts, "max-edge") ?? 1280,
                        MaxElements = IntOpt(opts, "max-elements") ?? 120,
                        Query = Opt(opts, "query"),
                        SourceSnapshotId = Opt(opts, "source-snapshot"),
                        CropX = IntOpt(opts, "crop-x"),
                        CropY = IntOpt(opts, "crop-y"),
                        CropWidth = IntOpt(opts, "crop-w"),
                        CropHeight = IntOpt(opts, "crop-h"),
                        Freshness = Opt(opts, "freshness") ?? "latest",
                        SaveToPath = Opt(opts, "out") ?? Path.Combine(Path.GetTempPath(), "winpilot_latest.jpg")
                    };

                    var snap = await session.SnapshotAsync(snapOpts);
                    if (snap.Success) session.SaveCliCache();
                    PrintJson(snap);
                    return snap.Success ? 0 : 1;
                }

                case "click":
                {
                    session.LoadCliCache();
                    ExpectSpec? expect = null;
                    if (opts.TryGetValue("expect", out var rawClickExpect))
                    {
                        if (!McpServer.TryParseStandaloneExpectJson(rawClickExpect, out expect, out var expErr))
                        {
                            PrintJson(new ActionResult
                            {
                                Success = false,
                                Action = "click",
                                Delivery = "error",
                                ErrorCode = "invalid_argument",
                                Retryable = false,
                                MayHaveApplied = false,
                                ForegroundImpact = "not_attempted",
                                Message = expErr ?? "Invalid expect argument."
                            });
                            return 1;
                        }
                    }
                    var res = session.Click(
                        refId: Opt(opts, "ref"),
                        x: IntOpt(opts, "x"),
                        y: IntOpt(opts, "y"),
                        coordSpace: Opt(opts, "coord-space"),
                        button: Opt(opts, "button") ?? "left",
                        window: Opt(opts, "window"),
                        mode: Opt(opts, "mode"),
                        snapshotId: Opt(opts, "snapshot-id"),
                        verify: Opt(opts, "verify"),
                        expect: expect);
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "type":
                {
                    session.LoadCliCache();
                    ExpectSpec? expect = null;
                    if (opts.TryGetValue("expect", out var rawTypeExpect))
                    {
                        if (!McpServer.TryParseStandaloneExpectJson(rawTypeExpect, out expect, out var expErr))
                        {
                            PrintJson(new ActionResult
                            {
                                Success = false,
                                Action = "type",
                                Delivery = "error",
                                ErrorCode = "invalid_argument",
                                Retryable = false,
                                MayHaveApplied = false,
                                ForegroundImpact = "not_attempted",
                                Message = expErr ?? "Invalid expect argument."
                            });
                            return 1;
                        }
                    }
                    var res = session.TypeText(
                        text: Opt(opts, "text") ?? "",
                        refId: Opt(opts, "ref"),
                        x: IntOpt(opts, "x"),
                        y: IntOpt(opts, "y"),
                        coordSpace: Opt(opts, "coord-space"),
                        clearFirst: opts.ContainsKey("clear"),
                        pressEnter: opts.ContainsKey("enter"),
                        window: Opt(opts, "window"),
                        mode: Opt(opts, "mode"),
                        snapshotId: Opt(opts, "snapshot-id"),
                        verify: Opt(opts, "verify"),
                        expect: expect,
                        textMode: Opt(opts, "text-mode"),
                        newlinePolicy: Opt(opts, "newline-policy"),
                        allowSubmit: opts.ContainsKey("allow-submit"));
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "hotkey":
                {
                    session.LoadCliCache();
                    var res = session.Hotkey(
                        keys: Opt(opts, "keys") ?? "",
                        window: Opt(opts, "window"),
                        mode: Opt(opts, "mode"),
                        allowSystemShortcut: opts.ContainsKey("allow-system-shortcut"),
                        snapshotId: Opt(opts, "snapshot-id"));
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "scroll":
                {
                    session.LoadCliCache();
                    var res = session.Scroll(
                        direction: Opt(opts, "direction") ?? "down",
                        amount: IntOpt(opts, "amount") ?? 3,
                        refId: Opt(opts, "ref"),
                        x: IntOpt(opts, "x"),
                        y: IntOpt(opts, "y"),
                        coordSpace: Opt(opts, "coord-space"),
                        window: Opt(opts, "window"),
                        mode: Opt(opts, "mode"));
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "drag":
                {
                    session.LoadCliCache();
                    int? fromX = IntOpt(opts, "from-x");
                    int? fromY = IntOpt(opts, "from-y");
                    int? toX = IntOpt(opts, "to-x");
                    int? toY = IntOpt(opts, "to-y");
                    if (!fromX.HasValue || !fromY.HasValue || !toX.HasValue || !toY.HasValue)
                    {
                        PrintJson(new ActionResult
                        {
                            Success = false,
                            Action = "drag",
                            Delivery = "error",
                            ErrorCode = "invalid_argument",
                            Retryable = false,
                            MayHaveApplied = false,
                            ForegroundImpact = "not_attempted",
                            Message = "drag requires explicit --from-x, --from-y, --to-x, and --to-y integer arguments."
                        });
                        return 1;
                    }
                    var res = session.Drag(
                        fromX: fromX.Value,
                        fromY: fromY.Value,
                        toX: toX.Value,
                        toY: toY.Value,
                        coordSpace: Opt(opts, "coord-space"),
                        window: Opt(opts, "window"),
                        mode: Opt(opts, "mode"));
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "wait":
                {
                    session.LoadCliCache();
                    var res = await session.WaitAsync(
                        waitForText: Opt(opts, "text"),
                        timeoutMs: IntOpt(opts, "timeout") ?? 6000,
                        window: Opt(opts, "window"),
                        snapshotId: Opt(opts, "snapshot-id"));
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "batch":
                {
                    session.LoadCliCache();
                    string? rawJson = Opt(opts, "json");
                    bool hasJsonOpt = opts.ContainsKey("json");
                    bool hasFileOpt = opts.TryGetValue("file", out var fPath);
                    if (!hasJsonOpt && hasFileOpt)
                    {
                        if (string.IsNullOrWhiteSpace(fPath) || !File.Exists(fPath))
                        {
                            PrintJson(McpServer.BatchValidationError("invalid_argument", $"Batch steps file '{fPath}' was not found.", 0));
                            return 1;
                        }
                        rawJson = await File.ReadAllTextAsync(fPath);
                    }
                    List<BatchStep> steps;
                    if (!hasJsonOpt && !hasFileOpt)
                    {
                        steps = new List<BatchStep>();
                    }
                    else if (string.IsNullOrWhiteSpace(rawJson))
                    {
                        PrintJson(McpServer.BatchValidationError("invalid_argument", "Batch steps JSON cannot be empty.", 0));
                        return 1;
                    }
                    else if (!McpServer.TryParseBatchStepsJson(rawJson, validateSemantics: true, out steps, out var parseErr, out int totalSteps))
                    {
                        PrintJson(McpServer.BatchValidationError("invalid_argument", parseErr ?? "Invalid batch steps JSON.", totalSteps));
                        return 1;
                    }

                    var finalOpts = new SnapshotOptions
                    {
                        Window = Opt(opts, "window") ?? session.LastSnapshot?.TargetWindow?.HwndHex,
                        SaveToPath = Opt(opts, "out") ?? Path.Combine(Path.GetTempPath(), "winpilot_latest.jpg")
                    };

                    var focusPolicy = opts.ContainsKey("focus-scope") || opts.ContainsKey("focus-restore")
                        ? new FocusPolicy
                        {
                            Scope = Opt(opts, "focus-scope") ?? "step",
                            Restore = Opt(opts, "focus-restore") ?? "if_safe",
                            MaxLeaseMs = IntOpt(opts, "max-lease-ms") ?? 3000,
                            AbortOnUserInput = !opts.ContainsKey("no-abort-on-user")
                        }
                        : null;

                    var batch = await session.ExecuteBatchAsync(
                        steps,
                        window: Opt(opts, "window"),
                        mode: Opt(opts, "mode"),
                        snapshotAfter: !opts.ContainsKey("no-snapshot"),
                        finalSnapshotOptions: finalOpts,
                        focusPolicy: focusPolicy);
                    session.SaveCliCache();
                    PrintJson(batch);
                    return batch.Success ? 0 : 1;
                }

                case "launch":
                {
                    string target = Opt(opts, "target") ?? (args.Length > 1 && !args[1].StartsWith("--") ? args[1] : "");
                    var res = session.WindowControl(
                        operation: "launch",
                        target: target,
                        arguments: Opt(opts, "args"),
                        background: opts.ContainsKey("background"));
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "window":
                {
                    session.LoadCliCache();
                    string op = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : (Opt(opts, "op") ?? "focus");
                    var res = session.WindowControl(
                        operation: op,
                        window: Opt(opts, "window"),
                        snapshotId: Opt(opts, "snapshot-id"));
                    PrintJson(res);
                    return res.Success ? 0 : 1;
                }

                case "hud":
                    return await HandleHudCliAsync(session, args.Skip(1).ToArray(), opts);

                default:
                    Console.Error.WriteLine($"Unknown command '{cmd}'. Run 'winpilot --help' for usage.");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> HandleHudCliAsync(PilotSession session, string[] subArgs, Dictionary<string, string> opts)
    {
        string sub = subArgs.Length > 0 && !subArgs[0].StartsWith("--") ? subArgs[0].ToLowerInvariant() : "status";
        string? explicitLang = Opt(opts, "lang");
        var ui = WinPilotStrings.Current;

        if (sub is "start" or "show")
        {
            if (opts.ContainsKey("stay"))
            {
                string? exe = HudClient.ResolveHudExecutable();
                if (exe != null && session.Hud.GetStatus() == null)
                {
                    string launchArgs = $"--agent-name \"{session.Hud.AgentName}\" --cursor-theme \"{session.Hud.CursorTheme}\" --stay";
                    if (!string.IsNullOrWhiteSpace(explicitLang)) launchArgs += $" --lang \"{explicitLang}\"";
                    Win32.StartDetachedProcess(exe, launchArgs, Path.GetDirectoryName(exe));
                    await Task.Delay(600);
                }
            }
            var resp = session.Hud.Send(new HudCommand
            {
                Type = "show",
                AgentName = session.Hud.AgentName,
                CursorTheme = session.Hud.CursorTheme,
                ActionText = Opt(opts, "text"),
                ModeLabel = session.DefaultMode,
                BackgroundOnlyLock = opts.ContainsKey("background-only") ? true : null,
                Language = explicitLang
            }, 1000);
            PrintJson(resp ?? new HudStatusResponse { Ok = false });
            return 0;
        }

        if (sub == "demo")
        {
            var mon = DpiHelper.GetMonitors().FirstOrDefault(m => m.IsPrimary)
                      ?? new MonitorInfoModel { Bounds = new RectBox(0, 0, 1920, 1080), DpiScale = 1.0 };
            session.Hud.Send(new HudCommand
            {
                Type = "show",
                AgentName = session.Hud.AgentName,
                CursorTheme = session.Hud.CursorTheme,
                ActionText = ui.DemoIntro,
                ModeLabel = "background",
                Language = explicitLang,
                MonitorBounds = mon.Bounds,
                MonitorDpiScale = mon.DpiScale
            }, 1200);

            int cx = mon.Bounds.CenterX, cy = mon.Bounds.CenterY;
            (int dx, int dy, string label, string btn)[] waypoints =
            [
                (-260, -100, ui.DemoScan, "left"),
                (0, -120, ui.DemoClick, "left"),
                (260, 40, ui.DemoRightClick, "right"),
                (-120, 140, ui.DemoDone, "double")
            ];

            foreach (var (dx, dy, label, btn) in waypoints)
            {
                int tx = cx + dx, ty = cy + dy;
                session.Hud.NotifyAction(label, "background", mon.Bounds, mon.DpiScale);
                session.Hud.AnimateVirtualCursor(tx, ty, new RectBox(tx - 65, ty - 28, 130, 56));
                await Task.Delay(500);
                session.Hud.PlayClickRipple(tx, ty, btn, new RectBox(tx - 65, ty - 28, 130, 56));
                await Task.Delay(700);
            }

            PrintJson(session.Hud.GetStatus() ?? new HudStatusResponse { Ok = true });
            return 0;
        }

        string ipcType = sub switch
        {
            "status" => "get_status",
            "language" or "lang" => "set_language",
            _ => sub
        };

        var r = session.Hud.Send(new HudCommand
        {
            Type = ipcType,
            AgentName = session.Hud.AgentName,
            CursorTheme = session.Hud.CursorTheme,
            ActionText = Opt(opts, "text"),
            ModeLabel = Opt(opts, "mode"),
            BackgroundOnlyLock = opts.ContainsKey("background-only") ? true : null,
            Language = explicitLang
        }, 500);

        PrintJson(r ?? new HudStatusResponse { Ok = false });
        return 0;
    }

    private static bool ValidMcpOptions(string[] args)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < args.Length; i++)
        {
            string option = args[i].ToLowerInvariant();
            if (!seen.Add(option)) return false;
            if (option == "--no-hud") continue;
            if (option is not ("--agent-name" or "--cursor-theme" or "--mode" or "--lang" or "--background-window"))
                return false;
            if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--")) return false;
            if (option == "--mode" && args[i] is not ("background" or "foreground" or "auto")) return false;
        }
        return true;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--")) continue;
            string key = a[2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                dict[key] = args[++i];
            }
            else
            {
                dict[key] = "true";
            }
        }
        return dict;
    }

    private static string? Opt(Dictionary<string, string> d, string key) => d.TryGetValue(key, out var v) ? v : null;
    private static int? IntOpt(Dictionary<string, string> d, string key) => d.TryGetValue(key, out var v) && int.TryParse(v, out int n) ? n : null;
    private static void PrintJson(object obj) => Console.WriteLine(JsonSerializer.Serialize(obj, PrettyJson));

    private static void PrintHelp()
    {
        Console.WriteLine("""
            WinPilot — Native Windows Computer Use Engine (MCP + CLI + Glass HUD)

            Usage:
              winpilot mcp [--agent-name Gemini] [--cursor-theme gemini|dragon] [--mode auto|background|foreground] [--lang <tag|auto>] [--no-hud]
              winpilot mcp --background-window <0xHWND> [--agent-name Gemini] [--cursor-theme gemini|dragon]
                Protect foreground. Bind one window for this MCP lifetime. Requires a compatible HUD.
                Use a fresh snapshotId and UIA refId for Edit replace/append and Button invoke.
              winpilot monitors
              winpilot windows [--filter <text>] [--visible-only]
              winpilot snapshot [--window <sel>] [--full-screen] [--ocr auto|always|never]
                                [--no-annotate] [--no-grid] [--out <path.jpg>] [--query <text>]
              winpilot click [--window <sel>] (--ref <e1|o1> | --x <px> --y <px>)
                             [--button left|right|middle|double] [--mode auto|background|foreground]
              winpilot type  [--window <sel>] --text "<text>" [--ref <id>] [--clear] [--enter]
              winpilot hotkey [--window <sel>] --keys "Ctrl+S" [--allow-system-shortcut]
              winpilot scroll [--window <sel>] --direction down|up|left|right [--amount 3]
              winpilot drag  [--window <sel>] --from-x <x> --from-y <y> --to-x <x> --to-y <y>
              winpilot wait  [--window <sel>] [--text "<expected>"] [--timeout 6000]
              winpilot batch [--window <sel>] (--json '<steps>' | --file steps.json) [--out <path.jpg>]
              winpilot launch <app> [--args "<args>"] [--background]
              winpilot window <focus|restore|maximize|minimize|close> --window <sel>
              winpilot hud <start|show|hide|status|pause|resume|stop|set_language|demo|shutdown>
                           [--agent-name Gemini] [--lang <tag|auto>] [--stay]
            """);
    }
}
