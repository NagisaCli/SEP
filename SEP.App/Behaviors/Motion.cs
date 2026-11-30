using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SEP.App.Behaviors;

/// <summary>
/// Shared switches and curves of SEP's motion. Every new animation asks <see cref="IsReduced"/> first: with Windows'
/// "Animation effects" turned off, or on software rendering (some Remote Desktop and VM sessions), values jump straight
/// to their end state and nothing loops.
/// </summary>
public static class Motion
{
    /// <summary>True when animations should be skipped (Windows setting off, or no hardware rendering tier).</summary>
    public static bool IsReduced => !SystemParameters.ClientAreaAnimation || (RenderCapability.Tier >> 16) == 0;

    /// <summary>A calm ease-out for numbers and bars: no overshoot, so a count never passes its value.</summary>
    public static IEasingFunction CountEase { get; } = Frozen(new QuinticEase { EasingMode = EasingMode.EaseOut });

    public static Duration Ms(double milliseconds) => new(TimeSpan.FromMilliseconds(milliseconds));

    private static IEasingFunction Frozen(EasingFunctionBase ease)
    {
        ease.Freeze();
        return ease;
    }
}
