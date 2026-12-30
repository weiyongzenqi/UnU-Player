using UnUPlayer.App.Network;

namespace UnUPlayer.App.Library;

/// <summary>Bangumi 头像 URL 白名单与候选选择：只接受官方图床 HTTPS 地址，无凭据与片段，限制长度并优先 small。</summary>
public static class BangumiAvatarPolicy
{
    public const int MaxUrlChars = 1024;
    private static readonly string[] AllowedHosts = ["lain.bgm.tv"];

    public static string? SelectAvatarUrl(string? small, string? medium, string? large)
    {
        var endpoints = BangumiEndpointPolicy.ResolveCurrent(out var snapshot);
        return SelectAvatarUrl(small, medium, large, snapshot, endpoints);
    }

    public static string? SelectAvatarUrl(
        string? small,
        string? medium,
        string? large,
        GatewayRuntimeSnapshot snapshot) =>
        SelectAvatarUrl(small, medium, large, snapshot, BangumiEndpointPolicy.Current);

    public static string? SelectAvatarUrl(
        string? small,
        string? medium,
        string? large,
        GatewayRuntimeSnapshot snapshot,
        BangumiEndpointConfig endpoints) =>
        Normalize(small, snapshot, endpoints) ?? Normalize(medium, snapshot, endpoints) ??
        Normalize(large, snapshot, endpoints);

    public static bool IsAllowedAvatarUrl(string? value) => Normalize(value) is not null;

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
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        var normalized = uri.AbsoluteUri;
        if (normalized.Length > MaxUrlChars) return null;
        if (endpoints.Preset == BangumiSourcePreset.Custom)
        {
            return BangumiEndpointPolicy.IsTrustedImageEndpoint(uri, endpoints, snapshot)
                ? normalized
                : null;
        }
        if (AllowedHosts.Any(host => string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.IsDefaultPort ? normalized : null;
        }
        return GatewayEndpointResolver.IsGatewayImageUrl(uri, snapshot)
            ? normalized
            : null;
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
