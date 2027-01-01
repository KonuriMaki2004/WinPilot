using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;
using Wpf = System.Windows;
using Controls = System.Windows.Controls;

namespace WinPilot.BackgroundTests;

// True WPF child elements have no independent HWND. This exercises scoped
// RuntimeId resolution on the production non-focusing native UIA client.
internal sealed class WpfProbe : Wpf.Window
{
    private readonly Controls.TextBox _field = new() { Height = 28 };
    private readonly Controls.Button _button = new() { Height = 34 };
    private readonly Controls.CheckBox _check = new() { Height = 24, Content = "Flag" };
    private readonly Controls.ListBox _list = new() { Height = 65 };
    private readonly Controls.ComboBox _combo = new() { Height = 24 };
    private readonly Controls.TextBox _lines = new()
    {
        Height = 60, IsReadOnly = true, VerticalScrollBarVisibility = Controls.ScrollBarVisibility.Auto,
        Text = string.Join(Environment.NewLine, Enumerable.Range(1, 35).Select(i => $"Row {i}"))
    };
    private int _expansions;
    private int _activations, _clicks, _mouseDowns, _wrong, _writes, _focus;
    private long _start, _end;

    public WpfProbe(string tag)
    {
        Title = "WinPilot WPF test " + tag;
        Width = 252; Height = 330; Left = 86; Top = 138;
        WindowStyle = Wpf.WindowStyle.ToolWindow;
        WindowStartupLocation = Wpf.WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        var panel = new Controls.StackPanel { Margin = new Wpf.Thickness(12) };
        panel.Children.Add(_field);
        panel.Children.Add(_button);
        panel.Children.Add(_check);
        _list.Items.Add("Alpha");
        _list.Items.Add("Beta");
        panel.Children.Add(_list);
        _combo.Items.Add("Choice");
        _combo.DropDownOpened += (_, _) => _expansions++;
        panel.Children.Add(_combo);
        panel.Children.Add(_lines);
        AutomationProperties.SetName(_check, "Flag");
        AutomationProperties.SetName(_combo, "Menu");
        AutomationProperties.SetName(_lines, "Rows");
        Content = panel;
        AutomationProperties.SetName(_field, "Field-" + tag);
        AutomationProperties.SetName(_button, "Apply-" + tag);
        _button.Content = "Apply-" + tag;
        _field.TextChanged += (_, _) =>
        {
            if (_field.Text != $"{tag}-{++_writes}") _wrong++;
            MeasureHandler();
        };
        _button.Click += (_, _) =>
        {
            if (_field.Text != $"{tag}-{++_clicks}") _wrong++;
            Title = $"WinPilot WPF test {tag} OK-{tag}-{_clicks}.";
            MeasureHandler();
        };
        Activated += (_, _) => _activations++;
        GotKeyboardFocus += (_, _) => _focus++;
        PreviewMouseDown += (_, _) => _mouseDowns++;
        ContentRendered += FirstRender;
    }

    private void MeasureHandler()
    {
        _start = Stopwatch.GetTimestamp();
        Thread.Sleep(35);
        _end = Stopwatch.GetTimestamp();
    }

    private void FirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= FirstRender;
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowPos(hwnd, 1, 0, 0, 0, 0, 0x13);
        Console.WriteLine($"0x{hwnd.ToInt64():X8}");
        var deadline = new DispatcherTimer { Interval = TimeSpan.FromMinutes(4) };
        deadline.Tick += (_, _) => Close();
        deadline.Start();
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is string command)
            {
                if (command == "rebuild")
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        var parent = (Controls.StackPanel)_field.Parent;
                        var replacement = new Controls.TextBox { Height = 28 };
                        AutomationProperties.SetName(replacement, AutomationProperties.GetName(_field));
                        replacement.TextChanged += (_, _) => _wrong++;
                        parent.Children.Remove(_field);
                        parent.Children.Insert(0, replacement);
                        parent.UpdateLayout();
                    });
                    Console.WriteLine("ok");
                    continue;
                }
                if (command != "state") break;
                var state = await Dispatcher.InvokeAsync(() => new
                {
                    activations = _activations, writes = _writes, clicks = _clicks, wrongValues = _wrong,
                    start = _start, end = _end, setTextCalls = 0, mouseDowns = _mouseDowns,
                    focused = _focus != 0 || IsKeyboardFocusWithin, value = _field.Text,
                    toggle = _check.IsChecked, selected = _list.SelectedIndex, expanded = _expansions,
                    row = _lines.GetFirstVisibleLineIndex(), offset = _lines.VerticalOffset
                });
                Console.WriteLine(JsonSerializer.Serialize(state));
            }
            await Dispatcher.InvokeAsync(Close);
        });
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
}
