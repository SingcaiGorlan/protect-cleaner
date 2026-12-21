using System.Windows;
using System.Windows.Media;

namespace ProtectCleaner;

public sealed record ThemeDef(string Id, string DisplayName, bool IsDark, Dictionary<string, string> Colors)
{
    public override string ToString() => DisplayName;
}

public static class ThemeManager
{
    public static readonly ThemeDef[] Themes = new[]
    {
        new ThemeDef("fluent-dark", "Fluent Dark（深色）", true, new Dictionary<string, string>
        {
            ["BgBrush"] = "#0F1115", ["SurfaceBrush"] = "#161A22", ["Surface2Brush"] = "#1D222C",
            ["BorderBrush"] = "#2A3140", ["TextBrush"] = "#E6EAF2", ["MutedBrush"] = "#8B94A6",
            ["AccentBrush"] = "#5B8DEF", ["AccentHoverBrush"] = "#7AA5F5",
            ["DangerBrush"] = "#FF6B6B", ["WarnBrush"] = "#FFB84D", ["OkBrush"] = "#4CD964",
            ["RowAltBrush"] = "#191E27", ["RowHoverBrush"] = "#1F2632", ["RowSelectedBrush"] = "#22304A",
            ["HeaderBrush"] = "#1D222C", ["HeaderTextBrush"] = "#9AA4B6", ["ScrollThumbBrush"] = "#3A4354",
            ["InputBgBrush"] = "#12151C", ["PillBgBrush"] = "#161A22",
        }),
        new ThemeDef("everything-light", "Everything 经典（浅色）", false, new Dictionary<string, string>
        {
            ["BgBrush"] = "#FFFFFF", ["SurfaceBrush"] = "#FFFFFF", ["Surface2Brush"] = "#F0F0F0",
            ["BorderBrush"] = "#C8C8C8", ["TextBrush"] = "#000000", ["MutedBrush"] = "#666666",
            ["AccentBrush"] = "#3399FF", ["AccentHoverBrush"] = "#5AB0FF",
            ["DangerBrush"] = "#C00000", ["WarnBrush"] = "#B26B00", ["OkBrush"] = "#008000",
            ["RowAltBrush"] = "#F6F9FC", ["RowHoverBrush"] = "#E5F3FB", ["RowSelectedBrush"] = "#CCE8FF",
            ["HeaderBrush"] = "#F0F0F0", ["HeaderTextBrush"] = "#333333", ["ScrollThumbBrush"] = "#C0C0C0",
            ["InputBgBrush"] = "#FFFFFF", ["PillBgBrush"] = "#F3F3F3",
        }),
        new ThemeDef("nord-dark", "Nord Dark", true, new Dictionary<string, string>
        {
            ["BgBrush"] = "#2E3440", ["SurfaceBrush"] = "#3B4252", ["Surface2Brush"] = "#434C5E",
            ["BorderBrush"] = "#4C566A", ["TextBrush"] = "#ECEFF4", ["MutedBrush"] = "#AEB8C8",
            ["AccentBrush"] = "#88C0D0", ["AccentHoverBrush"] = "#8FBCBB",
            ["DangerBrush"] = "#BF616A", ["WarnBrush"] = "#EBCB8B", ["OkBrush"] = "#A3BE8C",
            ["RowAltBrush"] = "#353C4A", ["RowHoverBrush"] = "#434C5E", ["RowSelectedBrush"] = "#4C566A",
            ["HeaderBrush"] = "#3B4252", ["HeaderTextBrush"] = "#D8DEE9", ["ScrollThumbBrush"] = "#4C566A",
            ["InputBgBrush"] = "#2E3440", ["PillBgBrush"] = "#3B4252",
        }),
        new ThemeDef("solarized-light", "Solarized Light", false, new Dictionary<string, string>
        {
            ["BgBrush"] = "#FDF6E3", ["SurfaceBrush"] = "#FDF6E3", ["Surface2Brush"] = "#EEE8D5",
            ["BorderBrush"] = "#D8D0BC", ["TextBrush"] = "#073642", ["MutedBrush"] = "#657B83",
            ["AccentBrush"] = "#268BD2", ["AccentHoverBrush"] = "#2AA198",
            ["DangerBrush"] = "#DC322F", ["WarnBrush"] = "#B58900", ["OkBrush"] = "#859900",
            ["RowAltBrush"] = "#F7F1DE", ["RowHoverBrush"] = "#EEE8D5", ["RowSelectedBrush"] = "#DCE9F5",
            ["HeaderBrush"] = "#EEE8D5", ["HeaderTextBrush"] = "#586E75", ["ScrollThumbBrush"] = "#D3CBB7",
            ["InputBgBrush"] = "#FFFDF5", ["PillBgBrush"] = "#EEE8D5",
        }),
        new ThemeDef("midnight-purple", "Midnight Purple（暗紫）", true, new Dictionary<string, string>
        {
            ["BgBrush"] = "#12101A", ["SurfaceBrush"] = "#1A1626", ["Surface2Brush"] = "#221D31",
            ["BorderBrush"] = "#332B4A", ["TextBrush"] = "#E8E3F5", ["MutedBrush"] = "#9B92B8",
            ["AccentBrush"] = "#A78BFA", ["AccentHoverBrush"] = "#B9A2FF",
            ["DangerBrush"] = "#F87171", ["WarnBrush"] = "#FBBF24", ["OkBrush"] = "#34D399",
            ["RowAltBrush"] = "#17131F", ["RowHoverBrush"] = "#261F38", ["RowSelectedBrush"] = "#30254A",
            ["HeaderBrush"] = "#221D31", ["HeaderTextBrush"] = "#A79BC8", ["ScrollThumbBrush"] = "#3E3459",
            ["InputBgBrush"] = "#15121F", ["PillBgBrush"] = "#1A1626",
        }),
        new ThemeDef("oled-black", "OLED Black（纯黑高对比）", true, new Dictionary<string, string>
        {
            ["BgBrush"] = "#000000", ["SurfaceBrush"] = "#0A0A0A", ["Surface2Brush"] = "#141414",
            ["BorderBrush"] = "#2B2B2B", ["TextBrush"] = "#F5F5F5", ["MutedBrush"] = "#9A9A9A",
            ["AccentBrush"] = "#3B82F6", ["AccentHoverBrush"] = "#60A5FA",
            ["DangerBrush"] = "#FF5555", ["WarnBrush"] = "#FFB000", ["OkBrush"] = "#22C55E",
            ["RowAltBrush"] = "#0E0E0E", ["RowHoverBrush"] = "#171717", ["RowSelectedBrush"] = "#1E3A5F",
            ["HeaderBrush"] = "#141414", ["HeaderTextBrush"] = "#A0A0A0", ["ScrollThumbBrush"] = "#3A3A3A",
            ["InputBgBrush"] = "#0A0A0A", ["PillBgBrush"] = "#141414",
        }),
    };

