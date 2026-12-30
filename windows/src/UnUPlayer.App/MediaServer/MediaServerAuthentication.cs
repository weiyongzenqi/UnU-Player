using System.Text;

namespace UnUPlayer.App.MediaServer;

/// <summary>Jellyfin/Emby 认证头生成；值经 percent-encode 保证不含逗号换行。</summary>
public static class MediaServerAuthentication
{
    public static string JellyfinAuthorization(MediaServerClientIdentity client, string accessToken = "")
    {
        client.Validate();
        var parts = new List<string>
        {
            $"MediaBrowser Client=\"{EncodeValue(client.ClientName)}\"",
            $"Device=\"{EncodeValue(client.DeviceName)}\"",
            $"DeviceId=\"{EncodeValue(client.DeviceId)}\"",
            $"Version=\"{EncodeValue(client.ClientVersion)}\"",
        };
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            parts.Add($"Token=\"{EncodeValue(accessToken)}\"");
        }
        return string.Join(", ", parts);
    }

    /// <summary>mpv http-header-fields 友好短形态；值内没有逗号，避免被 mpv 拆成非法头行。</summary>
    public static string JellyfinTokenAuthorization(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken)) throw new ArgumentException("访问令牌不能为空", nameof(accessToken));
        return $"MediaBrowser Token=\"{EncodeValue(accessToken)}\"";
    }

    public static string EmbyAuthorization(MediaServerClientIdentity client, string? userId = null)
    {
        client.Validate();
        var parts = new List<string>
        {
            $"Emby Client=\"{EncodeValue(client.ClientName)}\"",
            $"Device=\"{EncodeValue(client.DeviceName)}\"",
            $"DeviceId=\"{EncodeValue(client.DeviceId)}\"",
            $"Version=\"{EncodeValue(client.ClientVersion)}\"",
        };
        if (!string.IsNullOrWhiteSpace(userId))
        {
            parts.Add($"UserId=\"{EncodeValue(userId)}\"");
        }
        return string.Join(", ", parts);
    }

    // 与 Jellyfin 官方 TypeScript SDK encodeURIComponent 的取值范围一致。
    public static string EncodeValue(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var ch = (char)b;
            if ((b >= 'A' && b <= 'Z') ||
                (b >= 'a' && b <= 'z') ||
                (b >= '0' && b <= '9') ||
                ch is '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2"));
            }
        }
        return builder.ToString();
    }
}
