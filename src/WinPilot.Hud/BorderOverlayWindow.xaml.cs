using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using WinPilot.Core.Broker;
using WinPilot.Core.Models;
using WinPilot.Core.Native;

namespace WinPilot.Hud;

public partial class BorderOverlayWindow : Window
{
    private RectBox _monitorBounds = new(0, 0, 1920, 1080);
    private double _dpiScale = 1.0;
    private readonly DispatcherTimer _highlightFadeTimer;
    private readonly Stopwatch _animClock = Stopwatch.StartNew();
    private bool _hasCursorPos;
    private double _lastCursorDipX;
    private double _lastCursorDipY;
    private string _cursorTheme = "gemini";
    private bool _isPausedVisual;

    private readonly LinearGradientBrush _geminiAuraBrush;
    private readonly LinearGradientBrush _dragonAuraBrush;
    private readonly LinearGradientBrush _pausedAuraBrush;
    private readonly RotateTransform _auraRotatePrimary = new(0, 0.5, 0.5);
    private readonly RotateTransform _auraRotatePaused = new(0, 0.5, 0.5);

    private static readonly Geometry StarGeometry = Geometry.Parse(
        "M 12,0 C 12,7.5 16.5,12 24,12 C 16.5,12 12,16.5 12,24 C 12,16.5 7.5,12 0,12 C 7.5,12 12,7.5 12,0 Z");

    static BorderOverlayWindow()
    {
        StarGeometry.Freeze();
    }

    public BorderOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        IsVisibleChanged += OnIsVisibleChanged;

