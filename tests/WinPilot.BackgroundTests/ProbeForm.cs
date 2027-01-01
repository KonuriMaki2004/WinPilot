using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinPilot.BackgroundTests;

// A separate process per target. The two forms occupy the same screen rectangle.
// The test never sends hardware input or asks an application outside this fixture to act.
internal sealed class ProbeForm : Form
{
    // A real user32 EDIT in a WinForms Form. Keep the framework's own
    // TextBox next to it as a separate negative control, never a substitute.
    private sealed class ProbeField : NativeWindow
    {
        private nint _parent;
        public int SetTextCalls, FocusEvents, MouseDowns;
        public int DeferMs;
        private bool _applying;
        private System.Windows.Forms.Timer? _deferred;

        public void Install(nint parent, string tag)
        {
            _parent = parent;
            if (CreateWindowExW(0, "STATIC", "Field-" + tag, 0x50000000, 10, 12, 70, 25, parent, 91, 0, 0) == 0)
                throw new Exception("Label creation failed.");
            CreateEdit();
        }

        private void CreateEdit()
        {
            var field = CreateWindowExW(0, "EDIT", "", 0x50810080, 82, 10, 152, 24, _parent, 92, 0, 0);
            if (field == 0) throw new Exception("Native edit creation failed.");
            AssignHandle(field);
        }

        public string Text
        {
            get
            {
                var buffer = new System.Text.StringBuilder(256);
                GetWindowTextW(Handle, buffer, buffer.Capacity);
                return buffer.ToString();
            }
        }

        public bool ReadOnly
        {
            set
            {
                if (SendMessageW(Handle, 0x00CF, value ? 1 : 0, 0) == 0)
                    throw new Exception("Could not configure the read-only fixture.");
            }
        }

        public bool Rebuild()
        {
            var old = Handle;
            ReleaseHandle();
            if (!DestroyWindow(old)) return false;
            CreateEdit();
            SetTextCalls = 0;
            return old != Handle;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0007) FocusEvents++;
            if (m.Msg == 0x0201) MouseDowns++;
            if (m.Msg == 0x000C && !_applying) SetTextCalls++;
            if (m.Msg == 0x000C && DeferMs > 0)
            {
                // Acknowledge before committing, counting every provider attempt.
                if (_deferred == null)
                {
                    var value = Marshal.PtrToStringUni(m.LParam) ?? "";
                    _deferred = new System.Windows.Forms.Timer { Interval = DeferMs };
                    _deferred.Tick += (_, _) =>
                    {
                        _deferred.Stop();
                        _deferred.Dispose();
                        _deferred = null;
                        DeferMs = 0;
                        _applying = true;
                        try { SetWindowTextW(Handle, value); }
                        finally { _applying = false; }
                    };
                    _deferred.Start();
                }
                m.Result = 1;
                return;
            }
            base.WndProc(ref m);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowExW(uint ex, string cls, string name, uint style,
            int x, int y, int w, int h, nint parent, nint id, nint instance, nint param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
        [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint msg, nint w, nint l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, System.Text.StringBuilder text, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowTextW(nint hwnd, string title);
    }

    private sealed class ManagedField : TextBox
    {
        public int SetTextCalls, Notifications;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x000C) SetTextCalls++;
            base.WndProc(ref m);
        }
    }

    protected override void WndProc(ref Message m)
    {
        // Count every EN_CHANGE independently, even when the payload repeats.
        if (m.Msg == 0x111 && m.LParam != 0 && m.LParam == _field?.Handle &&
            ((m.WParam >> 16) & 0xffff) == 0x300)
        {
            _writes++;
            if (!_allowLiteral && _field.Text != $"{_tag}-{_writes}") _wrongValues++;
            MeasureHandler();
        }
        base.WndProc(ref m);
    }

    private sealed class TestDialog : Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    private bool _dialogOnClick;
    private bool _activateOnClick;
    private bool _allowLiteral;
    private int _focusEvents;
    private TestDialog? _dialog;
    private readonly ProbeField _field = new();
    private readonly ManagedField _managed = new() { Bounds = new Rectangle(15, 118, 220, 25) };
    private readonly Button _button = new() { Bounds = new Rectangle(15, 48, 220, 30) };
    private readonly CheckBox _toggle = new() { Bounds = new Rectangle(15, 88, 220, 26) };
    private readonly System.Windows.Forms.Timer _deadline = new() { Interval = 240000 };
    private int _activations, _clicks, _mouseDowns, _wrongValues;
    private long _start, _end;
    private int _writes;
    private readonly string _tag;
    protected override bool ShowWithoutActivation => true;

