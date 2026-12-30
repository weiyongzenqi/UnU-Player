using System.Net.Http;
using UnUPlayer.App.Network;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Danmaku;

/// <summary>
/// 弹弹play 访问入口：按设置选择内置代理或 AppId/AppSecret 直连；
/// AppSecret 只经平台密文封装解密，不缓存明文，也不把密文/明文带入异常消息。
/// </summary>
public static class DanmakuAccess
{
    public static bool IsConfigured(DanmakuSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.UseProxy) return true;
        return !string.IsNullOrWhiteSpace(settings.AppId) &&
               !string.IsNullOrWhiteSpace(settings.AppSecretProtected) &&
               SecretVault.IsProtected(settings.AppSecretProtected);
    }

    /// <summary>加密 AppSecret；空输入返回空字符串表示未配置。</summary>
    public static string ProtectAppSecret(string? plaintext)
    {
        var trimmed = (plaintext ?? string.Empty).Trim();
        if (trimmed.Length == 0) return string.Empty;
        return SecretVault.Protect(DanmakuSettings.AppSecretPurpose, trimmed);
    }

    /// <summary>
    /// 按设置创建客户端；未配置返回 null。内置代理模式始终可用；
    /// 直连模式需要 AppId 与可解密的 AppSecret，解密失败抛出 <see cref="SecretProtectionException"/>。
    /// </summary>
    public static DandanplayClient? CreateClient(
        DanmakuSettings settings,
        HttpClient? httpClient = null,
        TimeSpan? minRequestInterval = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.UseProxy)
        {
            var snapshot = GatewayConnectionPolicy.Snapshot;
            return new DandanplayClient(
                string.Empty,
                string.Empty,
                httpClient,
                baseUrl: DandanplayProxyConfig.ResolveProxyUrl(snapshot),
                proxyApiKey: DandanplayProxyConfig.ResolveApiKey(snapshot),
                minRequestInterval: minRequestInterval,
                gateway: snapshot);
        }
        var appId = (settings.AppId ?? string.Empty).Trim();
        if (appId.Length == 0 || string.IsNullOrWhiteSpace(settings.AppSecretProtected)) return null;
        var secret = SecretVault.Unprotect(DanmakuSettings.AppSecretPurpose, settings.AppSecretProtected).Trim();
        if (secret.Length == 0) return null;
        return new DandanplayClient(
            appId,
            secret,
            httpClient,
            minRequestInterval: minRequestInterval);
    }
}
