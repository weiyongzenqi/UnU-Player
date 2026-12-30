using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Library;

public enum BangumiSourcePreset
{
    Gateway,
    Official,
    Custom,
}

/// <summary>一次解析得到的 Bangumi 数据源端点；网关预设的地址由当前网关运行期快照推导。</summary>
public sealed record BangumiEndpointConfig(
    BangumiSourcePreset Preset,
    string SiteBaseUrl,
    string ApiBaseUrl,
    string NextApiBaseUrl,
    string ImageBaseUrl)
{
    public static BangumiEndpointConfig Official { get; } = new(
        BangumiSourcePreset.Official,
        BangumiSourceSettings.DefaultSiteBaseUrl,
        BangumiSourceSettings.DefaultApiBaseUrl,
        BangumiSourceSettings.DefaultNextApiBaseUrl,
        BangumiSourceSettings.DefaultImageBaseUrl);

    public bool IsGateway => Preset == BangumiSourcePreset.Gateway;

    public string PresetName => Preset switch
    {
        BangumiSourcePreset.Official => "OFFICIAL",
        BangumiSourcePreset.Custom => "CUSTOM",
        _ => "GATEWAY",
    };

    public string SourceLabel => Preset switch
    {
        BangumiSourcePreset.Official => "Bangumi 官方",
        BangumiSourcePreset.Custom => "自定义 Bangumi 镜像",
        _ => "UnU Gateway转发bangumi",
    };

    /// <summary>与 Android 兼容的来源身份串：预设名与四个端点拼接，用于第三方风险确认。</summary>
    public string Identity => $"{PresetName}|{SiteBaseUrl}|{ApiBaseUrl}|{NextApiBaseUrl}|{ImageBaseUrl}";
}

/// <summary>
/// Bangumi 数据源运行期策略：默认走网关；官方直连与已确认风险的自定义镜像使用官方路由风格直连。
/// 所有自定义地址只允许 HTTPS，禁止凭据、查询参数与片段；损坏或未确认的配置回退网关。
/// </summary>
public static class BangumiEndpointPolicy
{
    private sealed record SourceSnapshot(
        string Preset,
        string SiteBaseUrl,
        string ApiBaseUrl,
        string NextApiBaseUrl,
        string ImageBaseUrl,
        string AcceptedFor);

    private static readonly SourceSnapshot DefaultSource = new(
        BangumiSourceSettings.PresetGateway,
        BangumiSourceSettings.DefaultSiteBaseUrl,
        BangumiSourceSettings.DefaultApiBaseUrl,
        BangumiSourceSettings.DefaultNextApiBaseUrl,
        BangumiSourceSettings.DefaultImageBaseUrl,
        string.Empty);

    private static SourceSnapshot _source = DefaultSource;
    private static long _version;

    /// <summary>数据源配置代次；设置切换后递增，供缓存与搜索索引隔离旧来源结果。</summary>
    public static long Version => Interlocked.Read(ref _version);

    public static BangumiEndpointConfig Current => ResolveCurrent(out _);

    /// <summary>用同一个网关快照解析当前 Bangumi 端点，避免调用方重复读取快照造成错配。</summary>
    internal static BangumiEndpointConfig ResolveCurrent(out GatewayRuntimeSnapshot gateway)
    {
        gateway = GatewayConnectionPolicy.Snapshot;
        return Resolve(Volatile.Read(ref _source), gateway);
    }

    public static BangumiEndpointConfig Resolve(BangumiSourceSettings settings) =>
        Resolve(Capture(settings), GatewayConnectionPolicy.Snapshot);

    public static BangumiEndpointConfig Resolve(
        BangumiSourceSettings settings, GatewayRuntimeSnapshot gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        return Resolve(Capture(settings), gateway);
    }

