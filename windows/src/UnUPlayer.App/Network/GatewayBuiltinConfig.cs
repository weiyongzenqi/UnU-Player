using System.Text;

namespace UnUPlayer.App.Network;

/// <summary>
/// 内置网关配置：模块端点与共享兼容 API Key 以 XOR + 十六进制混淆保存，运行时解码。
/// 与 Android 端配置一致，仅用于降低静态直读成本，不提供密码学保护；任何日志与错误信息不得输出解码值。
/// </summary>
internal static class GatewayBuiltinConfig
{
    private const string ObfuscatedBangumiApiBaseUrlHex =
        "5f434347440d18184259425056435240564e1907000506070705194f4e4d1855505a";
    private const string ObfuscatedBangumiImageBaseUrlHex =
        "5f434347440d18184259425056435240564e1907000506070705194f4e4d1855505a185e";
    private const string ObfuscatedTmdbBaseUrlHex =
        "5f434347440d18184259425056435240564e1907000506070705194f4e4d18435a5355";
    private const string ObfuscatedDandanBaseUrlHex =
        "5f434347440d18184259425056435240564e1907000506070705194f4e4d18535659535659";
    private const string ObfuscatedApiKeyHex =
        "455359564d405400420f01547550706f744343706604567b720462070755766f7a5973040558070e75726204727e7b59";

    public const int Mask = (0x3 << 4) | 0x7;

    public static string BuiltinBangumiApiBaseUrl => DecodeObfuscatedValue(ObfuscatedBangumiApiBaseUrlHex);

    public static string BuiltinBangumiImageBaseUrl => DecodeObfuscatedValue(ObfuscatedBangumiImageBaseUrlHex);

    public static string BuiltinTmdbBaseUrl => DecodeObfuscatedValue(ObfuscatedTmdbBaseUrlHex);

    public static string BuiltinDandanBaseUrl => DecodeObfuscatedValue(ObfuscatedDandanBaseUrlHex);

    public static string BuiltinApiKey => DecodeObfuscatedValue(ObfuscatedApiKeyHex);

    /// <summary>独立 API Key 优先；未配置或已清除时回退内置兼容密钥。</summary>
    public static string ApiKey(GatewayRuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.ApiKey.Length > 0 ? snapshot.ApiKey : BuiltinApiKey;
    }

    internal static string DecodeObfuscatedValue(string hex, int mask = Mask)
    {
        if (string.IsNullOrWhiteSpace(hex) || (hex.Length & 1) != 0)
        {
            throw new FormatException("内置网关配置格式无效");
        }
        if (mask is < 0 or > 0xFF)
        {
            throw new ArgumentOutOfRangeException(nameof(mask));
        }
        var bytes = Convert.FromHexString(hex);
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] ^= (byte)mask;
        }
        return Encoding.UTF8.GetString(bytes);
    }
}
