using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinPilot.BackgroundTests;

internal static partial class Program
{
    private enum Fixture { WinForms, Native, Wpf, Mixed, Cross }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["--wpf", "A" or "B"])
        {
            new System.Windows.Application().Run(new WpfProbe(args[1]));
            return 0;
        }
        if (args is ["--native" or "--mixed", "A" or "B"])
        {
            ApplicationConfiguration.Initialize();
            NativeProbeWindow.Run(args[1], args[0] == "--mixed");
            return 0;
        }
        if (args is ["--fixture", "A" or "B"])
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new ProbeForm(args[1]));
            return 0;
        }
        if (args.Length < 2 || args[0] != "--live")
        {
            Console.WriteLine("Opt-in. On an idle desktop run --live <winpilot.exe> [--protected] [--rounds 100].");
            return 2;
        }

        try
        {
            int index = Array.IndexOf(args, "--rounds");
            int rounds = index < 0 ? 5 : Math.Clamp(int.Parse(args[index + 1]), 1, 200);
            var fixture = args.Contains("--native") ? Fixture.Native : args.Contains("--wpf") ? Fixture.Wpf
                : args.Contains("--cross") ? Fixture.Cross : args.Contains("--mixed") ? Fixture.Mixed : Fixture.WinForms;
            ApplicationConfiguration.Initialize();
            if (args.Contains("--patterns"))
            {
                int pattern = Array.IndexOf(args, "--pattern");
                Target.PatternsAsync(Path.GetFullPath(args[1]), pattern < 0 ? null : args[pattern + 1]).GetAwaiter().GetResult();
                return 0;
            }
            if (args.Contains("--faults"))
            {
                Target.FaultsAsync(Path.GetFullPath(args[1]), args).GetAwaiter().GetResult();
                return 0;
            }
            RunAsync(Path.GetFullPath(args[1]), args.Contains("--protected"), rounds, fixture, args).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex.Message);
            Console.Error.WriteLine($"{ex.GetType().Name} 0x{ex.HResult:X8} at {ex.StackTrace}");
            return 1;
        }
    }

    private static async Task RunAsync(string exe, bool protect, int rounds, Fixture fixture, string[] flags)
    {
        bool native = fixture == Fixture.Native;
        if (native && !protect) throw new Exception("Win32 Button is a deny-only protected regression.");
        bool cross = fixture == Fixture.Cross;
        if (cross && (!protect || !flags.Contains("--editor")))
            throw new Exception("Cross requires protected clients and a foreground test editor.");
        using var a = new Target(exe, "A", protect, cross ? Fixture.Mixed : fixture);
        using var b = new Target(exe, "B", protect, cross ? Fixture.Wpf : fixture);
        var editor = flags.Contains("--editor") ? await PlanEditor.OpenAsync() : null;
        try
        {
            using (var startup = new FocusEvents())
            {
                await Task.WhenAll(a.StartAsync(), b.StartAsync());
                if (cross)
                {
                    a.AlignTestWindow();
                    b.AlignTestWindow();
                    await Task.Delay(150);
                }
                if (!GetWindowRect(a.Handle, out var left) || !GetWindowRect(b.Handle, out var right) ||
                    left != right || left.Right <= left.Left || left.Bottom <= left.Top) throw new Exception("Target windows must completely overlap.");
                await Task.Delay(250);
                if (startup.Foreground != 0 || startup.FocusChanges != 0 || startup.InjectedMouse != 0 || startup.InjectedKeyboard != 0)
                    throw new Exception("Desktop interference during client startup.");
                if (editor != null) await editor.VerifyAsync();
            }
            Console.WriteLine("PASS overlapping, activatable targets. No focus or injected input during MCP startup.");
            await MeasureAsync(a, b, protect, fixture, rounds, editor, flags);
        }
        finally { if (editor != null) await editor.FinishAsync(); }
    }

    private static async Task MeasureAsync(Target a, Target b, bool protect, Fixture fixture, int rounds, PlanEditor? editor, string[] flags)
    {
        bool native = fixture == Fixture.Native;
        bool denyClick = native;
        bool moving = flags.Contains("--move");
        bool compose = flags.Contains("--ime") || flags.Contains("--ime-keys");
        if ((moving || flags.Contains("--test-image") || compose) && (editor == null || !protect))
            throw new Exception("The opt-in input/image checks require --editor --protected.");
        if (compose) await editor!.TryComposeAsync(flags.Contains("--ime-keys"));
        using var image = flags.Contains("--test-image") ? new TestImage(editor!.OwnerHandle) : null;
        if (image != null) await Task.Delay(140);
        var before = DesktopState.Read();
        Point expected = before.Cursor;
        int moves = 0;
        int samples = 0, overlappingWrites = 0, overlappingInvokes = 0;
        int foregroundEdits = 0, tripleOverlapRounds = 0;
        using var events = new FocusEvents();
        var duration = Stopwatch.StartNew();
        using var stop = new CancellationTokenSource();
        var monitor = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var state = DesktopState.Read();
                if (state != before with { Cursor = expected }) throw new Exception($"Unexpected desktop change. Foreground={before.Foreground != state.Foreground} " +
                    $"focus={before.Focus != state.Focus} cursor={expected != state.Cursor} clipboard={before.Clipboard != state.Clipboard}");
                if (moving)
                {
                    var next = editor!.Next(moves);
                    if (!editor.Owns(state) || !editor.OnPad(next) || events.MouseEvents != events.TestMoves)
                        throw new Exception("Editor no longer owns its test area or another mouse moved.");
                    EditorMotion.Move(next);
                    expected = next;
                    moves++;
                }
                samples++;
                await Task.Delay(moving ? 14 : 2);
            }
        });
        try
        {
            for (int n = 1; n <= rounds; n++)
            {
                await Task.WhenAll(a.SnapshotAsync(), b.SnapshotAsync());
                var writes = Task.WhenAll(a.WriteAsync(n), b.WriteAsync(n));
                List<long>? edited = null;
                if (fixture == Fixture.Cross)
                {
                    edited = [];
                    while (!writes.IsCompleted)
                    {
                        await Task.WhenAny(writes, Task.Delay(12));
                        if (!writes.IsCompleted) edited.Add(await editor!.EditDraftAsync(foregroundEdits++));
                    }
                    await writes;
                    if (edited.Any(tick => a.InHandler(tick) && b.InHandler(tick))) tripleOverlapRounds++;
                }
                else await writes;
                if (a.Overlaps(b)) overlappingWrites++;
                if (monitor.IsFaulted) await monitor;
                long start = a.StartTimestamp;
                long aEnd = a.EndTimestamp, bStart = b.StartTimestamp, bEnd = b.EndTimestamp;
                await Task.WhenAll(a.ApplyAsync(n), b.ApplyAsync(n));
                if (!denyClick && a.Overlaps(b)) overlappingInvokes++;
                if (edited != null)
                {
                    Console.WriteLine("CROSS " + JsonSerializer.Serialize(new
                    {
                        round = n, frequency = Stopwatch.Frequency,
                        writes = new long[] { 0, aEnd - start, bStart - start, bEnd - start },
                        draft = edited.Select(t => t - start),
                        invokes = new long[] { a.StartTimestamp - start, a.EndTimestamp - start,
                            b.StartTimestamp - start, b.EndTimestamp - start }
                    }));
                }
                if (monitor.IsFaulted) await monitor;
                if (editor != null) await editor.VerifyAsync();
            }
            await Task.Delay(300);
            await Task.WhenAll(a.CheckAsync(rounds, denyClick ? 0 : rounds), b.CheckAsync(rounds, denyClick ? 0 : rounds));
            if (editor != null) await editor.VerifyAsync();
        }
        finally
        {
            stop.Cancel();
            await monitor;
            if (moving && editor!.Owns(DesktopState.Read()) && DesktopState.Read().Cursor == expected && events.MouseEvents == events.TestMoves)
            {
                EditorMotion.Move(before.Cursor);
                moves++;
                if (DesktopState.Read().Cursor != before.Cursor) throw new Exception("Test driver did not finish at its starting point.");
            }
        }
        bool? imageIntact = image?.Verify();
        var metrics = new
        {
            protect, fixture = fixture.ToString(), rounds, writes = rounds * 2, invokes = denyClick ? 0 : rounds * 2,
            deniedInvokes = denyClick ? rounds * 2 : 0, overlappingWrites, overlappingInvokes,
            samples, nativeSetMessages = a.NativeSets + b.NativeSets, foregroundEvents = events.Foreground, focusChanges = events.FocusChanges,
            deniedManagedWrites = a.ManagedRefusals + b.ManagedRefusals,
            managedTextChanged = a.ManagedChanges + b.ManagedChanges,
            foregroundEdits, tripleOverlapRounds,
            editorChecks = editor?.Checks, imeOpen = editor?.ImeOpen, candidateBytes = editor?.CandidateBytes,
            compositionBytes = editor?.CompositionBytes, liveIme = editor?.LiveCandidates,
            imeOpens = editor?.CandidateOpens, imeCloses = editor?.CandidateCloses,
            compositionStarts = editor?.CompositionStarts, compositionEnds = editor?.CompositionEnds,
            newImeWindows = editor?.NewImeWindows, visibleImeChecks = editor?.VisibleImeChecks,
            selectionSize = editor?.SelectionSize,
            image = image?.Status, imageIntact, moves, taggedTestMoves = events.TestMoves,
            mouseEvents = events.MouseEvents, injectedMouse = events.InjectedMouse,
            injectedKeyboard = events.InjectedKeyboard, elapsedMs = duration.ElapsedMilliseconds
        };
        Console.WriteLine(JsonSerializer.Serialize(metrics));
        if (image != null && imageIntact != true)
            throw new Exception("Image fixture skipped because the clipboard was busy or nonempty.");
        if (moving && (events.TestMoves != moves || events.MouseEvents != moves || moves < 10))
            throw new Exception("Unexpected mouse input or movement was not exercised.");
        if (events.Foreground != 0 || events.FocusChanges != 0 || events.InjectedMouse != 0 || events.InjectedKeyboard != 0 || samples == 0)
            throw new Exception("Foreground or keyboard focus changed during delivery.");
        if (rounds >= 5 && (overlappingWrites == 0 || (!denyClick && overlappingInvokes == 0)))
            throw new Exception("No overlap in target-side handlers.");
        if (rounds >= 5 && fixture == Fixture.Cross && tripleOverlapRounds == 0)
            throw new Exception("No actual draft edit during overlapping target-side writes.");
        Console.WriteLine("PASS two independent MCP clients with target-side verification.");
    }

    private readonly record struct DesktopState(nint Foreground, nint Focus, Point Cursor, uint Clipboard)
    {
        public static DesktopState Read()
        {
            var info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
            if (!GetGUIThreadInfo(0, ref info) || !GetCursorPos(out var pos))
                throw new Exception("Cannot observe the interactive desktop.");
            return new(GetForegroundWindow(), info.Focus, pos, GetClipboardSequenceNumber());
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiInfo
        {
            public int Size, Flags;
            public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            public int Left, Top, Right, Bottom;
        }
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeRect(int Left, int Top, int Right, int Bottom);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    private sealed partial class Target : IDisposable
    {
        private readonly string exe, tag, _appHost;
        private readonly bool _protect;
        private readonly Fixture _fixture;
        private readonly Process _form;
        private readonly bool _shared;
        private readonly bool _createdHost;
        public nint Handle => new(Convert.ToInt64(_window, 16));
        private Target(Target owner, bool protect)
        {
            exe = owner.exe;
            tag = owner.tag;
            _appHost = owner._appHost;
            _protect = protect;
            _fixture = owner._fixture;
            _form = owner._form;
            _window = owner._window;
            _shared = true;
        }
        private long _start, _end;
        public int NativeSets { get; private set; }
        public int ManagedRefusals { get; private set; }
        public int ManagedChanges { get; private set; }
        public Target(string exe, string tag, bool protect, Fixture fixture = Fixture.WinForms, Target? sameApplication = null)
        {
            this.exe = exe;
            this.tag = tag;
            _protect = protect;
            _fixture = fixture;
            // Independent application names use independent Broker resources.
            // The same-application contention case is tested separately.
            _appHost = sameApplication?._appHost ?? Path.Combine(AppContext.BaseDirectory, $"WP-Lab-{tag}-{Guid.NewGuid():N}.exe");
            _createdHost = sameApplication == null;
            if (_createdHost) File.Copy(Environment.ProcessPath!, _appHost);
            _form = Launch(_appHost, fixture switch
            {
                Fixture.Native => "--native", Fixture.Wpf => "--wpf", Fixture.Mixed => "--mixed", _ => "--fixture"
            }, tag);
        }
        public bool Overlaps(Target other) => Math.Max(_start, other._start) < Math.Min(_end, other._end);
        public long StartTimestamp => _start;
        public long EndTimestamp => _end;
        public bool InHandler(long tick) => _start <= tick && tick < _end;
        public void AlignTestWindow()
        {
            CheckOwner();
            if (_shared || !_createdHost || !SetWindowPos(Handle, 1, 86, 138, 400, 410, 0x10))
                throw new Exception("Could not align the two disposable fixtures without activating them.");
        }
        private Process? _server;
        private string _window = "", _snapshot = "", _edit = "", _button = "", _managed = "";
        private int _seq;
        private static Process Launch(string path, params string[] args)
        {
            var info = new ProcessStartInfo(path)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true, UseShellExecute = false
            };
            foreach (string arg in args) info.ArgumentList.Add(arg);
            return Process.Start(info) ?? throw new Exception("Could not start test process.");
        }

        private static async Task<string> ReadAsync(Process process)
            => await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(12))
                ?? throw new Exception("Test process exited unexpectedly.");

        // Only the test runner's diagnostic client shares a managed UIA
        // process. Two concurrent first FromHandle calls can return E_FAIL.
        // The two MCP processes, snapshots and measured actions stay parallel.
        private static readonly object Inspection = new();
        private void DescribeFixture()
        {
            lock (Inspection)
            {
                CheckOwner();
                var root = System.Windows.Automation.AutomationElement.FromHandle(Handle);
                var controls = root.FindAll(System.Windows.Automation.TreeScope.Descendants,
                    System.Windows.Automation.Condition.TrueCondition);
                foreach (System.Windows.Automation.AutomationElement el in controls)
                {
                    var info = el.Current;
                    if (info.Name == "Field-" + tag || info.Name == "Apply-" + tag || info.Name == "Managed-" + tag)
                        Console.WriteLine($"test provider {tag} {info.FrameworkId} {info.ClassName} {info.ControlType.ProgrammaticName}");
                }
            }
        }

        public async Task StartAsync()
        {
            if (!_shared) _window = await ReadAsync(_form);
            CheckOwner();
            if (!_shared) await Task.Run(DescribeFixture);
            _server = _protect
                ? Launch(exe, "mcp", "--background-window", _window, "--agent-name", "WP-Test-" + tag,
                    "--cursor-theme", tag == "A" ? "dragon" : "gemini")
                : Launch(exe, "mcp", "--mode", "background", "--agent-name", "WP-Test-" + tag);
            var init = await RequestAsync("initialize", new { protocolVersion = "2024-11-05" });
            if (_protect && (!init.TryGetProperty("instructions", out var v) || !v.GetString()!.Contains(_window)))
                throw new Exception("The tested server did not confirm its window binding.");
            await _server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            if (_protect)
            {
                var tools = (await RequestAsync("tools/list", new { })).GetProperty("tools");
                if (tools.EnumerateArray().Any(x => x.GetProperty("name").GetString() is "winpilot_hotkey" or "winpilot_drag" or "winpilot_window_control"))
                    throw new Exception("Unexpected raw tool advertised.");
                var status = JsonSerializer.Deserialize<JsonElement>(await CallAsync("winpilot_hud", new { command = "status" }));
                if (status.GetProperty("protectedWindow").GetString() != _window)
                    throw new Exception("Missing protected HUD binding.");
            }
        }

        private void CheckOwner()
        {
            nint hwnd = new(Convert.ToInt64(_window, 16));
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (_form.HasExited || _form.Id != pid || GetForegroundWindow() == hwnd)
                throw new Exception($"Test {tag} closed or took foreground.");
        }

        private async Task<JsonElement> RequestAsync(string method, object p)
        {
            var request = new { jsonrpc = "2.0", id = ++_seq, method, @params = p };
            await _server!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            var response = JsonSerializer.Deserialize<JsonElement>(await ReadAsync(_server));
            if (!response.TryGetProperty("result", out var result)) throw new Exception(response.ToString());
            return result;
        }

        private async Task<string> CallAsync(string name, object arguments, string? expectedError = null)
        {
            CheckOwner();
            var res = await RequestAsync("tools/call", new { name, arguments });
            string text = res.GetProperty("content")[0].GetProperty("text").GetString()!;
            if (expectedError != null)
            {
                var header = JsonSerializer.Deserialize<JsonElement>(text.Split('\n')[0]);
                if (!res.GetProperty("isError").GetBoolean() || !header.TryGetProperty("errorCode", out var err) ||
                    err.GetString() != expectedError)
                    throw new Exception(name + " expected " + expectedError + " got " + text);
            }
            else if (res.GetProperty("isError").GetBoolean()) throw new Exception(name + " failed " + text);
            return text;
        }

        public async Task SnapshotAsync()
        {
            string raw = await CallAsync("winpilot_snapshot",
                new { window = _window, includeScreenshot = false, includeOcr = "never" });
            var meta = JsonSerializer.Deserialize<JsonElement>(raw.Split('\n')[0]);
            if (meta.GetProperty("window").GetProperty("hwnd").GetString() != _window)
                throw new Exception("Snapshot target changed.");
            _snapshot = meta.GetProperty("snapshotId").GetString()!;
            string Ref(string type, string name)
            {
                var hits = Regex.Matches(raw, $@"(?m)^\[(e\d+)\] {type} ""{name}-{tag}""");
                if (hits.Count != 1) throw new Exception($"No unique {type} on test {tag}. {raw}");
                return hits[0].Groups[1].Value;
            }
            _edit = Ref("Edit", "Field");
            _button = Ref("Button", "Apply");
            if (_fixture == Fixture.WinForms) _managed = Ref("Edit", "Managed");
        }

        public async Task WriteAsync(int n)
        {
            if (_protect && _fixture == Fixture.WinForms)
            {
                var refusal = JsonSerializer.Deserialize<JsonElement>(await CallAsync("winpilot_type", new
                {
                    snapshotId = _snapshot, refId = _managed, text = $"{tag}-{n}", textMode = "replace"
                }, "provider_may_repeat"));
                if (refusal.GetProperty("mayHaveApplied").GetBoolean()) throw new Exception("Duplicate-prone setter was issued.");
                ManagedRefusals++;
            }
            string raw = await CallAsync("winpilot_type", new
            {
                window = _window, snapshotId = _snapshot, refId = _edit,
                mode = "background", text = $"{tag}-{n}", clearFirst = true
            });
            CheckResult(raw, "ValuePattern");
            await CheckAsync(n, _fixture == Fixture.Native ? 0 : n - 1);
        }

        public async Task ApplyAsync(int n)
        {
            if (_fixture == Fixture.Native)
            {
                var denial = JsonSerializer.Deserialize<JsonElement>(await CallAsync("winpilot_click",
                    new { snapshotId = _snapshot, refId = _button }, "provider_may_focus"));
                if (denial.GetProperty("mayHaveApplied").GetBoolean()) throw new Exception("Unsafe button delivered.");
                await CheckAsync(n, 0);
                return;
            }
            string raw = await CallAsync("winpilot_click", new
            {
                window = _window, snapshotId = _snapshot, refId = _button, mode = "background",
                expect = new { kind = "window_title_contains", text = $"OK-{tag}-{n}.", timeoutMs = 1000 }
            });
            CheckResult(raw, "InvokePattern");
            await CheckAsync(n, n);
        }

        private void CheckResult(string raw, string pattern)
        {
            var action = JsonSerializer.Deserialize<JsonElement>(raw);
            if (action.GetProperty("delivery").GetString() != "background_uia:" + pattern ||
                action.GetProperty("targetHwndHex").GetString() != _window ||
                action.GetProperty("verification").GetProperty("status").GetString() != "verified" ||
                (_protect && (action.GetProperty("foregroundImpact").GetString() != "unchanged" ||
                    action.GetProperty("backgroundEpoch").GetInt64() <= 0)))
                throw new Exception("Unexpected delivery " + raw);
        }

        public async Task CheckAsync(int textIndex, int clickCount)
        {
            for (int i = 0; i < 30; i++)
            {
                await _form.StandardInput.WriteLineAsync("state");
                var state = JsonSerializer.Deserialize<JsonElement>(await ReadAsync(_form));
                NativeSets = state.GetProperty("setTextCalls").GetInt32();
                if (_fixture == Fixture.WinForms)
                {
                    ManagedChanges = state.GetProperty("managedNotifications").GetInt32();
                    if (state.GetProperty("managedSets").GetInt32() != 0 || ManagedChanges != 0)
                        throw new Exception("A rejected WinForms TextBox received a setter or TextChanged.");
                }
                if (_fixture is Fixture.Native or Fixture.Mixed or Fixture.WinForms && NativeSets != textIndex)
                    throw new Exception($"Unexpected provider WM_SETTEXT count on {tag} {state}");
                if (state.GetProperty("activations").GetInt32() != 0 || state.GetProperty("focused").GetBoolean() ||
                    state.GetProperty("mouseDowns").GetInt32() != 0 || state.GetProperty("wrongValues").GetInt32() != 0)
                    throw new Exception($"Test {tag} received focus, mouse input or a misrouted write: {state}.");
                if (state.GetProperty("clicks").GetInt32() == clickCount && state.GetProperty("writes").GetInt32() == textIndex &&
                    state.GetProperty("value").GetString() == (textIndex == 0 ? "" : $"{tag}-{textIndex}"))
                {
                    _start = state.GetProperty("start").GetInt64();
                    _end = state.GetProperty("end").GetInt64();
                    return;
                }
                await Task.Delay(10);
            }
            throw new Exception($"Incorrect write or button count on test {tag}.");
        }

        public void Dispose()
        {
            foreach (var p in new[] { _server, _shared ? null : _form })
            {
                if (p == null) continue;
                using (p)
                {
                    if (p.HasExited) continue;
                    p.StandardInput.Close();
                    if (!p.WaitForExit(3000)) { p.Kill(); p.WaitForExit(1500); }
                }
            }
            if (_createdHost) File.Delete(_appHost);
        }
    }
}
