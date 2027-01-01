using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinPilot.BackgroundTests;

internal static partial class Program
{
    private sealed partial class Target
    {
        private async Task FixtureCommand(string command)
        {
            CheckOwner();
            await _form.StandardInput.WriteLineAsync(command);
            if (await ReadAsync(_form) != "ok") throw new Exception("Failed to arm fixture " + command);
        }

        private async Task<JsonElement> StateAsync()
        {
            await _form.StandardInput.WriteLineAsync("state");
            return JsonSerializer.Deserialize<JsonElement>(await ReadAsync(_form));
        }

        private object Value(int n) => new { snapshotId = _snapshot, refId = _edit, text = $"{tag}-{n}", clearFirst = true };
        private object Button() => new { snapshotId = _snapshot, refId = _button };

        private async Task<JsonElement> ExpectDenial(string name, object arguments, params string[] allowedCodes)
        {
            var response = await RequestAsync("tools/call", new { name, arguments });
            var text = response.GetProperty("content")[0].GetProperty("text").GetString()!.Split('\n')[0];
            var header = JsonSerializer.Deserialize<JsonElement>(text);
            if (!response.GetProperty("isError").GetBoolean() || !header.TryGetProperty("errorCode", out var err) ||
                !allowedCodes.Contains(err.GetString()) || response.GetProperty("content").GetArrayLength() != 1)
                throw new Exception($"Expected {string.Join('/', allowedCodes)}, received {text}");
            Console.WriteLine($"  {name} blocked: {err}");
            return header;
        }

        private async Task<JsonElement> Cli(string temp, bool success, params string[] args)
        {
            CheckOwner();
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            };
            info.Environment["TEMP"] = temp;
            info.Environment["TMP"] = temp;
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            var raw = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync();
            var result = JsonSerializer.Deserialize<JsonElement>(raw);
            if ((process.ExitCode == 0) != success)
                throw new Exception($"CLI {args[0]} unexpected exit {process.ExitCode}. {result}");
            return result;
        }

        public static async Task FaultsAsync(string exe, string[] args)
        {
            if (Array.IndexOf(args, "--test-hud") is int index && index > 0)
            {
                await TestHudFaults(exe, int.Parse(args[index + 1]), args[index + 2]);
                return;
            }
            await Boundaries(exe);
            await ReplacedWpfControl(exe);
            await LiteralValues(exe);
            await DeferredEffects(exe);
            await BatchAndExpiry(exe);
            await Contention(exe);
            await UserVisits(exe);
            Console.WriteLine("PASS live negative cases.");
        }

