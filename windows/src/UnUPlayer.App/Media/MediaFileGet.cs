using System.Net.Http.Headers;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.WebDav;

namespace UnUPlayer.App.Media;

/// <summary>
/// 只处理从已验证媒体源发起的文件 GET。离开认证范围后不再使用源站客户端、请求头或默认头。
/// 播放在匿名跳转前停下，以免探测请求消耗一次性票据。下载及哈希在同一条请求链上直接读取。
/// </summary>
internal static class MediaFileGet
{
    private const int MaxRedirects = 5;
    internal enum Purpose { Download, Hash, Playback }

    internal sealed record Result(string Url, bool Anonymous, HttpResponseMessage? Response) : IDisposable
    {
        public void Dispose() => Response?.Dispose();
        public override string ToString() => $"媒体文件响应（匿名={Anonymous}，状态={Response?.StatusCode}）";
    }

    internal static async Task<Result> SendAsync(
        HttpClient source, HttpClient anonymousClient, string url, string? baseUrl,
        IReadOnlyDictionary<string, string> headers, Purpose purpose, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var initial) ||
            initial.Scheme is not ("http" or "https") || initial.UserInfo.Length != 0 || initial.Fragment.Length != 0)
            throw new HttpRequestException("媒体文件地址无效");
        var scope = baseUrl is null ? new Uri(initial.GetLeftPart(UriPartial.Authority)) : new Uri(baseUrl);
        if (!InScope(scope, initial)) throw new HttpRequestException("媒体文件超出来源范围");
        var current = initial.AbsoluteUri;
        var anonymous = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var hop = 0; ; hop++)
        {
            ct.ThrowIfCancellationRequested();
            if (hop > MaxRedirects || !visited.Add(current))
                throw new HttpRequestException("媒体文件跳转循环或超过上限");
            if (anonymous && purpose == Purpose.Playback) return new Result(current, true, null);
            using var message = new HttpRequestMessage(HttpMethod.Get, current);
            if (!anonymous)
            {
                foreach (var (name, value) in headers)
                {
                    if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                        value.Any(char.IsControl) || !message.Headers.TryAddWithoutValidation(name, value))
                        throw new HttpRequestException("媒体文件请求头无效");
                }
            }
            if (purpose != Purpose.Download)
            {
                message.Headers.Range = new RangeHeaderValue(0, purpose == Purpose.Hash
                    ? DanmakuFileHash.HashWindowBytes - 1 : 0);
                message.Headers.AcceptEncoding.Clear();
                message.Headers.AcceptEncoding.ParseAdd("identity");
                // 不支持 Range 的服务器可能返回完整视频，关闭时不为复用连接而继续排空响应体。
                message.Headers.ConnectionClose = true;
            }
            var client = anonymous ? anonymousClient : source;
            var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return new Result(current, anonymous, response);
            using (response)
            {
                var next = WebDavUrlPolicy.ResolveWebDavRedirectUrl(current, response.Headers.Location?.OriginalString);
                if (next is null || ReflectsCredential(next, headers))
                    throw new HttpRequestException("媒体文件跳转地址无效");
                var target = new Uri(next);
                anonymous |= headers.Count == 0 || !InScope(scope, target) ||
                    (purpose == Purpose.Playback && HasFileTicket(target));
                current = next;
            }
        }
    }

    // 部分反代将签名地址放在同一域名下。只识别明确的临时票据，不把普通查询参数视为授权。
    private static bool HasFileTicket(Uri target)
    {
        if (target.Query.Length < 2) return false;
        foreach (var pair in target.Query[1..].Split('&'))
        {
            var split = pair.IndexOf('=');
            if (split <= 0 || split == pair.Length - 1) continue;
            if (Uri.UnescapeDataString(pair[..split]).ToLowerInvariant() is
                "sig" or "sign" or "signature" or "token" or "ticket" or "auth_key" or
                "x-amz-signature" or "x-goog-signature" or "x-oss-signature") return true;
        }
        return false;
    }

    internal static bool InScope(Uri scope, Uri target)
    {
        if (!string.Equals(scope.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(scope.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            scope.Port != target.Port) return false;
        var prefix = scope.AbsolutePath.TrimEnd('/');
        if (prefix.Length == 0) return true;
        var path = target.AbsolutePath;
        if (path != prefix && !path.StartsWith(prefix + "/", StringComparison.Ordinal)) return false;
        // 反向代理可能再次解码路径。含多层转义或编码分隔符时不转发认证。
        foreach (var segment in path.Split('/'))
        {
            var decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.Contains('/') || decoded.Contains('\\') ||
                Uri.UnescapeDataString(decoded) != decoded) return false;
        }
        return true;
    }

    // CDN 可以有自己的 token 参数，但原站不能把本应用附带的凭据反射到跳转 URL 中。
    private static bool ReflectsCredential(string next, IReadOnlyDictionary<string, string> headers)
    {
        var decoded = Uri.UnescapeDataString(next);
        var twice = Uri.UnescapeDataString(decoded);
        foreach (var (name, value) in headers)
        {
            string secret;
            if (name.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase)) secret = value;
            else if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                const string prefix = "MediaBrowser Token=\"";
                secret = value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && value.EndsWith('"')
                    ? Uri.UnescapeDataString(value[prefix.Length..^1])
                    : value[(value.IndexOf(' ') + 1)..];
            }
            else continue;
            if (secret.Length > 0 && (next.Contains(secret, StringComparison.Ordinal) ||
                decoded.Contains(secret, StringComparison.Ordinal) || twice.Contains(secret, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }
}
