using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Monstray.Interop;
using Monstray.Timers;

namespace Monstray.Ui;

/// <summary>
/// Quick-Catch feedback when Gengar is hidden: a ring ripples out from the mouse pointer while a dot is "pulled
/// in", then a small glass chip ("+3 caught" / "+3 cut") rises next to the pointer, holds, and floats away.
/// Same glass tokens as the tray and the timer pill; blue for copies, purple for cut. Click-through, never takes
/// focus, closes itself (~1.6 s). Low animation: just the chip, fading in and out.
/// </summary>
internal sealed class CatchBurstWindow : Window
{
    private const double W = 240, H = 150;          // window around the pointer (DIP)
    private const double Cx = W / 2, Cy = H / 2 + 20; // pointer position inside the window

    public static void ShowAt(Point pointerDip, int count, bool isCut)
    {
        try { new CatchBurstWindow(pointerDip, count, isCut).Show(); } catch { }
    }

    private CatchBurstWindow(Point p, int count, bool isCut)
    {
        Title = "Monstray Catch";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Width = W;
        Height = H;
        Left = p.X - Cx;
        Top = p.Y - Cy;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        Brush accent = isCut ? Pill.Purple : Pill.Blue;
        var canvas = new Canvas { Width = W, Height = H };

        bool reduced = Motion.Reduced;

        // ---- Ripple ring + absorbed dot at the pointer ---------------------------------------
        var ring = new Ellipse { Width = 60, Height = 60, Stroke = accent, StrokeThickness = 2, Opacity = 0 };
        var dot = new Ellipse { Width = 16, Height = 16, Fill = accent, Opacity = 0 };
        if (!reduced)
        {
            Canvas.SetLeft(ring, Cx - 30); Canvas.SetTop(ring, Cy - 30);
            Canvas.SetLeft(dot, Cx - 8); Canvas.SetTop(dot, Cy - 8);
            canvas.Children.Add(ring);
            canvas.Children.Add(dot);
        }

        // ---- Glass chip: tray glyph + "+N" + verb ---------------------------------------------
        var glyph = new TextBlock
        {
            Text = MenuTheme.GlyphTray,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center
        };
        var num = new TextBlock
        {
            Text = "+" + count,
            Foreground = Pill.Text,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var verb = new TextBlock
        {
            Text = isCut ? "cut to tray" : "caught",
            Foreground = Pill.Muted,
            FontSize = 12,
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var chip = new Border
        {
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Background = Pill.Frozen(0xE622_2227),
            BorderBrush = Pill.Frozen(0x2EFF_FFFF),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 0, 13, 0),
            Opacity = 0,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { glyph, num, verb } }
        };
        canvas.Children.Add(chip);
        Content = canvas;

        // Chip sits above-right of the pointer (the dragged files stay visible under it)
        chip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double chipW = chip.DesiredSize.Width;
        Canvas.SetLeft(chip, Math.Min(W - chipW - 2, Cx + 10));
        Canvas.SetTop(chip, Cy - 50);

        SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(h, -20).ToInt64();
            NativeMethods.SetWindowLongPtr(h, -20, new IntPtr(ex | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW));
        };

        Loaded += (_, _) =>
        {
            KeepOnScreen(chipW);
            if (reduced) RunReduced(chip); else RunFull(ring, dot, chip);
        };
    }

    /// <summary>Near a screen edge, move the window so the chip stays fully visible.</summary>
    private void KeepOnScreen(double chipW)
    {
        Rect work = SystemParameters.WorkArea;
        double chipRight = Left + Math.Min(W - chipW - 2, Cx + 10) + chipW;
        if (chipRight > work.Right - 4) Left -= chipRight - (work.Right - 4);
        double chipTop = Top + Cy - 50;
        if (chipTop < work.Top + 4) Top += work.Top + 4 - chipTop;
    }

    private static DoubleAnimation Anim(double? from, double to, double ms, double beginMs, IEasingFunction? ease) =>
        new(to, TimeSpan.FromMilliseconds(ms))
        {
            From = from,
            BeginTime = TimeSpan.FromMilliseconds(beginMs),
            EasingFunction = ease
        };

    private void RunFull(Ellipse ring, Ellipse dot, Border chip)
    {
        var outQuint = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var outCubic = new CubicEase { EasingMode = EasingMode.EaseOut };
        var inCubic = new CubicEase { EasingMode = EasingMode.EaseIn };

        // Ring: 0.15 → 1 scale while fading out
        var ringScale = new ScaleTransform(0.15, 0.15);
        ring.RenderTransformOrigin = new Point(0.5, 0.5);
        ring.RenderTransform = ringScale;
        ringScale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(0.15, 1, 460, 0, outCubic));
        ringScale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(0.15, 1, 460, 0, outCubic));
        ring.BeginAnimation(OpacityProperty, Anim(0.95, 0, 460, 0, outCubic));

        // Dot: appears and is pulled into the pointer (files going in)
        var dotScale = new ScaleTransform(1, 1);
        dot.RenderTransformOrigin = new Point(0.5, 0.5);
        dot.RenderTransform = dotScale;
        dotScale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(1.1, 0, 260, 0, inCubic));
        dotScale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(1.1, 0, 260, 0, inCubic));
        dot.BeginAnimation(OpacityProperty, Anim(0.9, 0.3, 260, 0, inCubic));

        // Chip: rises out of the pointer with a soft overshoot, holds, then floats up and fades
        var chipScale = new ScaleTransform(0.7, 0.7);
        var chipMove = new TranslateTransform(0, 10);
        chip.RenderTransformOrigin = new Point(0, 1);
        chip.RenderTransform = new TransformGroup { Children = { chipScale, chipMove } };
        var back = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        chipScale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(0.7, 1, 320, 90, back));
        chipScale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(0.7, 1, 320, 90, back));

        var moveIn = Anim(10, 0, 320, 90, outQuint);
        moveIn.Completed += (_, _) => chipMove.BeginAnimation(TranslateTransform.YProperty, Anim(0, -10, 280, 900, inCubic));
        chipMove.BeginAnimation(TranslateTransform.YProperty, moveIn);

        var fadeIn = Anim(0, 1, 200, 90, outCubic);
        fadeIn.Completed += (_, _) =>
        {
            var fadeOut = Anim(1, 0, 280, 900, inCubic);
            fadeOut.Completed += (_, _) => Close();
            chip.BeginAnimation(OpacityProperty, fadeOut);
        };
        chip.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void RunReduced(Border chip)
    {
        var fadeIn = Anim(0, 1, 120, 0, null);
        fadeIn.Completed += (_, _) =>
        {
            var fadeOut = Anim(1, 0, 120, 1000, null);
            fadeOut.Completed += (_, _) => Close();
            chip.BeginAnimation(OpacityProperty, fadeOut);
        };
        chip.BeginAnimation(OpacityProperty, fadeIn);
    }
}
