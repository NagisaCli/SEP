using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SEP.App.Behaviors;

namespace SEP.App.Controls;

/// <summary>
/// A status dot that can breathe: while <see cref="IsPulsing"/> is true and the dot is on screen, two soft rings
/// ripple out of it (a "live" signal). It lays out as a plain dot of <see cref="DotSize"/>; the rings draw past its
/// bounds, so switching the pulse on or off never moves anything. It stops whenever it is hidden or unloaded, and never
/// pulses with Windows' animation effects off. It draws in OnRender: no effect, ClearType stays on around it.
/// </summary>
public class PulseDot : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(PulseDot), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DotSizeProperty = DependencyProperty.Register(
        nameof(DotSize), typeof(double), typeof(PulseDot),
        new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPulsingProperty = DependencyProperty.Register(
        nameof(IsPulsing), typeof(bool), typeof(PulseDot), new PropertyMetadata(false, (d, _) => ((PulseDot)d).UpdatePulse()));

    private static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        "Phase", typeof(double), typeof(PulseDot), new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private bool _running;

    public PulseDot()
    {
        VerticalAlignment = VerticalAlignment.Center;
        SnapsToDevicePixels = true;
        IsVisibleChanged += (_, _) => UpdatePulse();
        Loaded += (_, _) => UpdatePulse();
        Unloaded += (_, _) => Stop();
    }

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public double DotSize { get => (double)GetValue(DotSizeProperty); set => SetValue(DotSizeProperty, value); }
    public bool IsPulsing { get => (bool)GetValue(IsPulsingProperty); set => SetValue(IsPulsingProperty, value); }

    private void UpdatePulse()
    {
        bool run = IsPulsing && IsVisible && IsLoaded && !Motion.IsReduced;
        if (run == _running) return;
        if (!run)
        {
            Stop();
            return;
        }
        _running = true;
        var loop = new DoubleAnimation(0, 1, Motion.Ms(1800)) { RepeatBehavior = RepeatBehavior.Forever };
        loop.Freeze();
        BeginAnimation(PhaseProperty, loop);
    }

    private void Stop()
    {
        _running = false;
        BeginAnimation(PhaseProperty, null);
        SetValue(PhaseProperty, -1.0);
    }

    protected override Size MeasureOverride(Size availableSize) => new(DotSize, DotSize);

    protected override void OnRender(DrawingContext dc)
    {
        var fill = Fill;
        if (fill == null) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        double r = DotSize / 2;

        double phase = (double)GetValue(PhaseProperty);
        if (phase >= 0)
        {
            // two rings half a cycle apart; each grows to 2.6 × and fades out on an ease-out curve
            foreach (double offset in new[] { 0.0, 0.5 })
            {
                double t = (phase + offset) % 1;
                double grow = 1 - Math.Pow(1 - t, 3);
                double ring = r * (1 + 1.6 * grow);
                dc.PushOpacity(0.45 * (1 - t));
                dc.DrawEllipse(fill, null, center, ring, ring);
                dc.Pop();
            }
        }
        dc.DrawEllipse(fill, null, center, r, r);
    }
}
