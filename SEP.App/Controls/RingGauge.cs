using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SEP.App.Behaviors;

namespace SEP.App.Controls;

/// <summary>
/// A round gauge (Activity-ring style): a grey track and a coloured arc that sweeps to <see cref="Value"/> /
/// <see cref="Maximum"/> on the spring, with any content (a glyph, a number) centred inside. It draws in OnRender, so it
/// carries no effect and stays cheap in repeated rows. With <see cref="MemoryKey"/> set, a gauge that is re-created for
/// the same item (a list refilled by a live refresh) sweeps from where the last one stopped instead of from zero, so an
/// unchanged value does not move at all.
/// </summary>
public class RingGauge : ContentControl
{
    private static readonly Dictionary<string, double> LastFractions = new(StringComparer.OrdinalIgnoreCase);

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(RingGauge), new PropertyMetadata(0.0, OnTargetChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(RingGauge), new PropertyMetadata(1.0, OnTargetChanged));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(RingGauge), new FrameworkPropertyMetadata(5.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RingBrushProperty = DependencyProperty.Register(
        nameof(RingBrush), typeof(Brush), typeof(RingGauge), new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(RingGauge), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MemoryKeyProperty = DependencyProperty.Register(
        nameof(MemoryKey), typeof(string), typeof(RingGauge), new PropertyMetadata(null));

    private static readonly DependencyProperty SweepProperty = DependencyProperty.Register(
        "Sweep", typeof(double), typeof(RingGauge), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private bool _hasPlayed;

    static RingGauge()
    {
        HorizontalContentAlignmentProperty.OverrideMetadata(typeof(RingGauge), new FrameworkPropertyMetadata(HorizontalAlignment.Center));
        VerticalContentAlignmentProperty.OverrideMetadata(typeof(RingGauge), new FrameworkPropertyMetadata(VerticalAlignment.Center));
        FocusableProperty.OverrideMetadata(typeof(RingGauge), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(RingGauge), new FrameworkPropertyMetadata(false));
    }

    public RingGauge()
    {
        Loaded += (_, _) => Animate(firstShow: !_hasPlayed);
    }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public Brush? RingBrush { get => (Brush?)GetValue(RingBrushProperty); set => SetValue(RingBrushProperty, value); }
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public string? MemoryKey { get => (string?)GetValue(MemoryKeyProperty); set => SetValue(MemoryKeyProperty, value); }

    private double Target
    {
        get
        {
            double max = Maximum;
            if (double.IsNaN(Value) || double.IsNaN(max) || max <= 0) return 0;
            return Math.Clamp(Value / max, 0, 1);
        }
    }

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var gauge = (RingGauge)d;
        if (gauge.IsLoaded) gauge.Animate(firstShow: false);
    }

    private void Animate(bool firstShow)
    {
        double target = Target;
        double from = (double)GetValue(SweepProperty);
        if (firstShow)
        {
            _hasPlayed = true;
            from = MemoryKey is { Length: > 0 } key && LastFractions.TryGetValue(key, out var last) ? last : 0;
        }
        if (MemoryKey is { Length: > 0 } memory) LastFractions[memory] = target;

        if (Motion.IsReduced || Math.Abs(from - target) < 0.0005)
        {
            BeginAnimation(SweepProperty, null);
            SetValue(SweepProperty, target);
            return;
        }
        var sweep = new DoubleAnimation(from, target, Motion.Ms(firstShow ? 1100 : 700)) { EasingFunction = SpringEase.Default };
        sweep.Freeze();
        BeginAnimation(SweepProperty, sweep);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        double thickness = Math.Min(Thickness, size / 2);
        if (size <= thickness) return;

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        double radius = (size - thickness) / 2;

        if (TrackBrush != null)
            dc.DrawEllipse(null, new Pen(TrackBrush, thickness), center, radius, radius);

        double fraction = Math.Clamp((double)GetValue(SweepProperty), 0, 1);
        if (fraction <= 0.001 || RingBrush == null) return;

        var pen = new Pen(RingBrush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (fraction >= 0.9995)
        {
            dc.DrawEllipse(null, pen, center, radius, radius);
            return;
        }

        // clockwise from 12 o'clock
        double angle = fraction * 2 * Math.PI;
        var start = new Point(center.X, center.Y - radius);
        var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, fraction > 0.5, SweepDirection.Clockwise, true, true);
        }
        arc.Freeze();
        dc.DrawGeometry(null, pen, arc);
    }
}
