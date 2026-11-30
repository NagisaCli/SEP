using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SEP.App.Behaviors;

/// <summary>
/// Entrance motion, played once per element (coming back to a cached page does not replay it).
/// <list type="bullet">
/// <item><c>beh:Reveal.Stagger="True"</c> on a Panel or ItemsControl: its children fade in and settle upward one after
/// the other, 45 ms apart (widget rows, KPI cards, small fixed sets; not long or virtualised lists).</item>
/// <item><c>beh:Reveal.Pop="True"</c> on one element: it grows from 70 % on the spring and fades in (a hero tile).</item>
/// </list>
/// Only opacity and the element's own RenderTransform are animated, and only when that transform is free: a style that
/// already owns the element's RenderTransform keeps it and the element just fades.
/// </summary>
public static class Reveal
{
    private const double StepMs = 45;
    private const double Rise = 12;

    public static readonly DependencyProperty StaggerProperty = DependencyProperty.RegisterAttached(
        "Stagger", typeof(bool), typeof(Reveal), new PropertyMetadata(false, OnStaggerChanged));

    public static bool GetStagger(DependencyObject d) => (bool)d.GetValue(StaggerProperty);
    public static void SetStagger(DependencyObject d, bool value) => d.SetValue(StaggerProperty, value);

    public static readonly DependencyProperty PopProperty = DependencyProperty.RegisterAttached(
        "Pop", typeof(bool), typeof(Reveal), new PropertyMetadata(false, OnPopChanged));

    public static bool GetPop(DependencyObject d) => (bool)d.GetValue(PopProperty);
    public static void SetPop(DependencyObject d, bool value) => d.SetValue(PopProperty, value);

    private static void OnStaggerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement host) return;
        host.Loaded -= OnStaggerLoaded;
        if ((bool)e.NewValue) host.Loaded += OnStaggerLoaded;
    }

    private static void OnPopChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.Loaded -= OnPopLoaded;
        if ((bool)e.NewValue) element.Loaded += OnPopLoaded;
    }

    private static void OnStaggerLoaded(object sender, RoutedEventArgs e)
    {
        var host = (FrameworkElement)sender;
        host.Loaded -= OnStaggerLoaded;
        if (Motion.IsReduced) return;
        // item containers of an ItemsControl exist only after its first layout pass
        host.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            int index = 0;
            foreach (var child in Children(host))
                if (child.Visibility == Visibility.Visible)
                    Enter(child, TimeSpan.FromMilliseconds(index++ * StepMs));
        }));
    }

    private static void OnPopLoaded(object sender, RoutedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        element.Loaded -= OnPopLoaded;
        if (Motion.IsReduced) return;

        var fade = new DoubleAnimation(0, 1, Motion.Ms(260));
        fade.Freeze();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        if (!IsTransformFree(element)) return;

        var scale = new ScaleTransform(0.7, 0.7);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = scale;
        var grow = new DoubleAnimation(0.7, 1, Motion.Ms(620)) { EasingFunction = SpringEase.Default };
        grow.Completed += (_, _) => { if (ReferenceEquals(element.RenderTransform, scale)) element.RenderTransform = Transform.Identity; };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    private static void Enter(FrameworkElement element, TimeSpan delay)
    {
        // transparent until its turn, then a 300 ms fade; the base opacity (1) takes over when it ends
        var fade = new DoubleAnimationUsingKeyFrames
        {
            Duration = Motion.Ms(delay.TotalMilliseconds + 300),
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(delay)),
                new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(delay + TimeSpan.FromMilliseconds(300)), Motion.CountEase),
            },
            FillBehavior = FillBehavior.Stop,
        };
        fade.Freeze();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        if (!IsTransformFree(element)) return;

        var shift = new TranslateTransform(0, Rise);
        element.RenderTransform = shift;
        var settle = new DoubleAnimation(Rise, 0, Motion.Ms(520)) { BeginTime = delay, EasingFunction = SpringEase.Default };
        settle.Completed += (_, _) => { if (ReferenceEquals(element.RenderTransform, shift)) element.RenderTransform = Transform.Identity; };
        shift.BeginAnimation(TranslateTransform.YProperty, settle);
    }

    private static bool IsTransformFree(UIElement element) =>
        (element.RenderTransform == null || element.RenderTransform.Value.IsIdentity)
        && DependencyPropertyHelper.GetValueSource(element, UIElement.RenderTransformProperty).BaseValueSource
            is BaseValueSource.Default or BaseValueSource.Local;

    private static IEnumerable<FrameworkElement> Children(FrameworkElement host)
    {
        if (host is ItemsControl list)
        {
            for (int i = 0; i < list.Items.Count; i++)
                if (list.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container)
                    yield return container;
            yield break;
        }
        if (host is Panel panel)
        {
            foreach (UIElement child in panel.Children)
                if (child is FrameworkElement element)
                    yield return element;
        }
    }
}