    public static ThemeDef Current { get; private set; } = Themes[0];
    public static bool CompactDensity { get; private set; } = true;

    public static void Apply(string? themeId, bool compact)
    {
        var theme = Themes.FirstOrDefault(t => t.Id == themeId) ?? Themes[0];
        Current = theme;
        CompactDensity = compact;

        var res = Application.Current.Resources;
        foreach (var kv in theme.Colors)
            res[kv.Key] = BrushFrom(kv.Value);

        // density tokens
        res["CellFontSize"] = compact ? 12.0 : 13.5;
        res["GridFontSize"] = compact ? 12.5 : 13.5;
        res["CellPadding"] = compact ? new Thickness(8, 3, 8, 3) : new Thickness(10, 7, 10, 7);
        res["HeaderPadding"] = compact ? new Thickness(8, 4, 8, 4) : new Thickness(10, 8, 10, 8);
        res["RowMinHeight"] = compact ? 22.0 : 30.0;
        res["ControlHeight"] = compact ? 26.0 : 30.0;
        res["ButtonPadding"] = compact ? new Thickness(10, 3, 10, 3) : new Thickness(14, 6, 14, 6);
    }

    public static ThemeDef? ById(string? id) => Themes.FirstOrDefault(t => t.Id == id);

    private static SolidColorBrush BrushFrom(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex)!;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
