using System.Text;
using System.Text.Json;

namespace UnUPlayer.App.Services;

/// <summary>
/// 主题方案的 JSON 导入导出：与界面风格选择器 (windows-ui-style-picker) 的
/// ui-style-scheme v1 结构互通，同时接受 tokens 展开的扁平结构。
/// </summary>
public static class ThemeScheme
{
    public const string AppName = "UnU-Player for Windows";
    public const string Kind = "ui-style-scheme";
    public const int Version = 1;

    private static readonly string[] Modes = ["dark", "light", "system"];
    private static readonly string[] Materials = ["mica", "acrylic", "solid", "gradient"];
    private static readonly string[] Densities = ["compact", "standard", "relaxed"];
    private static readonly string[] Navs = ["sidebar", "top"];
    private static readonly string[] Fonts = ["modern", "rounded", "editorial"];
    private static readonly string[] Cards = ["soft", "outline", "glass"];
    private static readonly string[] Motions = ["subtle", "standard", "expressive"];
    private static readonly string[] Players = ["gradient", "glass", "minimal"];

    public static string ExportJson(ThemeSettings theme)
    {
        var preset = ThemePresets.All.FirstOrDefault(p => string.Equals(p.Id, theme.PresetId, StringComparison.OrdinalIgnoreCase));
        var basePreset = preset?.Id ?? ThemePresets.DefaultId;
        var presetName = preset?.Name ?? "自定义";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("app", AppName);
            writer.WriteString("kind", Kind);
            writer.WriteNumber("version", Version);
            writer.WriteString("preset", presetName);
            writer.WriteString("basePreset", basePreset);
            writer.WriteStartObject("tokens");
            writer.WriteString("mode", theme.Mode);
            writer.WriteString("accent", theme.Accent.ToUpperInvariant());
            writer.WriteString("accent2", theme.Accent2.ToUpperInvariant());
            writer.WriteString("bg", theme.Background.ToUpperInvariant());
            writer.WriteString("material", theme.Material);
            writer.WriteNumber("glass", theme.Glass);
            writer.WriteNumber("radius", theme.Radius);
            writer.WriteString("density", theme.Density);
            writer.WriteString("nav", theme.Nav);
            writer.WriteString("font", theme.Font);
            writer.WriteString("card", theme.Card);
            writer.WriteString("motion", theme.Motion);
            writer.WriteString("player", theme.Player);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// 解析主题方案 JSON。缺失字段沿用 fallback；出现类型/取值非法的字段时返回 false 并给出原因。
    /// 接受 picker 的 {"tokens":{...}} 与展开的扁平对象；已识别到至少一个主题字段才视为成功。
    /// </summary>
    public static bool TryImportJson(string json, ThemeSettings fallback, out ThemeSettings? result, out string error)
    {
        result = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "主题 JSON 为空";
            return false;
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            error = $"JSON 格式无效: {ex.Message}";
            return false;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "主题 JSON 顶层必须是对象";
                return false;
            }
            var source = root;
            if (TryGetProperty(root, "tokens", out var tokens))
            {
                if (tokens.ValueKind != JsonValueKind.Object)
                {
                    error = "tokens 必须是对象";
                    return false;
                }
                source = tokens;
            }

            var theme = Clone(fallback);
            var recognized = 0;
            try
            {
                var mode = ReadString(source, "mode");
                if (mode is not null)
                {
                    if (!Modes.Contains(mode)) { error = $"mode 取值无效: {mode}"; return false; }
                    theme.Mode = mode;
                    recognized++;
                }
                var accent = ReadString(source, "accent");
                if (accent is not null)
                {
                    if (!ThemePresets.IsHex(accent)) { error = $"accent 颜色无效: {accent}"; return false; }
                    theme.Accent = accent.ToUpperInvariant();
                    recognized++;
                }
                var accent2 = ReadString(source, "accent2");
                if (accent2 is not null)
                {
                    if (!ThemePresets.IsHex(accent2)) { error = $"accent2 颜色无效: {accent2}"; return false; }
                    theme.Accent2 = accent2.ToUpperInvariant();
                    recognized++;
                }
                var bg = ReadString(source, "bg") ?? ReadString(source, "background");
                if (bg is not null)
                {
                    if (!ThemePresets.IsHex(bg)) { error = $"bg 颜色无效: {bg}"; return false; }
                    theme.Background = bg.ToUpperInvariant();
                    recognized++;
                }
                var material = ReadString(source, "material");
                if (material is not null)
                {
                    if (!Materials.Contains(material)) { error = $"material 取值无效: {material}"; return false; }
                    theme.Material = material;
                    recognized++;
                }
                var glass = ReadNumber(source, "glass");
                if (glass is not null)
                {
                    theme.Glass = (int)Math.Round(Math.Clamp(glass.Value, 0, 100));
                    recognized++;
                }
                var radius = ReadNumber(source, "radius");
                if (radius is not null)
                {
                    theme.Radius = Math.Round(Math.Clamp(radius.Value, 0, 24));
                    recognized++;
                }
                var density = ReadString(source, "density");
                if (density is not null)
                {
                    if (!Densities.Contains(density)) { error = $"density 取值无效: {density}"; return false; }
                    theme.Density = density;
                    recognized++;
                }
                var nav = ReadString(source, "nav");
                if (nav is not null)
                {
                    if (!Navs.Contains(nav)) { error = $"nav 取值无效: {nav}"; return false; }
                    theme.Nav = nav;
                    recognized++;
                }
                var font = ReadString(source, "font");
                if (font is not null)
                {
                    if (!Fonts.Contains(font)) { error = $"font 取值无效: {font}"; return false; }
                    theme.Font = font;
                    recognized++;
                }
                var card = ReadString(source, "card");
                if (card is not null)
                {
                    if (!Cards.Contains(card)) { error = $"card 取值无效: {card}"; return false; }
                    theme.Card = card;
                    recognized++;
                }
                var motion = ReadString(source, "motion");
                if (motion is not null)
                {
                    if (!Motions.Contains(motion)) { error = $"motion 取值无效: {motion}"; return false; }
                    theme.Motion = motion;
                    recognized++;
                }
                var player = ReadString(source, "player");
                if (player is not null)
                {
                    if (!Players.Contains(player)) { error = $"player 取值无效: {player}"; return false; }
                    theme.Player = player;
                    recognized++;
                }
            }
            catch (ThemeFieldException ex)
            {
                error = ex.Message;
                return false;
            }
            if (recognized == 0)
            {
                error = "未找到可识别的主题字段";
                return false;
            }

            // 预设归属：与命名预设完全一致时恢复预设 id，否则视为自定义。
            var matched = ThemePresets.All.FirstOrDefault(p => Matches(theme, p));
            theme.PresetId = matched?.Id ?? "custom";
            theme.Normalize();
            result = theme;
            return true;
        }
    }

    private static ThemeSettings Clone(ThemeSettings source) => new()
    {
        PresetId = source.PresetId,
        Mode = source.Mode,
        Background = source.Background,
        Accent = source.Accent,
        Accent2 = source.Accent2,
        Material = source.Material,
        Glass = source.Glass,
        Radius = source.Radius,
        Density = source.Density,
        Nav = source.Nav,
        Font = source.Font,
        Card = source.Card,
        Motion = source.Motion,
        Player = source.Player,
    };

    private static bool Matches(ThemeSettings theme, ThemePreset preset) =>
        string.Equals(theme.Mode, preset.Mode, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Background, preset.Background, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Accent, preset.Accent, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Accent2, preset.Accent2, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Material, preset.Material, StringComparison.OrdinalIgnoreCase)
        && theme.Glass == preset.Glass
        && Math.Abs(theme.Radius - preset.Radius) < 0.01
        && string.Equals(theme.Density, preset.Density, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Nav, preset.Nav, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Font, preset.Font, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Card, preset.Card, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Motion, preset.Motion, StringComparison.OrdinalIgnoreCase)
        && string.Equals(theme.Player, preset.Player, StringComparison.OrdinalIgnoreCase);

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var element)) return null;
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ThemeFieldException($"{name} 必须是字符串");
        }
        return element.GetString() ?? string.Empty;
    }

    private static double? ReadNumber(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var element)) return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value))
        {
            throw new ThemeFieldException($"{name} 必须是数字");
        }
        return value;
    }

    private sealed class ThemeFieldException(string message) : Exception(message);
}
