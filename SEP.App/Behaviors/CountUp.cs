using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace SEP.App.Behaviors;

/// <summary>
/// Shows a bound value on a TextBlock and rolls every whole number in it to its new value, so a count reads as a change
/// instead of a swapped label. "12 / 20" rolls both numbers; words around the numbers stay as they are. A value whose
/// wording changes ("Offline" to "3 / 5") rolls up from zero. The first value rolls up when the TextBlock first shows.
/// Usage: <c>beh:CountUp.Text="{Binding ProjectCount}"</c> in place of <c>Text</c>.
/// </summary>
public static partial class CountUp
{
    private const double DurationMs = 720;

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(CountUp), new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject d) => (string?)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, string? value) => d.SetValue(TextProperty, value);

    // 0 → 1 while a roll plays; animated, so it needs a dependency property
    private static readonly DependencyProperty ProgressProperty = DependencyProperty.RegisterAttached(
        "Progress", typeof(double), typeof(CountUp), new PropertyMetadata(1.0, OnProgressChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(RollState), typeof(CountUp), new PropertyMetadata(null));

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    private sealed class RollState
    {
        public string Target = "";
        public string Skeleton = "";
        public List<string> Parts = new();   // text around the numbers: Parts.Count == To.Length + 1
        public long[] From = Array.Empty<long>();
        public long[] To = Array.Empty<long>();
        public bool PendingLoad;
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text) return;
        string target = e.NewValue as string ?? "";
        var previous = (RollState?)text.GetValue(StateProperty);
        var next = Parse(target);

        if (next.To.Length == 0 || Motion.IsReduced)
        {
            text.BeginAnimation(ProgressProperty, null);
            text.SetValue(StateProperty, next);
            text.Text = target;
            return;
        }

        // start from what is on screen now when the wording matches, otherwise from zero
        next.From = previous != null && previous.Skeleton == next.Skeleton && previous.To.Length == next.To.Length
            ? Current(previous, (double)text.GetValue(ProgressProperty))
            : new long[next.To.Length];
        text.SetValue(StateProperty, next);

        if (!text.IsLoaded)
        {
            // roll when it first shows; until then show the start values
            text.Text = Compose(next, 0);
            if (!next.PendingLoad)
            {
                next.PendingLoad = true;
                text.Loaded += OnLoaded;
            }
            return;
        }
        Play(text);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var text = (TextBlock)sender;
        text.Loaded -= OnLoaded;
        if (text.GetValue(StateProperty) is RollState state) state.PendingLoad = false;
        Play(text);
    }

    private static void Play(TextBlock text)
    {
        var state = (RollState)text.GetValue(StateProperty);
        bool same = true;
        for (int i = 0; i < state.To.Length; i++) same &= state.From[i] == state.To[i];
        if (same)
        {
            text.BeginAnimation(ProgressProperty, null);
            text.Text = state.Target;
            return;
        }
        var roll = new DoubleAnimation(0, 1, Motion.Ms(DurationMs)) { EasingFunction = Motion.CountEase };
        roll.Freeze();
        text.BeginAnimation(ProgressProperty, roll);
    }

    private static void OnProgressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text || text.GetValue(StateProperty) is not RollState state || state.PendingLoad) return;
        double progress = (double)e.NewValue;
        text.Text = progress >= 1 ? state.Target : Compose(state, progress);
    }

    private static RollState Parse(string target)
    {
        var state = new RollState { Target = target };
        var numbers = new List<long>();
        var skeleton = new StringBuilder();
        int last = 0;
        foreach (Match match in Digits().Matches(target))
        {
            // very long digit runs (ids, dates) are not counts: keep them as text
            if (match.Length > 9) continue;
            state.Parts.Add(target[last..match.Index]);
            skeleton.Append(target, last, match.Index - last).Append('\u0001');
            numbers.Add(long.Parse(match.Value, CultureInfo.InvariantCulture));
            last = match.Index + match.Length;
        }
        state.Parts.Add(target[last..]);
        skeleton.Append(target, last, target.Length - last);
        state.Skeleton = skeleton.ToString();
        state.To = numbers.ToArray();
        return state;
    }

    private static long[] Current(RollState state, double progress)
    {
        var values = new long[state.To.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = progress >= 1 || state.From.Length != values.Length
                ? state.To[i]
                : (long)Math.Round(state.From[i] + (state.To[i] - state.From[i]) * progress);
        return values;
    }

    private static string Compose(RollState state, double progress)
    {
        var values = Current(state, progress);
        var builder = new StringBuilder(state.Parts[0]);
        for (int i = 0; i < values.Length; i++)
            builder.Append(values[i].ToString(CultureInfo.CurrentCulture)).Append(state.Parts[i + 1]);
        return builder.ToString();
    }
}
