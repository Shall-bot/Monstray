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
    private readonly Slider _slider;
    private readonly TextBlock _valueText;
    private bool _syncing;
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

        _valueText = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(161, 161, 170)), FontSize = 12 };
        var titleRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
        titleRow.Children.Add(new TextBlock
        {
            Text = "Pet height",
            Foreground = new SolidColorBrush(Color.FromRgb(245, 245, 247)),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold
        });
        DockPanel.SetDock(_valueText, Dock.Right);
        titleRow.Children.Add(_valueText);

        _slider = new Slider
        {
            Style = (Style)MenuTheme.Resources["PtSlider"],
            Minimum = -80,
            Maximum = 150,
            SmallChange = 1,
            LargeChange = 10,
            IsSnapToTickEnabled = true,
            TickFrequency = 1,
            Value = Math.Clamp(-getOffset(), -80, 150)
        };
        System.Windows.Automation.AutomationProperties.SetName(_slider, "Pet height above the taskbar");
        _slider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            _setOffset(-Math.Round(e.NewValue));
            UpdateValueText();
        };

        var muted = new SolidColorBrush(Color.FromRgb(161, 161, 170));
        var scaleRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 4, 0, 12) };
        scaleRow.Children.Add(new TextBlock { Text = "Taskbar", Foreground = muted, FontSize = 11 });
        var topLabel = new TextBlock { Text = "Top of screen", Foreground = muted, FontSize = 11 };
        DockPanel.SetDock(topLabel, Dock.Right);
        scaleRow.Children.Add(topLabel);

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
            Child = new StackPanel { Children = { titleRow, _slider, scaleRow, resetBtn } }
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

        UpdateValueText();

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
            _slider.Focus();
        };
        Deactivated += (_, _) => AnimateClose();
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.Enter)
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

    private void Sync()
    {
        _syncing = true;
        try { _slider.Value = Math.Clamp(-_getOffset(), -80, 150); }
        finally { _syncing = false; }
        UpdateValueText();
    }

    private void UpdateValueText()
    {
        double h = -_getOffset();
        _valueText.Text = $"{(h > 0 ? "+" : "")}{h:0} px";
    }
}
