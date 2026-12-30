using System.Text.Json;
using System.Text.Json.Nodes;

namespace UnUPlayer.App.Library;

/// <summary>
/// Windows 与 Android 的节目覆盖 JSON 桥接：
/// 两端字段名一致，但 Windows 的 <c>danmakuMatchPriority</c> 是文本、Android 是字符串数组，
/// 且 Android 另有字幕/音轨字段。跨端导入导出只保留 Windows 能应用的弹幕字段。
/// </summary>
internal static class LibraryOverrideBridge
{
    internal static string? ToAndroidJson(string? windowsJson)
    {
        var settings = ShowOverrideJson.Decode(windowsJson);
        if (settings is null || settings.IsEmpty()) return null;
        var obj = new JsonObject();
        if (settings.DanmakuOpacity is { } opacity) obj["danmakuOpacity"] = opacity;
        if (settings.DanmakuFontSize is { } fontSize) obj["danmakuFontSize"] = fontSize;
        if (settings.DanmakuDisplayArea is { } area) obj["danmakuDisplayArea"] = area;
        if (settings.DanmakuSpeedMultiplier is { } speed) obj["danmakuSpeedMultiplier"] = speed;
        if (settings.DanmakuStrokeWidth is { } stroke) obj["danmakuStrokeWidth"] = stroke;
        if (settings.DanmakuTimeOffsetSec is { } offset) obj["danmakuTimeOffsetSec"] = offset;
        if (settings.DanmakuMaxOnScreen is { } maxOnScreen) obj["danmakuMaxOnScreen"] = maxOnScreen;
        if (settings.DanmakuHideScroll is { } hideScroll) obj["danmakuHideScroll"] = hideScroll;
        if (settings.DanmakuHideTop is { } hideTop) obj["danmakuHideTop"] = hideTop;
        if (settings.DanmakuHideBottom is { } hideBottom) obj["danmakuHideBottom"] = hideBottom;
        if (!string.IsNullOrWhiteSpace(settings.DanmakuMatchPriority))
        {
            var array = new JsonArray();
            foreach (var item in settings.DanmakuMatchPriority.Split(
                [',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                array.Add(item);
            }
            if (array.Count > 0) obj["danmakuMatchPriority"] = array;
        }
        return obj.Count == 0 ? null : obj.ToJsonString();
    }

    internal static string? ToWindowsJson(string? androidJson)
    {
        if (string.IsNullOrWhiteSpace(androidJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(androidJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var settings = new ShowOverrideSettings
            {
                DanmakuOpacity = ReadDouble(root, "danmakuOpacity"),
                DanmakuFontSize = ReadDouble(root, "danmakuFontSize"),
                DanmakuDisplayArea = ReadDouble(root, "danmakuDisplayArea"),
                DanmakuSpeedMultiplier = ReadDouble(root, "danmakuSpeedMultiplier"),
                DanmakuStrokeWidth = ReadDouble(root, "danmakuStrokeWidth"),
                DanmakuTimeOffsetSec = ReadDouble(root, "danmakuTimeOffsetSec"),
                DanmakuMaxOnScreen = ReadInt(root, "danmakuMaxOnScreen"),
                DanmakuHideScroll = ReadBool(root, "danmakuHideScroll"),
                DanmakuHideTop = ReadBool(root, "danmakuHideTop"),
                DanmakuHideBottom = ReadBool(root, "danmakuHideBottom"),
                DanmakuMatchPriority = ReadPriority(root),
            };
            return settings.IsEmpty() ? null : ShowOverrideJson.Encode(settings);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadPriority(JsonElement root)
    {
        if (!root.TryGetProperty("danmakuMatchPriority", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string>();
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) return null;
                var text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text)) items.Add(text.Trim());
            }
            return items.Count == 0 ? null : string.Join(",", items);
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        return null;
    }

    private static double? ReadDouble(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number) return null;
        return value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
    }

    private static int? ReadInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number) return null;
        return value.TryGetInt32(out var number) ? number : null;
    }

    private static bool? ReadBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}
