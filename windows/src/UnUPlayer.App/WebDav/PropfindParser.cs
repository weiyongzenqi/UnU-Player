using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using UnUPlayer.App.Media;

namespace UnUPlayer.App.WebDav;

/// <summary>
/// 解析 WebDAV PROPFIND multi-status XML 响应。只读取 multistatus/response 直接子节点与
/// propstat/prop 内的 DAV 属性，兼容任意命名空间前缀；禁用 DTD/外部实体防 XXE。
/// 空/白色 displayname 回退去 query/fragment 后的 href 末段；严格解析 RFC/ISO 日期，其他归零。
/// </summary>
public static class PropfindParser
{
    private const long MaxDocumentChars = 8L * 1024 * 1024;

    private static readonly string[] IsoOffsetFormats =
    [
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
    ];

    private static readonly string[] IsoUtcFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
    ];

    private static readonly string[] RfcFormats =
    [
        "r",
        "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
    ];

    public static IReadOnlyList<MediaEntry> Parse(string xml) => ParseCore(xml, false);

    internal static IReadOnlyList<MediaEntry> ParseForScan(string xml) => ParseCore(xml, true);

    private static IReadOnlyList<MediaEntry> ParseCore(string xml, bool strict)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new XmlException("PROPFIND 响应为空");
        }
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocumentChars,
        };
        XDocument document;
        using (var stringReader = new StringReader(xml))
        using (var reader = XmlReader.Create(stringReader, settings))
        {
            document = XDocument.Load(reader);
        }
        if (document.Root is null)
        {
            throw new XmlException("PROPFIND 响应缺少根元素");
        }

        if (strict && !IsName(document.Root, "multistatus")) throw new XmlException("目录响应格式错误");
        var entries = new List<MediaEntry>();
        foreach (var response in document.Root.Elements().Where(element => IsName(element, "response")))
        {
            if (response.Descendants().Any(element => IsName(element, "response")))
            {
                throw new XmlException("PROPFIND 响应包含嵌套 response");
            }

            string? href = null;
            string? displayName = null;
            long contentLength = 0;
            long lastModified = 0;
            var isCollection = false;
            var knownType = false;
            if (strict && (!IsSuccessfulPropstat(response) || response.Elements().Count(e => IsName(e, "href")) != 1))
                throw new XmlException("目录条目不完整");
            foreach (var child in response.Elements())
            {
                if (IsName(child, "href"))
                {
                    href ??= child.Value.Trim();
                    continue;
                }
                if (!IsName(child, "propstat")) continue;
                if (!IsSuccessfulPropstat(child)) continue;
                foreach (var prop in child.Elements().Where(element => IsName(element, "prop")))
                {
                    foreach (var property in prop.Elements())
                    {
                        if (IsName(property, "displayname"))
                        {
                            var value = property.Value.Trim();
                            if (value.Length > 0) displayName = value;
                        }
                        else if (IsName(property, "getcontentlength"))
                        {
                            var value = property.Value.Trim();
                            if (value.Length > 0 &&
                                long.TryParse(
                                    value,
                                    NumberStyles.None,
                                    CultureInfo.InvariantCulture,
                                    out var parsedLength))
                            {
                                contentLength = parsedLength;
                            }
                        }
                        else if (IsName(property, "getlastmodified"))
                        {
                            var parsed = ParseDate(property.Value);
                            if (parsed != 0) lastModified = parsed;
                        }
                        else if (IsName(property, "resourcetype"))
                        {
                            knownType = true;
                            if (property.Descendants().Any(element => IsName(element, "collection")))
                            {
                                isCollection = true;
                            }
                        }
                    }
                }
            }

            // 可选属性可能单独返回 404，资源类型必须来自成功的属性组。
            if (strict && (string.IsNullOrWhiteSpace(href) || !knownType))
                throw new XmlException("无法确认目录条目类型");
            if (string.IsNullOrWhiteSpace(href)) continue;
            var name = string.IsNullOrWhiteSpace(displayName) ? FallbackName(href) : displayName;
            entries.Add(new MediaEntry(name, href, isCollection, contentLength, lastModified));
        }
        if (strict && entries.Count == 0) throw new XmlException("目录响应没有任何资源");
        return entries;
    }

    private static bool IsName(XElement element, string localName) =>
        element.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase) &&
        (element.Name.NamespaceName.Length == 0 ||
         element.Name.NamespaceName.Equals("DAV:", StringComparison.OrdinalIgnoreCase));

    private static bool IsSuccessfulPropstat(XElement propstat)
    {
        var status = propstat.Elements()
            .FirstOrDefault(element => IsName(element, "status"))?
            .Value.Trim();
        if (string.IsNullOrEmpty(status)) return true;
        var parts = status.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 ||
            !parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) &&
               code == 200;
    }

    private static string FallbackName(string href)
    {
        var clean = StripQueryAndFragment(href);
        var trimmed = clean.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        var rawName = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        var name = DecodeFallbackSegment(rawName);
        return string.IsNullOrEmpty(name) ? clean : name;
    }

    private static string DecodeFallbackSegment(string value)
    {
        if (value.Length == 0) return value;
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static string StripQueryAndFragment(string value)
    {
        var query = value.IndexOf('?');
        var hash = value.IndexOf('#');
        var cut = query < 0 ? hash : hash < 0 ? query : Math.Min(query, hash);
        return cut < 0 ? value : value[..cut];
    }

    private static long ParseDate(string value)
    {
        var text = value.Trim();
        if (text.Length == 0) return 0;
        if (text.Length >= 5 && text[4] == '-')
        {
            if (DateTimeOffset.TryParseExact(
                    text,
                    IsoOffsetFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var offsetParsed))
            {
                return offsetParsed.ToUnixTimeMilliseconds();
            }
            if (DateTimeOffset.TryParseExact(
                    text,
                    IsoUtcFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var utcParsed))
            {
                return utcParsed.ToUnixTimeMilliseconds();
            }
            return 0;
        }

        if (TryNormalizeRfcOffset(text, out var normalized) &&
            DateTimeOffset.TryParseExact(
                normalized,
                "ddd, dd MMM yyyy HH:mm:ss zzz",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var rfcOffsetParsed))
        {
            return rfcOffsetParsed.ToUnixTimeMilliseconds();
        }
        if (DateTimeOffset.TryParseExact(
                text,
                RfcFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var rfcParsed))
        {
            return rfcParsed.ToUnixTimeMilliseconds();
        }
        return 0;
    }

    private static bool TryNormalizeRfcOffset(string text, out string normalized)
    {
        normalized = text;
        var space = text.LastIndexOf(' ');
        if (space <= 0 || space + 6 != text.Length) return false;
        var offset = text[(space + 1)..];
        if (offset.Length != 5 ||
            (offset[0] != '+' && offset[0] != '-') ||
            !char.IsAsciiDigit(offset[1]) ||
            !char.IsAsciiDigit(offset[2]) ||
            !char.IsAsciiDigit(offset[3]) ||
            !char.IsAsciiDigit(offset[4]))
        {
            return false;
        }
        normalized = text[..(space + 1)] + offset[..3] + ":" + offset[3..];
        return true;
    }
}
