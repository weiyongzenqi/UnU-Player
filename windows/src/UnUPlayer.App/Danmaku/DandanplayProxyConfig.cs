using UnUPlayer.App.Network;

namespace UnUPlayer.App.Danmaku;

/// <summary>
/// 内置弹弹play 代理配置：端点与 API Key 以 XOR + 十六进制混淆保存，运行时解码。
/// 与 Android 端配置一致，仅用于降低静态直读成本，不提供密码学保护；任何日志与错误信息不得输出解码值。
/// </summary>
internal static class DandanplayProxyConfig
{
    public static string ProxyUrl => GatewayBuiltinConfig.BuiltinDandanBaseUrl;

    public static string ApiKey => GatewayBuiltinConfig.BuiltinApiKey;

    /// <summary>按指定运行期快照解析代理端点（自定义基础地址 + /dandan）。</summary>
    internal static string ResolveProxyUrl(GatewayRuntimeSnapshot snapshot) =>
        GatewayEndpointResolver.DandanBaseUrl(snapshot);

    /// <summary>独立 API Key 优先，未配置时回退内置兼容密钥；必须与端点来自同一快照。</summary>
    internal static string ResolveApiKey(GatewayRuntimeSnapshot snapshot) =>
        GatewayBuiltinConfig.ApiKey(snapshot);

    internal static string DecodeObfuscatedValue(string hex, int mask = GatewayBuiltinConfig.Mask) =>
        GatewayBuiltinConfig.DecodeObfuscatedValue(hex, mask);
}
