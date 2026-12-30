using System.Text.Json;
using System.Text.Json.Serialization;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

/// <summary>
/// 节目专属设置覆盖（稀疏模型）：字段全为 null 表示跟随全局，非 null 表示本节目自定义。
/// 新增可覆盖项只需增加可空字段；JSON 反序列化忽略未知字段以保持前向兼容。
/// </summary>
public sealed record ShowOverrideSettings
{
    public double? DanmakuOpacity { get; init; }
    public double? DanmakuFontSize { get; init; }
    public double? DanmakuDisplayArea { get; init; }
    public double? DanmakuSpeedMultiplier { get; init; }
    public double? DanmakuStrokeWidth { get; init; }
    public double? DanmakuTimeOffsetSec { get; init; }
    public int? DanmakuMaxOnScreen { get; init; }
    public bool? DanmakuHideScroll { get; init; }
    public bool? DanmakuHideTop { get; init; }
    public bool? DanmakuHideBottom { get; init; }
    public string? DanmakuMatchPriority { get; init; }

    public bool IsEmpty() =>
        DanmakuOpacity is null &&
        DanmakuFontSize is null &&
        DanmakuDisplayArea is null &&
        DanmakuSpeedMultiplier is null &&
        DanmakuStrokeWidth is null &&
        DanmakuTimeOffsetSec is null &&
        DanmakuMaxOnScreen is null &&
        DanmakuHideScroll is null &&
        DanmakuHideTop is null &&
        DanmakuHideBottom is null &&
        string.IsNullOrWhiteSpace(DanmakuMatchPriority);

    /// <summary>把本节目覆盖叠加到全局弹幕设置：覆盖字段非 null 用覆盖值，归一化由全局设置模型统一裁剪。</summary>
    public DanmakuSettings ApplyTo(DanmakuSettings global)
    {
        ArgumentNullException.ThrowIfNull(global);
        var effective = global.Clone();
        if (DanmakuOpacity is double opacity) effective.Opacity = opacity;
        if (DanmakuFontSize is double fontSize) effective.FontSize = fontSize;
        if (DanmakuDisplayArea is double displayArea) effective.DisplayArea = displayArea;
        if (DanmakuSpeedMultiplier is double speed) effective.SpeedMultiplier = speed;
        if (DanmakuStrokeWidth is double stroke) effective.StrokeWidth = stroke;
        if (DanmakuTimeOffsetSec is double offset) effective.TimeOffsetSec = offset;
        if (DanmakuMaxOnScreen is int maxOnScreen) effective.MaxOnScreen = maxOnScreen;
        if (DanmakuHideScroll is bool hideScroll) effective.HideScroll = hideScroll;
        if (DanmakuHideTop is bool hideTop) effective.HideTop = hideTop;
        if (DanmakuHideBottom is bool hideBottom) effective.HideBottom = hideBottom;
        if (!string.IsNullOrWhiteSpace(DanmakuMatchPriority)) effective.MatchPriority = DanmakuMatchPriority;
        effective.Normalize();
        return effective;
    }
}

/// <summary>
/// 节目覆盖身份键：有 TMDB 的番剧跨库共用一份，否则按单库 + 番剧目录路径区分。
/// 只构造与匹配，不反解析。
/// </summary>
public static class ShowOverrideIdentity
{
    public const int MaxKeyLength = 4096;

    public static string Tmdb(long tmdbId) => "tmdb:" + tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string Anchor(string libraryId, string showPath) => $"show:{libraryId}:{showPath}";

    public static string KeyFor(long? tmdbId, string? libraryId, string? showPath)
    {
        if (tmdbId is > 0) return Tmdb(tmdbId.Value);
        var library = (libraryId ?? string.Empty).Trim();
        var path = (showPath ?? string.Empty).Trim();
        var key = Anchor(library, path);
        return key.Length > MaxKeyLength ? key[..MaxKeyLength] : key;
    }
}

/// <summary>节目覆盖的单个可编辑字段；用于跨窗口/异步编辑按字段合并写入，避免整段快照互相覆盖。</summary>
public enum ShowOverrideField
{
    Opacity,
    FontSize,
    DisplayArea,
    SpeedMultiplier,
    StrokeWidth,
    TimeOffsetSec,
    MaxOnScreen,
    HideScroll,
    HideTop,
    HideBottom,
    MatchPriority,
}

