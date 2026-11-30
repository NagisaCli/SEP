using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SEP.App.Behaviors;

namespace SEP.App.Controls;

/// <summary>
/// A thin light band that sweeps across its width while <see cref="IsActive"/> is true: the "working" signal along
/// the edge of a bar or card (the launch bar while SEP prepares and starts a module). The band is drawn from
/// <see cref="Fill"/>'s colour fading in and out, so it follows the theme. It fades away when the work ends, runs
/// only while visible, and with Windows' animation effects off it shows a steady tinted line instead.
/// </summary>
public class ActivitySweep : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(ActivitySweep), new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(ActivitySweep), new PropertyMetadata(false, (d, _) => ((ActivitySweep)d).Update()));

    private static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        "Phase", typeof(double), typeof(ActivitySweep), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private bool _running;

    public ActivitySweep()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        Opacity = 0;
        IsVisibleChanged += (_, _) => Update();
        Loaded += (_, _) => Update();
        Unloaded += (_, _) => { _running = false; BeginAnimation(PhaseProperty, null); };
    }

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }

    private void Update()
    {
        bool active = IsActive && IsLoaded;
        var fade = new DoubleAnimation(active ? 1 : 0, Motion.Ms(active ? 160 : 420));
        // the band keeps moving while it fades out, then stops: nothing loops once the work is done
        fade.Completed += (_, _) => { if (!_running) BeginAnimation(PhaseProperty, null); };
        BeginAnimation(OpacityProperty, Motion.IsReduced ? null : fade);
        if (Motion.IsReduced) Opacity = active ? 1 : 0;

        bool run = active && IsVisible && !Motion.IsReduced;
        if (run == _running) return;
        _running = run;
        if (!run)
        {
            if (!IsVisible || Motion.IsReduced) BeginAnimation(PhaseProperty, null);
            return;
        }
        var loop = new DoubleAnimation(0, 1, Motion.Ms(1400))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        loop.Freeze();
        BeginAnimation(PhaseProperty, loop);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        Color color = Fill is SolidColorBrush solid ? solid.Color : Colors.DodgerBlue;

        if (Motion.IsReduced)
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(160, color.R, color.G, color.B)), null, new Rect(0, 0, width, height));
            return;
        }

        double band = Math.Max(80, width * 0.35);
        double x = -band + ((double)GetValue(PhaseProperty)) * (width + band);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0),
                new GradientStop(color, 0.5),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1),
            },
        };
        brush.Freeze();
        dc.DrawRectangle(brush, null, new Rect(x, 0, band, height));
    }
}
