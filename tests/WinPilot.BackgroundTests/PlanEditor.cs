using System.Runtime.InteropServices;
using System.Diagnostics;

namespace WinPilot.BackgroundTests;

internal static partial class Program
{
    /// <summary>Opt-in foreground sentinel. Owned by the test, never the MCP.</summary>
    private sealed class PlanEditor : Form
    {
        private sealed class EditorField : TextBox
        {
            public bool CandidateVisible { get; private set; }
            public int Opens, Closes, CompositionStarts, CompositionEnds;
            protected override void WndProc(ref Message msg)
            {
                if (msg.Msg == 0x10D) CompositionStarts++;
                if (msg.Msg == 0x10E) CompositionEnds++;
                if (msg.Msg == 0x0282) // WM_IME_NOTIFY
                {
                    if (msg.WParam == 5) { Opens++; CandidateVisible = true; }
                    if (msg.WParam == 4) { Closes++; CandidateVisible = false; }
                }
                base.WndProc(ref msg);
            }
        }
        private readonly EditorField _text = new()
        {
            Bounds = new Rectangle(20, 38, 460, 115), Multiline = true,
            Text = "本周计划书 · 设计评审\r\n一、核对草案\r\n二、准备会议材料"
        };
        private readonly Panel _pad = new() { Bounds = new Rectangle(20, 164, 460, 50), BackColor = Color.AliceBlue };
        private Point _origin;
        private nint _padHandle;
        private string _draft = "";
        private int _start, _length, _lostFocus;
        private bool _armed;
        private nint _owner, _focus;
        public int Checks { get; private set; }
        public int CandidateBytes { get; private set; }
        public int CompositionBytes { get; private set; }
        public bool ImeOpen { get; private set; }
        private bool _requestedComposition;
        private bool _requireCandidates;
        public bool LiveCandidates => _text.CandidateVisible && CompositionBytes > 0;
        public int CandidateOpens => _text.Opens;
        public int CandidateCloses => _text.Closes;
        public int CompositionStarts => _text.CompositionStarts;
        public int CompositionEnds => _text.CompositionEnds;
        private nint[] _newImeWindows = [];
        public int NewImeWindows => _newImeWindows.Length;
        public int VisibleImeChecks { get; private set; }
        public int SelectionSize => _length;
        private readonly Label _candidates = new()
        {
            Bounds = new Rectangle(20, 222, 460, 26), Text = "测试期间请保留当前选区"
        };
        private readonly System.Windows.Forms.Timer _deadline = new() { Interval = 240000 };

        public PlanEditor()
        {
            Text = "WinPilot · 前台编辑器测试";
            ClientSize = new Size(500, 257);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            Controls.AddRange([new Label { Text = "计划书样稿  ·  保留选区与焦点", Bounds = new Rectangle(20, 10, 450, 24) },
                _text, _pad, _candidates]);
            _text.LostFocus += (_, _) => { if (_armed) _lostFocus++; };
            _deadline.Tick += (_, _) => Close();
            _deadline.Start();
        }

        public static async Task<PlanEditor> OpenAsync()
        {
            nint initial = GetForegroundWindow();
            var started = new TaskCompletionSource<PlanEditor>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var form = new PlanEditor();
                    form.Shown += (_, _) =>
                    {
                        SetForegroundWindow(form.Handle);
                        form.Activate();
                        form._text.Focus();
                        form._text.Select(2, 8);
                        form._owner = form.Handle;
                        form._focus = form._text.Handle;
                        started.TrySetResult(form);
                    };
                    Application.Run(form);
                }
                catch (Exception ex) { started.TrySetException(ex); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            var editor = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await Task.Delay(220);
                if (GetForegroundWindow() == initial && initial != editor._owner)
                {
                    // Test setup only. Request accessibility focus on this
                    // process's own field, before the measurement starts.
                    await Task.Run(() =>
                    {
                        if (GetForegroundWindow() != initial ||
                            GetWindowThreadProcessId(editor._focus, out var owner) == 0 || owner != Environment.ProcessId) return;
                        System.Windows.Automation.AutomationElement.FromHandle(editor._focus).SetFocus();
                    });
                }
                await Task.Delay(230);
                await editor.InvokeAsync(() =>
                {
                    editor._owner = editor.Handle;
                    editor._focus = editor._text.Handle;
                    if (GetForegroundWindow() != editor._owner && editor._text.Focused &&
                        GetWindowThreadProcessId(GetForegroundWindow(), out var owner) != 0 && owner == Environment.ProcessId)
                    {
                        SetForegroundWindow(editor._owner);
                        editor.Activate();
                        editor._text.Focus();
                    }
                    if (editor.Owns(DesktopState.Read())) editor._text.Select(2, 8);
                    editor._origin = editor._pad.PointToScreen(new Point(15, 20));
                    editor._padHandle = editor._pad.Handle;
                    editor._start = editor._text.SelectionStart;
                    editor._length = editor._text.SelectionLength;
                    editor._draft = editor._text.Text;
                    editor.ReadIme();
                    if (!editor.Owns(DesktopState.Read()) || editor._length != 8)
                    {
                        var now = DesktopState.Read();
                        GetWindowThreadProcessId(now.Foreground, out uint active);
                        throw new Exception($"Editor setup incomplete: foreground={now.Foreground == editor._owner} " +
                            $"focus={now.Focus == editor._focus} initial={now.Foreground == initial} " +
                            $"owned={active == Environment.ProcessId} field={now.Foreground == editor._focus} " +
                            $"nativeFocused={editor._text.Focused} activeForm={ActiveForm == editor} selected={editor._length}.");
                    }
                    editor._armed = true;
                });
                return editor;
            }
            catch { await editor.InvokeAsync(editor.Close); throw; }
        }

