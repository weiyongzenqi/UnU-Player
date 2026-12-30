using System.Globalization;
using System.Text;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

public sealed record SubtitleStyleSnapshot(
    string Font,
    double Scale,
    string Color,
    double BorderSize,
    bool Bold,
    string StyleOverride,
    string FontsDirectory = "");

/// <summary>内嵌字幕样式规范化与 mpv 运行时属性映射（字段语义与 Android SettingsState 字幕样式对齐）。</summary>
public static class SubtitleStyle
{
    public const string DefaultColor = "#FFFFFFFF";
    public const double DefaultScale = 1.0;
    public const double MinScale = 0.5;
    public const double MaxScale = 4.0;
    public const double DefaultBorderSize = 2.0;
    public const double MinBorderSize = 0.0;
    public const double MaxBorderSize = 6.0;
    public const string DefaultStyleOverride = "force";
    public const string FallbackMpvFont = "sans-serif";
    public const string FallbackMpvFontsDir = "~~/fonts";
    public const int MaxFontLength = 128;
    public const int MaxFontsDirectoryLength = 1024;

    private static readonly string[] AllowedStyleOverrides = ["no", "yes", "force", "scale"];

    public static SubtitleStyleSnapshot FromSettings(SubtitleSettings settings, string? fontsDirectory = null) =>
        new(
            NormalizeFont(settings.Font),
            NormalizeScale(settings.Scale),
            NormalizeColor(settings.Color),
            NormalizeBorderSize(settings.BorderSize),
            settings.Bold,
            NormalizeStyleOverride(settings.StyleOverride),
            NormalizeFontsDirectory(fontsDirectory));

    public static string NormalizeFont(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) return string.Empty;
        var builder = new StringBuilder(Math.Min(trimmed.Length, MaxFontLength));
        for (var i = 0; i < trimmed.Length;)
        {
            var ch = trimmed[i];
            if (char.IsHighSurrogate(ch) && i + 1 < trimmed.Length && char.IsLowSurrogate(trimmed[i + 1]))
            {
                // 代理对必须整体保留或整体丢弃，避免按 UTF-16 码元截断后留下孤立代理项。
                if (builder.Length + 2 > MaxFontLength) break;
                builder.Append(ch);
                builder.Append(trimmed[i + 1]);
                i += 2;
                continue;
            }
            if (char.IsSurrogate(ch) || char.IsControl(ch))
            {
                i++;
                continue;
            }
            if (builder.Length >= MaxFontLength) break;
            builder.Append(ch);
            i++;
        }
        return builder.ToString().Trim();
    }

    /// <summary>自定义字体已清空且此前确实写入过自定义字体时，才需要恢复 mpv 启动默认字体。</summary>
    public static bool ShouldRestoreDefaultFont(string? font, bool customFontApplied) =>
        NormalizeFont(font).Length == 0 && customFontApplied;

    /// <summary>自定义字体属性写入成功才标记为已应用；失败时保持原状态（旧自定义字体可能仍在生效）。</summary>
    public static bool NextFontAppliedAfterCustomSet(bool previousFontApplied, bool customFontSetSucceeded) =>
        customFontSetSucceeded || previousFontApplied;

    /// <summary>恢复默认字体成功才清除已应用标记；失败时保留待重试状态。</summary>
    public static bool NextFontAppliedAfterRestore(bool previousFontApplied, bool restoreSucceeded) =>
        restoreSucceeded ? false : previousFontApplied;

    /// <summary>规范导入字体目录（sub-fonts-dir）：去除控制字符、跳过孤立代理项并限制长度。</summary>
    public static string NormalizeFontsDirectory(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) return string.Empty;
        var builder = new StringBuilder(Math.Min(trimmed.Length, MaxFontsDirectoryLength));
        for (var i = 0; i < trimmed.Length;)
        {
            var ch = trimmed[i];
            if (char.IsHighSurrogate(ch) && i + 1 < trimmed.Length && char.IsLowSurrogate(trimmed[i + 1]))
            {
                if (builder.Length + 2 > MaxFontsDirectoryLength) break;
                builder.Append(ch);
                builder.Append(trimmed[i + 1]);
                i += 2;
                continue;
            }
            if (char.IsSurrogate(ch) || char.IsControl(ch))
            {
                i++;
                continue;
            }
            if (builder.Length >= MaxFontsDirectoryLength) break;
            builder.Append(ch);
            i++;
        }
        return builder.ToString().Trim();
    }

    /// <summary>自定义字体目录被清空且此前确实写入过自定义目录时，才需要恢复 mpv 默认目录。</summary>
    public static bool ShouldRestoreDefaultFontsDirectory(string? directory, bool customDirectoryApplied) =>
        NormalizeFontsDirectory(directory).Length == 0 && customDirectoryApplied;

    /// <summary>自定义字体目录属性写入成功才标记为已应用；失败时保持原状态。</summary>
    public static bool NextFontsDirectoryAppliedAfterSet(bool previousApplied, bool setSucceeded) =>
        setSucceeded || previousApplied;

    /// <summary>恢复默认字体目录成功才清除已应用标记；失败时保留待重试状态。</summary>
    public static bool NextFontsDirectoryAppliedAfterRestore(bool previousApplied, bool restoreSucceeded) =>
        restoreSucceeded ? false : previousApplied;

    public static double NormalizeScale(double value) =>
        double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, MinScale, MaxScale), 1, MidpointRounding.AwayFromZero)
            : DefaultScale;

    public static double NormalizeBorderSize(double value) =>
        double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, MinBorderSize, MaxBorderSize), 1, MidpointRounding.AwayFromZero)
            : DefaultBorderSize;

    public static string NormalizeColor(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 7 && trimmed[0] == '#') trimmed = "#FF" + trimmed[1..];
        if (trimmed.Length != 9 || trimmed[0] != '#') return DefaultColor;
        foreach (var ch in trimmed[1..])
        {
            if (!(ch is >= '0' and <= '9') &&
                !(ch is >= 'a' and <= 'f') &&
                !(ch is >= 'A' and <= 'F'))
            {
                return DefaultColor;
            }
        }
        return "#" + trimmed[1..].ToUpperInvariant();
    }

    public static string NormalizeStyleOverride(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return AllowedStyleOverrides.Contains(normalized, StringComparer.Ordinal)
            ? normalized
            : DefaultStyleOverride;
    }

    public static IReadOnlyList<KeyValuePair<string, string>> BuildMpvProperties(SubtitleStyleSnapshot style)
    {
        var font = NormalizeFont(style.Font);
        var fontsDirectory = NormalizeFontsDirectory(style.FontsDirectory);
        var properties = new List<KeyValuePair<string, string>>
        {
            new("sub-ass-override", NormalizeStyleOverride(style.StyleOverride)),
            new("sub-scale", FormatNumber(NormalizeScale(style.Scale))),
            new("sub-color", NormalizeColor(style.Color)),
            new("sub-border-size", FormatNumber(NormalizeBorderSize(style.BorderSize))),
            new("sub-bold", style.Bold ? "yes" : "no"),
        };
        if (fontsDirectory.Length > 0)
        {
            properties.Insert(0, new("sub-fonts-dir", fontsDirectory));
        }
        if (font.Length > 0)
        {
            properties.Insert(0, new("sub-font", font));
        }
        return properties;
    }

    private static string FormatNumber(double value) =>
        value.ToString("0.0##", CultureInfo.InvariantCulture);
}