    public static void ApplyFromSettings(BangumiSourceSettings settings)
    {
        Volatile.Write(ref _source, Capture(settings));
        Interlocked.Increment(ref _version);
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref _source, DefaultSource);
        Interlocked.Increment(ref _version);
    }

    /// <summary>按指定网关快照解析出网关预设的 Bangumi 端点（测试与客户端构造使用）。</summary>
    public static BangumiEndpointConfig GatewayConfig(GatewayRuntimeSnapshot gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var api = GatewayEndpointResolver.BangumiApiBaseUrl(gateway);
        return new BangumiEndpointConfig(
            BangumiSourcePreset.Gateway,
            BangumiSourceSettings.DefaultSiteBaseUrl,
            api,
            api,
            GatewayEndpointResolver.BangumiImageBaseUrl(gateway));
    }

    public static string? ValidateCustomEndpoints(
        string? siteBaseUrl,
        string? apiBaseUrl,
        string? nextApiBaseUrl,
        string? imageBaseUrl)
    {
        if (!TryNormalizeBaseUrl(siteBaseUrl, out _, out var siteError)) return "站点地址：" + siteError;
        if (!TryNormalizeBaseUrl(apiBaseUrl, out _, out var apiError)) return "v0 API 地址：" + apiError;
        if (!TryNormalizeBaseUrl(nextApiBaseUrl, out _, out var nextError)) return "Next API 地址：" + nextError;
        if (!TryNormalizeBaseUrl(imageBaseUrl, out _, out var imageError)) return "图片地址：" + imageError;
        return null;
    }

    /// <summary>校验并规范化 HTTPS 基础地址：拒绝空白、控制字符、反斜杠、账号密码、查询串与片段。</summary>
    public static bool TryNormalizeBaseUrl(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "不能为空";
            return false;
        }
        if (trimmed.Length > BangumiSourceSettings.MaxUrlChars)
        {
            error = $"长度不能超过 {BangumiSourceSettings.MaxUrlChars} 个字符";
            return false;
        }
        if (trimmed.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == '\\'))
        {
            error = "不能包含空白、控制字符或反斜杠";
            return false;
        }
        if (trimmed.Contains('?') || trimmed.Contains('#'))
        {
            error = "不能包含查询参数或片段";
            return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) ||
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(parsed.Host))
        {
            error = "必须使用 https:// 且包含主机名";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo) || trimmed.Contains('@'))
        {
            error = "不能包含账号密码";
            return false;
        }
        var value = trimmed.TrimEnd('/');
        if (value.Length <= "https://".Length)
        {
            error = "缺少主机名";
            return false;
        }
        normalized = value;
        return true;
    }

    /// <summary>将图片地址按当前 Bangumi 数据源映射：网关走网关代理，自定义镜像把 lain 图床改写到图片端点。</summary>
    public static string? MapImageUrl(
        string? value, BangumiEndpointConfig endpoints, GatewayRuntimeSnapshot gateway)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(gateway);
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (endpoints.Preset == BangumiSourcePreset.Gateway)
            return GatewayEndpointResolver.MapBangumiImageUrl(trimmed, gateway);
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return null;
        if (endpoints.Preset == BangumiSourcePreset.Official) return uri.AbsoluteUri;
        if (IsWithinImageBase(uri, endpoints.ImageBaseUrl)) return uri.AbsoluteUri;
        if (IsOfficialLainImage(uri))
        {
            var imageBase = endpoints.ImageBaseUrl.TrimEnd('/');
            return imageBase + uri.AbsolutePath + uri.Query;
        }
        return uri.AbsoluteUri;
    }

    /// <summary>判断 URL 是否属于当前 Bangumi 数据源的受信任图片端点。</summary>
    public static bool IsTrustedImageEndpoint(
        Uri uri, BangumiEndpointConfig endpoints, GatewayRuntimeSnapshot gateway)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(gateway);
        if (uri is null || !uri.IsAbsoluteUri || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }
        if (endpoints.Preset == BangumiSourcePreset.Gateway)
        {
            return GatewayEndpointResolver.IsGatewayImageUrl(uri, gateway) || IsOfficialLainImage(uri);
        }
        if (endpoints.Preset == BangumiSourcePreset.Official) return IsOfficialLainImage(uri);
        if (!Uri.TryCreate(endpoints.ImageBaseUrl, UriKind.Absolute, out var baseUri) ||
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return string.Equals(uri.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            uri.Port == baseUri.Port;
    }

    private static BangumiEndpointConfig Resolve(SourceSnapshot source, GatewayRuntimeSnapshot gateway)
    {
        var preset = BangumiSourceSettings.NormalizePreset(source.Preset);
        if (preset == BangumiSourceSettings.PresetOfficial || preset == BangumiSourceSettings.PresetGateway)
        {
            return preset == BangumiSourceSettings.PresetOfficial
                ? BangumiEndpointConfig.Official
                : GatewayConfig(gateway);
        }
        var site = TryNormalizeBaseUrl(source.SiteBaseUrl, out var normalizedSite, out _)
            ? normalizedSite
            : BangumiSourceSettings.DefaultSiteBaseUrl;
        if (TryNormalizeBaseUrl(source.ApiBaseUrl, out var api, out _) &&
            TryNormalizeBaseUrl(source.NextApiBaseUrl, out var next, out _) &&
            TryNormalizeBaseUrl(source.ImageBaseUrl, out var image, out _))
        {
            var config = new BangumiEndpointConfig(BangumiSourcePreset.Custom, site, api, next, image);
            if (string.Equals(source.AcceptedFor, config.Identity, StringComparison.Ordinal)) return config;
        }
        return GatewayConfig(gateway);
    }

    private static SourceSnapshot Capture(BangumiSourceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new SourceSnapshot(
            BangumiSourceSettings.NormalizePreset(settings.Preset),
            Clean(settings.CustomSiteBaseUrl, BangumiSourceSettings.MaxUrlChars),
            Clean(settings.CustomApiBaseUrl, BangumiSourceSettings.MaxUrlChars),
            Clean(settings.CustomNextApiBaseUrl, BangumiSourceSettings.MaxUrlChars),
            Clean(settings.CustomImageBaseUrl, BangumiSourceSettings.MaxUrlChars),
            Clean(settings.ThirdPartyDisclaimerAcceptedFor, BangumiSourceSettings.MaxAcceptanceChars));
    }

    private static string Clean(string? value, int maxChars)
    {
        var text = value ?? string.Empty;
        if (text.Any(char.IsControl) || text.Trim().Length > maxChars) return string.Empty;
        return text.Trim();
    }

    private static bool IsOfficialLainImage(Uri uri)
    {
        if (!uri.IsDefaultPort ||
            !string.Equals(uri.Host, "lain.bgm.tv", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var path = uri.AbsolutePath;
        if (path.Length <= 1 || path[0] != '/' || path.Contains("..", StringComparison.Ordinal) ||
            path.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }
        return path.All(ch =>
            char.IsAsciiLetterOrDigit(ch) || ch is '/' or '.' or '-' or '_');
    }

    private static bool IsWithinImageBase(Uri uri, string imageBaseUrl)
    {
        if (!Uri.TryCreate(imageBaseUrl, UriKind.Absolute, out var baseUri)) return false;
        if (!string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != baseUri.Port)
        {
            return false;
        }
        var path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0) return true;
        return uri.AbsolutePath.Equals(path, StringComparison.Ordinal) ||
            uri.AbsolutePath.StartsWith(path + "/", StringComparison.Ordinal);
    }
}