    public ProbeForm(string tag)
    {
        _tag = tag;
        Text = $"WinPilot focus test {tag}";
        BackColor = tag == "A" ? Color.FromArgb(220, 10, 190) : Color.FromArgb(30, 208, 52);
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(86, 138);
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ClientSize = new Size(252, 158);
        _managed.AccessibleName = $"Managed-{tag}";
        _button.AccessibleName = _button.Text = $"Apply-{tag}";
        _toggle.AccessibleName = _toggle.Text = $"Toggle-{tag}";
        Controls.AddRange([_managed, _button, _toggle]);
        foreach (Control child in Controls)
        {
            child.MouseDown += (_, _) => _mouseDowns++;
            child.GotFocus += (_, _) => _focusEvents++;
        }
        _managed.TextChanged += (_, _) => _managed.Notifications++;
        _button.Click += (_, _) =>
        {
            if (_field.Text != $"{_tag}-{++_clicks}") _wrongValues++;
            Text = $"WinPilot focus test {_tag} OK-{_tag}-{_clicks}.";
            if (_activateOnClick) Activate();
            if (_dialogOnClick)
            {
                _dialog = new TestDialog { Text = "Test confirmation", ShowInTaskbar = false, Width = 190, Height = 90 };
                _dialog.Show(this);
                Enabled = false;
            }
            MeasureHandler();
        };
        Activated += (_, _) => _activations++;
        Shown += (_, _) =>
        {
            _field.Install(Handle, tag);
            _managed.SetTextCalls = _managed.Notifications = 0;
            SetWindowPos(Handle, new IntPtr(1), 0, 0, 0, 0, 0x13); // bottom, no move/resize/activation
            Console.WriteLine($"0x{Handle.ToInt64():X8}");
            _deadline.Start();
            _ = Task.Run(ServeAsync);
        };
        _deadline.Tick += (_, _) => Close();
    }

    private void MeasureHandler()
    {
        // This is work in the target process, not the RPC client. Time intervals
        // overlap only if both applications have actually received a command.
        _start = Stopwatch.GetTimestamp();
        Thread.Sleep(35);
        _end = Stopwatch.GetTimestamp();
    }

    private async Task ServeAsync()
    {
        while (await Console.In.ReadLineAsync() is string command)
        {
            if (command != "state")
            {
                bool ok = await InvokeAsync(() =>
                {
                    switch (command)
                    {
                        case "rebuild": return _field.Rebuild();
                        case "dialog": _dialogOnClick = true; break;
                        case "activate": _activateOnClick = true; break;
                        case "literal": _allowLiteral = true; break;
                        case "readOnly": _field.ReadOnly = true; break;
                        case "defer80": _field.DeferMs = 80; break;
                        case "defer550": _field.DeferMs = 550; break;
                        case "rename": Text = "WP ambiguous test title"; break;
                        case "yield":
                            Hide();
                            Show();
                            SetWindowPos(Handle, 1, 0, 0, 0, 0, 0x13);
                            break;
                        case "minimize": WindowState = FormWindowState.Minimized; break;
                        default: return false;
                    }
                    return true;
                });
                Console.WriteLine(ok ? "ok" : "error");
                continue;
            }
            var state = await InvokeAsync(() => new
            {
                activations = _activations, writes = _writes, clicks = _clicks, wrongValues = _wrongValues,
                start = _start, end = _end, setTextCalls = _field.SetTextCalls,
                managedSets = _managed.SetTextCalls, managedNotifications = _managed.Notifications,
                mouseDowns = _mouseDowns + _field.MouseDowns, toggled = _toggle.Checked,
                focused = ContainsFocus || _focusEvents > 0 || _field.FocusEvents > 0, value = _field.Text, minimized = WindowState == FormWindowState.Minimized,
                dialog = _dialog?.Visible == true
            });
            Console.WriteLine(JsonSerializer.Serialize(state));
        }
        await InvokeAsync(Close);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
}
