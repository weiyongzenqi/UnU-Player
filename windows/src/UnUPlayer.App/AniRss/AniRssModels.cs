using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace UnUPlayer.App.AniRss;

/// <summary>Ani-RSS 地址校验结果；HTTP 明文地址需要用户显式确认风险。</summary>
public sealed record AniRssBaseUrlValidation(
    string? NormalizedUrl,
    bool RequiresCleartextConfirmation,
    string? ErrorMessage)
{
    public bool IsValid => NormalizedUrl is not null;
}

public sealed record AniRssConnectionState(
    string BaseUrl,
    bool Configured,
    bool CleartextConfirmed);

public sealed record AniRssServerProfile(string Version, bool StandbyRssEnabled);

public sealed record AniRssMikanCandidate(
    string Title,
    string PageUrl,
    string? BangumiUrl,
    long? BangumiSubjectId,
    long MikanId,
    string? WeekLabel,
    string? CoverUrl,
    double? Score,
    bool AlreadyExists,
    bool IdentityVerified);

public sealed record AniRssFilterOption(string Label, string Regex);
public sealed record AniRssFilterCombination(IReadOnlyList<AniRssFilterOption> Options);
public sealed record AniRssGroupResource(string Title, string? FormatSize, string? CreatedAt);

public sealed record AniRssGroup(
    string Label,
    string Rss,
    string? BangumiUrl,
    string? UpdateDay,
    IReadOnlyList<string> Tags,
    IReadOnlyList<AniRssFilterCombination> FilterCombinations,
    IReadOnlyList<AniRssGroupResource> Resources,
    bool IdentityVerified,
    bool FilterCombinationsTruncated = false,
    bool FilterOptionsTruncated = false);

public sealed record AniRssCreateRequest(
    long SubjectId,
    string Title,
    AniRssGroup PrimaryGroup,
    IReadOnlyList<AniRssGroup> StandbyGroups,
    IReadOnlyDictionary<string, AniRssFilterCombination> FilterCombinationsByRss,
    bool UnverifiedIdentityConfirmed = false,
    string? CustomDownloadPath = null,
    IReadOnlyList<string>? CustomPriorityKeywords = null,
    int? EpisodeOffset = null);

public sealed record AniRssSubscription(
    string Id,
    long? SubjectId,
    string Title,
    string? Subgroup,
    bool Enabled,
    string? RssUrl,
    string? PosterUrl);

public sealed record AniRssPreviewItem(
    string Title,
    string? RenamedTitle,
    double? Episode,
    string? FormatSize,
    bool AlreadyDownloaded,
    string? Subgroup,
    string? PublishedAt);

public sealed record AniRssPreview(
    string DownloadPath,
    IReadOnlyList<AniRssPreviewItem> Items,
    IReadOnlyList<string> OmittedEpisodes);

public sealed class AniRssPreparedSubscription
{
    public AniRssPreparedSubscription(long subjectId, string title, JsonObject payload)
    {
        SubjectId = subjectId;
        Title = title;
        Payload = payload;
    }

    public long SubjectId { get; }
    public string Title { get; }
    internal JsonObject Payload { get; }
}

public class AniRssException : Exception
{
    public AniRssException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class AniRssProtocolException : AniRssException
{
    public AniRssProtocolException(string message, Exception? inner = null)
        : base($"Ani-RSS 协议不兼容：{message}", inner) { }
}

public sealed class AniRssConflictException : AniRssException
{
    public AniRssConflictException(string message) : base(message) { }
}

/// <summary>
/// Ani-RSS 纯逻辑协议规则：地址/凭据输入约束、版本门槛、Bangumi/Mikan 身份解析与信封数据解析。
/// 规则与 Android 侧保持一致，所有错误信息只含固定中文说明，不回显敏感输入。
/// </summary>
public static class AniRssPolicy
{
    public const int MaxBaseUrlChars = 512;
    public const int MaxApiKeyChars = 512;
    public const int MaxSubscriptionIdChars = 128;
    public const int MaxFilterCombinationsPerGroup = 64;
    public const int MaxFilterOptionsPerCombination = 16;
    public const int MaxSearchKeywordChars = 200;
    public const int MinVersionMajor = 3;
    public const int MinVersionMinor = 0;
    public const int MinVersionPatch = 1;
    private const int MaxImageUrlChars = 2048;
    private const int MaxErrorDetailChars = 180;
    private const int MaxGenericTextChars = 2048;

