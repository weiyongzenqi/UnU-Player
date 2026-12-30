using System.Text.Json.Serialization;
using UnUPlayer.App.Library;

namespace UnUPlayer.App.Services;

/// <summary>Bangumi 数据源预设与自定义端点设置；自定义镜像在未确认风险前由运行期解析回退到网关。</summary>
public sealed class BangumiSourceSettings
{
    public const string PresetGateway = "gateway";
    public const string PresetOfficial = "official";
    public const string PresetCustom = "custom";
    public const int MaxUrlChars = 512;
    public const int MaxAcceptanceChars = 2048;
    public const string DefaultSiteBaseUrl = "https://bgm.tv";
    public const string DefaultApiBaseUrl = "https://api.bgm.tv";
    public const string DefaultNextApiBaseUrl = "https://next.bgm.tv/p1";
    public const string DefaultImageBaseUrl = "https://lain.bgm.tv";

    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string Preset { get; set; } = PresetGateway;

    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string CustomSiteBaseUrl { get; set; } = DefaultSiteBaseUrl;

    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string CustomApiBaseUrl { get; set; } = DefaultApiBaseUrl;

    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string CustomNextApiBaseUrl { get; set; } = DefaultNextApiBaseUrl;

    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string CustomImageBaseUrl { get; set; } = DefaultImageBaseUrl;

    /// <summary>已确认风险的自定义端点 identity；任一端点变化后需重新确认。</summary>
    [JsonConverter(typeof(TolerantStringJsonConverter))]
    public string ThirdPartyDisclaimerAcceptedFor { get; set; } = string.Empty;

    public void Normalize()
    {
        Preset = NormalizePreset(Preset);
        CustomSiteBaseUrl = NormalizeUrl(CustomSiteBaseUrl, MaxUrlChars, DefaultSiteBaseUrl);
        CustomApiBaseUrl = NormalizeUrl(CustomApiBaseUrl, MaxUrlChars, string.Empty);
        CustomNextApiBaseUrl = NormalizeUrl(CustomNextApiBaseUrl, MaxUrlChars, string.Empty);
        CustomImageBaseUrl = NormalizeUrl(CustomImageBaseUrl, MaxUrlChars, string.Empty);
        ThirdPartyDisclaimerAcceptedFor = Sanitize(
            ThirdPartyDisclaimerAcceptedFor, MaxAcceptanceChars, string.Empty);
    }

    internal static string NormalizePreset(string? value)
    {
        var preset = (value ?? string.Empty).Trim().ToLowerInvariant();
        return preset switch
        {
            PresetOfficial => PresetOfficial,
            PresetCustom => PresetCustom,
            _ => PresetGateway,
        };
    }

    private static string Sanitize(string? value, int maxChars, string fallback)
    {
        var text = value ?? string.Empty;
        if (text.Any(char.IsControl) || text.Trim().Length > maxChars) return fallback;
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? fallback : trimmed;
    }

    private static string NormalizeUrl(string? value, int maxChars, string fallback)
    {
        var raw = Sanitize(value, maxChars, fallback);
        return BangumiEndpointPolicy.TryNormalizeBaseUrl(raw, out var normalized, out _) ? normalized : raw;
    }
}
