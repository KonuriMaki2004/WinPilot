using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

namespace WinPilot.BackgroundTests;

internal static partial class Program
{
    private sealed partial class Target
    {
        // Only a disposable, separately named test HUD is eligible. The real
        // user's v1 pipe and the installed HUD are never fault-injection targets.
        private static async Task TestHudFaults(string exe, int pid, string pipe)
        {
            using var hud = Process.GetProcessById(pid);
            if (!pipe.StartsWith("WinPilot.Hud.v1.Tests", StringComparison.Ordinal) ||
                !string.Equals(hud.MainModule?.FileName, Path.Combine(Path.GetDirectoryName(exe)!, "WinPilot.Hud.exe"),
                    StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFullPath(exe).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                throw new Exception("Use a temporary test HUD with separate test endpoints.");

            async Task<JsonElement> Command(string type, string? session = null)
            {
                using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(1200);
                if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint owner) || owner != pid)
                    throw new Exception("Test HUD identity mismatch.");
                using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
                await writer.WriteLineAsync(JsonSerializer.Serialize(new { type, sessionId = session }));
                var reply = JsonSerializer.Deserialize<JsonElement>((await reader.ReadLineAsync())!);
                if (!reply.GetProperty("ok").GetBoolean() || reply.GetProperty("userPaused").GetBoolean() ||
                    reply.GetProperty("userStopped").GetBoolean()) throw new Exception("User control active or pipe unavailable.");
                return reply;
            }

            using var a = new Target(exe, "A", true, Fixture.Mixed);
            using var b = new Target(exe, "B", true, Fixture.Mixed);
            await Task.WhenAll(a.StartAsync(), b.StartAsync());
            await Task.WhenAll(a.SnapshotAsync(), b.SnapshotAsync());
            var status = await Command("get_status");
            var agents = status.GetProperty("sessions").EnumerateArray().ToArray();
            if (agents.Length != 2 || !status.GetProperty("visible").GetBoolean() ||
                agents.Select(agent => agent.GetProperty("protectedWindow").GetString()).ToHashSet().SetEquals([a._window,b._window]) == false)
                throw new Exception("Isolated HUD must show exactly the two bound test agents.");
            var sid = agents.Single(agent => agent.GetProperty("clientPid").GetInt32() == a._server!.Id)
                .GetProperty("sessionId").GetString()!;
            await Task.Run(() => InspectPill(hud, agents));
            Console.WriteLine("PASS A05 real WPF pill shows two bound windows and distinct, visible pause controls.");
            var pending = a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = false,
                steps = new object[]
                {
                    new { action = "type", refId = a._edit, text = "A-1", clearFirst = true, delayAfterMs = 900 },
                    new { action = "click", refId = a._button, delayAfterMs = 0 }
                }
            }, "paused_by_user", "lease_invalidated");

            for (int i = 0; i < 35 && (await a.StateAsync()).GetProperty("writes").GetInt32() == 0; i++)
                await Task.Delay(15);
            await a.CheckAsync(1, 0);
            await Command("pause_agent", sid);
            await b.WriteAsync(1);
            await pending;
            await a.CheckAsync(1, 0);
            await Command("resume_agent", sid);
            await a.ExpectDenial("winpilot_click", a.Button(), "needs_observation");
            await a.SnapshotAsync();
            await a.ApplyAsync(1);
            Console.WriteLine("PASS A05 isolated HUD pause during batch, second session unaffected, resume requires new observation.");