        // Theme 1 (gemini): Gemini Sky Blue -> Indigo -> Soft Violet -> Rose Pink
        _geminiAuraBrush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromRgb(96, 165, 250), 0.00),
            new(Color.FromRgb(99, 102, 241), 0.22),
            new(Color.FromRgb(167, 139, 250), 0.44),
            new(Color.FromRgb(232, 121, 249), 0.64),
            new(Color.FromRgb(244, 114, 182), 0.82),
            new(Color.FromRgb(96, 165, 250), 1.00)
        }, new Point(0, 0), new Point(1, 1))
        {
            RelativeTransform = _auraRotatePrimary
        };

        // Theme 2 (dragon): Moon-White (#F4F7FF) -> Ice-Blue (#8DDEFF) -> Soft Lavender (#C6B2FF) -> Stardust (#FFFFFF)
        _dragonAuraBrush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromRgb(244, 247, 255), 0.00), // #F4F7FF
            new(Color.FromRgb(141, 222, 255), 0.30), // #8DDEFF
            new(Color.FromRgb(198, 178, 255), 0.62), // #C6B2FF
            new(Color.FromRgb(255, 255, 255), 0.84), // #FFFFFF
            new(Color.FromRgb(244, 247, 255), 1.00)
        }, new Point(0, 0), new Point(1, 1))
        {
            RelativeTransform = _auraRotatePrimary
        };

        _pausedAuraBrush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromRgb(245, 158, 11), 0.00),
            new(Color.FromRgb(253, 224, 71), 0.45),
            new(Color.FromRgb(251, 146, 60), 0.78),
            new(Color.FromRgb(245, 158, 11), 1.00)
        }, new Point(0, 0), new Point(1, 1))
        {
            RelativeTransform = _auraRotatePaused
        };

        CursorBadgeBorder.BorderBrush = _geminiAuraBrush;
        DragonBadgeBorder.BorderBrush = _dragonAuraBrush;
        ApplyThemeVisuals();

        _highlightFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
        _highlightFadeTimer.Tick += (_, _) =>
        {
            _highlightFadeTimer.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
            fade.Completed += (_, _) => TargetHighlight.Visibility = Visibility.Collapsed;
            TargetHighlight.BeginAnimation(OpacityProperty, fade);
        };

        StartCursorIdleShimmer();
    }

    private LinearGradientBrush ActiveThemeBrush => _cursorTheme == "dragon" ? _dragonAuraBrush : _geminiAuraBrush;

    private void ApplyThemeVisuals()
    {
        bool isDragon = _cursorTheme == "dragon";
        GeminiCursorGroup.Visibility = isDragon ? Visibility.Collapsed : Visibility.Visible;
        DragonCursorGroup.Visibility = isDragon ? Visibility.Visible : Visibility.Collapsed;

        var activeBrush = ActiveThemeBrush;
        TargetHighlight.BorderBrush = activeBrush;
        TargetHighlight.Background = new SolidColorBrush(isDragon
            ? Color.FromArgb(34, 141, 222, 255)
            : Color.FromArgb(34, 139, 92, 246));
        TargetHighlightGlow.Color = isDragon
            ? Color.FromRgb(141, 222, 255)
            : Color.FromRgb(167, 139, 250);

        if (!_isPausedVisual)
        {
            AtmosphereGlowRect.Fill = activeBrush;
            PrimaryFlowBorder.BorderBrush = activeBrush;
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        double sec = _animClock.Elapsed.TotalSeconds;
        _auraRotatePrimary.Angle = (sec * 30.0) % 360.0;
        _auraRotatePaused.Angle = (sec * 24.0) % 360.0;
        AtmosphereGlowRect.Opacity = 0.54 + 0.08 * Math.Sin(sec * 1.4);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(exStyle));

        // Critical: exclude overlay from all screen captures so AI vision stays 100% clean!
        Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
    }

    private void StartCursorIdleShimmer()
    {
        var starPulse = new DoubleAnimation(0.86, 1.15, TimeSpan.FromSeconds(1.3))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        CursorStarScale.BeginAnimation(ScaleTransform.ScaleXProperty, starPulse);
        CursorStarScale.BeginAnimation(ScaleTransform.ScaleYProperty, starPulse);
        DragonStarScale.BeginAnimation(ScaleTransform.ScaleXProperty, starPulse);
        DragonStarScale.BeginAnimation(ScaleTransform.ScaleYProperty, starPulse);

        var starSpin = new DoubleAnimation(0, 90, TimeSpan.FromSeconds(5.5))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        CursorStarRot.BeginAnimation(RotateTransform.AngleProperty, starSpin);
        DragonStarRot.BeginAnimation(RotateTransform.AngleProperty, starSpin);

        var spark1 = new DoubleAnimation(0.4, 0.95, TimeSpan.FromSeconds(1.2))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        var spark2 = new DoubleAnimation(0.95, 0.35, TimeSpan.FromSeconds(1.5))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        SparkMagenta.BeginAnimation(OpacityProperty, spark1);
        SparkGold.BeginAnimation(OpacityProperty, spark2);
        DragonSpark.BeginAnimation(OpacityProperty, spark1);
    }

    public void SetMonitor(RectBox bounds, double dpiScale)
    {
        _monitorBounds = bounds;
        _dpiScale = dpiScale > 0.1 ? dpiScale : 1.0;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32.SetWindowPos(
                hwnd,
                Win32.HWND_TOPMOST,
                bounds.X, bounds.Y,
                bounds.Width, bounds.Height,
                Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
        }
        else
        {
            Left = bounds.X / _dpiScale;
            Top = bounds.Y / _dpiScale;
            Width = bounds.Width / _dpiScale;
            Height = bounds.Height / _dpiScale;
        }
    }

    public void SetAgentIdentity(string name, string? explicitTheme = null)
    {
        string displayName = string.IsNullOrWhiteSpace(name) ? "Gemini" : name.Trim();
        string resolvedTheme = CursorThemeResolver.Resolve(displayName, explicitTheme);
        CursorAgentLabel.Text = displayName;
        DragonAgentLabel.Text = displayName;
        if (!string.Equals(_cursorTheme, resolvedTheme, StringComparison.OrdinalIgnoreCase))
        {
            _cursorTheme = resolvedTheme;
            ApplyThemeVisuals();
        }
    }

    public void SetAgentName(string name) => SetAgentIdentity(name, null);

    public void SetPausedVisual(bool paused)
    {
        _isPausedVisual = paused;
        if (paused)
        {
            AtmosphereGlowRect.Fill = _pausedAuraBrush;
            PrimaryFlowBorder.BorderBrush = _pausedAuraBrush;
        }
        else
        {
            AtmosphereGlowRect.Fill = ActiveThemeBrush;
            PrimaryFlowBorder.BorderBrush = ActiveThemeBrush;
        }
    }

    public void MoveVirtualCursor(int screenX, int screenY, RectBox? highlightRect = null)
    {
        var mon = DpiHelper.GetMonitorForPoint(screenX, screenY);
        if (mon.Bounds != _monitorBounds)
        {
            SetMonitor(mon.Bounds, mon.DpiScale);
        }

        double dpi = GetEffectiveDpiScale();
        double targetX = (screenX - _monitorBounds.X) / dpi;
        double targetY = (screenY - _monitorBounds.Y) / dpi;

        VirtualCursor.Visibility = Visibility.Visible;

        if (!_hasCursorPos)
        {
            Canvas.SetLeft(VirtualCursor, targetX);
            Canvas.SetTop(VirtualCursor, targetY);
            _hasCursorPos = true;
        }
        else
        {
            double dist = double.Hypot(targetX - _lastCursorDipX, targetY - _lastCursorDipY);
            if (dist > 48)
            {
                SpawnStardustTrail(_lastCursorDipX, _lastCursorDipY, targetX, targetY);
            }

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(Math.Clamp(150 + dist * 0.14, 170, 300));
            var animX = new DoubleAnimation(_lastCursorDipX, targetX, dur) { EasingFunction = ease };
            var animY = new DoubleAnimation(_lastCursorDipY, targetY, dur) { EasingFunction = ease };
            VirtualCursor.BeginAnimation(Canvas.LeftProperty, animX);
            VirtualCursor.BeginAnimation(Canvas.TopProperty, animY);
        }

        _lastCursorDipX = targetX;
        _lastCursorDipY = targetY;

        if (highlightRect.HasValue && !highlightRect.Value.IsEmpty)
        {
            ShowHighlight(highlightRect.Value);
        }
    }

    public void ShowHighlight(RectBox screenRect)
    {
        double dpi = GetEffectiveDpiScale();
        double x = (screenRect.X - _monitorBounds.X) / dpi;
        double y = (screenRect.Y - _monitorBounds.Y) / dpi;
        double w = Math.Max(8, screenRect.Width / dpi);
        double h = Math.Max(8, screenRect.Height / dpi);

        Canvas.SetLeft(TargetHighlight, x);
        Canvas.SetTop(TargetHighlight, y);
        TargetHighlight.Width = w;
        TargetHighlight.Height = h;
        TargetHighlight.BeginAnimation(OpacityProperty, null);
        TargetHighlight.Opacity = 1.0;
        TargetHighlight.Visibility = Visibility.Visible;

        _highlightFadeTimer.Stop();
        _highlightFadeTimer.Start();
    }

    public void PlayClickRipple(int screenX, int screenY, string button = "left")
    {
        MoveVirtualCursor(screenX, screenY);

        double dpi = GetEffectiveDpiScale();
        double cx = (screenX - _monitorBounds.X) / dpi;
        double cy = (screenY - _monitorBounds.Y) / dpi;

        bool isDragon = _cursorTheme == "dragon";
        Color primaryColor = button.ToLowerInvariant() switch
        {
            "right" => isDragon ? Color.FromRgb(198, 178, 255) : Color.FromRgb(236, 72, 153),
            "middle" => Color.FromRgb(52, 211, 153),
            _ => isDragon ? Color.FromRgb(141, 222, 255) : Color.FromRgb(96, 165, 250)
        };
        Color accentColor = isDragon
            ? Color.FromRgb(244, 247, 255)
            : (button.ToLowerInvariant() == "right" ? Color.FromRgb(168, 85, 247) : Color.FromRgb(244, 114, 182));

        SpawnSingleRipple(cx, cy, primaryColor, 0);
        SpawnStarBurst(cx, cy, primaryColor, accentColor);

        if (string.Equals(button, "double", StringComparison.OrdinalIgnoreCase))
        {
            SpawnSingleRipple(cx, cy, accentColor, 115);
        }
    }

    private void SpawnStardustTrail(double x0, double y0, double x1, double y1)
    {
        Color[] palette = _cursorTheme == "dragon"
            ? [
                Color.FromRgb(255, 255, 255), // #FFFFFF
                Color.FromRgb(244, 247, 255), // #F4F7FF
                Color.FromRgb(141, 222, 255), // #8DDEFF
                Color.FromRgb(198, 178, 255)  // #C6B2FF
              ]
            : [
                Color.FromRgb(96, 165, 250),
                Color.FromRgb(167, 139, 250),
                Color.FromRgb(244, 114, 182),
                Color.FromRgb(251, 191, 36)
              ];

        const int count = 4;
        for (int i = 1; i <= count; i++)
        {
            double t = (double)i / (count + 1);
            double px = x0 + (x1 - x0) * t + ((i % 2 == 0 ? 1 : -1) * 4);
            double py = y0 + (y1 - y0) * t + ((i % 2 == 0 ? -3 : 3));
            double size = 6 + (i % 2) * 2;

            var star = new Path
            {
                Data = StarGeometry,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                Fill = new SolidColorBrush(palette[i % palette.Length]),
                Opacity = 0,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(0.4, 0.4)
            };

            Canvas.SetLeft(star, px - size / 2);
            Canvas.SetTop(star, py - size / 2);
            RippleLayer.Children.Add(star);

            var delay = TimeSpan.FromMilliseconds(i * 30);
            var fade = new DoubleAnimationUsingKeyFrames { BeginTime = delay };
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80))));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420))));
            fade.Completed += (_, _) => RippleLayer.Children.Remove(star);

            var grow = new DoubleAnimation(0.4, 1.1, TimeSpan.FromMilliseconds(360)) { BeginTime = delay };
            var st = (ScaleTransform)star.RenderTransform;
            st.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            star.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void SpawnStarBurst(double cx, double cy, Color c1, Color c2)
    {
        Color c3 = _cursorTheme == "dragon" ? Color.FromRgb(255, 255, 255) : Color.FromRgb(251, 191, 36);
        Color c4 = _cursorTheme == "dragon" ? Color.FromRgb(198, 178, 255) : Color.FromRgb(167, 139, 250);

        (double dx, double dy, Color c)[] rays =
        [
            (-18, -15, c1),
            (20, -12, c3),
            (-15, 18, c2),
            (18, 16, c4)
        ];

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(360);

        foreach (var (dx, dy, col) in rays)
        {
            var spark = new Path
            {
                Data = StarGeometry,
                Width = 8.5,
                Height = 8.5,
                Stretch = Stretch.Uniform,
                Fill = new SolidColorBrush(col),
                Opacity = 0.9,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1.0, 1.0)
            };
            Canvas.SetLeft(spark, cx - 4.25);
            Canvas.SetTop(spark, cy - 4.25);
            RippleLayer.Children.Add(spark);

            var animX = new DoubleAnimation(cx - 4.25, cx - 4.25 + dx, dur) { EasingFunction = ease };
            var animY = new DoubleAnimation(cy - 4.25, cy - 4.25 + dy, dur) { EasingFunction = ease };
            var fade = new DoubleAnimation(0.9, 0.0, dur);
            var shrink = new DoubleAnimation(1.0, 0.25, dur);
            fade.Completed += (_, _) => RippleLayer.Children.Remove(spark);

            spark.BeginAnimation(Canvas.LeftProperty, animX);
            spark.BeginAnimation(Canvas.TopProperty, animY);
            spark.BeginAnimation(OpacityProperty, fade);
            var st = (ScaleTransform)spark.RenderTransform;
            st.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        }
    }

    private void SpawnSingleRipple(double cx, double cy, Color color, int delayMs)
    {
        var ellipse = new Ellipse
        {
            Width = 10,
            Height = 10,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 2.2,
            Fill = new SolidColorBrush(Color.FromArgb(35, color.R, color.G, color.B)),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
            Opacity = 0.9
        };

        Canvas.SetLeft(ellipse, cx - 5);
        Canvas.SetTop(ellipse, cy - 5);
        RippleLayer.Children.Add(ellipse);

        var dur = TimeSpan.FromMilliseconds(420);
        var begin = TimeSpan.FromMilliseconds(delayMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var scaleX = new DoubleAnimation(1.0, 5.2, dur) { BeginTime = begin, EasingFunction = ease };
        var scaleY = new DoubleAnimation(1.0, 5.2, dur) { BeginTime = begin, EasingFunction = ease };
        var fade = new DoubleAnimation(0.9, 0.0, dur) { BeginTime = begin };

        fade.Completed += (_, _) => RippleLayer.Children.Remove(ellipse);

        var st = (ScaleTransform)ellipse.RenderTransform;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        ellipse.BeginAnimation(OpacityProperty, fade);
    }

    private double GetEffectiveDpiScale()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            if (dpi.DpiScaleX > 0.1) return dpi.DpiScaleX;
        }
        catch { }
        return _dpiScale;
    }
}
