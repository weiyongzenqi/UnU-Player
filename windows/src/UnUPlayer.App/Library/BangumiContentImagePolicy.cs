using UnUPlayer.App.Network;

namespace UnUPlayer.App.Library;

public enum BangumiImageUrlPolicy
{
    Reject,
    ClickToLoad,
    AutoLoad,
}

/// <summary>评论正文图片 URL 策略：官方案例域名 HTTPS 自动加载，其他合法 http(s) 外链点击加载，非法地址拒绝。</summary>
public static class BangumiContentImagePolicy
{
    public const int MaxUrlChars = 2048;
    public const string OfficialImageBaseUrl = "https://lain.bgm.tv";
    private static readonly string[] AutoLoadHosts = ["lain.bgm.tv"];

    public static string? Normalize(string? value)
    {
        var endpoints = BangumiEndpointPolicy.ResolveCurrent(out var snapshot);
        return Normalize(value, snapshot, endpoints);
    }

    public static string? Normalize(string? value, GatewayRuntimeSnapshot snapshot) =>
        Normalize(value, snapshot, BangumiEndpointPolicy.Current);

    public static string? Normalize(
        string? value, GatewayRuntimeSnapshot snapshot, BangumiEndpointConfig endpoints)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(endpoints);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Any(char.IsControl)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > MaxUrlChars) return null;
        if (trimmed.Contains('#') || trimmed.Contains('\\') || trimmed.Any(char.IsWhiteSpace)) return null;
        if (HasAtSignInAuthority(trimmed)) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!uri.IsDefaultPort && !BangumiEndpointPolicy.IsTrustedImageEndpoint(uri, endpoints, snapshot))
        {
            return null;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        var normalized = uri.AbsoluteUri;
        return normalized.Length <= MaxUrlChars ? normalized : null;
    }

    public static BangumiImageUrlPolicy Classify(string? value)
    {
        var endpoints = BangumiEndpointPolicy.ResolveCurrent(out var snapshot);
        return Classify(value, snapshot, endpoints);
    }

    public static BangumiImageUrlPolicy Classify(string? value, GatewayRuntimeSnapshot snapshot) =>
        Classify(value, snapshot, BangumiEndpointPolicy.Current);

    public static BangumiImageUrlPolicy Classify(
        string? value, GatewayRuntimeSnapshot snapshot, BangumiEndpointConfig endpoints)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(endpoints);
        var normalized = Normalize(value, snapshot, endpoints);
        if (normalized is null) return BangumiImageUrlPolicy.Reject;
        var uri = new Uri(normalized);
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return BangumiImageUrlPolicy.ClickToLoad;
        var autoLoad = endpoints.Preset switch
        {
            BangumiSourcePreset.Custom =>
                BangumiEndpointPolicy.IsTrustedImageEndpoint(uri, endpoints, snapshot),
            _ => AutoLoadHosts.Any(host => string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase)) ||
                GatewayEndpointResolver.IsGatewayImageUrl(uri, snapshot),
        };
        return autoLoad ? BangumiImageUrlPolicy.AutoLoad : BangumiImageUrlPolicy.ClickToLoad;
    }

    /// <summary>按当前 Bangumi 图片端点生成表情图片地址；未知表情码返回 null 由界面回落文本。</summary>
    public static string? EmojiImageUrl(string? code)
    {
        var endpoints = BangumiEndpointPolicy.ResolveCurrent(out var snapshot);
        return EmojiImageUrl(code, snapshot, endpoints);
    }

    public static string? EmojiImageUrl(string? code, GatewayRuntimeSnapshot snapshot) =>
        EmojiImageUrl(code, snapshot, BangumiEndpointPolicy.Current);

    public static string? EmojiImageUrl(
        string? code, GatewayRuntimeSnapshot snapshot, BangumiEndpointConfig endpoints)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(endpoints);
        if (BangumiEmojiCatalog.ImagePath(code) is not { } path) return null;
        var imageBase = (endpoints.IsGateway
            ? GatewayEndpointResolver.BangumiImageBaseUrl(snapshot)
            : endpoints.ImageBaseUrl).TrimEnd('/');
        return Normalize($"{imageBase}/{path}", snapshot, endpoints);
    }

    public static string HostLabel(string? value)
    {
        var normalized = Normalize(value);
        return normalized is null ? "外链" : new Uri(normalized).Host;
    }

    private static bool HasAtSignInAuthority(string url)
    {
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return false;
        var start = scheme + 3;
        var end = url.Length;
        var slash = url.IndexOf('/', start);
        if (slash >= 0) end = Math.Min(end, slash);
        var query = url.IndexOf('?', start);
        if (query >= 0) end = Math.Min(end, query);
        var fragment = url.IndexOf('#', start);
        if (fragment >= 0) end = Math.Min(end, fragment);
        return end > start && url.AsSpan(start, end - start).Contains('@');
    }
}