        public async Task TryComposeAsync(bool viaTestKeys)
        {
            var previous = VisibleImeWindows();
            if (viaTestKeys)
            {
                _requireCandidates = true;
                // Only this opt-in test driver types. Use paired letters without
                // shortcuts or submission, only while our own edit has focus.
                foreach (char key in "JIHUA")
                {
                    await InvokeAsync(() =>
                    {
                        if (!ImeOpen || !Owns(DesktopState.Read()) || !_text.Focused ||
                            !TestKeys.Compose(_owner, _focus, key))
                            throw new Exception("No active test editor with Chinese IME or user input detected.");
                        _requestedComposition = true;
                    });
                    await Task.Delay(120);
                }
            }
            else await InvokeAsync(() =>
            {
                if (!Owns(DesktopState.Read()) || !ImeOpen) return;
                var context = ImmGetContext(_focus);
                if (context == 0) return;
                try
                {
                    // Only this test edit's IME context. No layout or IME mode
                    // change, synthetic key presses, commit or global hotkey.
                    const string sample = "jihua";
                    _requestedComposition = ImmSetCompositionStringW(context, 9, sample, sample.Length * 2, 0, 0);
                    if (_requestedComposition)
                    {
                        ImmNotifyIME(context, 0x0015, 2, 0); // CPS_CONVERT
                        ImmNotifyIME(context, 0x0010, 0, 0); // NI_OPENCANDIDATE
                    }
                }
                finally { ImmReleaseContext(_focus, context); }
            });
            await Task.Delay(380);
            _newImeWindows = VisibleImeWindows().Except(previous).ToArray();
            await InvokeAsync(() =>
            {
                _start = _text.SelectionStart;
                _length = _text.SelectionLength;
                _draft = _text.Text;
                ReadIme();
                if (_requireCandidates && (!LiveCandidates || CandidateCloses != 0 || CompositionEnds != 0))
                    throw new Exception("The system IME did not signal an open candidate list.");
                if (LiveCandidates) _candidates.Text = "系统输入法候选窗口测试";
            });
        }

        // Count newly visible Windows input surfaces without looking at a
        // window title, screen pixels or any candidate/keystroke content.
        private HashSet<nint> VisibleImeWindows()
        {
            var hosts = new HashSet<uint>();
            foreach (var name in new[] { "TextInputHost", "ChsIME", "ChtIME", "InputApp" })
            foreach (var host in Process.GetProcessesByName(name))
            {
                using (host) hosts.Add((uint)host.Id);
            }
            var found = new HashSet<nint>();
            if (!GetWindowRect(_owner, out var rect)) return found;
            void Collect(nint hwnd)
            {
                if (hwnd != 0 && GetWindowThreadProcessId(hwnd, out var pid) != 0 && hosts.Contains(pid) &&
                    IsInputSurfaceVisible(hwnd) && GetWindowRect(hwnd, out var box) &&
                    box.Bottom > box.Top && box.Right > box.Left && box.Left < rect.Right && box.Right > rect.Left &&
                    box.Top < rect.Bottom && box.Bottom > rect.Top)
                    found.Add(hwnd);
            }
            EnumWindows((hwnd, _) => { Collect(hwnd); return true; }, 0);
            // Modern input surfaces can be child windows. Hit-test the
            // test editor rectangle only. No mouse movement or pixel read.
            for (int y = rect.Top; y < rect.Bottom; y += 15)
                for (int x = rect.Left; x < rect.Right; x += 24)
                    Collect(WindowFromPoint(new Point(x, y)));
            return found;
        }