    private static readonly HashSet<string> BangumiHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bgm.tv", "bangumi.tv", "chii.in",
    };
    private static readonly Regex BangumiSubjectPath = new(
        @"^/subject/(\d+)/?$", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
    private static readonly Regex MikanPath = new(
        @"^/Home/Bangumi/(\d+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));
    private static readonly Regex UrlScheme = new(
        @"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    public static AniRssBaseUrlValidation ValidateBaseUrl(string? value, bool cleartextConfirmed)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new AniRssBaseUrlValidation(null, false, "地址不能为空");
        }
        if (trimmed.Length > MaxBaseUrlChars)
        {
            return new AniRssBaseUrlValidation(null, false, "地址过长");
        }
        if (trimmed.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
        {
            return new AniRssBaseUrlValidation(null, false, "地址格式无效");
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new AniRssBaseUrlValidation(null, false, "只支持 http:// 或 https://");
        }
        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return new AniRssBaseUrlValidation(null, false, "缺少主机名");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return new AniRssBaseUrlValidation(null, false, "地址不能包含用户名或密码");
        }
        if (trimmed.Contains('?') || trimmed.Contains('#'))
        {
            return new AniRssBaseUrlValidation(null, false, "地址不能包含查询参数或片段");
        }
        var path = uri.AbsolutePath.Trim('/');
        var lastSegment = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.Equals(lastSegment, "api", StringComparison.OrdinalIgnoreCase))
        {
            return new AniRssBaseUrlValidation(null, false, "地址不能以 /api 结尾，请填写 Ani-RSS 服务根地址");
        }
        var cleartext = uri.Scheme == Uri.UriSchemeHttp;
        if (cleartext && !cleartextConfirmed)
        {
            return new AniRssBaseUrlValidation(
                null,
                true,
                "HTTP 会明文传输 API Key，需先确认风险");
        }
        return new AniRssBaseUrlValidation(trimmed.TrimEnd('/'), cleartext, null);
    }

    /// <summary>请求前重新校验已保存地址（忽略明文确认状态，因为持久化前已确认过）。</summary>
    public static string RequireRequestBaseUrl(string? value)
    {
        var validation = ValidateBaseUrl(value, cleartextConfirmed: true);
        return validation.NormalizedUrl ?? throw new AniRssException("Ani-RSS 地址无效");
    }

