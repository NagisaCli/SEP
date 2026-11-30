using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SEP.App.Behaviors;

/// <summary>
/// A bar's fill grows from its left end when it first shows, so a chart builds itself instead of popping in.
/// Usage: <c>beh:BarGrow.IsEnabled="True"</c> on the fill element (not the track). Uses the element's own
/// RenderTransform, which must otherwise be unset; skipped with Windows' animation effects off.
/// </summary>
public static class BarGrow
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(BarGrow), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fill) return;
        fill.Loaded -= OnLoaded;
        if ((bool)e.NewValue) fill.Loaded += OnLoaded;
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var fill = (FrameworkElement)sender;
        fill.Loaded -= OnLoaded;
        if (Motion.IsReduced) return;

        var scale = new ScaleTransform(0, 1);
        fill.RenderTransformOrigin = new Point(0, 0.5);
        fill.RenderTransform = scale;
        var grow = new DoubleAnimation(0, 1, Motion.Ms(900)) { EasingFunction = Motion.CountEase };
        grow.Completed += (_, _) => { if (ReferenceEquals(fill.RenderTransform, scale)) fill.RenderTransform = Transform.Identity; };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
    }
}
