using System.Text;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.Player;

/// <summary>mpv HTTP 重定向策略：携带认证头时禁止跟随，其余按媒体源解析结果限制 5 跳或使用默认策略。</summary>
public enum HttpRedirectPolicy
{
    Follow,
    FollowLimited,
    Deny,
}

/// <summary>
/// 播放用 mpv HTTP 选项快照。按文件在 loadfile 前通过 options/* 属性应用；
/// 中文字段说明见 PlayerHttpOptions.Build / BuildDefault。ToString 不输出请求头值。
/// </summary>
public sealed partial class PlayerHttpOptions
{
    [GeneratedRegex("^[!#$%&'*+\\-.^_`|~0-9A-Za-z]+\\z", RegexOptions.CultureInvariant)]
    private static partial Regex HttpTokenRegex();
    private PlayerHttpOptions(
        string headerFields,
        string streamLavfOptions,
        string tlsVerify,
        HttpRedirectPolicy redirectPolicy,
        bool containsCredentials)
    {
        HeaderFields = headerFields;
        StreamLavfOptions = streamLavfOptions;
        TlsVerify = tlsVerify;
        RedirectPolicy = redirectPolicy;
        ContainsCredentials = containsCredentials;
    }

    public string HeaderFields { get; }
    public string StreamLavfOptions { get; }
    public string TlsVerify { get; }
    public HttpRedirectPolicy RedirectPolicy { get; }
    public bool ContainsCredentials { get; }

    public override string ToString() =>
        $"PlayerHttpOptions(HeaderFields=<redacted>, StreamLavfOptions={StreamLavfOptions}, " +
        $"TlsVerify={TlsVerify}, RedirectPolicy={RedirectPolicy})";

    /// <summary>
    /// 按媒体源播放请求构建选项：携带敏感认证头或 FollowRedirects=false 时禁止重定向(max_redirects=0)，
    /// 仅显式允许链式重定向(FollowRedirects=true)时限制最多 5 跳。
    /// </summary>
    public static PlayerHttpOptions Build(
        IReadOnlyDictionary<string, string>? headers,
        bool followRedirects,
        bool allowTlsInsecure)
    {
        var normalized = NormalizeHeaders(headers);
        var hasCredentials = normalized.Keys.Any(IsRedirectSensitiveHeader);
        var redirectPolicy = hasCredentials || !followRedirects
            ? HttpRedirectPolicy.Deny
            : HttpRedirectPolicy.FollowLimited;
        return new PlayerHttpOptions(
            headerFields: normalized.Count == 0 ? string.Empty : SerializeHeaderFields(normalized),
            streamLavfOptions: StreamLavfOptionsFor(redirectPolicy),
            tlsVerify: allowTlsInsecure ? "no" : "yes",
            redirectPolicy: redirectPolicy,
            containsCredentials: hasCredentials);
    }

    /// <summary>本地文件/测试图案/无策略默认播放：不携带请求头，重定向保持 mpv 默认(清除先前 max_redirects)。</summary>
    public static PlayerHttpOptions BuildDefault(bool allowTlsInsecure) =>
        new(
            headerFields: string.Empty,
            streamLavfOptions: StreamLavfOptionsFor(HttpRedirectPolicy.Follow),
            tlsVerify: allowTlsInsecure ? "no" : "yes",
            redirectPolicy: HttpRedirectPolicy.Follow,
            containsCredentials: false);

    private static string StreamLavfOptionsFor(HttpRedirectPolicy policy) => policy switch
    {
        HttpRedirectPolicy.Follow => string.Empty,
        HttpRedirectPolicy.FollowLimited => "max_redirects=5",
        _ => "max_redirects=0",
    };

    private static Dictionary<string, string> NormalizeHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null) return normalized;
        foreach (var (name, value) in headers)
        {
            ValidateHeader(name, value);
            normalized[name] = value;
        }
        return normalized;
    }

    internal static string SerializeHeaderFields(IReadOnlyDictionary<string, string> headers) =>
        string.Join(",", headers.Select(pair => $"{pair.Key}: {EscapeHeaderValue(pair.Value)}"));

    internal static string EscapeHeaderValue(string value)
    {
        if (value.Length == 0) return value;
        var needsEscape = value.Contains(',') ||
                          value.Contains(':') ||
                          value.StartsWith('"') ||
                          value.StartsWith('[') ||
                          value.StartsWith('%');
        if (!needsEscape) return value;
        return $"%{Encoding.UTF8.GetByteCount(value)}%{value}";
    }

    private static void ValidateHeader(string name, string value)
    {
        if (string.IsNullOrEmpty(name) ||
            !HttpTokenRegex().IsMatch(name) ||
            value.Any(char.IsControl))
        {
            throw new ArgumentException("HTTP 请求头包含非法字符");
        }
    }

    private static bool IsRedirectSensitiveHeader(string name) =>
        name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-MediaBrowser-Token", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-Emby-Authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-MediaBrowser-Authorization", StringComparison.OrdinalIgnoreCase);
}
