using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace SEP.App.Converters;

public class BoolToStarConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is true ? "★" : "☆";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class LockToBackgroundConverter : IValueConverter
{
    private static readonly SolidColorBrush GreenBrush = new((Color)ColorConverter.ConvertFromString("#064E3B"));
    private static readonly SolidColorBrush AmberBrush = new((Color)ColorConverter.ConvertFromString("#78350F"));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is true ? AmberBrush : GreenBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class LockToForegroundConverter : IValueConverter
{
    private static readonly SolidColorBrush GreenText = new((Color)ColorConverter.ConvertFromString("#34D399"));
    private static readonly SolidColorBrush AmberText = new((Color)ColorConverter.ConvertFromString("#FBBF24"));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is true ? AmberText : GreenText;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>
/// Picks one of several localized texts by a bool/enum/int selector so the choice re-evaluates when the
/// language changes. values[0] is the selector; a bool picks values[1] (true) or values[2] (false);
/// an enum or int n picks values[1 + n].
/// </summary>
public class SwitchConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2) return string.Empty;
        int index = values[0] switch
        {
            bool b => b ? 0 : 1,
            Enum e => System.Convert.ToInt32(e),
            int i => i,
            _ => 0,
        };
        int slot = 1 + index;
        return slot < values.Length ? values[slot] ?? string.Empty : string.Empty;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>string.Format with a localized format string: values[0] is the format, the rest are arguments.</summary>
public class FormatConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length == 0 || values[0] is not string format) return string.Empty;
        var args = new object[values.Length - 1];
        for (int i = 1; i < values.Length; i++)
        {
            args[i - 1] = values[i] == DependencyProperty.UnsetValue ? string.Empty : values[i];
        }
        try { return string.Format(culture, format, args); }
        catch (FormatException) { return format; }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>Joins a sequence of strings with ", "; an empty sequence renders as an em dash.</summary>
public class JoinConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is System.Collections.Generic.IEnumerable<string> items)
        {
            string joined = string.Join(", ", items);
            return joined.Length > 0 ? joined : "—";
        }
        return value?.ToString() ?? "—";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>Highlights the active filter tab: Primary when the bound value equals the parameter, else Secondary.</summary>
public class SelectedToAppearanceConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal)
            ? Wpf.Ui.Controls.ControlAppearance.Primary
            : Wpf.Ui.Controls.ControlAppearance.Secondary;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return !string.IsNullOrWhiteSpace(value as string) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is true ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is true ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

/// <summary>
/// A stable accent colour for a name (project, user, team), picked by a hash of the text so an item keeps its colour
/// across sessions and pages. Same hues and order as the web UI's ten-colour palette, one step deeper so the white
/// monogram text on top keeps at least 3.5:1 in both themes.
/// </summary>
public class PaletteConverter : IValueConverter
{
    private static readonly SolidColorBrush[] Palette = CreatePalette(
        "#3E6FE0", "#0E9384", "#C2790F", "#DC3F55", "#8455EB", "#1A88C2", "#D9603A", "#3F9142", "#C2437E", "#5A6BD8");

    private static SolidColorBrush[] CreatePalette(params string[] hex)
    {
        var brushes = new SolidColorBrush[hex.Length];
        for (int i = 0; i < hex.Length; i++)
        {
            brushes[i] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex[i]));
            brushes[i].Freeze();
        }
        return brushes;
    }

    public static SolidColorBrush ForName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return Palette[0];
        int hash = 0;
        foreach (char c in name) hash = (hash * 31 + char.ToUpperInvariant(c)) & 0x7FFFFFFF;
        return Palette[hash % Palette.Length];
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => ForName(value?.ToString());

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>
/// Status token ("进行中", "已完成", …) to its localized label. values[0] is the token; values[1] is any
/// Loc indexer binding so the label re-evaluates when the language changes.
/// </summary>
public class StatusLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        string token = values.Length > 0 ? values[0] as string ?? string.Empty : string.Empty;
        return ViewModels.StatusOption.LabelOf(token);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>A hex colour string ("#4F8CFF") to a frozen brush; anything unparsable gives the neutral text colour.</summary>
