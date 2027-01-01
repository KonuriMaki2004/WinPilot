using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WinPilot.BackgroundTests;

// A standard user32 EDIT and BUTTON, independent of the WinForms accessibility
// provider. Here even a duplicate low-level WM_SETTEXT is a hard test failure.
internal sealed class NativeProbeWindow : NativeWindow
{
    private sealed class ControlMessages : NativeWindow
    {
        public int Sets, Focus, MouseDowns;
        protected override void WndProc(ref Message msg)
        {
            if (msg.Msg == 0x000C) Sets++;
            if (msg.Msg == 0x0007) Focus++;
            if (msg.Msg == 0x0201) MouseDowns++;
            base.WndProc(ref msg);
        }
    }

    private readonly string _tag;
    private readonly nint _field, _apply;
    private readonly Button? _managedButton;
    private readonly ControlMessages _messages = new(), _buttonMessages = new();
    private int _activations, _writes, _clicks, _wrongValues;
    private long _start, _end;

    private NativeProbeWindow(string tag, bool mixed)
    {
        _tag = tag;
        CreateHandle(new CreateParams
        {
            Caption = $"WinPilot native test {tag}", X = 86, Y = 138, Width = 260, Height = 145,
            // The window CAN activate. Only its initial show uses SWP_NOACTIVATE.
            Style = 0x00C80000, ExStyle = 0x00000080
        });
        ControlChild("STATIC", "Field-" + tag, 1, 4, 0);
        _field = ControlChild("EDIT", "", 2, 28, 0x00810080);
        if (mixed)
        {
            _managedButton = new Button { AccessibleName = "Apply-" + tag, Text = "Apply-" + tag };
            _managedButton.Click += (_, _) => Apply();
            _apply = _managedButton.Handle;
            SetParent(_apply, Handle);
            if (!SetWindowPos(_apply, 1, 10, 64, 220, 25, 0x0050)) throw new Exception("Attach failed.");
        }
        else _apply = ControlChild("BUTTON", "Apply-" + tag, 3, 64, 0x00010000);
        _messages.AssignHandle(_field);
        _buttonMessages.AssignHandle(_apply);
        if (!SetWindowPos(Handle, 1, 0, 0, 0, 0, 0x0053)) throw new Exception("Show failed.");
    }

    private nint ControlChild(string cls, string name, int id, int y, uint extra)
    {
        var child = CreateWindowExW(0, cls, name, 0x50000000 | extra, 10, y, 220, 25, Handle, id, 0, 0);
        return child != 0 ? child : throw new Exception("Native fixture unavailable.");
    }

    private string FieldText()
    {
        var buffer = new StringBuilder(120);
        GetWindowTextW(_field, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    protected override void WndProc(ref Message msg)
    {
        if (msg.Msg == 6 && (msg.WParam & 0xffff) != 0) _activations++;
        if (msg.Msg == 0x111 && msg.LParam != 0)
        {
            int code = (int)((msg.WParam >> 16) & 0xffff);
            if (msg.LParam == _field && code == 0x300) // EN_CHANGE
            {
                if (FieldText() != $"{_tag}-{++_writes}") _wrongValues++;
                MeasureHandler();
            }
            if (msg.LParam == _apply && code == 0) Apply(); // BN_CLICKED
        }
        if (msg.Msg == 0x0010) Application.ExitThread();
        base.WndProc(ref msg);
    }

    private void Apply()
    {
        if (FieldText() != $"{_tag}-{++_clicks}") _wrongValues++;
        SetWindowTextW(Handle, $"WinPilot native test {_tag} OK-{_tag}-{_clicks}.");
        MeasureHandler();
    }

    private void MeasureHandler()
    {
        _start = Stopwatch.GetTimestamp();
        Thread.Sleep(35);
        _end = Stopwatch.GetTimestamp();
    }

    public static void Run(string tag, bool mixed)
    {
        using var queue = new Control();
        _ = queue.Handle;
        var probe = new NativeProbeWindow(tag, mixed);
        using var deadline = new System.Windows.Forms.Timer { Interval = 240000 };
        deadline.Tick += (_, _) => Application.ExitThread();
        deadline.Start();
        // Advertise this fixture only after its message pump can answer
        // WM_GETOBJECT for an immediately arriving UIA client.
        queue.BeginInvoke(() => Console.WriteLine($"0x{probe.Handle.ToInt64():X8}"));
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is "state")
            {
                var state = await queue.InvokeAsync(() => new
                {
                    activations = probe._activations, writes = probe._writes, clicks = probe._clicks,
                    wrongValues = probe._wrongValues, start = probe._start, end = probe._end,
                    setTextCalls = probe._messages.Sets,
                    mouseDowns = probe._messages.MouseDowns + probe._buttonMessages.MouseDowns,
                    focused = probe._messages.Focus > 0 || probe._buttonMessages.Focus > 0, value = probe.FieldText()
                });
                Console.WriteLine(JsonSerializer.Serialize(state));
            }
            await queue.InvokeAsync(Application.ExitThread);
        });
        Application.Run();
        probe._managedButton?.Dispose();
        if (probe.Handle != 0) probe.DestroyHandle();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint ex, string cls, string name, uint style,
        int x, int y, int w, int h, nint parent, nint id, nint instance, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowTextW(nint hwnd, string title);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern nint SetParent(nint child, nint parent);
}
