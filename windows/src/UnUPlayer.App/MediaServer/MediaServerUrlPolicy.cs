using System.Text;

namespace UnUPlayer.App.MediaServer;

public sealed record MediaServerUrlValidation(
    string? NormalizedApiBaseUrl = null,
    string? ErrorMessage = null,
    bool RequiresCleartextConfirmation = false)
{
    public bool IsValid => NormalizedApiBaseUrl is not null;
}

/// <summary>媒体服务器 URL 安全策略：服务根校验、同源资源解析与禁止 token/查询凭据外泄。</summary>
public static class MediaServerUrlPolicy
{
    public static MediaServerUrlValidation ValidateBaseUrl(string? value, MediaServerVendor vendor)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) return new MediaServerUrlValidation(ErrorMessage: "请输入服务器地址");
        if (trimmed.Any(char.IsControl) || trimmed.Contains('\\'))
        {
            return new MediaServerUrlValidation(ErrorMessage: "服务器地址格式无效");
        }
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return new MediaServerUrlValidation(ErrorMessage: "服务器地址必须使用 http:// 或 https://");
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return new MediaServerUrlValidation(ErrorMessage: "服务器地址格式无效");
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return new MediaServerUrlValidation(ErrorMessage: "服务器地址必须使用 http:// 或 https://");
        }
        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return new MediaServerUrlValidation(ErrorMessage: "服务器地址缺少主机名或 IP");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return new MediaServerUrlValidation(ErrorMessage: "地址中不能包含 user:password@");
        }
        if (!string.IsNullOrEmpty(uri.Query) || trimmed.Contains('?') || trimmed.Contains('#'))
        {
            return new MediaServerUrlValidation(ErrorMessage: "服务器地址不能包含查询参数或片段");
        }

        var normalized = trimmed.TrimEnd('/');
        if (vendor == MediaServerVendor.Emby &&
            !normalized.EndsWith("/emby", StringComparison.OrdinalIgnoreCase))
        {
            normalized += "/emby";
        }
        // 在附加 /emby 后重新规范化，避免 http:// 或尾部多余斜杠造成的边界。
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var normalizedUri) ||
            !HasSameOrigin(uri, normalizedUri) ||
            !string.IsNullOrEmpty(normalizedUri.Query) ||
            !string.IsNullOrEmpty(normalizedUri.Fragment))
        {
            return new MediaServerUrlValidation(ErrorMessage: "服务器地址格式无效");
        }
        return new MediaServerUrlValidation(
            NormalizedApiBaseUrl: normalizedUri.GetLeftPart(UriPartial.Path).TrimEnd('/'),
            RequiresCleartextConfirmation: normalizedUri.Scheme == Uri.UriSchemeHttp);
    }

    public static string RequireApiBaseUrl(string? value, MediaServerVendor vendor, bool allowCleartext)
    {
        var validation = ValidateBaseUrl(value, vendor);
        if (!validation.IsValid)
        {
            throw new MediaServerUrlException(validation.ErrorMessage ?? $"{vendor.DisplayName()} 服务器地址无效");
        }
        if (validation.RequiresCleartextConfirmation && !allowCleartext)
        {
            throw new MediaServerUrlException($"HTTP {vendor.DisplayName()} 必须经过用户明确授权");
        }
        return validation.NormalizedApiBaseUrl!;
    }

    public static string BuildUrl(
        string apiBaseUrl,
        IReadOnlyList<string> pathSegments,
        IReadOnlyDictionary<string, string?>? query = null)
    {
        if (string.IsNullOrWhiteSpace(apiBaseUrl)) throw new ArgumentException("接口基址不能为空", nameof(apiBaseUrl));
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(baseUri.UserInfo))
        {
            throw new ArgumentException("接口基址无效", nameof(apiBaseUrl));
        }

        var builder = new StringBuilder();
        builder.Append(baseUri.Scheme).Append("://").Append(baseUri.Authority);
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        builder.Append(basePath);
        foreach (var segment in pathSegments)
        {
            if (segment is null) continue;
            if (segment is "." or "..") throw new ArgumentException("接口路径段无效", nameof(pathSegments));
            builder.Append('/').Append(Uri.EscapeDataString(segment));
        }
        if (query is not null)
        {
            var first = true;
            foreach (var (name, value) in query)
            {
                if (value is null) continue;
                builder.Append(first ? '?' : '&');
                first = false;
                builder.Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            }
        }
        return builder.ToString();
    }

    public static string? ResolveResourceUrl(string apiBaseUrl, string? value, string accessToken)
    {
        var candidate = CredentialFreeUrlOrNull(value, accessToken);
        if (candidate is null) return null;
        var trimmed = candidate.Trim();
        if (trimmed.Length == 0 || trimmed.Contains('#') || trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Any(char.IsControl) || trimmed.Contains('\\'))
        {
            return null;
        }
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var baseUri)) return null;

        var absolute = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                       trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (absolute)
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return null;
            if (!string.IsNullOrEmpty(parsed.UserInfo) ||
                HasDotSegment(trimmed, parsed) ||
                ContainsCredential(trimmed, accessToken) ||
                !HasSameOrigin(baseUri, parsed) ||
                !IsWithinBasePath(baseUri, parsed))
            {
                return null;
            }
            return parsed.AbsoluteUri;
        }

        var firstSlash = trimmed.IndexOf('/');
        var firstSegment = firstSlash < 0 ? trimmed : trimmed[..firstSlash];
        if (firstSegment.Contains(':', StringComparison.Ordinal)) return null;

        var relativeCandidate = trimmed.TrimStart('/');
        if (!Uri.TryCreate("https://relative.invalid/" + relativeCandidate, UriKind.Absolute, out var relative))
        {
            return null;
        }
        if (HasDotSegment(relativeCandidate, relative) || ContainsCredential(relativeCandidate, accessToken))
        {
            return null;
        }

        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var relativePath = relative.AbsolutePath.TrimStart('/');
        var builder = new StringBuilder();
        builder.Append(baseUri.Scheme).Append("://").Append(baseUri.Authority);
        builder.Append(basePath).Append('/').Append(relativePath);
        if (relative.Query.Length > 0)
        {
            builder.Append(relative.Query);
        }
        var result = builder.ToString();
        // 用完整解析复核同源与基路径边界，防止编码段或双重斜杠绕过。
        if (!Uri.TryCreate(result, UriKind.Absolute, out var verified) ||
            HasDotSegment(relativeCandidate, verified) ||
            !HasSameOrigin(baseUri, verified) ||
            !IsWithinBasePath(baseUri, verified) ||
            ContainsCredential(result, accessToken))
        {
            return null;
        }
        return result;
    }

    public static bool BaseUrlsMatch(string? first, string? second, MediaServerVendor vendor)
    {
        var firstValidation = ValidateBaseUrl(first, vendor);
        var secondValidation = ValidateBaseUrl(second, vendor);
        if (!firstValidation.IsValid || !secondValidation.IsValid) return false;
        if (!Uri.TryCreate(firstValidation.NormalizedApiBaseUrl, UriKind.Absolute, out var firstUri) ||
            !Uri.TryCreate(secondValidation.NormalizedApiBaseUrl, UriKind.Absolute, out var secondUri))
        {
            return false;
        }
        return HasSameOrigin(firstUri, secondUri) &&
               string.Equals(firstUri.AbsolutePath.TrimEnd('/'), secondUri.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
    }

    public static bool HasSameOrigin(Uri first, Uri second) =>
        string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.Host, second.Host, StringComparison.OrdinalIgnoreCase) &&
        first.Port == second.Port;

    public static string? CredentialFreeUrlOrNull(string? value, string accessToken)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return ContainsCredential(value, accessToken) ? null : value;
    }

    public static bool IsCredentialParameter(string name) =>
        string.Equals(name, "api_key", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "apikey", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "access_token", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "token", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "x-emby-token", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsCredential(string candidate, string accessToken)
    {
        if (!string.IsNullOrEmpty(accessToken) && candidate.Contains(accessToken, StringComparison.Ordinal))
        {
            return true;
        }
        var queryStart = candidate.IndexOf('?');
        if (queryStart < 0) return false;
        var hash = candidate.IndexOf('#', queryStart + 1);
        var queryEnd = hash < 0 ? candidate.Length : hash;
        return QueryContainsCredential(candidate[(queryStart + 1)..queryEnd], accessToken);
    }

    private static bool QueryContainsCredential(string query, string accessToken)
    {
        foreach (var part in query.Split('&'))
        {
            if (part.Length == 0) continue;
            var equals = part.IndexOf('=');
            var rawName = equals < 0 ? part : part[..equals];
            var rawValue = equals < 0 ? string.Empty : part[(equals + 1)..];
            if (!TryDecodeQueryComponent(rawName, out var name) ||
                !TryDecodeQueryComponent(rawValue, out var value))
            {
                // 非法百分号编码无法安全判定参数语义，按包含凭据处理。
                return true;
            }
            name = name.Trim();
            if (IsCredentialParameter(name)) return true;
            if (!string.IsNullOrEmpty(accessToken) &&
                (name.Contains(accessToken, StringComparison.Ordinal) ||
                 value.Contains(accessToken, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryDecodeQueryComponent(string raw, out string decoded)
    {
        decoded = string.Empty;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '%') continue;
            if (i + 2 >= raw.Length || !Uri.IsHexDigit(raw[i + 1]) || !Uri.IsHexDigit(raw[i + 2]))
            {
                return false;
            }
            i += 2;
        }
        try
        {
            decoded = Uri.UnescapeDataString(raw);
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool IsWithinBasePath(Uri baseUri, Uri candidate)
    {
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        if (basePath.Length == 0) return true;
        var candidatePath = candidate.AbsolutePath;
        return candidatePath.Equals(basePath, StringComparison.Ordinal) ||
               candidatePath.StartsWith(basePath + "/", StringComparison.Ordinal);
    }

    private static bool HasDotSegment(string raw, Uri uri)
    {
        foreach (var segment in uri.AbsolutePath.Split('/'))
        {
            if (segment is "." or "..") return true;
        }
        // 点段/编码斜杠检查只作用于路径部分；query 可合法包含 %2F 等编码值。
        var queryStart = raw.IndexOf('?');
        var rawPath = queryStart < 0 ? raw : raw[..queryStart];
        foreach (var segment in rawPath.Split('/'))
        {
            if (segment.Length == 0) continue;
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(segment);
            }
            catch (UriFormatException)
            {
                return true;
            }
            if (decoded is "." or ".." || decoded.Contains('/') || decoded.Contains('\\'))
            {
                return true;
            }
        }
        return false;
    }
}

public sealed class MediaServerUrlException : Exception
{
    public MediaServerUrlException(string message) : base(message)
    {
    }
}