public class HexToBrushConverter : IValueConverter
{
    // Every card asks twice (stripe and badge) for one of a handful of category colours: parse each once.
    // Null marks a string that does not parse, so it is not retried; the cap only guards against free-typed input.
    private static readonly ConcurrentDictionary<string, SolidColorBrush?> Cache = new(StringComparer.Ordinal);
    private const int MaxCached = 256;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string s && s.Length > 0 && Parse(s) is { } brush) return brush;
        return Application.Current?.TryFindResource("SepText2Brush") ?? Brushes.Gray;
    }

    private static SolidColorBrush? Parse(string hex)
    {
        if (Cache.TryGetValue(hex, out var cached)) return cached;
        SolidColorBrush? brush = null;
        try
        {
            brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
        }
        catch (FormatException) { }
        if (Cache.Count >= MaxCached) Cache.Clear();
        Cache[hex] = brush;
        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>Bytes to a short human size ("12.4 KB").</summary>
public class FileSizeConverter : IValueConverter
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB" };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double bytes = value switch { long l => l, int i => i, double d => d, _ => 0 };
        int u = 0;
        while (bytes >= 1024 && u < Units.Length - 1) { bytes /= 1024; u++; }
        return u == 0 ? $"{bytes:0} {Units[u]}" : $"{bytes:0.#} {Units[u]}";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>A fraction 0..1 to a width in pixels for the distribution bars: parameter is the full width.</summary>
public class FractionToWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double fraction = value is double d ? d : 0;
        double full = parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 200;
        return Math.Max(2, Math.Round(full * Math.Clamp(fraction, 0, 1)));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>A fraction 0..1 to a star GridLength; parameter "rest" gives the complement, so two columns split a track.</summary>
public class FractionToStarConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double fraction = Math.Clamp(value is double d ? d : 0, 0, 1);
        if (string.Equals(parameter as string, "rest", StringComparison.OrdinalIgnoreCase)) fraction = 1 - fraction;
        return new GridLength(Math.Max(fraction, 0.0001), GridUnitType.Star);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>Visible when a number is not zero (or a collection is not empty).</summary>
public class NonZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool nonZero = value switch
        {
            int i => i != 0,
            long l => l != 0,
            double d => d != 0,
            System.Collections.ICollection c => c.Count > 0,
            _ => false,
        };
        return nonZero ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>Visible when a number is zero (or a collection is empty).</summary>
public class ZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool isZero = value switch
        {
            int i => i == 0,
            long l => l == 0,
            double d => Math.Abs(d) < 0.0001,
            System.Collections.ICollection c => c.Count == 0,
            _ => true,
        };
        return isZero ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>
/// Project status token ("进行中", "已完成", "暂停", "归档") to its badge tone: in progress = success, completed = info,
/// on hold = warning, archived (and anything unknown) = neutral. Same colours as the overview's status chart.
/// </summary>
public class StatusToToneConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (value as string) switch
    {
        "进行中" => Controls.BadgeTone.Success,
        "已完成" => Controls.BadgeTone.Info,
        "暂停" => Controls.BadgeTone.Warning,
        _ => Controls.BadgeTone.Neutral,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>The first N items of a sequence (parameter N, default 3): a card shows a few tags, then "+n".</summary>
public class TakeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        int n = parameter is string s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 3;
        if (value is not System.Collections.IEnumerable items) return Array.Empty<object>();
        var taken = new System.Collections.Generic.List<object>(n);
        foreach (var item in items)
        {
            if (taken.Count == n) break;
            taken.Add(item);
        }
        return taken;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>
/// "+n" for the items beyond the first N of a collection (parameter N, default 3); empty when nothing is hidden.
/// Bound to a Visibility it answers Visible / Collapsed instead, so one converter drives both the chip and its text.
/// </summary>
public class OverflowCountConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        int n = parameter is string s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 3;
        int count = value is System.Collections.ICollection c ? c.Count : 0;
        if (targetType == typeof(Visibility)) return count > n ? Visibility.Visible : Visibility.Collapsed;
        return count > n ? "+" + (count - n).ToString(CultureInfo.InvariantCulture) : string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>
/// The <see cref="PaletteConverter"/> colour of a name as a lit diagonal gradient (lighter top left, deeper bottom
/// right): monograms read as glossy tiles. Brushes are built once per palette entry and frozen.
/// </summary>
public class PaletteGradientConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<Color, LinearGradientBrush> Cache = new();

    public static LinearGradientBrush ForName(string? name) => Cache.GetOrAdd(PaletteConverter.ForName(name).Color, color =>
    {
        var brush = new LinearGradientBrush(Mix(color, Colors.White, 0.22), Mix(color, Colors.Black, 0.12), new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        return brush;
    });

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => ForName(value?.ToString());

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>Upper-cases a caption ("Workspace" → "WORKSPACE"); scripts without case pass through unchanged.</summary>
public class UpperConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value?.ToString()?.ToUpper(culture) ?? string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>
/// True when the bound value's text equals the parameter: checks the segment of a segmented control that matches the
/// current filter (<c>IsChecked="{Binding FilterTab, Converter={StaticResource EqualsConverter}, ConverterParameter=All, Mode=OneWay}"</c>).
/// </summary>
public class EqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// A square's width to the corner radius of an Apple squircle-like tile (a quarter of the size, rounded): monograms
/// keep their proportions at any size (32 px → 8, 44 px → 11). Parameter: an optional factor instead of 0.25.
/// </summary>
public class SquircleRadiusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double size = value is double d && !double.IsNaN(d) ? d : 0;
        double factor = parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0.25;
        return new CornerRadius(Math.Round(size * factor));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>
/// A module's picture on the launch page: its glyph, or with parameter "tone" its tile colour. Takes a
/// <see cref="Models.ModuleRoute"/> or a module id; unknown modules get a neutral app glyph.
/// </summary>
public class ModuleGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string id = value switch
        {
            Models.ModuleRoute route => route.Module.Id,
            string text => text,
            _ => "",
        };
        // one product colour per family, one glyph per module
        string module = id.Contains('-') ? id[(id.IndexOf('-') + 1)..] : id;
        if (parameter as string == "tone")
        {
            string product = value is Models.ModuleRoute r ? r.Product.Id : id;
            return product switch
            {
                "e3d" => module switch
                {
                    "design" => Controls.BadgeTone.Accent,
                    "draw" or "isodraft" or "spooler" => Controls.BadgeTone.Info,
                    "paragon" or "propcon" or "specon" => Controls.BadgeTone.Purple,
                    "smm" => Controls.BadgeTone.Success,
                    _ => Controls.BadgeTone.Neutral,
                },
                "admin" => module == "lexicon" ? Controls.BadgeTone.Warning : Controls.BadgeTone.Danger,
                "engineering" => module is "monitor" ? Controls.BadgeTone.Neutral : Controls.BadgeTone.Success,
                "diagrams" => module is "monitor" ? Controls.BadgeTone.Neutral : Controls.BadgeTone.Info,
                _ => Controls.BadgeTone.Neutral,
            };
        }
        return module switch
        {
            "design" => Wpf.Ui.Controls.SymbolRegular.Cube24,
            "draw" => Wpf.Ui.Controls.SymbolRegular.DrawShape24,
            "paragon" => Wpf.Ui.Controls.SymbolRegular.BookDatabase24,
            "propcon" => Wpf.Ui.Controls.SymbolRegular.Box24,
            "specon" => Wpf.Ui.Controls.SymbolRegular.Pipeline24,
            "isodraft" => Wpf.Ui.Controls.SymbolRegular.DocumentOnePage24,
            "spooler" => Wpf.Ui.Controls.SymbolRegular.Print24,
            "smm" => Wpf.Ui.Controls.SymbolRegular.Diagram24,
            "monitor" => Wpf.Ui.Controls.SymbolRegular.Pulse24,
            "admin" => Wpf.Ui.Controls.SymbolRegular.ShieldKeyhole24,
            "lexicon" => Wpf.Ui.Controls.SymbolRegular.Translate24,
            "engineering" => Wpf.Ui.Controls.SymbolRegular.TagMultiple24,
            "config" => Wpf.Ui.Controls.SymbolRegular.Settings24,
            "diagrams" => Wpf.Ui.Controls.SymbolRegular.Flowchart24,
            _ => Wpf.Ui.Controls.SymbolRegular.Apps24,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
}


/// <summary>
/// True when every bound value is set (not null, not false), otherwise null: lets a template trigger on
/// <c>Tag = {x:Null}</c> treat several conditions as one ("module and project chosen").
/// </summary>
public class AllSetConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.All(value => value != null && value != DependencyProperty.UnsetValue && value is not false) ? true : null;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotImplementedException();
}
