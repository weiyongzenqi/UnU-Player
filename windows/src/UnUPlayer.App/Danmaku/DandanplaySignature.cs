using System.Security.Cryptography;
using System.Text;

namespace UnUPlayer.App.Danmaku;

/// <summary>弹弹play 开放 API X-Signature 签名：base64(sha256(AppId + Timestamp + Path + AppSecret))。</summary>
public static class DandanplaySignature
{
    /// <summary>Path 必须不含协议/域名/query，仅传入以 / 开头的接口路径。</summary>
    public static string Compute(string appId, long timestamp, string path, string appSecret)
    {
        ArgumentNullException.ThrowIfNull(appId);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(appSecret);
        var payload = Encoding.UTF8.GetBytes($"{appId}{timestamp}{path}{appSecret}");
        return Convert.ToBase64String(SHA256.HashData(payload));
    }
}
