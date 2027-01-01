using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using WinPilot.Core.Broker;
using WinPilot.Core.Localization;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Hud;

public partial class StatusPillWindow : Window
{
    private const int HotkeyIdStop = 0x5750; // "WP"
    private HwndSource? _hwndSource;
    private bool _userDragged;
    private RectBox? _lastMonitorBounds;
    private double _lastDpiScale = 1.0;

    public event Action? PauseToggled;
    public event Action? StopRequested;
    public event Action? BackgroundLockToggled;
    public event Action<string>? AgentPauseToggled;

    public StatusPillWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
        StartStarPulse();
        UpdateView("Gemini", "gemini", "", "auto", false, false, false, WinPilotStrings.Current, null);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle));

        // Critical: invisible to all screen captures so AI vision stays completely clean!
        Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);

        // Register global Emergency Stop hotkey: Ctrl+Alt+Esc
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        Win32.RegisterHotKey(hwnd, HotkeyIdStop, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, 0x1B);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32.UnregisterHotKey(hwnd, HotkeyIdStop);
        }
        _hwndSource?.RemoveHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY && wParam.ToInt32() == HotkeyIdStop)
        {
            StopRequested?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void StartStarPulse()
    {
        var scale = (ScaleTransform)StarIcon.RenderTransform;
        var anim = new DoubleAnimation(0.88, 1.12, TimeSpan.FromSeconds(1.2))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);

        var rimSpin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(6.0))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        PillRimRotate.BeginAnimation(RotateTransform.AngleProperty, rimSpin);
    }

    public void PositionOnMonitor(RectBox monitorBounds, double dpiScale)
    {
        _lastMonitorBounds = monitorBounds;
        _lastDpiScale = dpiScale > 0.1 ? dpiScale : 1.0;
        if (_userDragged) return;
        UpdateLayout();
        double w = ActualWidth > 10 ? ActualWidth : 480;
        double monLeftDip = monitorBounds.X / _lastDpiScale;
        double monTopDip = monitorBounds.Y / _lastDpiScale;
        double monWidthDip = monitorBounds.Width / _lastDpiScale;

        Left = monLeftDip + (monWidthDip - w) / 2.0;
        Top = monTopDip + 8;
    }

    public void UpdateView(
        string agentName,
        string? cursorTheme,
        string actionText,
        string modeLabel,
        bool paused,
        bool stopped,
        bool bgOnlyLock,
        UiStrings? ui = null,
        IReadOnlyList<AgentSessionSummary>? sessions = null)
    {
        var s = ui ?? WinPilotStrings.Current;
        string agent = string.IsNullOrWhiteSpace(agentName) ? "Gemini" : agentName;
        string theme = CursorThemeResolver.Resolve(agent, cursorTheme);
        bool isDragon = theme == "dragon";

        PillRoot.FlowDirection = s.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

        // Apply emblem & rim accent matching active agent theme
        StarIcon.Fill = isDragon
            ? new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromRgb(255, 255, 255), 0.0),
                new(Color.FromRgb(141, 222, 255), 0.55),
                new(Color.FromRgb(198, 178, 255), 1.0)
            }, new Point(0, 0), new Point(1, 1))
            : new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromRgb(96, 165, 250), 0.0),
                new(Color.FromRgb(167, 139, 250), 0.5),
                new(Color.FromRgb(244, 114, 182), 1.0)
            }, new Point(0, 0), new Point(1, 1));

        if (stopped)
        {
            HeadlineText.Text = s.FormatHeadlineStopped(agent);
            SubtitleText.Text = s.SubtitleStopped;
            ModeBadgeText.Text = s.BadgeStopped;
            ModeBadge.Background = new SolidColorBrush(Color.FromArgb(45, 239, 68, 68));
            ModeBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(120, 248, 113, 113));
            ModeBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(254, 202, 202));
            PauseBtn.Content = s.BtnResume;
        }
        else if (paused)
        {
            HeadlineText.Text = s.FormatHeadlinePaused(agent);
            SubtitleText.Text = s.SubtitlePaused;
            ModeBadgeText.Text = s.BadgePaused;
            ModeBadge.Background = new SolidColorBrush(Color.FromArgb(45, 245, 158, 11));
            ModeBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(120, 251, 191, 36));
            ModeBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(253, 230, 138));
            PillGlow.Color = Color.FromRgb(245, 158, 11);
            PauseBtn.Content = s.BtnResume;
        }
        else
        {
            HeadlineText.Text = s.FormatHeadlineActive(agent);
            SubtitleText.Text = string.IsNullOrWhiteSpace(actionText)
                ? s.SubtitleReady
                : actionText;

            bool isBg = bgOnlyLock || string.Equals(modeLabel, "background", StringComparison.OrdinalIgnoreCase);
            ModeBadgeText.Text = isBg
                ? s.BadgeBackground
                : (string.Equals(modeLabel, "foreground", StringComparison.OrdinalIgnoreCase) ? s.BadgeForeground : s.BadgeAuto);
            ModeBadge.Background = new SolidColorBrush(isBg ? Color.FromArgb(42, 16, 185, 129) : Color.FromArgb(42, 56, 189, 248));
            ModeBadge.BorderBrush = new SolidColorBrush(isBg ? Color.FromArgb(110, 52, 211, 153) : Color.FromArgb(100, 56, 189, 248));
            ModeBadgeText.Foreground = new SolidColorBrush(isBg ? Color.FromRgb(110, 231, 183) : Color.FromRgb(125, 211, 252));
            PillGlow.Color = isDragon ? Color.FromRgb(141, 222, 255) : Color.FromRgb(99, 102, 241);
            PauseBtn.Content = s.BtnPause;
        }

        BgLockBtn.Background = new SolidColorBrush(bgOnlyLock
            ? Color.FromArgb(85, 16, 185, 129)
            : Color.FromArgb(36, 255, 255, 255));
        BgLockBtn.BorderBrush = new SolidColorBrush(bgOnlyLock
            ? Color.FromArgb(165, 52, 211, 153)
            : Color.FromArgb(40, 255, 255, 255));
        BgLockBtn.Content = bgOnlyLock ? s.BtnBgOnlyActive : s.BtnBgOnly;
        BgLockBtn.ToolTip = s.TooltipBgOnly;
        StopBtn.Content = s.BtnStop;
        StopBtn.ToolTip = s.TooltipStop;

        UpdateMultiAgentStrip(sessions, s);

        if (IsVisible && !_userDragged && _lastMonitorBounds.HasValue)
        {
            PositionOnMonitor(_lastMonitorBounds.Value, _lastDpiScale);
        }
    }

    private readonly Dictionary<string, (Border Box, Ellipse Dot, TextBlock Label, Button Toggle)> _chips = new();

    private static string BackgroundLabel(AgentSessionSummary session, UiStrings ui)
    {
        if (session.Paused) return ui.BadgePaused;
        return ui.Protection.ForState(session.BackgroundState);
    }

    private void UpdateMultiAgentStrip(IReadOnlyList<AgentSessionSummary>? sessions, UiStrings ui)
    {
        var shown = sessions?.Where(s => sessions.Count > 1 || s.ProtectedWindow != null).ToArray() ?? [];
        AgentSessionsPanel.Visibility = shown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Never replace a user's pause button between mouse-down and mouse-up.
        foreach (var old in _chips.Keys.Where(key => !shown.Any(s => s.SessionId == key)).ToList())
        {
            AgentSessionsPanel.Children.Remove(_chips[old].Box);
            _chips.Remove(old);
        }
        foreach (var sess in shown)
        {
            string sid = sess.SessionId;
            if (!_chips.TryGetValue(sid, out var chip))
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 5, 0) };
                var label = new TextBlock
                {
                    FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240))
                };
                var toggle = new Button
                {
                    Padding = new Thickness(6, 2, 6, 2), FontSize = 10, Cursor = Cursors.Hand, Focusable = false,
                    Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                    Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                    BorderThickness = new Thickness(0.8)
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(toggle, "AgentPause_" + sid);
                toggle.Click += (_, _) => AgentPauseToggled?.Invoke(sid);
                panel.Children.Add(dot);
                panel.Children.Add(label);
                panel.Children.Add(toggle);
                var box = new Border
                {
                    Child = panel, CornerRadius = new CornerRadius(10), Padding = new Thickness(7, 2, 5, 2),
                    Margin = new Thickness(0, 0, 6, 3), BorderThickness = new Thickness(1)
                };
                _chips[sid] = chip = (box, dot, label, toggle);
                AgentSessionsPanel.Children.Add(box);
            }
            var accent = sess.Paused ? Color.FromRgb(251, 191, 36)
                : sess.CursorTheme == "dragon" ? Color.FromRgb(141, 222, 255) : Color.FromRgb(167, 139, 250);
            string name = sess.AgentName.Length > 12 ? sess.AgentName[..11] + "…" : sess.AgentName;
            chip.Label.Width = sess.ProtectedWindow == null ? 110 : 223;
            chip.Label.Text = sess.ProtectedWindow == null
                ? name + (sess.HoldsLease ? " ●" : sess.Paused ? $" ({ui.BadgePaused})" : "")
                : $"{name} · {sess.ProtectedWindow} · {BackgroundLabel(sess, ui)}";
            chip.Label.ToolTip = chip.Label.Text;
            chip.Toggle.Content = sess.Paused ? ui.BtnResume : ui.BtnPause;
            System.Windows.Automation.AutomationProperties.SetName(chip.Toggle, $"{chip.Toggle.Content} · {chip.Label.Text}");
            chip.Dot.Fill = new SolidColorBrush(accent);
            chip.Box.Background = new SolidColorBrush(Color.FromArgb(sess.HoldsLease ? (byte)55 : (byte)26, accent.R, accent.G, accent.B));
            chip.Box.BorderBrush = new SolidColorBrush(Color.FromArgb(sess.HoldsLease ? (byte)150 : (byte)65, accent.R, accent.G, accent.B));
        }
    }

    private void PillRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _userDragged = true;
            try { DragMove(); } catch { }
        }
    }

    private void BgLockBtn_Click(object sender, RoutedEventArgs e) => BackgroundLockToggled?.Invoke();
    private void PauseBtn_Click(object sender, RoutedEventArgs e) => PauseToggled?.Invoke();
    private void StopBtn_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
}
