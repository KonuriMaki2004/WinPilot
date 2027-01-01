using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinPilot.BackgroundTests;

internal static partial class Program
{
    private sealed partial class Target
    {
        // Exercise the remaining native COM slots through ordinary background
        // MCP. No scope expansion for the protected session in this release.
        public static async Task PatternsAsync(string exe, string? only)
        {
            using var a = new Target(exe, "A", true, Fixture.Wpf);
            await a.StartAsync();
            using var normal = new Target(a, false);
            await normal.StartAsync();
            var editor = await PlanEditor.OpenAsync();
            try
            {
                using var events = new FocusEvents();
                int exercised = 0;
                foreach (var (label, provider, property) in new[]
                {
                    ("Apply-A", "Invoke", "clicks"),
                    ("Flag", "Toggle", "toggle"),
                    ("Beta", "SelectionItem", "selected"),
                    ("Rows", "Scroll", "offset"),
                    ("Menu", "ExpandCollapse", "expanded")
                })
                {
                    if (only != null && only != provider) continue;
                    exercised++;
                    string tool = provider == "Scroll" ? "winpilot_scroll" : "winpilot_click";
                    async Task<object> ActionFor(Target t)
                    {
                        var snapshot = await t.CallAsync("winpilot_snapshot", new
                        {
                            window = a._window, includeScreenshot = false, includeOcr = "never"
                        });
                        string id = JsonSerializer.Deserialize<JsonElement>(snapshot.Split('\n')[0]).GetProperty("snapshotId").GetString()!;
                        var match = Regex.Match(snapshot, $@"(?m)^\[(e\d+)\] \w+ ""{label}""");
                        if (!match.Success) throw new Exception("Missing " + label + " in " + snapshot);
                        return new { snapshotId = id, refId = match.Groups[1].Value };
                    }
                    if (provider != "Invoke")
                        await a.ExpectDenial(tool, await ActionFor(a), provider == "Scroll" ? "protected_background" : "pattern_not_allowed");
                    var action = await ActionFor(normal);
                    await Task.Delay(260);
                    if (events.Foreground != 0 || events.FocusChanges != 0 || !editor.Owns(DesktopState.Read()))
                        throw new Exception("Focus moved before the pattern dispatch.");
                    var result = JsonSerializer.Deserialize<JsonElement>(await normal.CallAsync(tool, action));
                    var delivery = result.GetProperty("delivery").GetString();
                    await Task.Delay(100);
                    var state = await a.StateAsync();
                    var v = state.GetProperty(property);
                    bool applied = provider == "Toggle" ? v.GetBoolean() : v.GetDouble() > 0;
                    Console.WriteLine($"  test window is foreground={GetForegroundWindow() == a.Handle}, target activations={state.GetProperty("activations")}, focused={state.GetProperty("focused")}");
                    Console.WriteLine($"  ordinary {provider} delivery={delivery} applied={applied} foregroundEvents={events.Foreground} focusChanges={events.FocusChanges}");
                    if (delivery != "background_uia:" + provider + "Pattern" || !applied ||
                        state.GetProperty("focused").GetBoolean() || state.GetProperty("activations").GetInt32() != 0 ||
                        events.InjectedMouse != 0 || events.InjectedKeyboard != 0 || events.Foreground != 0 || events.FocusChanges != 0)
                        throw new Exception("Pattern result inconsistent: " + provider);
                    await editor.VerifyAsync();
                }
                if (exercised == 0) throw new Exception("Invalid pattern.");
                Console.WriteLine($"PASS {exercised} ordinary UIA pattern cases. Protected sessions decline unapproved patterns.");
            }
            finally { await editor.FinishAsync(); }
        }
    }
}
