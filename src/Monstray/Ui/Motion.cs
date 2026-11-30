using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Monstray.Ui;

/// <summary>
/// One switch for every animation in Monstray. "Low animation" (Gengar's right-click menu) or Windows'
/// "Animation effects" turned off: genies become a short pop (scale + fade, ~10 frames), and Gengar is
/// redrawn 10 instead of 20 times a second (same speed, half the drawing) — for slow PCs, battery, or
/// people who simply prefer it calmer.
/// </summary>
public static class Motion
{
    /// <summary>User choice, saved in user_settings.json ("lowAnimation").</summary>
    public static bool Low { get; set; }

    /// <summary>True when animations should be replaced by the quick pop.</summary>
    public static bool Reduced => Low || !SystemParameters.ClientAreaAnimation;

    public const double PopInMs = 170, PopOutMs = 120;

    /// <summary>
    /// Quick, smooth entrance: grows from 94 % and drifts a few pixels away from <paramref name="origin"/>
    /// (relative 0..1 point the element seems to come from, e.g. towards the pet), fading in with an ease-out.
    /// </summary>
    public static void PopIn(UIElement element, Point origin, Vector drift, Action? done = null)
    {
        var (scale, move) = Transforms(element, origin);
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(PopInMs);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, dur) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, dur) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(drift.X, 0, dur) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(drift.Y, 0, dur) { EasingFunction = ease });
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(PopInMs * 0.7)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (done != null) fade.Completed += (_, _) => done();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>Quick exit, the reverse of <see cref="PopIn"/>: shrinks towards the origin and fades out (ease-in).</summary>
    public static void PopOut(UIElement element, Point origin, Vector drift, Action? done = null)
    {
        var (scale, move) = Transforms(element, origin);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(PopOutMs);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, dur) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, dur) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(drift.X, dur) { EasingFunction = ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(drift.Y, dur) { EasingFunction = ease });
        var fade = new DoubleAnimation(0, dur) { EasingFunction = ease };
        if (done != null) fade.Completed += (_, _) => done();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private static (ScaleTransform Scale, TranslateTransform Move) Transforms(UIElement element, Point origin)
    {
        // Reuse our own pair when present so repeated pops don't stack transforms
        if (element.RenderTransform is TransformGroup g && g.Children.Count == 2 &&
            g.Children[0] is ScaleTransform s && g.Children[1] is TranslateTransform t)
        {
            element.RenderTransformOrigin = origin;
            return (s, t);
        }
        var scale = new ScaleTransform(1, 1);
        var move = new TranslateTransform();
        element.RenderTransform = new TransformGroup { Children = { scale, move } };
        element.RenderTransformOrigin = origin;
        return (scale, move);
    }
}
