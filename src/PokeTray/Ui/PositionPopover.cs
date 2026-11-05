using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace PokeTray.Ui;

/// <summary>
/// Small glass popover next to the pet for adjusting its height above the taskbar.
/// Replaces the old Y-axis accordion inside the right-click menu.
/// Slider value = height in px (positive = higher), i.e. the negated Y offset.
/// </summary>
internal sealed class PositionPopover : Window
{
    private const double PanelW = 248;
    private const double Pad = 14; // transparent margin for the shadow

    private readonly Func<double> _getOffset;
    private readonly Action<double> _setOffset;
    private readonly TextBox _box;
    private const int MinHeightPx = -80, MaxHeightPx = 150;
    private bool _closing;

    public PositionPopover(Rect petRect, Func<double> getOffset, Action<double> setOffset, Action resetToTaskbar)
    {
        _getOffset = getOffset;
        _setOffset = setOffset;
        Resources.MergedDictionaries.Add(MenuTheme.Resources);

        Title = "Pet position";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = (FontFamily)MenuTheme.Resources["PtUiFont"];
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        var muted = new SolidColorBrush(Color.FromRgb(161, 161, 170));
        var titleRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 10) };
        titleRow.Children.Add(new TextBlock
        {
            Text = "Pet height",
            Foreground = new SolidColorBrush(Color.FromRgb(245, 245, 247)),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold
        });
        var unit = new TextBlock { Text = "px above the taskbar", Foreground = muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(unit, Dock.Right);
        titleRow.Children.Add(unit);

        // [ down ] [ value ] [ up ]  - arrows nudge by 1 (Shift: 10, hold to repeat), the box takes any number
        _box = new TextBox
        {
            Text = "0",
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(245, 245, 247)),
            CaretBrush = Brushes.White,
            SelectionBrush = new SolidColorBrush(Color.FromRgb(10, 132, 255)),
            Background = new SolidColorBrush(Color.FromArgb(0x1A, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Height = 34,
            Margin = new Thickness(6, 0, 6, 0),
            MaxLength = 5,
            Template = BuildBoxTemplate()
        };
        System.Windows.Automation.AutomationProperties.SetName(_box, "Pet height above the taskbar, in pixels");
        _box.GotKeyboardFocus += (_, _) => _box.SelectAll();
        _box.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!_box.IsKeyboardFocusWithin) { _box.Focus(); e.Handled = true; }
        };
        _box.PreviewKeyDown += (_, e) =>
        {
            int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
            switch (e.Key)
            {
                case Key.Up: Nudge(step); e.Handled = true; break;
                case Key.Down: Nudge(-step); e.Handled = true; break;
                case Key.Enter: Commit(); _box.SelectAll(); e.Handled = true; break;
            }
        };
        _box.LostKeyboardFocus += (_, _) => Commit();
        _box.PreviewMouseWheel += (_, e) =>
        {
            if (!_box.IsKeyboardFocusWithin) return;
            Nudge(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
        };

        var down = CreateArrow(false, -1);
        var up = CreateArrow(true, 1);
        var stepper = new Grid();
        stepper.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stepper.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stepper.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(down, 0);
        Grid.SetColumn(_box, 1);
        Grid.SetColumn(up, 2);
        stepper.Children.Add(down);
        stepper.Children.Add(_box);
        stepper.Children.Add(up);

        var hint = new TextBlock
        {
            Text = "Arrows or \u2191\u2193 keys. Hold Shift for \u00b110.",
            Foreground = muted,
            FontSize = 11,
            Margin = new Thickness(0, 8, 0, 12)
        };

        var resetBtn = new Button { Content = "Back to the taskbar", Style = (Style)MenuTheme.Resources["PtGhostButton"] };
        resetBtn.Click += (_, _) =>
        {
            resetToTaskbar();
            Sync();
        };

        var panel = new Border
        {
            Width = PanelW,
            Style = (Style)MenuTheme.Resources["PtPopoverPanel"],
            Child = new StackPanel { Children = { titleRow, stepper, hint, resetBtn } }
        };
        var shadow = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromRgb(18, 18, 20)),
            Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Direction = 270, Opacity = 0.5, Color = Colors.Black }
        };
        var root = new Grid { Margin = new Thickness(Pad), RenderTransformOrigin = new Point(0.5, 1) };
        root.Children.Add(shadow);
        root.Children.Add(panel);
        Content = root;

        Sync();

        // Place beside the pet (right side, or left if there is no room), bottoms aligned.
        var work = SystemParameters.WorkArea;
        double estH = 150;
        double left = petRect.Right + 4 - Pad;
        if (left + PanelW + Pad * 2 > work.Right) left = petRect.Left - PanelW - Pad - 4;
        Left = Math.Max(work.Left, left);
        Top = Math.Max(work.Top, petRect.Bottom - estH - Pad);

        Loaded += (_, _) =>
        {
            Top = Math.Max(work.Top, Math.Min(Top, work.Bottom - ActualHeight));
            var scale = new ScaleTransform(0.92, 0.92);
            root.RenderTransform = scale;
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            _box.Focus();
        };
        Deactivated += (_, _) => AnimateClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                AnimateClose();
                e.Handled = true;
            }
        };
    }

    public void AnimateClose()
    {
        if (_closing) return;
        _closing = true;
        if (Content is not UIElement root)
        {
            Close();
            return;
        }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(120));
        fade.Completed += (_, _) => { try { Close(); } catch { } };
        root.BeginAnimation(OpacityProperty, fade);
    }

    private void Sync() => _box.Text = Current().ToString();

    private int Current() => (int)Math.Clamp(Math.Round(-_getOffset()), MinHeightPx, MaxHeightPx);

    private void Apply(int height)
    {
        height = Math.Clamp(height, MinHeightPx, MaxHeightPx);
        _setOffset(-height);
        _box.Text = height.ToString();
    }

    private void Nudge(int delta)
    {
        if (!int.TryParse(_box.Text.Trim(), out int shown)) shown = Current();
        Apply(shown + delta);
        _box.SelectAll();
    }

    /// <summary>Typed value: accepts "12", "+12", "-5"; anything else snaps back to the current height.</summary>
    private void Commit()
    {
        if (int.TryParse(_box.Text.Trim(), out int typed)) Apply(typed);
        else Sync();
    }

    private Button CreateArrow(bool up, int delta)
    {
        var glyph = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(up ? "M 1,6 L 6,1 L 11,6" : "M 1,1 L 6,6 L 11,1"),
            Stroke = new SolidColorBrush(Color.FromRgb(245, 245, 247)),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var btn = new Button
        {
            Content = glyph,
            Width = 40,
            Height = 34,
            Cursor = Cursors.Hand,
            Style = (Style)MenuTheme.Resources["PtGhostButton"]
        };
        System.Windows.Automation.AutomationProperties.SetName(btn, up ? "Higher" : "Lower");

        // Hold to repeat: a short pause, then steady steps
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        bool firstTick = true;
        int Step() => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 * delta : delta;
        timer.Tick += (_, _) =>
        {
            if (firstTick) { firstTick = false; timer.Interval = TimeSpan.FromMilliseconds(45); }
            Nudge(Step());
        };
        btn.PreviewMouseLeftButtonDown += (_, _) =>
        {
            firstTick = true;
            timer.Interval = TimeSpan.FromMilliseconds(380);
            Commit();
            Nudge(Step());
            timer.Start();
        };
        btn.PreviewMouseLeftButtonUp += (_, _) => timer.Stop();
        btn.MouseLeave += (_, _) => timer.Stop();
        btn.LostMouseCapture += (_, _) => timer.Stop();
        // keyboard activation (Space/Enter on a focused arrow)
        btn.Click += (_, _) =>
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed && !btn.IsMouseOver) Nudge(Step());
        };
        return btn;
    }

    private static ControlTemplate BuildBoxTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.Name = "Bd";
        var host = new FrameworkElementFactory(typeof(ScrollViewer));
        host.Name = "PART_ContentHost";
        host.SetValue(Control.PaddingProperty, new Thickness(4, 0, 4, 0));
        host.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(host);
        var tpl = new ControlTemplate(typeof(TextBox)) { VisualTree = border };
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(10, 132, 255)), "Bd"));
        tpl.Triggers.Add(focus);
        return tpl;
    }
}
