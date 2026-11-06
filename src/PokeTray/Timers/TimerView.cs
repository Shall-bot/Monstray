using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace PokeTray.Timers;

/// <summary>Small helpers for the pill-shaped buttons and segmented switches used by the Timer tab.</summary>
internal static class Pill
{
    public static readonly Brush Text = Frozen(0xFFF5_F5F7);
    public static readonly Brush Muted = Frozen(0xFFA1_A1AA);
    public static readonly Brush Blue = Frozen(0xFF0A_84FF);
    public static readonly Brush Green = Frozen(0xFF30_D158);
    public static readonly Brush Purple = Frozen(0xFFBF_5AF2);
    public static readonly Brush Cyan = Frozen(0xFF40_C8E0);

    public static SolidColorBrush Frozen(uint argb)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        b.Freeze();
        return b;
    }

    private static ControlTemplate Template(double radius)
    {
        var bd = new FrameworkElementFactory(typeof(Border)) { Name = "Bd" };
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetBinding(FrameworkElement.MarginProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.AppendChild(cp);
        var t = new ControlTemplate(typeof(Button)) { VisualTree = bd };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.82));
        t.Triggers.Add(hover);
        var press = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        press.Setters.Add(new Setter(UIElement.OpacityProperty, 0.65));
        t.Triggers.Add(press);
        return t;
    }

    public static Button Make(object content, double height, double radius, Thickness pad, double fontSize = 12)
    {
        return new Button
        {
            Content = content,
            Height = height,
            Padding = pad,
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            Foreground = Text,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Template = Template(radius),
            FocusVisualStyle = null
        };
    }

    /// <summary>Segment inside a <see cref="Bar"/>: on = lit.</summary>
    public static Button Segment(string text, double height = 24)
    {
        var b = Make(text, height, 7, new Thickness(11, 0, 11, 0), 12);
        b.Focusable = false; // keeps Space for the tray (start / pause)
        SetOn(b, false);
        return b;
    }

    public static void SetOn(Button b, bool on)
    {
        b.Background = on ? Frozen(0x24FF_FFFF) : Brushes.Transparent;
        b.Foreground = on ? Text : Muted;
    }

    public static Border Bar(IEnumerable<Button> segments)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var s in segments) row.Children.Add(s);
        return new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = Frozen(0x12FF_FFFF),
            BorderBrush = Frozen(0x14FF_FFFF),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Child = row,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static Button Chip(string text, bool on)
    {
        var b = Make(text, 26, 13, new Thickness(11, 0, 11, 0), 12);
        b.Margin = new Thickness(0, 0, 6, 0);
        b.Focusable = false;
        b.BorderBrush = on ? Frozen(0x990A_84FF) : Frozen(0x1AFF_FFFF);
        b.Background = on ? Frozen(0x380A_84FF) : Frozen(0x12FF_FFFF);
        b.Foreground = on ? Frozen(0xFFCF_E4FF) : Frozen(0xFFE5_E5EA);
        return b;
    }

    public static Button Round(string glyph)
    {
        var b = Make(glyph, 26, 13, new Thickness(0), 15);
        b.Width = 26;
        b.Focusable = false;
        b.Margin = new Thickness(0, 0, 6, 0);
        b.Background = Frozen(0x14FF_FFFF);
        return b;
    }
}

/// <summary>
/// Body of the tray's Timer tab: a progress ring with the time, presets and Start/Pause/Reset.
/// <see cref="ModeBar"/> (Pomodoro / Timer / Stopwatch) goes into the tray header.
/// </summary>
internal sealed class TimerView : Grid
{
    private const double RingSize = 148, RingThickness = 8;
    private static readonly double RingCircum = Math.PI * (RingSize - RingThickness) / RingThickness; // in stroke-thickness units

    private readonly TimerService _svc;

    private readonly Dictionary<TimerMode, Button> _modeButtons = new();
    private readonly Grid _ringPanel = new();
    private readonly Ellipse _ringFg;
    private readonly TextBlock _big, _sub, _statLeft;
    private readonly StackPanel _rounds = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly WrapPanel _chips = new();
    private readonly Button _toggleBtn, _resetBtn, _skipBtn;
    private readonly TextBlock _toggleText;
    private readonly System.Windows.Shapes.Path _toggleIcon;

    public FrameworkElement ModeBar { get; }