    public static string NormalizeApiKey(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxApiKeyChars || trimmed.Any(char.IsControl))
        {
            throw new AniRssException("API Key 不能为空、不能包含控制字符且长度不能超过 512");
        }
        return trimmed;
    }

    public static string RequireSubscriptionId(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxSubscriptionIdChars || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("Ani-RSS 订阅 ID 无效", nameof(value));
        }
        return trimmed;
    }

    public static string RequireSearchKeyword(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) throw new ArgumentException("搜索词不能为空", nameof(value));
        if (trimmed.Length > MaxSearchKeywordChars) throw new ArgumentException("搜索词过长", nameof(value));
        return trimmed;
    }

    public static bool IsHttpUrl(string? value)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (normalized.Length == 0 || normalized.Length > MaxGenericTextChars || normalized.Any(char.IsControl)) return false;
        if (!normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrWhiteSpace(uri.Host) &&
               string.IsNullOrEmpty(uri.UserInfo);
    }

    public static long? BangumiSubjectIdFromUrl(string? value)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !BangumiHosts.Contains(uri.Host))
        {
            return null;
        }
        var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var match = BangumiSubjectPath.Match("/" + escapedPath.Trim('/'));
        return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;
    }

    public static long? MikanIdFromPageUrl(string? value)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }
        var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var match = MikanPath.Match("/" + escapedPath.Trim('/'));
        return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;
    }

    /// <summary>
    /// 解析 Mikan 封面地址：允许相对路径并补齐到条目页来源，拒绝凭据 URL 与从 HTTPS 降级到 HTTP。
    /// </summary>
    public static string? ResolveMikanCoverUrl(string pageUrl, string? value)
    {
        var target = (value ?? string.Empty).Trim();
        if (target.Length == 0 || target.Length > MaxImageUrlChars || target.Any(char.IsControl)) return null;
        if (UrlScheme.IsMatch(target) &&
            !target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var baseUri) ||
            MikanIdFromPageUrl(pageUrl) is null)
        {
            return null;
        }
        var origin = $"{baseUri.Scheme}://{baseUri.Authority}";
        string resolved;
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            resolved = target;
        }
        else if (target.StartsWith("//", StringComparison.Ordinal))
        {
            resolved = baseUri.Scheme + ":" + target;
        }
        else if (target.StartsWith('/'))
        {
            resolved = origin + target;
        }
        else
        {
            var basePath = baseUri.AbsolutePath;
            var slash = basePath.LastIndexOf('/');
            var directory = slash >= 0 ? basePath[..(slash + 1)] : "/";
            resolved = origin + directory + target;
        }
        var hash = resolved.IndexOf('#');
        if (hash >= 0) resolved = resolved[..hash];
        if (!IsHttpUrl(resolved) || !Uri.TryCreate(resolved, UriKind.Absolute, out var parsed))
        {
            return null;
        }
        if (baseUri.Scheme == Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }
        return parsed.AbsoluteUri;
    }

    public static void RequireSupportedVersion(string? version)
    {
        var text = (version ?? string.Empty).Trim();
        var withoutPrefix = text.StartsWith('v') || text.StartsWith('V') ? text[1..] : text;
        var parts = withoutPrefix.Split('.');
        var numbers = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (i >= parts.Length)
            {
                numbers[i] = 0;
                continue;
            }
            var digits = 0;
            while (digits < parts[i].Length && parts[i][digits] is >= '0' and <= '9') digits++;
            if (digits == 0 ||
                !int.TryParse(parts[i][..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedNumber))
            {
                throw new AniRssProtocolException($"无法识别服务版本 {text}");
            }
            numbers[i] = parsedNumber;
        }
        var comparison = CompareVersion(numbers, [MinVersionMajor, MinVersionMinor, MinVersionPatch]);
        if (comparison < 0)
        {
            throw new AniRssException($"Ani-RSS {text} 过旧，最低支持 v{MinVersionMajor}.{MinVersionMinor}.{MinVersionPatch}");
        }
    }

    public static void ValidateCreateRequest(AniRssCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SubjectId <= 0) throw new ArgumentException("Bangumi subject ID 无效");
        if (string.IsNullOrWhiteSpace(request.Title)) throw new ArgumentException("番剧标题不能为空");
        if (request.PrimaryGroup is null) throw new ArgumentException("主字幕组不能为空");
        var standby = request.StandbyGroups ?? [];
        var groups = new List<AniRssGroup>(standby.Count + 1) { request.PrimaryGroup };
        groups.AddRange(standby);
        if (groups.DistinctBy(group => group.Rss).Count() != groups.Count)
        {
            throw new ArgumentException("主 RSS 与备用 RSS 不能重复");
        }
        foreach (var group in groups)
        {
            if (!IsHttpUrl(group.Rss)) throw new ArgumentException("字幕组 RSS 必须是有效的 http(s) 地址");
            var groupSubjectId = group.BangumiUrl is null ? null : BangumiSubjectIdFromUrl(group.BangumiUrl);
            if (group.BangumiUrl is not null && groupSubjectId is null)
            {
                throw new ArgumentException("字幕组 Bangumi 身份格式无效");
            }
            if (groupSubjectId is not null && groupSubjectId != request.SubjectId)
            {
                throw new ArgumentException("字幕组关联到了其他 Bangumi 番剧");
            }
            if (groupSubjectId != request.SubjectId && !request.UnverifiedIdentityConfirmed)
            {
                throw new ArgumentException("字幕组缺少 Bangumi 身份，请先明确确认");
            }
        }
        var groupByRss = groups.ToDictionary(group => group.Rss, StringComparer.Ordinal);
        if (request.FilterCombinationsByRss is not null)
        {
            foreach (var (rss, combination) in request.FilterCombinationsByRss)
            {
                if (!groupByRss.TryGetValue(rss, out var group))
                {
                    throw new ArgumentException("资源筛选组合不属于已选择的字幕组");
                }
                if (!group.FilterCombinations.Any(existing => CombinationsEqual(existing, combination)))
                {
                    throw new ArgumentException("资源筛选组合不属于对应字幕组");
                }
            }
        }
        if (request.CustomDownloadPath is not null && string.IsNullOrWhiteSpace(request.CustomDownloadPath))
        {
            throw new ArgumentException("自定义下载路径不能为空");
        }
        if (request.CustomPriorityKeywords is not null &&
            request.CustomPriorityKeywords.Any(keyword => string.IsNullOrWhiteSpace(keyword)))
        {
            throw new ArgumentException("优先关键词不能包含空项");
        }
    }

    /// <summary>只在 /api/rssToAni 的完整 Ani 上修改用户明确选择的字段，未知字段原样保留。</summary>
    public static JsonObject PatchPayload(JsonObject servicePayload, AniRssCreateRequest request)
    {
        ArgumentNullException.ThrowIfNull(servicePayload);
        ValidateCreateRequest(request);
        var values = (JsonObject)servicePayload.DeepClone();
        var standby = request.StandbyGroups ?? [];
        values["url"] = request.PrimaryGroup.Rss;
        values["subgroup"] = request.PrimaryGroup.Label;
        values["bgmUrl"] = request.PrimaryGroup.BangumiUrl ?? $"https://bgm.tv/subject/{request.SubjectId}";
        values["enable"] = true;
        var standbyArray = new JsonArray();
        foreach (var group in standby)
        {
            var item = new JsonObject
            {
                ["label"] = group.Label,
                ["url"] = group.Rss,
                ["offset"] = 0,
            };
            standbyArray.Add((JsonNode)item);
        }
        values["standbyRssList"] = standbyArray;
        if (request.FilterCombinationsByRss is { Count: > 0 })
        {
            var selectedGroups = new List<AniRssGroup>(standby.Count + 1) { request.PrimaryGroup };
            selectedGroups.AddRange(standby);
            var changedPrefixes = selectedGroups
                .Where(group => request.FilterCombinationsByRss.ContainsKey(group.Rss))
                .Select(group => "{{" + group.Label + "}}:")
                .ToList();
            var matchValues = new List<string>();
            if (values["match"] is JsonArray existingMatch)
            {
                foreach (var element in existingMatch)
                {
                    if (element is not JsonValue value || !value.TryGetValue<string>(out var entry)) continue;
                    if (changedPrefixes.Any(prefix => entry.StartsWith(prefix, StringComparison.Ordinal))) continue;
                    if (!matchValues.Contains(entry, StringComparer.Ordinal)) matchValues.Add(entry);
                }
            }
            foreach (var group in selectedGroups)
            {
                if (!request.FilterCombinationsByRss.TryGetValue(group.Rss, out var combination)) continue;
                foreach (var option in combination.Options)
                {
                    var entry = "{{" + group.Label + "}}:" + option.Regex;
                    if (!matchValues.Contains(entry, StringComparer.Ordinal)) matchValues.Add(entry);
                }
            }
            var matchArray = new JsonArray();
            foreach (var entry in matchValues) matchArray.Add((JsonNode)JsonValue.Create(entry)!);
            values["match"] = matchArray;
        }
        if (request.CustomDownloadPath?.Trim() is { Length: > 0 } customPath)
        {
            values["customDownloadPath"] = true;
            values["customDownloadPathTemplate"] = customPath;
        }
        if (request.CustomPriorityKeywords is not null)
        {
            var normalized = request.CustomPriorityKeywords
                .Select(keyword => keyword.Trim())
                .Where(keyword => keyword.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (normalized.Count > 0)
            {
                var keywordsArray = new JsonArray();
                foreach (var keyword in normalized) keywordsArray.Add((JsonNode)JsonValue.Create(keyword)!);
                values["customPriorityKeywordsEnable"] = true;
                values["customPriorityKeywords"] = keywordsArray;
            }
        }
        if (request.EpisodeOffset is int offset) values["offset"] = offset;
        RequirePayload(values);
        return values;
    }

    public static JsonObject RequirePayload(JsonObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var mainUrl = GetStringNode(payload["url"]);
        if (mainUrl is null) throw new ArgumentException("Ani-RSS 主 RSS 不能为空");
        if (!IsHttpUrl(mainUrl)) throw new ArgumentException("Ani-RSS 主 RSS 必须是有效的 http(s) 地址");
        var standbyUrls = new List<string>();
        if (payload["standbyRssList"] is JsonArray standby)
        {
            foreach (var element in standby)
            {
                if (element is not JsonObject item) throw new ArgumentException("Ani-RSS 备用 RSS 结构无效");
                var url = GetStringNode(item["url"]);
                if (url is null) throw new ArgumentException("Ani-RSS 备用 RSS 地址不能为空");
                standbyUrls.Add(url);
            }
        }
        if (standbyUrls.Any(url => !IsHttpUrl(url))) throw new ArgumentException("Ani-RSS 备用 RSS 必须是有效的 http(s) 地址");
        if (standbyUrls.Distinct(StringComparer.Ordinal).Count() != standbyUrls.Count ||
            standbyUrls.Contains(mainUrl, StringComparer.Ordinal))
        {
            throw new ArgumentException("Ani-RSS RSS 地址不能重复");
        }
        return payload;
    }

    internal static string? GetStringNode(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }
        return null;
    }

    internal static long? GetLongNode(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number)) return number;
            if (value.TryGetValue<int>(out var intNumber)) return intNumber;
        }
        return null;
    }

    internal static string? ExtractErrorDetail(string? body, string? sensitiveValue = null)
    {
        if (string.IsNullOrEmpty(body)) return null;
        string? candidate = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "message", "msg", "error", "detail" })
                {
                    if (document.RootElement.TryGetProperty(name, out var element) &&
                        element.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(element.GetString()))
                    {
                        candidate = element.GetString();
                        break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            candidate = body.Split(['\r', '\n']).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        }
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var sanitized = new string(candidate.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        sanitized = RedactSensitive(sanitized, sensitiveValue);
        return TruncateSafe(sanitized, MaxErrorDetailChars);
    }

    /// <summary>清理界面展示文本：移除控制字符，截断时不拆开 UTF-16 代理对。</summary>
    public static string SanitizeDisplayText(string? value, int maxLength)
    {
        if (maxLength < 0) throw new ArgumentOutOfRangeException(nameof(maxLength));
        var raw = value ?? string.Empty;
        if (maxLength == 0 || raw.Length == 0) return string.Empty;
        var builder = new System.Text.StringBuilder(Math.Min(raw.Length, maxLength));
        for (var index = 0; index < raw.Length; index++)
        {
            var ch = raw[index];
            if (char.IsControl(ch)) continue;
            if (char.IsHighSurrogate(ch))
            {
                if (index + 1 >= raw.Length || !char.IsLowSurrogate(raw[index + 1])) continue;
                if (builder.Length + 2 > maxLength) break;
                builder.Append(ch);
                builder.Append(raw[index + 1]);
                index++;
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            if (builder.Length >= maxLength) break;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    /// <summary>将服务端错误详情中可能回显的敏感值替换为掩码。</summary>
    internal static string RedactSensitive(string text, string? sensitiveValue)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(sensitiveValue)) return text;
        var patterns = new List<(int Length, string Pattern)>();
        var seen = new HashSet<(string Value, bool DoubleEncoded)>();
        void AddEncoded(string? value, bool doubleEncoded)
        {
            if (string.IsNullOrEmpty(value) ||
                string.Equals(value, sensitiveValue, StringComparison.Ordinal) ||
                !seen.Add((value, doubleEncoded)))
            {
                return;
            }
            var pattern = BuildPercentCaseInsensitivePattern(value, doubleEncoded);
            if (!string.IsNullOrEmpty(pattern)) patterns.Add((value.Length, pattern));
        }
        var escaped = Uri.EscapeDataString(sensitiveValue);
        var formEncoded = WebUtility.UrlEncode(sensitiveValue) ?? string.Empty;
        var jsEncoded = EncodeJsUriComponent(sensitiveValue);
        AddEncoded(escaped, doubleEncoded: false);
        AddEncoded(formEncoded, doubleEncoded: false);
        AddEncoded(jsEncoded, doubleEncoded: false);
        AddEncoded(Uri.EscapeDataString(escaped), doubleEncoded: true);
        AddEncoded(Uri.EscapeDataString(formEncoded), doubleEncoded: true);
        AddEncoded(Uri.EscapeDataString(jsEncoded), doubleEncoded: true);
        AddEncoded(WebUtility.UrlEncode(escaped), doubleEncoded: true);
        AddEncoded(WebUtility.UrlEncode(formEncoded), doubleEncoded: true);
        AddEncoded(WebUtility.UrlEncode(jsEncoded), doubleEncoded: true);
        AddEncoded(EncodeJsUriComponent(escaped), doubleEncoded: true);
        AddEncoded(EncodeJsUriComponent(formEncoded), doubleEncoded: true);
        AddEncoded(EncodeJsUriComponent(jsEncoded), doubleEncoded: true);
        patterns.Add((sensitiveValue.Length, Regex.Escape(sensitiveValue)));
        // 最长形式优先，避免单重编码先截断双重编码，或原始值先截断编码形式。
        var combined = string.Join(
            "|",
            patterns
                .OrderByDescending(entry => entry.Length)
                .Select(entry => "(?:" + entry.Pattern + ")"));
        try
        {
            return Regex.Replace(
                text,
                combined,
                "***",
                RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private const string JsUnreservedChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.!~*'()";

    /// <summary>模拟 JS encodeURIComponent：保留 A-Z a-z 0-9 - _ . ! ~ * ' ( )，其余 UTF-8 字节转大写 %XX。</summary>
    private static string EncodeJsUriComponent(string value)
    {
        if (value.Length == 0) return string.Empty;
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        var builder = new System.Text.StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            if (b < 128 && JsUnreservedChars.IndexOf((char)b) >= 0)
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%');
                builder.Append("0123456789ABCDEF"[b >> 4]);
                builder.Append("0123456789ABCDEF"[b & 0xF]);
            }
        }
        return builder.ToString();
    }

    private static string BuildPercentCaseInsensitivePattern(string encoded, bool foldNestedPercent)
    {
        if (encoded.Length == 0) return string.Empty;
        var builder = new System.Text.StringBuilder(encoded.Length * 2);
        for (var index = 0; index < encoded.Length; index++)
        {
            var ch = encoded[index];
            if (ch == '%' &&
                index + 2 < encoded.Length &&
                IsHexDigit(encoded[index + 1]) &&
                IsHexDigit(encoded[index + 2]))
            {
                builder.Append('%');
                AppendHexPattern(builder, encoded[index + 1]);
                AppendHexPattern(builder, encoded[index + 2]);
                var isDoubleEncodedPercent = encoded[index + 1] == '2' && encoded[index + 2] == '5';
                index += 2;
                // 仅双重编码形式中的 %25XX：后两位是内层 %XX 的十六进制字符，也需忽略大小写。
                if (foldNestedPercent &&
                    isDoubleEncodedPercent &&
                    index + 2 < encoded.Length &&
                    IsHexDigit(encoded[index + 1]) &&
                    IsHexDigit(encoded[index + 2]))
                {
                    AppendHexPattern(builder, encoded[index + 1]);
                    AppendHexPattern(builder, encoded[index + 2]);
                    index += 2;
                }
                continue;
            }
            builder.Append(Regex.Escape(ch.ToString()));
        }
        return builder.ToString();
    }

    private static bool IsHexDigit(char ch) =>
        ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static void AppendHexPattern(System.Text.StringBuilder builder, char ch)
    {
        if (ch is >= 'A' and <= 'F' or >= 'a' and <= 'f')
        {
            builder.Append('[').Append(char.ToUpperInvariant(ch)).Append(char.ToLowerInvariant(ch)).Append(']');
        }
        else
        {
            builder.Append(ch);
        }
    }

    internal static string TruncateSafe(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        var cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }

    private static bool CombinationsEqual(AniRssFilterCombination left, AniRssFilterCombination right)
    {
        if (left.Options.Count != right.Options.Count) return false;
        for (var i = 0; i < left.Options.Count; i++)
        {
            if (!string.Equals(left.Options[i].Label, right.Options[i].Label, StringComparison.Ordinal) ||
                !string.Equals(left.Options[i].Regex, right.Options[i].Regex, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static int CompareVersion(int[] left, int[] right)
    {
        for (var i = 0; i < 3; i++)
        {
            var result = left[i].CompareTo(right[i]);
            if (result != 0) return result;
        }
        return 0;
    }
}

/// <summary>解析 Ani-RSS 各接口 data 字段；字段结构不符合契约时抛出协议异常。</summary>
public static class AniRssProtocol
{
    public static AniRssServerProfile ParseProfile(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("/api/config data 应为对象");
        var version = GetString(data, "version") ?? throw new AniRssProtocolException("/api/config 缺少 version");
        AniRssPolicy.RequireSupportedVersion(version);
        return new AniRssServerProfile(version, GetBool(data, "standbyRss") ?? false);
    }

    public static IReadOnlyList<AniRssSubscription> ParseSubscriptions(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("/api/listAni data 应为对象");
        if (!data.TryGetProperty("weekList", out var weeks) || weeks.ValueKind != JsonValueKind.Array)
        {
            throw new AniRssProtocolException("/api/listAni 缺少 weekList");
        }
        var result = new List<AniRssSubscription>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var week in weeks.EnumerateArray())
        {
            if (week.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("weekList 元素应为对象");
            if (!week.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                throw new AniRssProtocolException("weekList.items 应为数组");
            }
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("订阅元素应为对象");
                var rawId = GetString(item, "id") ?? throw new AniRssProtocolException("订阅缺少 id");
                var id = rawId.Trim();
                if (id.Length == 0 ||
                    id.Length > AniRssPolicy.MaxSubscriptionIdChars ||
                    id.Any(char.IsControl))
                {
                    throw new AniRssProtocolException("订阅 id 非法");
                }
                var title = GetString(item, "title") ?? throw new AniRssProtocolException("订阅缺少 title");
                var bgmUrl = GetString(item, "bgmUrl");
                var image = GetString(item, "image");
                var posterUrl = image is { Length: <= 2048 } &&
                                !image.Any(char.IsControl) &&
                                AniRssPolicy.IsHttpUrl(image)
                    ? image
                    : null;
                if (!seen.Add(id)) continue;
                result.Add(new AniRssSubscription(
                    id,
                    AniRssPolicy.BangumiSubjectIdFromUrl(bgmUrl),
                    title,
                    GetString(item, "subgroup"),
                    GetBool(item, "enable") ?? false,
                    GetString(item, "url"),
                    posterUrl));
            }
        }
        return result;
    }

    public static AniRssPreview ParsePreview(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("/api/previewAni data 应为对象");
        if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new AniRssProtocolException("/api/previewAni 缺少 items");
        }
        var parsedItems = new List<AniRssPreviewItem>();
        foreach (var element in items.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("preview items 元素应为对象");
            var title = GetString(element, "title") ?? throw new AniRssProtocolException("预览资源缺少 title");
            parsedItems.Add(new AniRssPreviewItem(
                title,
                GetString(element, "reName"),
                GetDouble(element, "episode"),
                GetString(element, "formatSize"),
                GetBool(element, "hasDownloaded") ?? false,
                GetString(element, "subgroup"),
                GetString(element, "pubDate")));
        }
        var omitted = new List<string>();
        if (data.TryGetProperty("omitList", out var omitList) && omitList.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in omitList.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    var value = element.GetString();
                    if (!string.IsNullOrEmpty(value)) omitted.Add(value);
                }
                else if (element.ValueKind == JsonValueKind.Number)
                {
                    omitted.Add(element.GetRawText());
                }
            }
        }
        return new AniRssPreview(GetString(data, "downloadPath") ?? string.Empty, parsedItems, omitted);
    }

    public static IReadOnlyList<AniRssMikanCandidate> ParseMikanCandidates(long subjectId, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("/api/mikan data 应为对象");
        if (!data.TryGetProperty("weeks", out var weeks) || weeks.ValueKind != JsonValueKind.Array)
        {
            throw new AniRssProtocolException("/api/mikan 缺少 weeks");
        }
        var result = new List<AniRssMikanCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var week in weeks.EnumerateArray())
        {
            if (week.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("mikan weeks 元素应为对象");
            var weekLabel = GetString(week, "weekLabel");
            if (!week.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                throw new AniRssProtocolException("mikan week.items 应为数组");
            }
            foreach (var element in items.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("mikan item 应为对象");
                var pageUrl = GetString(element, "url") ?? throw new AniRssProtocolException("mikan item 缺少 url");
                var mikanId = AniRssPolicy.MikanIdFromPageUrl(pageUrl) ??
                              throw new AniRssProtocolException("mikan item url 非法");
                var bangumiUrl = GetString(element, "bgmUrl");
                var urlSubjectId = bangumiUrl is null ? null : AniRssPolicy.BangumiSubjectIdFromUrl(bangumiUrl);
                if (bangumiUrl is not null && urlSubjectId is null)
                {
                    throw new AniRssProtocolException("mikan item bgmUrl 非法");
                }
                var numericSubjectId = GetLong(element, "bgmId");
                if (numericSubjectId is <= 0) numericSubjectId = null;
                if (urlSubjectId is not null && numericSubjectId is not null && urlSubjectId != numericSubjectId)
                {
                    throw new AniRssProtocolException("mikan item Bangumi 身份冲突");
                }
                var candidateSubjectId = urlSubjectId ?? numericSubjectId;
                if (candidateSubjectId is not null && candidateSubjectId != subjectId) continue;
                if (!seen.Add(pageUrl)) continue;
                var title = GetString(element, "title") ?? throw new AniRssProtocolException("mikan item 缺少 title");
                var cover = GetString(element, "cover");
                result.Add(new AniRssMikanCandidate(
                    title,
                    pageUrl,
                    bangumiUrl ?? (candidateSubjectId is long id ? $"https://bgm.tv/subject/{id}" : null),
                    candidateSubjectId,
                    mikanId,
                    weekLabel,
                    AniRssPolicy.ResolveMikanCoverUrl(pageUrl, cover),
                    GetDouble(element, "score"),
                    GetBool(element, "exists") ?? false,
                    candidateSubjectId == subjectId));
            }
        }
        return result;
    }

    public static IReadOnlyList<AniRssGroup> ParseMikanGroups(
        long subjectId,
        AniRssMikanCandidate candidate,
        bool allowUnverifiedIdentity,
        JsonElement data)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (AniRssPolicy.MikanIdFromPageUrl(candidate.PageUrl) is null)
        {
            throw new ArgumentException("Mikan 番剧地址无效", nameof(candidate));
        }
        if (!candidate.IdentityVerified && !allowUnverifiedIdentity)
        {
            throw new ArgumentException("候选缺少 Bangumi 身份，请先明确确认", nameof(candidate));
        }
        if (data.ValueKind != JsonValueKind.Array) throw new AniRssProtocolException("/api/mikanGroup data 应为数组");
        var result = new List<AniRssGroup>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in data.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("mikanGroup 元素应为对象");
            var rss = GetString(element, "rss") ?? throw new AniRssProtocolException("字幕组缺少 rss");
            if (!AniRssPolicy.IsHttpUrl(rss)) throw new AniRssProtocolException("字幕组 rss 非 http(s) 地址");
            var bangumiUrl = GetString(element, "bgmUrl") ?? candidate.BangumiUrl;
            var groupSubjectId = bangumiUrl is null ? null : AniRssPolicy.BangumiSubjectIdFromUrl(bangumiUrl);
            if (bangumiUrl is not null && groupSubjectId is null)
            {
                throw new AniRssProtocolException("字幕组 bgmUrl 非法");
            }
            if (groupSubjectId is not null && groupSubjectId != subjectId) continue;
            if (!seen.Add(rss)) continue;
            var label = GetString(element, "label") ?? throw new AniRssProtocolException("字幕组缺少 label");
            var groupRegex = element.TryGetProperty("groupRegex", out var regexElement) &&
                             regexElement.ValueKind == JsonValueKind.Object
                ? regexElement
                : (JsonElement?)null;
            var tags = ParseStringArray(groupRegex, "tags");
            var combinations = ParseFilterCombinations(
                groupRegex,
                out var filtersTruncated,
                out var filterOptionsTruncated);
            var resources = ParseResources(element);
            result.Add(new AniRssGroup(
                label,
                rss,
                bangumiUrl,
                GetString(element, "updateDay"),
                tags,
                combinations,
                resources,
                groupSubjectId == subjectId,
                filtersTruncated,
                filterOptionsTruncated));
        }
        return result;
    }

    public static JsonObject ParsePreparedPayload(JsonElement data, AniRssCreateRequest request)
    {
        if (data.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("/api/rssToAni data 应为完整 Ani 对象");
        var node = JsonNode.Parse(data.GetRawText()) as JsonObject
                   ?? throw new AniRssProtocolException("/api/rssToAni data 应为完整 Ani 对象");
        try
        {
            return AniRssPolicy.PatchPayload(node, request);
        }
        catch (ArgumentException ex)
        {
            throw new AniRssProtocolException(ex.Message);
        }
    }

    private static List<string> ParseStringArray(JsonElement? groupRegex, string name)
    {
        var result = new List<string>();
        if (groupRegex is not { } regex || !regex.TryGetProperty(name, out var value)) return result;
        if (value.ValueKind != JsonValueKind.Array) throw new AniRssProtocolException($"groupRegex.{name} 应为数组");
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String) throw new AniRssProtocolException($"groupRegex.{name} 元素应为字符串");
            result.Add(element.GetString() ?? string.Empty);
        }
        return result;
    }

    private static List<AniRssFilterCombination> ParseFilterCombinations(
        JsonElement? groupRegex,
        out bool combinationsTruncated,
        out bool optionsTruncated)
    {
        combinationsTruncated = false;
        optionsTruncated = false;
        var result = new List<AniRssFilterCombination>();
        if (groupRegex is not { } regex || !regex.TryGetProperty("regexList", out var value)) return result;
        if (value.ValueKind != JsonValueKind.Array) throw new AniRssProtocolException("groupRegex.regexList 应为二维数组");
        foreach (var rowElement in value.EnumerateArray())
        {
            if (rowElement.ValueKind != JsonValueKind.Array) throw new AniRssProtocolException("regexList 行应为数组");
            var options = new List<AniRssFilterOption>();
            var rowTruncated = false;
            foreach (var optionElement in rowElement.EnumerateArray())
            {
                if (optionElement.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("regexList 选项应为对象");
                var label = GetString(optionElement, "label") ?? throw new AniRssProtocolException("regexList 选项缺少 label");
                var optionRegex = GetString(optionElement, "regex") ?? throw new AniRssProtocolException("regexList 选项缺少 regex");
                if (options.Count >= AniRssPolicy.MaxFilterOptionsPerCombination)
                {
                    rowTruncated = true;
                    break;
                }
                options.Add(new AniRssFilterOption(label, optionRegex));
            }
            if (rowTruncated)
            {
                // 跳过超限组合，避免选中后向服务端提交不完整的匹配规则；尾部空行/超限行不算组合截断。
                optionsTruncated = true;
                continue;
            }
            if (options.Count == 0) continue;
            if (result.Count >= AniRssPolicy.MaxFilterCombinationsPerGroup)
            {
                combinationsTruncated = true;
                break;
            }
            result.Add(new AniRssFilterCombination(options));
        }
        return result;
    }

    private static List<AniRssGroupResource> ParseResources(JsonElement group)
    {
        var result = new List<AniRssGroupResource>();
        if (!group.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return result;
        foreach (var element in items.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) throw new AniRssProtocolException("字幕组资源应为对象");
            var title = GetString(element, "title") ?? throw new AniRssProtocolException("字幕组资源缺少 title");
            result.Add(new AniRssGroupResource(
                title,
                GetString(element, "formatSize"),
                GetString(element, "createdAt")));
        }
        return result;
    }

    private static string? GetString(JsonElement objectElement, string name)
    {
        if (!objectElement.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool? GetBool(JsonElement objectElement, string name)
    {
        if (!objectElement.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static long? GetLong(JsonElement objectElement, string name)
    {
        if (!objectElement.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number) return null;
        return value.TryGetInt64(out var number) ? number : null;
    }

    private static double? GetDouble(JsonElement objectElement, string name)
    {
        if (!objectElement.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number) return null;
        return value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
    }
}