        private static async Task Boundaries(string exe)
        {
            using var a = new Target(exe, "A", true);
            using var b = new Target(exe, "B", true);
            await Task.WhenAll(a.StartAsync(), b.StartAsync());
            await a.SnapshotAsync();
            await b.SnapshotAsync();

            if (a._snapshot == b._snapshot) throw new Exception("Snapshot IDs collided across clients.");
            await a.ExpectDenial("winpilot_type", b.Value(1), "snapshot_expired");
            await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = false, steps = new object[]
                {
                    new { action = "type", refId = a._edit, text = "A-1", textMode = "replace" },
                    new { action = "type", refId = a._managed, text = "A-1", textMode = "replace" }
                }
            }, "provider_may_repeat");
            await a.CheckAsync(0, 0);
            Console.WriteLine("PASS duplicate-prone WinForms setter blocked before the first batch mutation.");
            await a.ExpectDenial("winpilot_snapshot", new { window = b._window }, "target_conflict");
            await a.ExpectDenial("winpilot_snapshot", new { fullScreen = true }, "protected_background");
            await a.ExpectDenial("winpilot_snapshot", new { captureMethod = "bitblt" }, "protected_background");
            await a.ExpectDenial("winpilot_hud", new { command = "set_mode", mode = "foreground" }, "protected_background");
            await a.ExpectDenial("winpilot_click", new { x = 25, y = 30 }, "protected_background");
            // An ignored argument must never turn a typo into a real write.
            await a.ExpectDenial("winpilot_type", new { snapshotId = a._snapshot, refId = a._edit,
                text = "A-1", clearFirst = true, Window = b._window }, "protected_background", "target_conflict");
            await a.ExpectDenial("winpilot_type", new { snapshotId = a._snapshot, refId = a._edit,
                clearFirst = true }, "protected_background");
            await a.ExpectDenial("winpilot_type", new { snapshotId = a._snapshot, refId = a._edit,
                text = "A-1", clearFirst = true, textMode = "append" }, "protected_background");
            await a.ExpectDenial("winpilot_type", new { snapshotId = a._snapshot, refId = a._edit,
                text = "A-1", clearFirst = true, expect = new { kind = "value_contains" } }, "protected_background");
            await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, steps = new object[]
                {
                    new { action = "type", refId = a._edit, text = "A-1", textMode = "replace" },
                    new { action = "click", refId = a._button, expect = new { kind = "text_appears", value = "missing" } }
                }
            }, "protected_background");
            await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, steps = new object[] { new { action = "type", refId = a._edit, window = b._window, text = "INVALID", clearFirst = true } }
            }, "target_conflict");
            await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, steps = new object[] { new { action = "click", refId = a._button }, new { action = "focus" } }
            }, "protected_background");
            foreach (var method in new[] { "printwindow", "wgc" })
            {
                await a.VerifyPixels(method);
                await b.VerifyPixels(method);
            }
            await a.CheckAsync(0, 0);
            Console.WriteLine("PASS A03 protected routes and scoped screenshot.");

            var stale = a.Value(1);
            for (int i = 0; i < 7; i++) await a.SnapshotAsync();
            await a.ExpectDenial("winpilot_type", stale, "snapshot_expired");
            await a.FixtureCommand("rebuild");
            await Task.Delay(90);
            await a.ExpectDenial("winpilot_type", a.Value(1), "stale_element", "needs_observation");
            await a.CheckAsync(0, 0);

            string temp = Directory.CreateTempSubdirectory("wp-cli-probe-").FullName;
            try
            {
                await Task.WhenAll(a.FixtureCommand("rename"), b.FixtureCommand("rename"));
                var ambiguous = await a.Cli(temp, false, "snapshot", "--window", "WP ambiguous test title", "--ocr", "never", "--no-screenshot");
                if (ambiguous.GetProperty("errorCode").GetString() != "window_not_found") throw new Exception("Ambiguity accepted.");
                async Task<(string snap, string edit)> Cache()
                {
                    var disk = await a.Cli(temp, true, "snapshot", "--window", a._window, "--ocr", "never", "--no-screenshot");
                    var field = disk.GetProperty("elements").EnumerateArray().Single(e =>
                        e.GetProperty("controlType").GetString() == "Edit" && e.GetProperty("name").GetString() == "Field-A");
                    return (disk.GetProperty("snapshotId").GetString()!, field.GetProperty("refId").GetString()!);
                }
                var old = await Cache();
                await a.FixtureCommand("rebuild");
                var rejected = await a.Cli(temp, false, "type", "--snapshot-id", old.snap, "--ref", old.edit,
                    "--clear", "--text", "A-1", "--mode", "background");
                if (rejected.GetProperty("errorCode").GetString() != "stale_element") throw new Exception("Rebuilt edit accepted.");
                var fresh = await Cache();
                File.SetLastWriteTimeUtc(Path.Combine(temp, "winpilot_last_snapshot.json"), DateTime.UtcNow.AddMinutes(-5));
                var expired = await a.Cli(temp, false, "type", "--snapshot-id", fresh.snap, "--ref", fresh.edit,
                    "--clear", "--text", "A-1", "--mode", "background");
                if (expired.GetProperty("errorCode").GetString() != "snapshot_expired") throw new Exception("Expired CLI ref accepted.");
                fresh = await Cache();
                var ok = await a.Cli(temp, true, "type", "--snapshot-id", fresh.snap, "--ref", fresh.edit,
                    "--clear", "--text", "A-1", "--mode", "background");
                if (ok.GetProperty("delivery").GetString() != "background_uia:ValuePattern") throw new Exception("Wrong CLI route.");
                await a.CheckAsync(1, 0);
                await b.CheckAsync(0, 0);
            }
            finally
            {
                File.Delete(Path.Combine(temp, "winpilot_last_snapshot.json"));
                if (!Directory.EnumerateFileSystemEntries(temp).Any()) Directory.Delete(temp);
            }
            Console.WriteLine("PASS A03 ambiguous title, cached CLI ref behind overlapping windows, rebuilt control and eviction.");

            await b.FixtureCommand("minimize");
            await Task.Delay(200);
            await b.ExpectDenial("winpilot_snapshot", new { }, "window_minimized");
            await b.ExpectDenial("winpilot_type", b.Value(1), "window_minimized");
            if (!(await b.StateAsync()).GetProperty("minimized").GetBoolean()) throw new Exception("Target restored.");
            a._form.StandardInput.Close();
            await a._form.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            await a.ExpectDenial("winpilot_type", a.Value(2), "window_identity_changed", "window_closed");
            await b.CheckAsync(0, 0);
            Console.WriteLine("PASS A03 closed and minimized targets.");
        }

        private static async Task ReplacedWpfControl(string exe)
        {
            using var a = new Target(exe, "A", true, Fixture.Wpf);
            await a.StartAsync();
            await a.SnapshotAsync();
            await a.FixtureCommand("rebuild");
            await Task.Delay(100);
            await a.ExpectDenial("winpilot_type", a.Value(1), "stale_element", "needs_observation");
            await a.CheckAsync(0, 0);
            Console.WriteLine("PASS A03 same-name WPF element rebuilt without a child HWND. Stale ref rejected.");
        }

        private async Task VerifyPixels(string method)
        {
            // Both windows have identical geometry and distinct color markers.
            // Check image bytes in memory. Never save an image to disk.
            var response = await RequestAsync("tools/call", new
            {
                name = "winpilot_snapshot",
                arguments = new { includeScreenshot = true, includeUia = false, captureMethod = method,
                    includeOcr = "never", annotate = false, showGrid = false }
            });
            var content = response.GetProperty("content");
            var meta = JsonSerializer.Deserialize<JsonElement>(content[0].GetProperty("text").GetString()!.Split('\n')[0]);
            if (response.GetProperty("isError").GetBoolean() || content.GetArrayLength() != 2 ||
                meta.GetProperty("capture").GetString() is not ("printwindow" or "wgc") ||
                meta.GetProperty("window").GetProperty("hwnd").GetString() != _window)
                throw new Exception("Missing scoped image.");
            using var buffer = new MemoryStream(content[1].GetProperty("data").GetBytesFromBase64());
            using var frame = new Bitmap(buffer);
            int pink = 0, green = 0;
            for (int y = 0; y < frame.Height; y += 3)
            for (int x = 0; x < frame.Width; x += 3)
            {
                var pixel = frame.GetPixel(x, y);
                if (pixel.R > 165 && pixel.G < 65 && pixel.B > 135) pink++;
                if (pixel.R < 95 && pixel.G > 145 && pixel.B < 105) green++;
            }
            int mine = tag == "A" ? pink : green;
            int theirs = tag == "A" ? green : pink;
            if (mine < 100 || theirs > 5) throw new Exception($"Wrong window pixels in {method} frame {tag} ({mine}/{theirs}).");
            Console.WriteLine($"  {tag} {method} -> {meta.GetProperty("capture")} own marker={mine} other={theirs}");
        }

        private static async Task LiteralValues(string exe)
        {
            using var a = new Target(exe, "A", true);
            await a.StartAsync();
            await a.FixtureCommand("literal");
            await a.SnapshotAsync();
            using var events = new FocusEvents();
            string value = "";
            foreach (var (mode, text) in new[] { ("replace", "预算 🐾"), ("append", "【草稿】"), ("replace", "") })
            {
                value = mode == "append" ? value + text : text;
                var result = await a.CallAsync("winpilot_type", new
                {
                    snapshotId = a._snapshot, refId = a._edit, text, textMode = mode,
                    expect = new { kind = "value_equals", equals = value }
                });
                a.CheckResult(result, "ValuePattern");
                if ((await a.StateAsync()).GetProperty("value").GetString() != value)
                    throw new Exception("Wrong Unicode value.");
            }
            await a.FixtureCommand("readOnly");
            await a.SnapshotAsync();
            await a.ExpectDenial("winpilot_type", a.Value(1), "pattern_not_allowed");
            var state = await a.StateAsync();
            if (events.InjectedKeyboard != 0 || events.InjectedMouse != 0 || events.FocusChanges != 0 || events.Foreground != 0 ||
                state.GetProperty("writes").GetInt32() != 3 || state.GetProperty("value").GetString() != "")
                throw new Exception("Unexpected effect during semantic editing.");
            Console.WriteLine("PASS Unicode replace, append, explicit clear and read-only refusal without injected input.");
        }

        private static async Task SelfActivation(string exe, PlanEditor editor)
        {
            using var a = new Target(exe, "A", true);
            await a.StartAsync();
            if (!editor.Owns(DesktopState.Read())) throw new Exception("The test editor did not regain focus after yield.");
            await a.SnapshotAsync();
            await a.WriteAsync(1);
            await a.FixtureCommand("activate");
            a.CheckOwner();
            if (!editor.Owns(DesktopState.Read()) || !AllowSetForegroundWindow((uint)a._form.Id))
                throw new Exception("Self-activation test cannot be armed.");
            var failed = await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = false,
                steps = new object[]
                {
                    new { action = "click", refId = a._button, delayAfterMs = 0,
                        expect = new { kind = "window_title_contains", text = "OK-A-1.", timeoutMs = 700 } },
                    new { action = "type", refId = a._edit, text = "A-2", clearFirst = true }
                }
            }, "target_in_use", "foreground_changed");
            var first = failed.GetProperty("steps")[0];
            var state = await a.StateAsync();
            if (first.GetProperty("foregroundImpact").GetString() is not ("target_in_use" or "foreground_changed") ||
                !first.GetProperty("mayHaveApplied").GetBoolean() || first.GetProperty("retryable").GetBoolean() ||
                first.GetProperty("focusRestored").GetBoolean() || state.GetProperty("writes").GetInt32() != 1 ||
                state.GetProperty("clicks").GetInt32() != 1 || GetForegroundWindow() != a.Handle)
                throw new Exception("Lost activation evidence or fought the foreground.");
            Console.WriteLine("PASS A04 application activated itself. One delivered click, next edit stopped, no focus restoration.");
        }

        private static async Task DeferredEffects(string exe)
        {
            using var a = new Target(exe, "A", true);
            using var b = new Target(exe, "B", true);
            await Task.WhenAll(a.StartAsync(), b.StartAsync());
            await Task.WhenAll(a.SnapshotAsync(), b.SnapshotAsync());
            await a.FixtureCommand("defer80");
            await a.WriteAsync(1);
            await b.FixtureCommand("defer550");
            var delayed = await b.ExpectDenial("winpilot_type", b.Value(1), "uia_value_rejected", "uia_delivery_unknown");
            if (!delayed.GetProperty("mayHaveApplied").GetBoolean() || delayed.GetProperty("retryable").GetBoolean())
                throw new Exception("Unknown delivery must not be retried.");
            if (delayed.GetProperty("verification").GetProperty("status").GetString() != "unknown")
                throw new Exception("A timeout is not evidence the delayed operation failed.");
            await Task.Delay(700);
            await b.CheckAsync(1, 0);
            await b.ExpectDenial("winpilot_type", b.Value(2), "needs_observation");
            Console.WriteLine("PASS A04 delayed commit and readback timeout without replay.");

            await a.FixtureCommand("dialog");
            var result = await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = true,
                steps = new object[]
                {
                    new { action = "click", refId = a._button, delayAfterMs = 0,
                        expect = new { kind = "window_title_contains", text = "OK-A-1.", timeoutMs = 1000 } },
                    new { action = "type", text = "A-2", refId = a._edit, clearFirst = true }
                }
            }, "target_dialog", "foreground_changed");
            var steps = result.GetProperty("steps");
            var click = steps[0];
            if (!result.GetProperty("mayHaveApplied").GetBoolean() ||
                result.GetProperty("foregroundImpact").GetString() != click.GetProperty("foregroundImpact").GetString() ||
                steps.GetArrayLength() != 1 || !click.GetProperty("mayHaveApplied").GetBoolean() ||
                click.GetProperty("verification").GetProperty("status").GetString() != "verified" ||
                click.GetProperty("foregroundImpact").GetString() == "unchanged" ||
                !(await a.StateAsync()).GetProperty("dialog").GetBoolean()) throw new Exception("Lost independent action/impact evidence.");
            await a.CheckAsync(1, 1);
            await b.CheckAsync(1, 0);
            Console.WriteLine("PASS A04 owned dialog stopped batch after verified click, without replay or confirmation.");
        }

        private static async Task BatchAndExpiry(string exe)
        {
            using var a = new Target(exe, "A", true, Fixture.Mixed);
            await a.StartAsync();
            await a.SnapshotAsync();
            var raw = await a.CallAsync("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = true,
                steps = new object[]
                {
                    new { action = "type", refId = a._edit, text = "A-1", clearFirst = true, delayAfterMs = 0 },
                    new { action = "click", refId = a._button, delayAfterMs = 60 },
                    new { action = "wait", waitForText = "Apply-A", timeoutMs = 750, delayAfterMs = 0 }
                }
            });
            var lines = raw.Split('\n');
            var header = JsonSerializer.Deserialize<JsonElement>(lines[0]);
            var snap = JsonSerializer.Deserialize<JsonElement>(lines[1]);
            if (header.GetProperty("completedSteps").GetInt32() != 3 ||
                snap.GetProperty("window").GetProperty("hwnd").GetString() != a._window ||
                snap.GetProperty("capture").GetString() is not ("printwindow" or "wgc") ||
                header.GetProperty("steps")[1].GetProperty("verification").GetProperty("status").GetString() != "unknown")
                throw new Exception("Incorrect protected batch outcome or disclosure.");
            await a.CheckAsync(1, 1);
            await a.ExpectDenial("winpilot_click", a.Button(), "needs_observation");
            await a.SnapshotAsync();
            await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = false,
                steps = new object[] { new { action = "click", refId = a._button },
                    new { action = "type", refId = a._edit, text = "A-2", clearFirst = true } }
            }, "needs_observation", "protected_background");
            await a.CheckAsync(1, 1);
            var expired = await a.ExpectDenial("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = false,
                steps = new object[] { new { action = "type", refId = a._edit, text = "A-2", clearFirst = true, delayAfterMs = 3270 } }
            }, "lease_invalidated", "lease_expired");
            if (expired.GetProperty("retryable").GetBoolean() || !expired.GetProperty("mayHaveApplied").GetBoolean())
                throw new Exception("Expired action set retryable or lost its delivery state.");
            await a.CheckAsync(2, 1);
            Console.WriteLine("PASS protected type/click/wait, window-only snapshotAfter, unverified Invoke and expired final delay.");
        }

        private static async Task Contention(string exe)
        {
            using var a = new Target(exe, "A", true);
            await a.StartAsync();
            using var b = new Target(a, true);
            using var ordinary = new Target(a, false);
            using var sibling = new Target(exe, "B", true, sameApplication: a);
            await Task.WhenAll(b.StartAsync(), ordinary.StartAsync(), sibling.StartAsync());
            await Task.WhenAll(a.SnapshotAsync(), b.SnapshotAsync(), ordinary.SnapshotAsync(), sibling.SnapshotAsync());
            var pending = a.CallAsync("winpilot_batch", new
            {
                snapshotId = a._snapshot, snapshotAfter = false,
                steps = new object[]
                {
                    new { action = "type", refId = a._edit, text = "A-1", clearFirst = true, delayAfterMs = 2400 },
                    new { action = "click", refId = a._button, delayAfterMs = 0 }
                }
            });
            for (int i = 0; i < 40 && (await a.StateAsync()).GetProperty("writes").GetInt32() == 0; i++)
                await Task.Delay(20);
            await a.CheckAsync(1, 0);
            await b.ExpectDenial("winpilot_type", b.Value(2), "target_busy");
            await ordinary.ExpectDenial("winpilot_type", ordinary.Value(2), "target_busy");
            await sibling.ExpectDenial("winpilot_type", sibling.Value(1), "target_busy");
            await sibling.CheckAsync(0, 0);
            if (pending.IsCompleted) throw new Exception("Expected the original writer to remain in flight.");
            a._server!.Kill();
            await a._server.WaitForExitAsync();
            try { await pending; }
            catch (Exception ex) when (ex.Message.Contains("exited unexpectedly")) { }
            await Task.Delay(150);
            await b.ExpectDenial("winpilot_type", b.Value(2), "needs_observation");
            await b.SnapshotAsync();
            await b.CallAsync("winpilot_type", b.Value(2));
            await b.CheckAsync(2, 0);
            Console.WriteLine("PASS A05 protected + ordinary contention and actual MCP crash recovery before lease expiry.");
        }

        private static async Task UserVisits(string exe)
        {
            using var a = new Target(exe, "A", true);
            await a.StartAsync();
            var editor = await PlanEditor.OpenAsync();
            try
            {
                await a.SnapshotAsync();
                a.CheckOwner();
                var current = DesktopState.Read();
                if (!editor.Owns(current) || !SetForegroundWindow(a.Handle)) throw new Exception("Test visit not permitted.");
                await Task.Delay(120);
                if (GetForegroundWindow() != a.Handle) throw new Exception("Visit missed.");
                await a.ExpectDenial("winpilot_type", a.Value(1), "target_in_use");
                if (GetForegroundWindow() != a.Handle || (await a.StateAsync()).GetProperty("writes").GetInt32() != 0)
                    throw new Exception("Client interfered with user ownership.");
                await a._form.StandardInput.WriteLineAsync("yield");
                if (await ReadAsync(a._form) != "ok") throw new Exception("Could not leave the probe.");
                await Task.Delay(120);
                if (GetForegroundWindow() == a.Handle) throw new Exception("The probe is still active.");
                await a.ExpectDenial("winpilot_type", a.Value(1), "needs_observation");
                if ((await a.StateAsync()).GetProperty("writes").GetInt32() != 0) throw new Exception("Stale write after visit.");
                Console.WriteLine("PASS A05 entry into target yields immediately, stale snapshot blocked even after leaving.");
                await SelfActivation(exe, editor);
            }
            finally { await editor.FinishAsync(); }
        }

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);
    }
}