    public TimerView(TimerService svc)
    {
        _svc = svc;
        Margin = new Thickness(4, 2, 4, 0);

        // ---- mode switch (header) ----
        var modes = new (TimerMode Mode, string Label)[]
        {
            (TimerMode.Pomodoro, "Pomodoro"), (TimerMode.Countdown, "Timer"),
            (TimerMode.Stopwatch, "Stopwatch")
        };
        foreach (var (mode, label) in modes)
        {
            var b = Pill.Segment(label);
            var m = mode;
            b.Click += (_, _) => _svc.SetMode(m);
            _modeButtons[mode] = b;
        }
        ModeBar = Pill.Bar(_modeButtons.Values);

        // ---- ring + controls ----
        _ringPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _ringPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var ring = new Grid { Width = RingSize, Height = RingSize, VerticalAlignment = VerticalAlignment.Center };
        ring.Children.Add(new Ellipse { Stroke = Pill.Frozen(0x1AFF_FFFF), StrokeThickness = RingThickness });
        _ringFg = new Ellipse
        {
            StrokeThickness = RingThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeDashCap = PenLineCap.Round,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(-90)
        };
        ring.Children.Add(_ringFg);
        _big = new TextBlock { FontSize = 32, FontWeight = FontWeights.SemiBold, Foreground = Pill.Text, HorizontalAlignment = HorizontalAlignment.Center };
        _sub = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) };
        ring.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _big, _sub } });
        TextOptions.SetTextFormattingMode(_big, TextFormattingMode.Display);
        Grid.SetColumn(ring, 0);
        _ringPanel.Children.Add(ring);

        _statLeft = new TextBlock { FontSize = 12, Foreground = Pill.Muted, VerticalAlignment = VerticalAlignment.Center };
        var stat = new DockPanel { LastChildFill = false };
        stat.Children.Add(_statLeft);
        DockPanel.SetDock(_rounds, Dock.Right);
        stat.Children.Add(_rounds);

        _toggleIcon = new System.Windows.Shapes.Path { Fill = Brushes.White, Stretch = Stretch.Uniform, Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center };
        _toggleText = new TextBlock { Foreground = Brushes.White, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _toggleBtn = Pill.Make(new StackPanel { Orientation = Orientation.Horizontal, Children = { _toggleIcon, _toggleText } }, 34, 17, new Thickness(18, 0, 18, 0), 13);
        _toggleBtn.Background = Pill.Blue;
        _toggleBtn.MinWidth = 104;
        _toggleBtn.Margin = new Thickness(0, 0, 8, 0);
        _toggleBtn.Click += (_, _) => _svc.Toggle();
        _resetBtn = Pill.Make("Reset", 34, 17, new Thickness(14, 0, 14, 0), 13);
        _resetBtn.Background = Pill.Frozen(0x14FF_FFFF);
        _resetBtn.BorderBrush = Pill.Frozen(0x1AFF_FFFF);
        _resetBtn.Margin = new Thickness(0, 0, 8, 0);
        _resetBtn.Click += (_, _) => _svc.Reset();
        _skipBtn = Pill.Make("Skip", 34, 17, new Thickness(14, 0, 14, 0), 13);
        _skipBtn.Background = Pill.Frozen(0x14FF_FFFF);
        _skipBtn.BorderBrush = Pill.Frozen(0x1AFF_FFFF);
        _skipBtn.Click += (_, _) => _svc.Skip();
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Children = { _toggleBtn, _resetBtn, _skipBtn } };

        var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) };
        stat.Margin = new Thickness(0, 0, 0, 10);
        _chips.Margin = new Thickness(0, 0, 0, 8);
        side.Children.Add(stat);
        side.Children.Add(_chips);
        side.Children.Add(controls);
        Grid.SetColumn(side, 1);
        _ringPanel.Children.Add(side);

        Children.Add(_ringPanel);

        _svc.Changed += Refresh;
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) Refresh(); };
        Unloaded += (_, _) => _svc.Changed -= Refresh;
        Refresh();
    }

    private static Brush PhaseBrush(TimerService s) => s.Mode switch
    {
        TimerMode.Pomodoro => s.Phase switch { PomoPhase.Focus => Pill.Blue, PomoPhase.ShortBreak => Pill.Green, _ => Pill.Purple },
        TimerMode.Stopwatch => Pill.Cyan,
        _ => Pill.Blue
    };

    public void Refresh()
    {
        var s = _svc;
        foreach (var (mode, btn) in _modeButtons) Pill.SetOn(btn, mode == s.Mode);

        Brush color = PhaseBrush(s);
        double frac = Math.Clamp(s.Fraction, 0, 1);
        _ringFg.Stroke = color;
        // The dash is measured in stroke thicknesses; a round cap adds half a thickness at each end.
        double dash = Math.Max(0.001, frac * RingCircum - 1);
        _ringFg.StrokeDashArray = new DoubleCollection { dash, RingCircum * 2 };
        _ringFg.Visibility = frac <= 0.001 ? Visibility.Collapsed : Visibility.Visible;

        _big.Text = s.Mode == TimerMode.Stopwatch ? TimerService.FormatTime(Math.Floor(s.DisplaySeconds)) : TimerService.FormatTime(s.DisplaySeconds);
        _sub.Foreground = color;

        bool pomo = s.Mode == TimerMode.Pomodoro;
        _skipBtn.Visibility = pomo ? Visibility.Visible : Visibility.Collapsed;
        _rounds.Visibility = pomo ? Visibility.Visible : Visibility.Collapsed;

        switch (s.Mode)
        {
            case TimerMode.Pomodoro:
                _sub.Text = (s.Phase switch { PomoPhase.Focus => "FOCUS", PomoPhase.ShortBreak => "SHORT BREAK", _ => "LONG BREAK" });
                _statLeft.Text = s.Phase == PomoPhase.Focus
                    ? $"Round {s.Round} of {TimerService.RoundsPerSet}"
                    : $"Next: focus {(s.Phase == PomoPhase.LongBreak ? 1 : s.Round + 1)} of {TimerService.RoundsPerSet}";
                _rounds.Children.Clear();
                for (int n = 1; n <= TimerService.RoundsPerSet; n++)
                {
                    _rounds.Children.Add(new Border
                    {
                        Width = 18, Height = 5, CornerRadius = new CornerRadius(3), Margin = new Thickness(5, 0, 0, 0),
                        Background = n < s.Round ? Pill.Blue : (n == s.Round ? Pill.Frozen(0x8C0A_84FF) : Pill.Frozen(0x24FF_FFFF))
                    });
                }
                SetChips(new[] { 15, 25, 50 }, s.FocusMinutes, m => _svc.SetFocusMinutes(m), plusMinus: false);
                break;
            case TimerMode.Countdown:
                _sub.Text = s.CountdownRemaining <= 0 ? "DONE" : "COUNTDOWN";
                _statLeft.Text = $"Set {s.CountdownMinutes} min";
                SetChips(new[] { 1, 5, 10, 30 }, s.CountdownMinutes, m => _svc.SetCountdownMinutes(m), plusMinus: true);
                break;
            default:
                _sub.Text = "STOPWATCH";
                _statLeft.Text = s.IsRunning ? "Running" : (s.StopwatchSeconds > 0 ? "Paused" : "Ready");
                _chips.Children.Clear();
                break;
        }

        _toggleText.Text = s.IsRunning ? "Pause" : (s.Mode == TimerMode.Stopwatch && s.StopwatchSeconds > 0 ? "Resume" : "Start");
        _toggleIcon.Data = Geometry.Parse(s.IsRunning ? "M 0,0 L 3.6,0 L 3.6,12 L 0,12 Z M 7.4,0 L 11,0 L 11,12 L 7.4,12 Z" : "M 0,0 L 11,6 L 0,12 Z");
        _toggleBtn.Background = s.Mode == TimerMode.Pomodoro && s.Phase != PomoPhase.Focus ? Pill.Green : (s.Mode == TimerMode.Stopwatch ? Pill.Cyan : Pill.Blue);
    }

    private void SetChips(int[] presets, int current, Action<int> pick, bool plusMinus)
    {
        _chips.Children.Clear();
        foreach (int p in presets)
        {
            int minutes = p;
            var chip = Pill.Chip($"{minutes} min", minutes == current);
            chip.Click += (_, _) => pick(minutes);
            _chips.Children.Add(chip);
        }
        if (!plusMinus) return;
        var minus = Pill.Round("−");
        minus.Click += (_, _) => _svc.SetCountdownMinutes(_svc.CountdownMinutes - 1);
        var plus = Pill.Round("+");
        plus.Click += (_, _) => _svc.SetCountdownMinutes(_svc.CountdownMinutes + 1);
        System.Windows.Automation.AutomationProperties.SetName(minus, "One minute less");
        System.Windows.Automation.AutomationProperties.SetName(plus, "One minute more");
        _chips.Children.Add(minus);
        _chips.Children.Add(plus);
    }

    /// <summary>Space in the tray starts or pauses.</summary>
    public void ToggleFromKeyboard()
    {
        _svc.Toggle();
    }
}
