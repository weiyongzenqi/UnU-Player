using System.Text.Json.Serialization;
using UnUPlayer.App.Network;

namespace UnUPlayer.App.Services;

/// <summary>
/// 网关连接设置：自定义基础地址、手动优选 IP、IPv6 开关与独立 API Key 密文。
/// 独立密钥仅保存 DPAPI unu-sec:v2: 密文，明文不进入设置 JSON、日志或界面回显。
/// 无效地址与优选 IP 保留在设置中以便界面提示和修正（运行期策略不会采用它们）。
/// </summary>
[JsonConverter(typeof(TolerantGatewaySettingsJsonConverter))]
public sealed class GatewaySettings
{
    public const string ApiKeyPurpose = "gateway:api-key";
    public const int MaxProtectedKeyChars = 8192;

    /// <summary>与 SettingsStore 的后台规范化及保存事务共享的字段锁。</summary>
    internal static readonly object SyncRoot = new();

    public string BaseUrl { get; set; } = string.Empty;
    public string PreferredIps { get; set; } = string.Empty;
    public bool Ipv6Enabled { get; set; }
    public string ApiKeyProtected { get; set; } = string.Empty;

    /// <summary>已保存密文无效并被清除后置位；跨重启保留提示，重新配置或清除密钥时复位。</summary>
    public bool ApiKeyNeedsReentry { get; set; }

    public void Normalize()
    {
        lock (SyncRoot)
        {
            var baseUrl = (BaseUrl ?? string.Empty).Trim();
            BaseUrl = GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(baseUrl, out var normalizedBase, out _)
                ? normalizedBase
                : baseUrl;

            var preferredIps = (PreferredIps ?? string.Empty).Trim();
            PreferredIps = GatewayConnectionPolicy.TryNormalizePreferredIps(
                preferredIps,
                Ipv6Enabled,
                out var normalizedIps,
                out _)
                ? normalizedIps
                : preferredIps;

            var protectedKey = (ApiKeyProtected ?? string.Empty).Trim();
            if (protectedKey.Length == 0)
            {
                ApiKeyProtected = string.Empty;
                return;
            }
            if (protectedKey.Length > MaxProtectedKeyChars ||
                protectedKey.Any(char.IsControl) ||
                !SecretVault.IsProtected(protectedKey))
            {
                ApiKeyProtected = string.Empty;
                ApiKeyNeedsReentry = true;
                return;
            }
            ApiKeyProtected = protectedKey;
            ApiKeyNeedsReentry = false;
        }
    }
}
