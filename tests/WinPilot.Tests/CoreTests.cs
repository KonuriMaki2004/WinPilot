using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using WinPilot.Core.Automation;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["--background"])
        {
            BackgroundPolicyTests.RunAll(Run, Assert);
            await OfflineRoutingTests.RunAllAsync(Run, RunAsync, Assert);
            Console.WriteLine($"WinPilot background tests: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }
        DpiHelper.EnsurePerMonitorDpiAwareness();

        Run("Monitor enumeration returns at least one monitor", () =>
        {
            var monitors = DpiHelper.GetMonitors();
            Assert(monitors.Count > 0, "Expected at least 1 monitor");
            Assert(monitors.Any(m => m.IsPrimary), "Expected a primary monitor");
            Assert(monitors.All(m => m.Bounds.Width > 0 && m.Bounds.Height > 0 && m.DpiScale > 0), "Valid monitor bounds/DPI");
        });

        Run("Virtual-desk coordinate conversion stays inside [0..65535]", () =>
        {
            var vs = DpiHelper.GetVirtualScreenBounds();
            var (x0, y0) = DpiHelper.ToSendInputVirtualCoords(vs.X, vs.Y);
            var (x1, y1) = DpiHelper.ToSendInputVirtualCoords(vs.Right - 1, vs.Bottom - 1);
            Assert(x0 >= 0 && x0 <= 100 && y0 >= 0 && y0 <= 100, $"Top-left mapped to ({x0},{y0})");
            Assert(x1 >= 65400 && x1 <= 65535 && y1 >= 65400 && y1 <= 65535, $"Bottom-right mapped to ({x1},{y1})");
        });

        bool isCi = string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);

        Run("Window enumeration lists active desktop windows", () =>
        {
            var wm = new WindowManager();
            var wins = wm.ListWindows(includeMinimized: true);
            if (isCi && wins.Count == 0)
            {
                Console.WriteLine("    [skip] Headless CI session has no visible desktop windows.");
                return;
            }
            Assert(wins.Count > 0, "Expected at least 1 visible window");
            Assert(wins.All(w => w.HwndHex.StartsWith("0x")), "All HWNDs formatted as hex");
        });

        await RunAsync("Snapshot captures screen, runs Set-of-Mark annotator, and encodes JPEG", async () =>
        {
            var session = new PilotSession();
            session.Hud.Enabled = false;
            var snap = await session.SnapshotAsync(new SnapshotOptions
            {
                FullScreen = true,
                IncludeUia = false,
                IncludeOcr = isCi ? "never" : "always",
                Annotate = true,
                ShowGrid = true,
                MaxEdge = 1280
            });
            Assert(snap.ImageBytes != null && snap.ImageBytes.Length > 2000, $"Expected valid JPEG bytes, got {snap.ImageBytes?.Length ?? 0}");
            Assert(snap.ImageWidth > 0 && snap.ImageHeight > 0, "Valid rendered dimensions");
            Assert(snap.ImageWidth <= 1280 && snap.ImageHeight <= 1280, "MaxEdge constraint respected");
            Console.WriteLine($"    [info] Snapshot {snap.ImageWidth}x{snap.ImageHeight}, {snap.ImageBytes!.Length / 1024}KB, OCR={snap.OcrUsed} ({snap.OcrNote}), {snap.ElapsedMs}ms");
        });

        Run("Frame diff is ~0 for identical frames", () =>
        {
            var cap = new ScreenCapture();
            var f1 = cap.CaptureMonitor(null);
            double diff = ScreenCapture.ComputeFrameDiff(f1, f1);
            Assert(diff == 0.0, $"Expected 0 diff, got {diff}");
        });

        Run("System shortcut guard blocks Alt+F4 by default", () =>
        {
            var session = new PilotSession();
            session.Hud.Enabled = false;
            var res = session.Hotkey("Alt+F4");
            Assert(!res.Success && res.ErrorCode == "system_shortcut_blocked", $"Expected blocked shortcut, got {res.ErrorCode}");
        });

        Run("UiaFilter strips Qt6 dummy-Invoke layout containers, splitters, and spacer noise", () =>
        {
            var cap = new RectBox(0, 0, 1500, 900);
            string[] qtDummy = ["Invoke", "Value"];

            // Unnamed empty Qt6 QWidget / Group spacer
            var spacer = new UiaNodeCandidate("Group", "", "", "", new RectBox(300, 40, 80, 28), cap, false, false, qtDummy, 3, true);
            Assert(UiaFilter.Classify(spacer) == ElementDisposition.Skip, "Unnamed Qt6 Group spacer must be skipped");

            // Named Qt6 QGroupBox with child controls
            var groupBox = new UiaNodeCandidate("Group", "产品测试记录 — 基础与汇总指标", "", "", new RectBox(310, 140, 1100, 230), cap, true, false, qtDummy, 5, true);
            Assert(UiaFilter.Classify(groupBox) == ElementDisposition.Skip, "Qt6 QGroupBox parent wrapper must be skipped");

            // Qt6 ToolBar wrapper with children
            var toolbar = new UiaNodeCandidate("ToolBar", "主工具栏", "", "", new RectBox(0, 30, 1500, 44), cap, true, false, qtDummy, 2, true);
            Assert(UiaFilter.Classify(toolbar) == ElementDisposition.Skip, "Qt6 ToolBar container must be skipped");

            // Qt6 unnamed QSplitterHandle Thumb (even with Qt internal AutomationId populated)
            var splitter = new UiaNodeCandidate("Thumb", "", "APMLogViewer.QSplitterHandle", "", new RectBox(300, 80, 6, 650), cap, false, false, qtDummy, 3, true);
            Assert(UiaFilter.Classify(splitter) == ElementDisposition.Skip, "Unnamed Qt6 splitter Thumb must be skipped even with AutomationId");

            // Qt6 QLabel Text with bogus InvokePattern -> Informative, NEVER Interactive
            var label = new UiaNodeCandidate("Text", "电池通道:", "", "", new RectBox(320, 90, 70, 22), cap, false, false, ["Invoke"], 6, true);
            Assert(UiaFilter.Classify(label) == ElementDisposition.Informative, "Qt6 QLabel Text must be Informative, not Interactive");

            // Single punctuation text fragment -> Skip
            var dot = new UiaNodeCandidate("Text", "·", "", "", new RectBox(320, 90, 8, 16), cap, false, false, [], 8, false);
            Assert(UiaFilter.Classify(dot) == ElementDisposition.Skip, "Single punctuation Text fragment must be skipped");

            // Multi-column Qt6 QTreeWidget blank column cell -> Skip (named TreeItem stays Interactive)
            var blankTreeCol = new UiaNodeCandidate("TreeItem", "", "", "", new RectBox(150, 540, 80, 20), cap, false, false, qtDummy, 6, true);
            Assert(UiaFilter.Classify(blankTreeCol) == ElementDisposition.Skip, "Empty Qt6 TreeItem column cell must be skipped");
            var namedTreeRow = new UiaNodeCandidate("TreeItem", "BAT", "", "", new RectBox(40, 540, 90, 20), cap, false, false, qtDummy, 6, true);
            Assert(UiaFilter.Classify(namedTreeRow) == ElementDisposition.Interactive, "Named Qt6 TreeItem must stay Interactive");
        });

        Run("UiaFilter preserves all real Qt6 interactive controls including unnamed Edit/ComboBox/Spinner", () =>
        {
            var cap = new RectBox(0, 0, 1500, 900);
            string[] qtDummy = ["Invoke", "Value"];

            var edit = new UiaNodeCandidate("Edit", "", "", "", new RectBox(40, 88, 180, 24), cap, false, false, qtDummy, 6, true);
            Assert(UiaFilter.Classify(edit) == ElementDisposition.Interactive, "Unnamed Qt6 Edit must stay Interactive");

            var combo = new UiaNodeCandidate("ComboBox", "", "", "1×", new RectBox(140, 745, 50, 24), cap, false, false, ["Invoke", "Expand", "Value"], 5, true);
            Assert(UiaFilter.Classify(combo) == ElementDisposition.Interactive, "Unnamed Qt6 ComboBox must stay Interactive");

            var spinner = new UiaNodeCandidate("Spinner", "", "", "44.0", new RectBox(540, 90, 65, 24), cap, false, false, ["Invoke", "Value", "Range"], 6, true);
            Assert(UiaFilter.Classify(spinner) == ElementDisposition.Interactive, "Unnamed Qt6 Spinner must stay Interactive");

            var btn = new UiaNodeCandidate("Button", "续航测试记录", "", "", new RectBox(760, 42, 96, 26), cap, false, false, qtDummy, 4, true);
            Assert(UiaFilter.Classify(btn) == ElementDisposition.Interactive, "Qt6 Button must stay Interactive");

            var header = new UiaNodeCandidate("Header", "里程", "", "", new RectBox(350, 400, 120, 24), cap, false, false, ["Select", "Value"], 7, true);
            Assert(UiaFilter.Classify(header) == ElementDisposition.Interactive, "Leaf table Header must stay Interactive");

            var status = new UiaNodeCandidate("StatusBar", "就绪", "", "", new RectBox(0, 872, 1500, 24), cap, false, false, qtDummy, 2, true);
            Assert(UiaFilter.Classify(status) == ElementDisposition.Informative, "Named StatusBar should remain Informative");
        });

        Run("WGC CaptureSessionPool captures cold + warm pooled frames without stealing focus", () =>
        {
            using var cap = new ScreenCapture();
            if (isCi && !cap.IsWgcSupported)
            {
                Console.WriteLine("    [skip] Headless CI runner does not expose WGC graphics session.");
                return;
            }
            Assert(cap.IsWgcSupported, "Expected WGC to be supported on Windows 10/11");
            var wm = new WindowManager();
            var win = wm.ListWindows(includeMinimized: false).FirstOrDefault();
            if (isCi && win == null)
            {
                Console.WriteLine("    [skip] Headless CI runner has no non-minimized window for live WGC test.");
                return;
            }
            Assert(win != null, "Expected at least one non-minimized window for read-only WGC test");

            var swCold = Stopwatch.StartNew();
            var fCold = cap.CaptureWindow(win!.Hwnd, new CaptureRequestOptions("wgc", win.ProcessName, "latest"));
            swCold.Stop();
            if (isCi && fCold.Method != "wgc")
            {
                Console.WriteLine($"    [skip] Headless CI fell back to '{fCold.Method}' (no GPU WGC compositor).");
                return;
            }
            Assert(fCold.Method == "wgc", $"Expected capture method 'wgc', got '{fCold.Method}'");
            Assert(fCold.RawWidth > 100 && fCold.RawHeight > 100, $"Valid WGC frame size {fCold.RawWidth}x{fCold.RawHeight}");

            var swWarm = Stopwatch.StartNew();
            var fWarm = cap.CaptureWindow(win.Hwnd, new CaptureRequestOptions("wgc", win.ProcessName, "latest"));
            swWarm.Stop();
            var metrics = cap.GetWgcMetrics();
            Assert(fWarm.Method == "wgc", $"Expected pooled warm WGC hit, got '{fWarm.Method}'");
            Console.WriteLine($"    [info] WGC pool '{win.ProcessName}' ({fWarm.RawWidth}x{fWarm.RawHeight}): cold={swCold.ElapsedMilliseconds}ms, warm={swWarm.ElapsedMilliseconds}ms, warmHits={metrics.WarmHits}, gpuCopy={metrics.LastGpuCopyMs:F1}ms");
        });

        Run("CropFrame produces exact 1:1 sub-region with accurate screen bounds", () =>
        {
            using var cap = new ScreenCapture();
            var full = cap.CaptureMonitor(null);
            var cropped = ScreenCapture.CropFrame(full, new RectBox(100, 80, 320, 240));
            Assert(cropped.RawWidth == 320 && cropped.RawHeight == 240, $"Got {cropped.RawWidth}x{cropped.RawHeight}");
            Assert(cropped.BoundsScreen.X == full.BoundsScreen.X + 100 && cropped.BoundsScreen.Y == full.BoundsScreen.Y + 80, "Screen origin shifted accurately");
        });

        Run("Compact summary deduplicates repeated Qt QGroupBox Edit names and strips default Invoke/Value boilerplate", () =>
        {
            var els = new List<UiElementInfo>();
            for (int i = 1; i <= 5; i++)
            {
                els.Add(new UiElementInfo
                {
                    RefId = $"e{i}",
                    ControlType = "Edit",
                    Name = "产品测试记录 — 基础与汇总指标（可手工微调后导出）",
                    BoundsLocal = new RectBox(100, i * 30, 120, 24),
                    IsInteractive = true,
                    Patterns = ["Invoke", "Value"]
                });
            }
            els.Add(new UiElementInfo
            {
                RefId = "e6",
                ControlType = "CheckBox",
                Name = "只看 .BIN",
                Value = "state=On",
                BoundsLocal = new RectBox(200, 40, 80, 24),
                IsInteractive = true,
                Patterns = ["Invoke", "Toggle", "Value"]
            });
            string summary = PilotSession.BuildCompactSummary(els, 1280, 720, 1.0, 1.0);
            Assert(!summary.Contains("产品测试记录"), "Repeated long Qt Edit group name must be stripped");
            Assert(!summary.Contains("(Invoke,Value)"), "Boilerplate (Invoke,Value) must be omitted");
            Assert(summary.Contains("(Toggle)") && summary.Contains("只看 .BIN"), "Meaningful Toggle pattern and Chinese name preserved");
        });

        Run("Expired or unknown snapshotId returns snapshot_expired cleanly", () =>
        {
            var session = new PilotSession();
            session.Hud.Enabled = false;
            var res = session.Click(refId: "e1", snapshotId: "snap_does_not_exist");
            Assert(!res.Success && res.ErrorCode == "snapshot_expired", $"Expected snapshot_expired, got {res.ErrorCode}");
        });

        Run("WinPilotStrings ships 20 complete, well-formatted language catalogs", () =>
        {
            Assert(WinPilotStrings.SupportedLanguages.Count == 20, $"Expected 20 languages, got {WinPilotStrings.SupportedLanguages.Count}");
            foreach (string lang in WinPilotStrings.SupportedLanguages)
            {
                var ui = WinPilotStrings.ForLocale(lang);
                Assert(!string.IsNullOrWhiteSpace(ui.FormatHeadlineActive("Gemini")), $"{lang}: HeadlineActive");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatHeadlinePaused("Gemini")), $"{lang}: HeadlinePaused");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatHeadlineStopped("Gemini")), $"{lang}: HeadlineStopped");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatObserveWindow("App")), $"{lang}: ObserveWindow");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatObserveRegion("App")), $"{lang}: ObserveRegion");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatWaitText("Done")), $"{lang}: WaitText");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatClickLabel("Save")), $"{lang}: ClickLabel");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatClickCoords(10, 20)), $"{lang}: ClickCoords");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatTypeText("Hello")), $"{lang}: TypeText");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatHotkey("Ctrl+S")), $"{lang}: Hotkey");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatScroll("down")), $"{lang}: Scroll");
                Assert(!string.IsNullOrWhiteSpace(ui.FormatDrag(1, 2, 3, 4)), $"{lang}: Drag");
                Assert(!string.IsNullOrWhiteSpace(ui.BtnBgOnly) && !string.IsNullOrWhiteSpace(ui.BtnStop), $"{lang}: Buttons");
            }
            Assert(WinPilotStrings.ForLocale("ar-SA").IsRtl, "Arabic must enable RTL");
            Assert(!WinPilotStrings.ForLocale("zh-CN").IsRtl, "Chinese must stay LTR");
            Assert(WinPilotStrings.ForLocale("zh-TW").Tag == "zh-Hant", "zh-TW maps to zh-Hant");
            Assert(WinPilotStrings.ForLocale("zh-CN").Tag == "zh-Hans", "zh-CN maps to zh-Hans");
        });

        Run("AppLocaleResolver follows Antigravity app_storage.json, config.json, argv.json, and system default", () =>
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), $"winpilot_i18n_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                string appStorage = Path.Combine(tmpDir, "app_storage.json");
                string configJson = Path.Combine(tmpDir, "config.json");
                string argvJson = Path.Combine(tmpDir, "argv.json");
                Func<string, string?> noEnv = _ => null;

                // Case 1: Only autoLocaleBannerDismissed in app_storage.json -> follows OS UI culture (System default)
                File.WriteAllText(appStorage, """{"agy.i18n.autoLocaleBannerDismissed": "true"}""");
                var r1 = AppLocaleResolver.Resolve(null, noEnv, [appStorage], [configJson], [argvJson], "zh-CN");
                Assert(r1.Tag == "zh-Hans" && r1.Source == "system_default", $"Case 1 failed: {r1}");

                // Case 2: Antigravity Desktop explicit locale in app_storage.json (including JSON-quoted value)
                File.WriteAllText(appStorage, """{"agy.i18n.autoLocaleBannerDismissed": "true", "agy.i18n.locale": "\"ja-JP\""}""");
                var r2 = AppLocaleResolver.Resolve(null, noEnv, [appStorage], [configJson], [argvJson], "zh-CN");
                Assert(r2.Tag == "ja" && r2.Source == "antigravity_app_storage", $"Case 2 failed: {r2}");

                // Case 3: Antigravity Desktop sets explicit "system" sentinel -> follows OS culture even if IDE has "fr"
                File.WriteAllText(appStorage, """{"agy.i18n.locale": "system"}""");
                File.WriteAllText(argvJson, "// VSCode / Antigravity IDE locale\n{ \"locale\": \"fr\" }");
                var r3 = AppLocaleResolver.Resolve(null, noEnv, [appStorage], [configJson], [argvJson], "zh-TW");
                Assert(r3.Tag == "zh-Hant" && r3.Source == "antigravity_app_storage:system_default", $"Case 3 failed: {r3}");

                // Case 4: config.json userSettings protobuf enum style ("LOCALE_DE_DE") newer than app_storage.json
                File.WriteAllText(appStorage, """{"agy.i18n.locale": "en-US"}""");
                File.SetLastWriteTimeUtc(appStorage, DateTime.UtcNow.AddMinutes(-5));
                File.WriteAllText(configJson, """{"userSettings": {"themeMode": "THEME_MODE_INHERIT", "locale": "LOCALE_DE_DE"}}""");
                File.SetLastWriteTimeUtc(configJson, DateTime.UtcNow);
                var r4 = AppLocaleResolver.Resolve(null, noEnv, [appStorage], [configJson], [argvJson], "zh-CN");
                Assert(r4.Tag == "de" && r4.Source == "antigravity_config", $"Case 4 failed: {r4}");

                // Case 5: Unsupported but valid BCP-47 locale (sv-SE) in Antigravity falls back to English, NOT OS zh-CN
                File.WriteAllText(appStorage, """{"agy.i18n.locale": "sv-SE"}""");
                File.SetLastWriteTimeUtc(appStorage, DateTime.UtcNow.AddMinutes(1));
                var r5 = AppLocaleResolver.Resolve(null, noEnv, [appStorage], [configJson], [argvJson], "zh-CN");
                Assert(r5.Tag == "en" && r5.RawLocale == "sv-SE" && r5.Source == "antigravity_app_storage", $"Case 5 failed: {r5}");

                // Case 6: Antigravity IDE JSONC argv.json fallback when Desktop configs have no locale
                File.WriteAllText(appStorage, """{"agy.i18n.autoLocaleBannerDismissed": "true"}""");
                File.WriteAllText(configJson, """{"userSettings": {"fontSize": 14}}""");
                var r6 = AppLocaleResolver.Resolve(null, noEnv, [appStorage], [configJson], [argvJson], "zh-CN");
                Assert(r6.Tag == "fr" && r6.Source == "antigravity_ide", $"Case 6 failed: {r6}");

                // Case 7: Explicit override wins over everything
                var r7 = AppLocaleResolver.Resolve("ko-KR", noEnv, [appStorage], [configJson], [argvJson], "zh-CN");
                Assert(r7.Tag == "ko" && r7.Source == "override", $"Case 7 failed: {r7}");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        });

        Run("InputEngine detects Electron/CEF/Qt/UWP windows as unreliable for raw PostMessage while keeping classic Win32 fast", () =>
        {
            Assert(InputEngine.IsUnreliableForBackgroundPost("lceda-pro", "Chrome_WidgetWin_1"), "JLCEDA Chrome_WidgetWin_1 must bypass raw PostMessage in auto mode");
            Assert(InputEngine.IsUnreliableForBackgroundPost("CustomApp", "Chrome_WidgetWin_1"), "Any Electron app by className must be detected");
            Assert(InputEngine.IsUnreliableForBackgroundPost("APMLogViewer", "Qt6120QWindowIcon"), "Qt6 window must be detected");
            Assert(InputEngine.IsUnreliableForBackgroundPost("ApplicationFrameHost", "ApplicationFrameWindow"), "UWP ApplicationFrameWindow must be detected");
            Assert(!InputEngine.IsUnreliableForBackgroundPost("notepad", "Notepad"), "Classic Win32 Notepad remains eligible for background PostMessage");
        });

        Run("UiaInspector container pruning skips leaves, named buttons, and offscreen/out-of-viewport subtrees", () =>
        {
            var cap = new RectBox(0, 0, 1920, 1032);
            var inView = new RectBox(400, 200, 120, 32);
            var outView = new RectBox(2400, 200, 120, 32);

            Assert(!UiaInspector.ShouldExpandContainer("Text", "顶层", false, inView, cap, 8, 24, true), "Leaf Text must not expand");
            Assert(!UiaInspector.ShouldExpandContainer("Button", "同步并检查", false, inView, cap, 10, 24, true), "Named Button must not expand inner spans");
            Assert(UiaInspector.ShouldExpandContainer("Button", "", false, inView, cap, 10, 24, true), "Unnamed icon Button may expand");
            Assert(!UiaInspector.ShouldExpandContainer("Pane", "", true, inView, cap, 8, 24, true), "Deep offscreen Pane must be pruned");
            Assert(!UiaInspector.ShouldExpandContainer("Group", "", false, outView, cap, 6, 24, true), "Out-of-viewport container must be pruned");
            Assert(UiaInspector.ShouldExpandContainer("Document", "", false, cap, cap, 9, 24, true), "Visible Document container must expand");
            Assert(UiaInspector.ShouldExpandContainer("Pane", "", true, null, cap, 2, 24, true), "Shallow Chromium wrapper depth<=3 must still expand");
        });

        await OfflineRoutingTests.RunAllAsync(Run, RunAsync, Assert);
        await V03AcceptanceTests.RunAllAsync(Run, RunAsync, Assert);
        BackgroundPolicyTests.RunAll(Run, Assert);
        await GroupBRegressionTests.RunAllAsync(Run, RunAsync, Assert);
        await GroupCRegressionTests.RunAllAsync(Run, RunAsync, Assert);

        Console.WriteLine($"\nWinPilot.Tests Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }
}
