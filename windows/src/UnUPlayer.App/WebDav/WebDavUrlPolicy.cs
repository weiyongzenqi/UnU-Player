using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.WebDav;

public sealed record WebDavUrlValidation(
    string? NormalizedUrl = null,
    string? ErrorMessage = null,
    bool RequiresCleartextConfirmation = false)
{
    public bool IsValid => NormalizedUrl is not null;
}

/// <summary>
/// WebDAV 地址与同源策略。只接受 HTTP(S) 基址，拒绝 userinfo/query/fragment；
/// 服务器返回的绝对 href 必须与基址同源且不含 userinfo，播放重定向拒绝 HTTPS 降级。
/// 错误消息不回显服务端 href，避免泄露其中可能携带的凭据或 token。
/// </summary>
public static partial class WebDavUrlPolicy
{
    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9+.-]*://", RegexOptions.CultureInvariant)]
    private static partial Regex AbsoluteUriSchemeRegex();

    public static WebDavUrlValidation ValidateWebDavBaseUrl(string value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return new WebDavUrlValidation(ErrorMessage: "请输入服务器地址");
        }
        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址必须使用 http:// 或 https://");
        }
        var rawScheme = trimmed[..schemeEnd];
        if (!rawScheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !rawScheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址必须使用 http:// 或 https://");
        }

        var authorityStart = schemeEnd + 3;
        var authorityEnd = trimmed.Length;
        foreach (var separator in new[] { '/', '?', '#' })
        {
            var index = trimmed.IndexOf(separator, authorityStart);
            if (index >= 0 && index < authorityEnd) authorityEnd = index;
        }
        if (authorityStart == authorityEnd)
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址缺少主机名或 IP");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址格式无效");
        }
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址必须使用 http:// 或 https://");
        }
        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址缺少主机名或 IP");
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            return new WebDavUrlValidation(ErrorMessage: "地址中不能包含 user:password@，请使用下方凭据字段");
        }
        if (trimmed.Contains('?') || trimmed.Contains('#'))
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址不能包含查询参数或片段");
        }
        if (trimmed.Contains('\\'))
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址包含非法字符");
        }
        var rawPath = trimmed[authorityEnd..];
        string normalizedPath;
        try
        {
            normalizedPath = rawPath.Length == 0 ? string.Empty : NormalizeWebDavPath(rawPath).TrimEnd('/');
        }
        catch (WebDavException)
        {
            return new WebDavUrlValidation(ErrorMessage: "服务器地址包含不允许的路径段或字符");
        }
        var normalizedUrl = $"{parsed.GetLeftPart(UriPartial.Authority)}{normalizedPath}";
        return new WebDavUrlValidation(
            NormalizedUrl: normalizedUrl,
            RequiresCleartextConfirmation: parsed.Scheme == Uri.UriSchemeHttp);
    }

    public static bool WebDavUrlsHaveSameOrigin(string first, string second)
    {
        if (!TryParseHttpUrl(first, out var firstUri) || !TryParseHttpUrl(second, out var secondUri))
        {
            return false;
        }
        return string.Equals(firstUri.Scheme, secondUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(firstUri.Host, secondUri.Host, StringComparison.OrdinalIgnoreCase) &&
               firstUri.Port == secondUri.Port;
    }

    public static string ResolveWebDavUrl(string baseUrl, string path)
    {
        var normalizedBase = NormalizeBaseUrl(baseUrl);
        var safePath = SanitizeWebDavHref(normalizedBase, path);
        if (StartsWithHttpScheme(safePath)) return safePath;

        var (origin, basePath) = SplitBase(normalizedBase);
        if (safePath.StartsWith('/'))
        {
            var normalizedPath = NormalizeWebDavPath(safePath);
            if (basePath.Length > 0 &&
                (normalizedPath == "/" + basePath || normalizedPath.StartsWith("/" + basePath + "/", StringComparison.Ordinal)))
            {
                return origin + normalizedPath;
            }
            return normalizedBase + normalizedPath;
        }
        return normalizedBase + "/" + NormalizeWebDavPath(safePath);
    }

    public static string BuildWebDavRequestUrl(string baseUrl, string path)
    {
        var normalizedBase = NormalizeBaseUrl(baseUrl);
        var safePath = SanitizeWebDavHref(normalizedBase, path);
        if (StartsWithHttpScheme(safePath)) return safePath;
        if (AbsoluteUriSchemeRegex().IsMatch(safePath))
        {
            throw new WebDavException("WebDAV 服务器返回了不受支持的绝对 URL，已拒绝以保护 Basic 凭据", securityViolation: true);
        }

        var (origin, basePath) = SplitBase(normalizedBase);
        var cleanPath = safePath.StartsWith('/') ? safePath : "/" + safePath;
        var normalizedPath = NormalizeWebDavPath(cleanPath);
        if (basePath.Length > 0 &&
            (normalizedPath == "/" + basePath || normalizedPath.StartsWith("/" + basePath + "/", StringComparison.Ordinal)))
        {
            return origin + cleanPath;
        }
        return normalizedBase + cleanPath;
    }

    /// <summary>
    /// 将 PROPFIND 条目 href 归一化为同源绝对路径（保留 percent 编码，目录带尾斜杠）。
    /// 相对 href 相对请求目录解析，避免主候选返回相对地址时错误落到基址根目录。
    /// </summary>
    public static string NormalizeWebDavEntryPath(
        string baseUrl,
        string requestPath,
        string href,
        bool isDirectory)
    {
        var normalizedBase = NormalizeBaseUrl(baseUrl);
        var safeHref = SanitizeWebDavHref(normalizedBase, href);
        string originPath;
        if (StartsWithHttpScheme(safeHref))
        {
            originPath = ExtractAbsolutePath(safeHref);
        }
        else if (safeHref.StartsWith('/'))
        {
            originPath = safeHref;
        }
        else
        {
            var requestUrl = BuildWebDavRequestUrl(normalizedBase, requestPath);
            var requestPathOnly = ExtractAbsolutePath(StripQueryAndFragment(requestUrl));
            var requestDirectory = requestPathOnly.EndsWith('/')
                ? requestPathOnly
                : requestPathOnly[..(requestPathOnly.LastIndexOf('/') + 1)];
            originPath = requestDirectory + safeHref;
        }
        var normalized = NormalizeWebDavPath(originPath);
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        if (isDirectory)
        {
            if (normalized.Length == 0) normalized = "/";
            if (!normalized.EndsWith('/')) normalized += "/";
        }
        else
        {
            normalized = normalized.TrimEnd('/');
            if (normalized.Length == 0) normalized = "/";
        }
        return normalized;
    }

    /// <summary>
    /// 把同源绝对资源路径转换为相对配置基址挂载点的浏览路径；不在挂载前缀下时返回 null(拒绝重解释)。
    /// 挂载前缀比较忽略大小写以兼容服务端重定向规范化路径大小写，避免双重挂载。
    /// </summary>
    public static string? TryToMountRelativeWebDavPath(string baseUrl, string originPath)
    {
        var normalizedBase = NormalizeBaseUrl(baseUrl);
        var (_, basePath) = SplitBase(normalizedBase);
        if (basePath.Length == 0) return originPath;
        var prefix = "/" + basePath;
        if (string.Equals(originPath, prefix, StringComparison.OrdinalIgnoreCase)) return "/";
        if (originPath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = originPath[prefix.Length..];
            return relative.Length == 0 ? "/" : relative;
        }
        return null;
    }

    /// <summary>计算 WebDAV 挂载相对浏览路径的父路径；根目录返回 null。</summary>
    public static string? GetParentWebDavPath(string currentPath)
    {
        var trimmed = (currentPath ?? string.Empty).TrimEnd('/');
        if (trimmed.Length == 0) return null;
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..(slash + 1)];
    }

    public static string? ResolveWebDavRedirectUrl(string currentUrl, string? location)
    {
        var target = location?.Trim() ?? string.Empty;
        if (target.Length == 0 || target.Any(char.IsControl) || target.Contains('\\')) return null;
        if (!TryParseHttpUrl(currentUrl, out var baseUri)) return null;
        if (!Uri.TryCreate(baseUri, target, out var resolved)) return null;
        if (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps) return null;
        if (!string.IsNullOrEmpty(resolved.UserInfo)) return null;
        if (baseUri.Scheme == Uri.UriSchemeHttps && resolved.Scheme != Uri.UriSchemeHttps) return null;
        var absolute = resolved.AbsoluteUri;
        var fragmentIndex = absolute.IndexOf('#');
        return fragmentIndex < 0 ? absolute : absolute[..fragmentIndex];
    }

    public static string SanitizeWebDavHref(string baseUrl, string href)
    {
        var trimmed = (href ?? string.Empty).Trim();
        string sanitized;
        if (StartsWithHttpScheme(trimmed))
        {
            sanitized = RequireSafeAbsoluteHref(trimmed, baseUrl);
        }
        else if (AbsoluteUriSchemeRegex().IsMatch(trimmed))
        {
            throw new WebDavException("WebDAV 服务器返回了不受支持的绝对 URL，已拒绝以保护 Basic 凭据", securityViolation: true);
        }
        else
        {
            sanitized = StripQueryAndFragment(trimmed);
            ValidateWebDavPathSegments(sanitized);
        }
        if (sanitized.Length == 0)
        {
            throw new WebDavException("WebDAV 服务器返回了无效的资源路径");
        }
        return sanitized;
    }

    public static IReadOnlyList<MediaEntry> FilterWebDavSelfEntry(
        string baseUrl,
        string requestPath,
        IReadOnlyList<MediaEntry> entries)
    {
        var requested = CanonicalWebDavResourceUrl(ResolveWebDavUrl(baseUrl, requestPath));
        var result = new List<MediaEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var entryUrl = ResolveWebDavUrl(baseUrl, entry.Path);
            if (string.Equals(CanonicalWebDavResourceUrl(entryUrl), requested, StringComparison.Ordinal))
            {
                continue;
            }
            result.Add(entry);
        }
        return result;
    }

    internal static string NormalizeWebDavPath(string path)
    {
        var decoded = PercentDecodeWebDav(path);
        ValidateDecodedPath(decoded);
        return string.Join('/', decoded.Split('/').Select(PercentEncodeWebDavSegment));
    }

    private static void ValidateWebDavPathSegments(string path) =>
        ValidateDecodedPath(PercentDecodeWebDav(path));

    private static void ValidateDecodedPath(string decodedPath)
    {
        if (decodedPath.Contains('\\'))
        {
            throw new WebDavException("WebDAV 资源路径包含非法字符，已拒绝");
        }
        foreach (var segment in decodedPath.Split('/'))
        {
            if (segment is "." or "..")
            {
                throw new WebDavException("WebDAV 资源路径包含不允许的上级目录段，已拒绝");
            }
        }
    }

    private static string RequireSafeAbsoluteHref(string path, string baseUrl)
    {
        if (!Uri.TryCreate(path, UriKind.Absolute, out var parsed))
        {
            throw new WebDavException("WebDAV 服务器返回了无效的资源地址");
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            throw new WebDavException("WebDAV 服务器返回了含凭据的 URL，已拒绝", securityViolation: true);
        }
        if (!WebDavUrlsHaveSameOrigin(path, baseUrl))
        {
            throw new WebDavException("WebDAV 服务器返回了跨源 URL，已拒绝以保护 Basic 凭据", securityViolation: true);
        }
        var cleaned = StripQueryAndFragment(path);
        ValidateWebDavPathSegments(ExtractAbsolutePath(cleaned));
        return cleaned;
    }

    private static string ExtractAbsolutePath(string absoluteUrl)
    {
        var schemeEnd = absoluteUrl.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return "/";
        var afterScheme = absoluteUrl[(schemeEnd + 3)..];
        var slash = afterScheme.IndexOf('/');
        return slash < 0 ? "/" : afterScheme[slash..];
    }

    private static string CanonicalWebDavResourceUrl(string url)
    {
        var withoutQuery = StripQueryAndFragment(url);
        if (TryParseHttpUrl(withoutQuery, out var parsed))
        {
            var path = parsed.AbsolutePath;
            if (!path.StartsWith('/')) path = "/" + path;
            return $"{parsed.Scheme.ToLowerInvariant()}|{parsed.Host.ToLowerInvariant()}|{parsed.Port}|{CanonicalWebDavPath(path)}";
        }

        var schemeIndex = withoutQuery.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex < 0) return CanonicalWebDavPath(withoutQuery);
        var scheme = withoutQuery[..schemeIndex].ToLowerInvariant();
        var remainder = withoutQuery[(schemeIndex + 3)..];
        var slash = remainder.IndexOf('/');
        var authority = (slash < 0 ? remainder : remainder[..slash]).ToLowerInvariant();
        var pathPart = slash < 0 ? string.Empty : remainder[(slash + 1)..];
        return $"{scheme}://{authority}{CanonicalWebDavPath("/" + pathPart)}";
    }

    private static string CanonicalWebDavPath(string path)
    {
        var decoded = PercentDecodeWebDav(path).Replace('\\', '/');
        var parts = new List<string>();
        foreach (var segment in decoded.Split('/'))
        {
            switch (segment)
            {
                case "":
                case ".":
                    break;
                case "..":
                    if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                    break;
                default:
                    parts.Add(segment);
                    break;
            }
        }
        return parts.Count == 0 ? "/" : "/" + string.Join('/', parts);
    }

    private static string PercentDecodeWebDav(string value)
    {
        var output = new StringBuilder(value.Length);
        var bytes = new List<byte>();
        void FlushBytes()
        {
            if (bytes.Count == 0) return;
            output.Append(Encoding.UTF8.GetString(bytes.ToArray()));
            bytes.Clear();
        }

        var index = 0;
        while (index < value.Length)
        {
            var ch = value[index];
            if (ch == '%' && index + 2 < value.Length &&
                TryHexByte(value[index + 1], out var high) && TryHexByte(value[index + 2], out var low))
            {
                bytes.Add((byte)((high << 4) | low));
                index += 3;
                continue;
            }
            FlushBytes();
            output.Append(ch);
            index++;
        }
        FlushBytes();
        return output.ToString();
    }

    private static bool TryHexByte(char ch, out int value)
    {
        if (ch is >= '0' and <= '9') { value = ch - '0'; return true; }
        if (ch is >= 'a' and <= 'f') { value = ch - 'a' + 10; return true; }
        if (ch is >= 'A' and <= 'F') { value = ch - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    private static string PercentEncodeWebDavSegment(string segment)
    {
        if (segment.Length == 0) return string.Empty;
        const string hex = "0123456789ABCDEF";
        var builder = new StringBuilder();
        foreach (var value in Encoding.UTF8.GetBytes(segment))
        {
            if ((value >= '0' && value <= '9') ||
                (value >= 'A' && value <= 'Z') ||
                (value >= 'a' && value <= 'z') ||
                value == '-' || value == '.' || value == '_' || value == '~')
            {
                builder.Append((char)value);
            }
            else
            {
                builder.Append('%');
                builder.Append(hex[value >> 4]);
                builder.Append(hex[value & 0x0F]);
            }
        }
        return builder.ToString();
    }

    private static bool TryParseHttpUrl(string? value, out Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrWhiteSpace(parsed.Host))
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    private static bool StartsWithHttpScheme(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string StripQueryAndFragment(string value)
    {
        var query = value.IndexOf('?');
        var hash = value.IndexOf('#');
        var cut = query < 0 ? hash : hash < 0 ? query : Math.Min(query, hash);
        return cut < 0 ? value : value[..cut];
    }

    private static string NormalizeBaseUrl(string baseUrl)
    {
        var validation = ValidateWebDavBaseUrl(baseUrl ?? string.Empty);
        if (!validation.IsValid)
        {
            throw new WebDavException(validation.ErrorMessage ?? "WebDAV 服务器地址无效");
        }
        return validation.NormalizedUrl!;
    }

    private static (string Origin, string BasePath) SplitBase(string baseUrl)
    {
        var schemeEnd = baseUrl.IndexOf("://", StringComparison.Ordinal);
        var afterScheme = baseUrl[(schemeEnd + 3)..];
        var slash = afterScheme.IndexOf('/');
        if (slash < 0)
        {
            return (baseUrl, string.Empty);
        }
        var origin = baseUrl[..(schemeEnd + 3 + slash)];
        var basePath = afterScheme[(slash + 1)..];
        return (origin, basePath);
    }
}
