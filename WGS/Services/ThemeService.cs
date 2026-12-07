using System.Windows;
using System.Windows.Media;

namespace WGS.Services;

/// <summary>
/// Colour themes. Every theme replaces the base colours of Themes/Colors.xaml before the first window is built,
/// so everything that uses those resources follows the theme. Status colours (green / red / yellow) stay the same
/// in every theme so "running", "stopped" and warnings look the same everywhere. A change applies at the next start.
/// </summary>
public static class ThemeService
{
    public const string DefaultTheme = "Default";

    private sealed record Palette(
        string BgDeep, string BgSurface, string BgSurface2, string BgSurface3, string BgDialog,
        string Border, string Accent,
        string TextPrimary, string TextBody, string TextSecondary, string TextDim, string TextMuted);

    // Default = the original WGS colours. Keep it identical to Themes/Colors.xaml.
    private static readonly (string Name, Palette P)[] Themes =
    [
        ("Default",       new("#0D1117", "#161B22", "#21262D", "#2D333B", "#1C2128", "#30363D", "#58A6FF", "#E6EDF3", "#C9D1D9", "#8B949E", "#6E7681", "#484F58")),
        ("Midnight Blue", new("#0A1020", "#101A30", "#18243D", "#22304F", "#141F37", "#2B3B60", "#4EA1FF", "#E4ECFA", "#C5D2EA", "#8A9BBE", "#6B7CA0", "#434F78")),
        ("Crimson",       new("#120A0C", "#1B1013", "#26171B", "#331E24", "#201317", "#45272E", "#FF6B7D", "#F2E6E8", "#D9C5C9", "#A88C92", "#86696F", "#5A4248")),
        ("Forest",        new("#0A120D", "#101B14", "#17261C", "#1F3326", "#132018", "#2A4433", "#4ADE80", "#E5F2E9", "#C6DCCD", "#8CA897", "#6B8676", "#44594C")),
        ("Purple",        new("#100C18", "#171224", "#211A33", "#2B2242", "#1C162B", "#3A2F57", "#B48CFF", "#EDE7FA", "#D2C8EA", "#9D90BE", "#7C709E", "#51486E")),
        ("Graphite",      new("#111111", "#1A1A1A", "#232323", "#2E2E2E", "#1E1E1E", "#3A3A3A", "#2DD4BF", "#EAEAEA", "#CFCFCF", "#9A9A9A", "#7A7A7A", "#505050")),
    ];

    public static IReadOnlyList<string> Names { get; } = Themes.Select(t => t.Name).ToList();

    public static string Normalize(string? name) =>
        Themes.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
            ? Themes.First(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)).Name
            : DefaultTheme;

    /// <summary>Puts the theme's colours into the Colors.xaml dictionary. Call before any window is created.</summary>
    public static void Apply(string? name)
    {
        var theme = Normalize(name);
        if (theme == DefaultTheme) return;     // Colors.xaml already holds the default colours
        var p = Themes.First(t => t.Name == theme).P;

        var app = System.Windows.Application.Current;
        if (app == null) return;
        var dict = app.Resources.MergedDictionaries
            .FirstOrDefault(d => d.Source?.OriginalString.EndsWith("Colors.xaml", StringComparison.OrdinalIgnoreCase) == true)
            ?? app.Resources;

        void Set(string key, string hex)
        {
            var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            dict[key + "Color"] = c;
            var b = new SolidColorBrush(c);
            b.Freeze();
            dict[key + "Brush"] = b;
        }

        Set("BgDeep", p.BgDeep);
        Set("BgSurface", p.BgSurface);
        Set("BgSurface2", p.BgSurface2);
        Set("BgSurface3", p.BgSurface3);
        Set("BgDialog", p.BgDialog);
        Set("Border", p.Border);
        Set("BorderActive", p.Accent);
        Set("AccentBlue", p.Accent);
        Set("AccentSoft", "#33" + p.Accent.TrimStart('#'));   // accent at 20 % opacity for selected items
        Set("TextPrimary", p.TextPrimary);
        Set("TextBody", p.TextBody);
        Set("TextSecondary", p.TextSecondary);
        Set("TextDim", p.TextDim);
        Set("TextMuted", p.TextMuted);
    }
}
