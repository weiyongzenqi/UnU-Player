using System.Text.RegularExpressions;

namespace UnUPlayer.App.Services;

/// <summary>日志边界兜底脱敏：只处理将要持久化的文本，不改变实际网络请求。</summary>
public static partial class LogRedactor
{
    [GeneratedRegex("""(?i)https?://[^\s"'<>]*/(?:videos|items)/[^\s"'<>]+""")]
    private static partial Regex MediaServerResourceUrlRegex();

    [GeneratedRegex("""(?i)https?://[^\s"'<>]+""")]
    private static partial Regex HttpUrlRegex();

    [GeneratedRegex("""(?i)((?:\\?["'])?\bauthorization\b(?:\\?["'])?\s*[:=]\s*)((?:\\"(?:[^"\\]|\\.)*?\\"|\\'(?:[^'\\]|\\.)*?\\'|"(?:[^"\\]|\\.)*?"|'(?:[^'\\]|\\.)*?'))""")]
    private static partial Regex AuthorizationQuotedRegex();

    [GeneratedRegex("""(?i)((?:\\?["'])?\bauthorization\b(?:\\?["'])?\s*[:=]\s*)((?:basic|bearer|negotiate|ntlm)\s+)((?:\\"(?:[^"\\]|\\.)*?\\"|\\'(?:[^'\\]|\\.)*?\\'|"(?:[^"\\]|\\.)*?"|'(?:[^'\\]|\\.)*?'|[^\s,;"']+))""")]
    private static partial Regex AuthorizationBasicBearerRegex();

    [GeneratedRegex("""(?i)((?:\\?["'])?\bauthorization\b(?:\\?["'])?\s*[:=]\s*)(?!\s*(?:basic|bearer|negotiate|ntlm)\b)(?!\s*[\\"'])((?:[A-Za-z][A-Za-z0-9_-]*\s+(?:(?:[A-Za-z][A-Za-z0-9_-]*=(?:\\"(?:[^"\\]|\\.)*?\\"|\\'(?:[^'\\]|\\.)*?\\'|"(?:[^"\\]|\\.)*?"|'(?:[^'\\]|\\.)*?'|[^\s,;"']+))(?:\s*,\s*(?:[A-Za-z][A-Za-z0-9_-]*=(?:\\"(?:[^"\\]|\\.)*?\\"|\\'(?:[^'\\]|\\.)*?\\'|"(?:[^"\\]|\\.)*?"|'(?:[^'\\]|\\.)*?'|[^\s,;"']+)))*|[^\s,;"']+)|[^\s,;"']+))""")]
    private static partial Regex AuthorizationGenericRegex();

    [GeneratedRegex("""(?i)((?:\\?["'])?\b(?:cookie|set-cookie)\b(?:\\?["'])?\s*[:=]\s*)((?:\\"(?:[^"\\]|\\.)*?\\"|\\'(?:[^'\\]|\\.)*?\\'|"(?:[^"\\]|\\.)*?"|'(?:[^'\\]|\\.)*?'|[^\s;\r\n]+(?:;\s*[^\s;\r\n]+)*))""")]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex("""(?i)((?:\\?["'])?\b(?:play[_-]?session[_-]?id|device[_-]?id|x-mediabrowser-token|x-emby-token|client[_-]?secret|proxyapikey|appsecret|access[_-]?token|refresh[_-]?token|api[_-]?key|password|passwd|pwd|secret|token)\b(?:\\?["'])?\s*[:=]\s*)((?:\\"(?:[^"\\]|\\.)*?\\"|\\'(?:[^'\\]|\\.)*?\\'|"(?:[^"\\]|\\.)*?"|'(?:[^'\\]|\\.)*?'|[^\s,;&#"']+))""")]
    private static partial Regex SecretFieldRegex();

    [GeneratedRegex("""(?i)(https?://)[^/@\s]+@""")]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex("""(?i)(unu-sec:v\d+:)[A-Za-z0-9+/=_-]+""")]
    private static partial Regex ProtectedTokenRegex();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var result = MediaServerResourceUrlRegex().Replace(text, "<redacted-media-url>");
        result = HttpUrlRegex().Replace(result, static match => RedactUrlQueryAndFragment(match.Value));
        result = AuthorizationQuotedRegex().Replace(result, RedactQuotedValue);
        result = AuthorizationBasicBearerRegex().Replace(result, RedactAuthorizationScheme);
        result = AuthorizationGenericRegex().Replace(result, static match => match.Groups[1].Value + "<redacted>");
        result = CookieHeaderRegex().Replace(result, RedactQuotedValue);
        result = SecretFieldRegex().Replace(result, RedactQuotedValue);
        result = UrlUserInfoRegex().Replace(result, "$1<redacted>@");
        result = ProtectedTokenRegex().Replace(result, "$1<redacted>");
        return result;
    }

    private static string RedactQuotedValue(Match match)
    {
        var prefix = match.Groups[1].Value;
        var value = match.Groups[2].Value;
        if (value.Length >= 4 && value[0] == '\\' && value[1] == '"' && value[^2] == '\\' && value[^1] == '"')
        {
            return prefix + "\\\"<redacted>\\\"";
        }
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return prefix + "\"<redacted>\"";
        }
        if (value.Length >= 4 && value[0] == '\\' && value[1] == '\'' && value[^2] == '\\' && value[^1] == '\'')
        {
            return prefix + "\\'<redacted>\\'";
        }
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return prefix + "'<redacted>'";
        }
        return prefix + "<redacted>";
    }

    private static string RedactAuthorizationScheme(Match match) =>
        match.Groups[1].Value + match.Groups[2].Value + "<redacted>";

    private static string RedactUrlQueryAndFragment(string url)
    {
        var queryIndex = url.IndexOf('?');
        var fragmentIndex = url.IndexOf('#');
        var cut = int.MaxValue;
        if (queryIndex >= 0) cut = queryIndex;
        if (fragmentIndex >= 0 && fragmentIndex < cut) cut = fragmentIndex;
        return cut == int.MaxValue ? url : url[..cut] + "?<redacted>";
    }
}