        private static bool IsInputSurfaceVisible(nint window) => IsWindowVisible(window) &&
            DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked == 0;
        private delegate bool WindowCallback(nint window, nint data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

        private void ReadIme()
        {
            nint context = ImmGetContext(_focus);
            if (context == 0) return;
            try
            {
                ImeOpen = ImmGetOpenStatus(context);
                CandidateBytes = (int)ImmGetCandidateListW(context, 0, 0, 0);
                CompositionBytes = Math.Max(0, ImmGetCompositionStringW(context, 8, 0, 0));
            }
            finally { ImmReleaseContext(_focus, context); }
        }

        public bool Owns(DesktopState state) => state.Foreground == _owner && state.Focus == _focus;
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
        public Point Next(int tick) => new(_origin.X + (tick * 7) % 315, _origin.Y + tick % 14);
        public bool OnPad(Point p) => WindowFromPoint(p) == _padHandle;
        // The foreground application edits its own sample draft. No global key
        // input or clipboard. Return a system-wide monotonic timestamp for
        // comparison with both independent background handler intervals.
        public Task<long> EditDraftAsync(int index) => InvokeAsync(() =>
        {
            if (!Owns(DesktopState.Read()) || _lostFocus != 0 || _text.Text != _draft ||
                _text.SelectionStart != _start || _text.SelectionLength != _length)
                throw new Exception("The draft or selection changed before a local edit.");
            const string sample = "测试计划书修订稿。";
            string addition = sample[index % sample.Length].ToString();
            _text.AppendText(addition);
            long tick = Stopwatch.GetTimestamp();
            _draft += addition;
            _text.Select(_start, _length);
            if (_text.Text != _draft || !Owns(DesktopState.Read()) || _lostFocus != 0)
                throw new Exception("The foreground draft edit failed.");
            return tick;
        });
        public Task VerifyAsync() => InvokeAsync(() =>
        {
            if (!Owns(DesktopState.Read()) || _lostFocus != 0) throw new Exception("Editor lost keyboard focus.");
            if (_draft != _text.Text || _text.SelectionStart != _start || _text.SelectionLength != _length)
                throw new Exception("Test editor text or selected range was disturbed.");
            var previous = (ImeOpen, CandidateBytes, CompositionBytes, LiveCandidates);
            ReadIme();
            if (previous != (ImeOpen, CandidateBytes, CompositionBytes, LiveCandidates))
                throw new Exception("IME state changed.");
            if (_requireCandidates && (!LiveCandidates || CandidateCloses != 0 || CompositionEnds != 0))
                throw new Exception("The active system composition or its candidate list was interrupted.");
            if (_newImeWindows.Any(IsInputSurfaceVisible)) VisibleImeChecks++;
            else if (_requireCandidates) throw new Exception("No visible system IME surface over the test editor.");
            Checks++;
        });

        public Task FinishAsync() => InvokeAsync(() =>
        {
            _armed = false;
            if (_requestedComposition && Owns(DesktopState.Read()))
            {
                var context = ImmGetContext(_focus);
                if (context != 0)
                {
                    ImmNotifyIME(context, 0x0015, 4, 0);
                    ImmReleaseContext(_focus, context);
                }
            }
            Close();
        });
        public nint OwnerHandle => _owner;
        [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point p);
        [DllImport("imm32.dll")] private static extern nint ImmGetContext(nint hwnd);
        [DllImport("imm32.dll")] private static extern bool ImmReleaseContext(nint hwnd, nint himc);
        [DllImport("imm32.dll")] private static extern bool ImmGetOpenStatus(nint himc);
        [DllImport("imm32.dll", CharSet = CharSet.Unicode)] private static extern bool ImmSetCompositionStringW(
            nint context, uint index, string text, int bytes, nint read, int readBytes);
        [DllImport("imm32.dll")] private static extern bool ImmNotifyIME(nint context, uint action, uint index, uint value);
        [DllImport("imm32.dll")] private static extern uint ImmGetCandidateListW(nint himc, uint index, nint list, uint size);
        [DllImport("imm32.dll")] private static extern int ImmGetCompositionStringW(nint himc, uint index, nint buffer, int size);
    }
}