/// <summary>单字段补丁：数值/整型/布尔/文本为 null 表示清除该字段覆盖（恢复跟随全局）。</summary>
public sealed record ShowOverridePatch(
    ShowOverrideField Field,
    double? Number = null,
    int? Integer = null,
    bool? Flag = null,
    string? Text = null);

public static class ShowOverrideOperations
{
    /// <summary>把补丁依次应用到已有覆盖；未出现在补丁中的字段保持不变。</summary>
    public static ShowOverrideSettings ApplyPatches(
        ShowOverrideSettings current,
        IEnumerable<ShowOverridePatch> patches)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(patches);
        var result = current;
        foreach (var patch in patches)
        {
            result = patch.Field switch
            {
                ShowOverrideField.Opacity => result with { DanmakuOpacity = patch.Number },
                ShowOverrideField.FontSize => result with { DanmakuFontSize = patch.Number },
                ShowOverrideField.DisplayArea => result with { DanmakuDisplayArea = patch.Number },
                ShowOverrideField.SpeedMultiplier => result with { DanmakuSpeedMultiplier = patch.Number },
                ShowOverrideField.StrokeWidth => result with { DanmakuStrokeWidth = patch.Number },
                ShowOverrideField.TimeOffsetSec => result with { DanmakuTimeOffsetSec = patch.Number },
                ShowOverrideField.MaxOnScreen => result with { DanmakuMaxOnScreen = patch.Integer },
                ShowOverrideField.HideScroll => result with { DanmakuHideScroll = patch.Flag },
                ShowOverrideField.HideTop => result with { DanmakuHideTop = patch.Flag },
                ShowOverrideField.HideBottom => result with { DanmakuHideBottom = patch.Flag },
                ShowOverrideField.MatchPriority => result with
                {
                    DanmakuMatchPriority = string.IsNullOrWhiteSpace(patch.Text) ? null : patch.Text,
                },
                _ => result,
            };
        }
        return result;
    }

    /// <summary>把稀疏覆盖 overlay 的非空字段叠加到 baseSettings 上；两边均不被修改。</summary>
    public static ShowOverrideSettings Overlay(
        ShowOverrideSettings? baseSettings,
        ShowOverrideSettings? overlay)
    {
        var merged = baseSettings ?? new ShowOverrideSettings();
        if (overlay is null) return merged;
        return merged with
        {
            DanmakuOpacity = overlay.DanmakuOpacity ?? merged.DanmakuOpacity,
            DanmakuFontSize = overlay.DanmakuFontSize ?? merged.DanmakuFontSize,
            DanmakuDisplayArea = overlay.DanmakuDisplayArea ?? merged.DanmakuDisplayArea,
            DanmakuSpeedMultiplier = overlay.DanmakuSpeedMultiplier ?? merged.DanmakuSpeedMultiplier,
            DanmakuStrokeWidth = overlay.DanmakuStrokeWidth ?? merged.DanmakuStrokeWidth,
            DanmakuTimeOffsetSec = overlay.DanmakuTimeOffsetSec ?? merged.DanmakuTimeOffsetSec,
            DanmakuMaxOnScreen = overlay.DanmakuMaxOnScreen ?? merged.DanmakuMaxOnScreen,
            DanmakuHideScroll = overlay.DanmakuHideScroll ?? merged.DanmakuHideScroll,
            DanmakuHideTop = overlay.DanmakuHideTop ?? merged.DanmakuHideTop,
            DanmakuHideBottom = overlay.DanmakuHideBottom ?? merged.DanmakuHideBottom,
            DanmakuMatchPriority = string.IsNullOrWhiteSpace(overlay.DanmakuMatchPriority)
                ? merged.DanmakuMatchPriority
                : overlay.DanmakuMatchPriority,
        };
    }
}

/// <summary>节目覆盖 JSON 编解码：稀疏输出（null 字段省略），损坏内容降级为 null。</summary>
public static class ShowOverrideJson
{
    public static string Encode(ShowOverrideSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return JsonSerializer.Serialize(settings, ShowOverrideJsonContext.Default.ShowOverrideSettings);
    }

    public static ShowOverrideSettings? Decode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Length > 16_384) return null;
        try
        {
            return JsonSerializer.Deserialize(raw, ShowOverrideJsonContext.Default.ShowOverrideSettings);
        }
        catch
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ShowOverrideSettings))]
internal partial class ShowOverrideJsonContext : JsonSerializerContext
{
}
