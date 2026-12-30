using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace UnUPlayer.App.Library;

public sealed record TvShowNfo(
    long? TmdbId,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Plot,
    double? Rating,
    string? ReleaseDate,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Studios)
{
    // 自动扫描区分未声明 ID 和已声明但无法确认的身份，后者不能回退到同名合并。
    internal bool HasInvalidIdentity { get; init; }
    internal SourceNfoIdentity? SourceIdentity { get; init; }
}

public sealed record SeasonNfo(
    int SeasonNumber,
    string? Title,
    int? Year,
    string? ReleaseDate);

public sealed record EpisodeNfo(
    string? Title,
    string? Plot,
    double? Rating,
    int? Year,
    string? Aired,
    int? Episode,
    int? Season,
    int? Runtime);

public sealed record BangumiIni(long Id, int Offset = 0);

/// <summary>
/// 本地番剧库 NFO/INI 解析（与 Android/旧桌面实现语义对齐）：
/// tvshow.nfo / season.nfo / episodedetails NFO 使用禁用 DTD 与外部解析器的 XmlReader，
/// 失败返回 null；bangumi.ini 只解析 [Bangumi] 段的 id 与 offset。
/// </summary>
public static class NfoParser
{
    public static TvShowNfo? ParseTvShowNfo(string? xml) => ParseTvShowNfo(xml, resolveIdentity: false);

    internal static TvShowNfo? ParseTvShowNfo(string? xml, bool resolveIdentity)
    {
        var root = LoadXmlRoot(xml);
        if (root is null) return null;
        long? tmdbId = null, sourceTmdbId = null;
        var hasTmdbId = false;
        var conflictingIds = false;
        string? title = null;
        string? originalTitle = null;
        int? year = null;
        string? plot = null;
        double? rating = null;
        string? releaseDate = null;
        var genres = new List<string>();
        var studios = new List<string>();
        foreach (var element in OutsideActors(root))
        {
            var name = element.Name.LocalName;
            var text = element.Value.Trim();
            switch (name)
            {
                case "tmdbid":
                case "uniqueid" when string.Equals(element.Attribute("type")?.Value, "tmdb",
                         StringComparison.OrdinalIgnoreCase):
                    var id = ParseLong(text);
                    // 严格 NFO 展示沿用原有优先级。增量身份独立校验所有字段，不使用后来手动匹配的 ID。
                    if (name == "tmdbid" || tmdbId is null) tmdbId = id;
                    hasTmdbId = true;
                    // 允许冗余字段留空或损坏，只要所有有效来源都指向同一节目。
                    if (id is > 0)
                    {
                        if (sourceTmdbId is not null && sourceTmdbId != id) conflictingIds = true;
                        sourceTmdbId ??= id;
                    }
                    break;
                case "title":
                    if (string.IsNullOrEmpty(title) && text.Length > 0) title = text;
                    break;
                case "originaltitle":
                    originalTitle = text.Length == 0 ? null : text;
                    break;
                case "year":
                    year = ParseInt(text);
                    break;
                case "plot":
                    plot = text.Length == 0 ? null : text;
                    break;
                case "rating":
                    rating = ParseDouble(text);
                    break;
                case "premiered" when releaseDate is null:
                case "releasedate":
                    if (text.Length > 0) releaseDate = text;
                    break;
                case "genre":
                    if (text.Length > 0) genres.Add(text);
                    break;
                case "studio":
                    if (text.Length > 0) studios.Add(text);
                    break;
            }
        }
        if (string.IsNullOrEmpty(title)) return null;
        var invalidIdentity = conflictingIds || (hasTmdbId && sourceTmdbId is null) ||
            !root.Name.LocalName.Equals("tvshow", StringComparison.OrdinalIgnoreCase);
        // 独立节目仍可按标题入库，不能让冲突字段的排列顺序决定后续刮削使用的 ID。
        if (resolveIdentity) tmdbId = invalidIdentity ? null : sourceTmdbId;
        return new TvShowNfo(tmdbId, title, originalTitle, year, plot, rating, releaseDate, genres, studios)
        {
            HasInvalidIdentity = resolveIdentity && invalidIdentity,
            SourceIdentity = invalidIdentity || title.Length > 512 ? null : new(sourceTmdbId, title, year),
        };
    }

    public static SeasonNfo? ParseSeasonNfo(string? xml)
    {
        var root = LoadXmlRoot(xml);
        if (root is null) return null;
        int? seasonNumber = null;
        string? title = null;
        int? year = null;
        string? releaseDate = null;
        foreach (var element in root.Descendants())
        {
            var text = element.Value.Trim();
            switch (element.Name.LocalName)
            {
                case "seasonnumber":
                    seasonNumber = ParseInt(text);
                    break;
                case "title":
                    title = text.Length == 0 ? null : text;
                    break;
                case "year":
                    year = ParseInt(text);
                    break;
                case "premiered" when releaseDate is null:
                case "releasedate":
                    if (text.Length > 0) releaseDate = text;
                    break;
            }
        }
        return seasonNumber is int number ? new SeasonNfo(number, title, year, releaseDate) : null;
    }

    public static EpisodeNfo? ParseEpisodeNfo(string? xml)
    {
        var root = LoadXmlRoot(xml);
        if (root is null) return null;
        string? title = null;
        string? plot = null;
        double? rating = null;
        int? year = null;
        string? aired = null;
        int? episode = null;
        int? season = null;
        int? runtime = null;
        foreach (var element in root.Descendants())
        {
            var text = element.Value.Trim();
            switch (element.Name.LocalName)
            {
                case "title":
                    title = text.Length == 0 ? null : text;
                    break;
                case "plot":
                    plot = text.Length == 0 ? null : text;
                    break;
                case "rating":
                    rating = ParseDouble(text);
                    break;
                case "year":
                    year = ParseInt(text);
                    break;
                case "aired":
                    aired = text.Length == 0 ? null : text;
                    break;
                case "episode":
                    episode = ParseInt(text);
                    break;
                case "season":
                    season = ParseInt(text);
                    break;
                case "runtime":
                    runtime = ParseInt(text);
                    break;
            }
        }
        return new EpisodeNfo(title, plot, rating, year, aired, episode, season, runtime);
    }

    public static BangumiIni? ParseBangumiIni(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var inSection = false;
        long? id = null;
        var offset = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (line.Equals("[Bangumi]", StringComparison.OrdinalIgnoreCase))
                {
                    inSection = true;
                    continue;
                }
                if (inSection) break;
                continue;
            }
            if (!inSection) continue;
            var separator = line.IndexOf('=');
            if (separator < 0) continue;
            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            switch (key.ToLowerInvariant())
            {
                case "id":
                    id = ParseLong(value);
                    break;
                case "offset":
                    offset = ParseInt(value) ?? 0;
                    break;
            }
        }
        return id is long valueId ? new BangumiIni(valueId, offset) : null;
    }

    private static XElement? LoadXmlRoot(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersInDocument = 8L * 1024 * 1024,
                CloseInput = true,
            };
            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            return document.Root;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<XElement> OutsideActors(XElement root)
    {
        foreach (var element in root.Descendants())
        {
            if (IsInsideActor(element)) continue;
            yield return element;
        }
    }

    private static bool IsInsideActor(XElement element)
    {
        for (var current = element; current is not null; current = current.Parent)
        {
            if (current.Name.LocalName == "actor") return true;
        }
        return false;
    }

    private static long? ParseLong(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static int? ParseInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static double? ParseDouble(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) &&
        double.IsFinite(result)
            ? result
            : null;
}