            // Cancel an in-progress expectation while the user has the control.
            // Delivery is already proven by the fixture. Further probing must
            // stop without waiting out the requested seven-second timeout.
            var verifying = a.ExpectDenial("winpilot_type", new
            {
                snapshotId = a._snapshot, refId = a._edit, text = "A-2", textMode = "replace",
                expect = new { kind = "window_title_contains", text = "never-observed", timeoutMs = 7000 }
            }, "lease_invalidated", "paused_by_user");
            for (int i = 0; i < 60 && (await a.StateAsync()).GetProperty("writes").GetInt32() < 2; i++)
                await Task.Delay(15);
            await a.CheckAsync(2, 1);
            await Task.Delay(120);
            await Command("pause_agent", sid);
            var timer = Stopwatch.StartNew();
            var interrupted = await verifying;
            if (timer.ElapsedMilliseconds > 1600 || !interrupted.GetProperty("mayHaveApplied").GetBoolean() ||
                interrupted.GetProperty("verification").GetProperty("status").GetString() != "unknown")
                throw new Exception($"Revocation must interrupt verification promptly. Waited {timer.ElapsedMilliseconds}ms.");
            await Command("resume_agent", sid);
            await a.ExpectDenial("winpilot_click", a.Button(), "needs_observation");
            Console.WriteLine($"PASS A05 revocation interrupted active verification in {timer.ElapsedMilliseconds}ms with delivery preserved.");

            await Command("pause");
            await a.ExpectDenial("winpilot_list_windows", new { }, "paused_by_user");
            await a.ExpectDenial("winpilot_type", a.Value(3), "paused_by_user");
            await b.ExpectDenial("winpilot_click", b.Button(), "paused_by_user");
            await Command("stop");
            await a.ExpectDenial("winpilot_type", a.Value(3), "stopped_by_user");
            await b.ExpectDenial("winpilot_click", b.Button(), "stopped_by_user");
            // Simulate the actual loss of this disposable Broker without
            // restarting a production HUD or asking any client to clear a lock.
            hud.Kill();
            await hud.WaitForExitAsync();
            await a.ExpectDenial("winpilot_type", a.Value(3), "hud_unavailable", "broker_unavailable");
            await b.ExpectDenial("winpilot_click", b.Button(), "hud_unavailable", "broker_unavailable");
            await a.CheckAsync(2, 1);
            await b.CheckAsync(1, 0);
            Console.WriteLine("PASS A05 isolated model pause/stop and physical Broker process loss fail closed.");
        }

        private static void InspectPill(Process hud, JsonElement[] agents)
        {
            // Inspect only the disposable, pipe-owner-verified WPF window.
            // Do not invoke, click, focus or resume any user controls.
            hud.Refresh();
            var hwnd = hud.MainWindowHandle;
            // A WS_EX_TOOLWINDOW without a taskbar entry may have no MainWindowHandle.
            EnumWindows((window, _) =>
            {
                if (GetWindowThreadProcessId(window, out uint pid) == 0 || pid != hud.Id || !IsWindowVisible(window)) return true;
                var root = AutomationElement.FromHandle(window);
                if (root.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "StopBtn")) == null) return true;
                hwnd = window;
                return false;
            }, 0);
            if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != hud.Id)
                throw new Exception("Test HUD window missing.");
            var pill = AutomationElement.FromHandle(hwnd);
            var elements = pill.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition)
                .Cast<AutomationElement>().Where(el => !el.Current.IsOffscreen && !el.Current.BoundingRectangle.IsEmpty).ToList();
            var buttons = elements.Where(el => el.Current.ControlType == ControlType.Button && el.Current.IsEnabled)
                .Select(el => el.Current.AutomationId).ToHashSet();
            if (!new[] { "PauseBtn", "StopBtn", "BgLockBtn" }.All(buttons.Contains)) throw new Exception("Missing HUD controls.");
            foreach (var agent in agents)
            {
                var sid = agent.GetProperty("sessionId").GetString();
                var window = agent.GetProperty("protectedWindow").GetString()!;
                if (!buttons.Contains("AgentPause_" + sid) || !elements.Any(el => el.Current.Name.Contains(window)))
                    throw new Exception("Missing distinct pause control or window label.");
            }
        }

        private delegate bool WindowCallback(nint window, nint data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
        [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    }
}
