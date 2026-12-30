using System.Globalization;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.Services;

public sealed record ThemePreset(
    string Id,
    string Name,
    string Description,
    string Mode,
    string Background,
    string Accent,
    string Accent2,
    string Material,
    int Glass,
    double Radius,
    string Density,
    string Nav,
    string Font,
    string Card,
    string Motion,
    string Player)
{
    public ThemeSettings ToSettings() => new()
    {
        PresetId = Id,
        Mode = Mode,
        Background = Background,
        Accent = Accent,
        Accent2 = Accent2,
        Material = Material,
        Glass = Glass,
        Radius = Radius,
        Density = Density,
        Nav = Nav,
        Font = Font,
        Card = Card,
        Motion = Motion,
        Player = Player,
    };
}

public static partial class ThemePresets
{
    public const string DefaultId = "starry";

    public static readonly IReadOnlyList<ThemePreset> All =
    [
        new("starry", "星夜 Mica", "深色 Fluent Mica · 蓝紫与青", "dark", "#0B0D12", "#6E8BFF", "#56D6FF",
            "mica", 62, 12, "standard", "sidebar", "modern", "soft", "standard", "gradient"),
        new("sakura", "樱雾 Glass", "深色 Acrylic · 粉紫与暖橙", "dark", "#120D15", "#FF7FA8", "#FFB86B",
            "acrylic", 78, 16, "standard", "sidebar", "rounded", "glass", "expressive", "glass"),
        new("lime", "青柠脉冲", "石墨实色 · 青柠与天蓝", "dark", "#0D1110", "#9BE15D", "#38BDF8",
            "solid", 35, 8, "compact", "top", "modern", "outline", "standard", "minimal"),
        new("paper", "暖纸晨曦", "浅色暖纸 · 琥珀与橙", "light", "#F5EFE6", "#D97706", "#EA580C",
            "mica", 30, 14, "relaxed", "sidebar", "editorial", "soft", "subtle", "gradient"),
        new("salt", "海盐晴空", "浅色清爽 · 海蓝与青", "light", "#F3F7FD", "#2563EB", "#0EA5E9",
            "mica", 48, 10, "compact", "top", "modern", "soft", "standard", "glass"),
        new("inkgold", "墨金影院", "近黑极简 · 墨黑与金", "dark", "#09090B", "#E8B45A", "#C084FC",
            "solid", 28, 6, "compact", "sidebar", "editorial", "outline", "subtle", "minimal"),
    ];

    public static readonly IReadOnlyList<string> AccentSwatches =
    [
        "#6E8BFF", "#8B7CFF", "#B18CFF", "#FF7FA8", "#FB7185", "#FF9F6B",
        "#E8B45A", "#9BE15D", "#2DD4BF", "#38BDF8", "#2563EB", "#F43F5E",
    ];

    public static readonly IReadOnlyList<string> Accent2Swatches =
    [
        "#56D6FF", "#7DD3FC", "#C084FC", "#FFB86B", "#FFD166", "#4ADE80",
        "#2DD4BF", "#F472B6", "#FB923C", "#A78BFA", "#93C5FD", "#E879F9",
    ];

    public static readonly IReadOnlyList<string> BackgroundSwatches =
    [
        "#0B0D12", "#09090B", "#0D1110", "#120D15", "#101425", "#1A1F2B",
        "#F3F7FD", "#F5EFE6", "#F0F4FA", "#FFF7ED", "#E8F0EA", "#F7F1FF",
    ];

    public static bool IsPresetId(string? id) =>
        All.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static ThemePreset Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static bool IsHex(string? value) =>
        !string.IsNullOrEmpty(value) && HexRegex().IsMatch(value);

    public static Windows.UI.Color ParseColor(string hex, byte alpha = 255)
    {
        if (!IsHex(hex)) return Windows.UI.Color.FromArgb(alpha, 11, 13, 18);
        var span = hex.AsSpan().TrimStart('#');
        var r = byte.Parse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var g = byte.Parse(span.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var b = byte.Parse(span.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return Windows.UI.Color.FromArgb(alpha, r, g, b);
    }

    public static Windows.UI.Color WithAlpha(string hex, byte alpha) => ParseColor(hex, alpha);

    public static Windows.UI.Color Blend(Windows.UI.Color a, Windows.UI.Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Windows.UI.Color.FromArgb(
            (byte)(a.A + (b.A - a.A) * t),
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }

    [GeneratedRegex("^#?[0-9a-fA-F]{6}$")]
    private static partial Regex HexRegex();
}
