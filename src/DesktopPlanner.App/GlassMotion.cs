using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopPlanner.App;

internal static class GlassMotion
{
    internal const int Open = 200, Close = 130, State = 180, Progress = 160, Menu = 160;
    private static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
    private static readonly CubicEase EaseOut = new() { EasingMode = EasingMode.EaseOut };

    private static DoubleAnimation Animate(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop };

    internal static void Enter(FrameworkElement element, int milliseconds, bool scale = false)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (!Enabled) return;
        element.BeginAnimation(UIElement.OpacityProperty, Animate(.18, element.Opacity, milliseconds));
        if (!scale) return;
        var transform = new ScaleTransform();
        element.RenderTransformOrigin = new Point(.5, .5);
        element.RenderTransform = transform;
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, Animate(.97, 1, milliseconds));
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, Animate(.97, 1, milliseconds));
    }

    internal static void SetProgress(RangeBase bar, double value, bool animate = true)
    {
        var from = bar.Value;
        bar.BeginAnimation(RangeBase.ValueProperty, null);
        bar.Value = value;
        if (animate && Enabled && from != value)
            bar.BeginAnimation(RangeBase.ValueProperty, Animate(from, value, Progress));
    }

    internal static void Exit(FrameworkElement element, Action completed)
    {
        if (!Enabled) { completed(); return; }
        var animation = Animate(element.Opacity, 0, Close);
        animation.Completed += (_, _) => completed();
        element.BeginAnimation(UIElement.OpacityProperty, animation);
    }
}
