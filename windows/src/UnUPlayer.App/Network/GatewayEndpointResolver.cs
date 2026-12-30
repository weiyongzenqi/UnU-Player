namespace UnUPlayer.App.Network;

/// <summary>
/// 网关模块端点解析与 URL 归属判断：自定义基础地址替换内置模块根，图片 URL 映射到网关 /bgm/i。
/// 所有判断基于传入的不可变运行期快照，避免选项与密钥跨代次混用。
/// </summary>
internal static class GatewayEndpointResolver
{
    public static string BangumiApiBaseUrl(GatewayRuntimeSnapshot snapshot) =>
        Resolve(snapshot, GatewayBuiltinConfig.BuiltinBangumiApiBaseUrl, "/bgm");

    public static string BangumiImageBaseUrl(GatewayRuntimeSnapshot snapshot) =>
        Resolve(snapshot, GatewayBuiltinConfig.BuiltinBangumiImageBaseUrl, "/bgm/i");

    public static string TmdbBaseUrl(GatewayRuntimeSnapshot snapshot) =>
        Resolve(snapshot, GatewayBuiltinConfig.BuiltinTmdbBaseUrl, "/tmdb");

    public static string DandanBaseUrl(GatewayRuntimeSnapshot snapshot) =>
        Resolve(snapshot, GatewayBuiltinConfig.BuiltinDandanBaseUrl, "/dandan");

    public static string Resolve(GatewayRuntimeSnapshot snapshot, string builtinUrl, string modulePath) =>
        GatewayConnectionPolicy.ResolveModuleUrl(snapshot, builtinUrl, modulePath);

    public static IReadOnlyList<string> EndpointBases(GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return
        [
            BangumiApiBaseUrl(snapshot),
            BangumiImageBaseUrl(snapshot),
            TmdbBaseUrl(snapshot),
            DandanBaseUrl(snapshot),
        ];
    }

    public static bool IsGatewayEndpointUrl(Uri? uri, GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        foreach (var baseUrl in EndpointBases(snapshot))
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)) continue;
            if (!string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)) continue;
            if (uri.Port != baseUri.Port) continue;
            if (IsPathWithin(uri.AbsolutePath, baseUri.AbsolutePath)) return true;
        }
        return false;
    }

    public static bool IsGatewayImageUrl(Uri? uri, GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!Uri.TryCreate(BangumiImageBaseUrl(snapshot), UriKind.Absolute, out var baseUri)) return false;
        if (!string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Port != baseUri.Port) return false;
        return IsPathWithin(uri.AbsolutePath, baseUri.AbsolutePath);
    }

    private static readonly string[] RewrittenGatewayImageMarkers = ["/i/pic/", "/i/img/smiles/"];

    internal static bool IsTmdbImageUrl(Uri uri, GatewayRuntimeSnapshot snapshot) =>
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.GetLeftPart(UriPartial.Path) == TmdbBaseUrl(snapshot).TrimEnd('/') + "/asset/tmdb" &&
        uri.Query.StartsWith("?path=%2Ft%2Fp%2F", StringComparison.OrdinalIgnoreCase) && !uri.Query.Contains('&');

    /// <summary>
    /// 把官方 lain.bgm.tv 图片地址与服务端按 bgmPublicBase 重写出的网关图片地址映射到当前网关图片端点；
    /// 已是当前网关图片或未知外链保持原样。仅映射 /pic/ 与 /img/smiles/ 路径，避免把未知路径送进网关图片白名单。
    /// </summary>
    public static string? MapBangumiImageUrl(string? value, GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return null;
        if (IsGatewayImageUrl(uri, snapshot)) return uri.AbsoluteUri;
        var imageBase = BangumiImageBaseUrl(snapshot).TrimEnd('/');
        if (string.Equals(uri.Host, "lain.bgm.tv", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort)
        {
            if (!IsAllowedBangumiImagePath(uri.AbsolutePath)) return uri.AbsoluteUri;
            return imageBase + uri.AbsolutePath + uri.Query;
        }
        if (TryExtractRewrittenGatewayImagePath(uri.AbsolutePath, out var suffix))
        {
            return imageBase + suffix + uri.Query;
        }
        return uri.AbsoluteUri;
    }

    private static bool IsAllowedBangumiImagePath(string path) =>
        path.StartsWith("/pic/", StringComparison.Ordinal) ||
        path.StartsWith("/img/smiles/", StringComparison.Ordinal);

    private static bool TryExtractRewrittenGatewayImagePath(string path, out string suffix)
    {
        foreach (var marker in RewrittenGatewayImageMarkers)
        {
            var index = path.IndexOf(marker, StringComparison.Ordinal);
            if (index < 2) continue;
            var prefixStart = path.LastIndexOf('/', index - 1);
            if (prefixStart < 0) continue;
            var prefix = path[(prefixStart + 1)..index];
            if (!IsValidModulePrefix(prefix)) continue;
            // marker 以 /i 开头，suffix 保留 /pic/... 或 /img/smiles/... 以便拼到当前网关图片端点后。
            suffix = path[(index + 2)..];
            return true;
        }
        suffix = string.Empty;
        return false;
    }

    private static bool IsValidModulePrefix(string prefix) =>
        prefix.Length is >= 2 and <= 32 &&
        prefix.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9');

    private static bool IsPathWithin(string path, string prefix)
    {
        var normalized = prefix.TrimEnd('/');
        if (normalized.Length == 0) return path.StartsWith('/');
        return path.Equals(normalized, StringComparison.Ordinal) ||
               path.StartsWith(normalized + "/", StringComparison.Ordinal);
    }
}
