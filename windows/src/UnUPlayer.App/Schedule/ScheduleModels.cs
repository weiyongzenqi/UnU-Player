using System.Globalization;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Library;
using UnUPlayer.App.Network;

namespace UnUPlayer.App.Schedule;

/// <summary>时间表观看计划；Storage 值与 Android 侧 ScheduleStatus.name 保持一致，便于后续同步互操作。</summary>
public enum ScheduleStatus
{
    None = 0,
    Want = 1,
    Watching = 2,
    Dropped = 3,
}

public static class ScheduleStatuses
{
    public const string WantStorage = "WANT";
    public const string WatchingStorage = "WATCHING";
    public const string DroppedStorage = "DROPPED";

    public static bool TryParseStorage(string? value, out ScheduleStatus status)
    {
        switch ((value ?? string.Empty).Trim().ToUpperInvariant())
        {
            case WantStorage:
                status = ScheduleStatus.Want;
                return true;
            case WatchingStorage:
                status = ScheduleStatus.Watching;
                return true;
            case DroppedStorage:
                status = ScheduleStatus.Dropped;
                return true;
            default:
                status = ScheduleStatus.None;
                return false;
        }
    }

    public static string ToStorage(ScheduleStatus status) => status switch
    {
        ScheduleStatus.Want => WantStorage,
        ScheduleStatus.Watching => WatchingStorage,
        ScheduleStatus.Dropped => DroppedStorage,
        _ => string.Empty,
    };

    public static string Label(ScheduleStatus status) => status switch
    {
        ScheduleStatus.Want => "想看",
        ScheduleStatus.Watching => "在看",
        ScheduleStatus.Dropped => "丢弃",
        _ => "未标记",
    };
}

/// <summary>本地时间表标记；SyncVersion 为后续跨设备同步保留的单调逻辑版本。</summary>
public sealed record ScheduleWatch(
    long SubjectId,
    string Title,
    int AirWeekday,
    long? AnimeId,
    long? TmdbId,
    long WatchedAtMs,
    ScheduleStatus Status,
    long SyncVersion);

/// <summary>本次会话内的本地写入覆盖：保留逻辑版本、状态与数据库返回的规范化 watch。</summary>
public readonly record struct ScheduleLocalWatchWrite(
    long Version,
    ScheduleStatus Status,
    ScheduleWatch? Saved);

/// <summary>取消标记墓碑：用于后续同步避免旧设备快照把已删除标记带回来。</summary>
public sealed record ScheduleWatchDeletion(
    long SubjectId,
    long DeletedAtMs,
    long SyncVersion);

/// <summary>周表条目：来自 Bangumi 官方 /calendar，并合并本地观看计划状态。</summary>
public sealed record ScheduleEntry(
    long SubjectId,
    string Title,
    string? OriginalTitle,
    int Weekday,
    string? AirDate,
    string? PosterUrl,
    double? Rating,
    int? Rank,
    int? WatchingCount,
    long? AnimeId,
    long? TmdbId,
    ScheduleStatus Status,
    ScheduleLibraryMatch? LibraryMatch = null,
    string? Platform = null)
{
    public bool Watched => Status != ScheduleStatus.None;
    internal DateTimeOffset? BroadcastAt { get; init; }
    internal string? BroadcastLabel => BroadcastAt?.ToString("HH:mm", CultureInfo.InvariantCulture);

    public bool IsTheatrical =>
        string.Equals(Platform?.Trim(), ScheduleSeason.TheatricalPlatform, StringComparison.Ordinal);
}

public static class ScheduleTime
{
    /// <summary>ISO 星期约定：1=周一 … 7=周日。</summary>
    public static int CurrentWeekday(DateTimeOffset localNow) =>
        ((int)localNow.DayOfWeek + 6) % 7 + 1;

    public static bool IsValidWeekday(int weekday) => weekday is >= 1 and <= 7;

    public static string WeekdayLabel(int weekday) => weekday switch
    {
        1 => "周一",
        2 => "周二",
        3 => "周三",
        4 => "周四",
        5 => "周五",
        6 => "周六",
        7 => "周日",
        _ => "未知",
    };

    /// <summary>ISO 日期（YYYY-MM-DD）按字面日历日推算星期（1=周一 … 7=周日）；非法输入返回 null。</summary>
    public static int? IsoDateToWeekday(string? date)
    {
        if (string.IsNullOrWhiteSpace(date)) return null;
        if (!DateOnly.TryParseExact(
                date.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return null;
        }
        return ((int)parsed.DayOfWeek + 6) % 7 + 1;
    }
}

/// <summary>时间表主动搜索历史：最近使用优先、忽略大小写去重、单条最长 120 字符、默认最多 12 条。</summary>
public static class ScheduleSearchHistoryPolicy
{
    public const int DefaultLimit = 12;
    public const int MaxQueryChars = 120;

    public static string NormalizeQuery(string? query)
    {
        if (string.IsNullOrEmpty(query)) return string.Empty;
        var builder = new StringBuilder(Math.Min(query.Length, MaxQueryChars));
        for (var i = 0; i < query.Length; i++)
        {
            var ch = query[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= query.Length || !char.IsLowSurrogate(query[i + 1])) continue;
                if (builder.Length + 2 > MaxQueryChars) break;
                builder.Append(ch).Append(query[++i]);
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            if (char.IsControl(ch))
            {
                if (builder.Length < MaxQueryChars) builder.Append(' ');
                continue;
            }
            if (builder.Length >= MaxQueryChars) break;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    /// <summary>按字符上限做代理对安全截断（不拆分代理对，不保留末尾孤立高代理）。</summary>
    public static string TruncateSafe(string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0) return string.Empty;
        if (value.Length <= maxChars)
        {
            return char.IsHighSurrogate(value[^1]) ? value[..^1] : value;
        }
        var cut = maxChars;
        if (char.IsHighSurrogate(value[cut - 1])) cut--;
        return value[..cut].TrimEnd();
    }

    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? history, int limit = DefaultLimit) =>
        Update(history, string.Empty, limit);

    public static IReadOnlyList<string> Update(
        IReadOnlyList<string>? history,
        string? query,
        int limit = DefaultLimit)
    {
        if (limit <= 0) return [];
        var normalized = NormalizeQuery(query);
        var result = new List<string>(Math.Min(limit, (history?.Count ?? 0) + 1));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (normalized.Length > 0)
        {
            result.Add(normalized);
            seen.Add(normalized);
        }
        if (history is null) return result;
        foreach (var item in history)
        {
            if (result.Count >= limit) break;
            var candidate = NormalizeQuery(item);
            if (candidate.Length == 0 || !seen.Add(candidate)) continue;
            result.Add(candidate);
        }
        return result;
    }
}

/// <summary>时间表主动搜索关键词/纯数字 subject ID 规范化纯逻辑。</summary>
public static class ScheduleSearchQuery
{
    public const int MaxSubjectIdDigits = 9;

    public static long? TryParseSubjectId(string? keyword)
    {
        var text = keyword ?? string.Empty;
        if (text.Length is < 1 or > MaxSubjectIdDigits || !text.All(char.IsAsciiDigit)) return null;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;
    }

    public static string Normalize(string? raw, int maxChars = BangumiScrapeClient.MaxKeywordChars)
    {
        var normalized = ScheduleSearchHistoryPolicy.NormalizeQuery(raw);
        return ScheduleSearchHistoryPolicy.TruncateSafe(normalized, Math.Clamp(maxChars, 1, ScheduleSearchHistoryPolicy.MaxQueryChars));
    }
}

/// <summary>把 Bangumi 搜索结果映射为时间表卡片条目，并合并本地观看计划状态。</summary>
public static class ScheduleSearchMapper
{
    public const int MaxResults = 20;

    public static IReadOnlyList<ScheduleEntry> BuildEntries(
        IReadOnlyList<BangumiScrapeSubject> subjects,
        IReadOnlyList<ScheduleWatch>? watches = null,
        int limit = MaxResults)
    {
        if (subjects is null) return [];
        limit = Math.Clamp(limit, 1, MaxResults);
        var watchStatus = new Dictionary<long, ScheduleStatus>();
        if (watches is not null)
        {
            foreach (var watch in watches)
            {
                if (watch is null || watch.SubjectId <= 0 || watch.Status == ScheduleStatus.None) continue;
                watchStatus[watch.SubjectId] = watch.Status;
            }
        }
        var result = new List<ScheduleEntry>(Math.Min(limit, subjects.Count));
        var seen = new HashSet<long>();
        foreach (var subject in subjects)
        {
            if (result.Count >= limit) break;
            if (subject is null || subject.SubjectId <= 0) continue;
            if (!seen.Add(subject.SubjectId)) continue;
            var title = ScheduleCalendarParser.SanitizeText(subject.Title, ScheduleCalendarParser.MaxTitleChars);
            if (title.Length == 0) continue;
            var originalRaw = ScheduleCalendarParser.SanitizeText(
                subject.OriginalTitle,
                ScheduleCalendarParser.MaxTitleChars);
            var originalTitle = originalRaw.Length > 0 &&
                !string.Equals(originalRaw, title, StringComparison.Ordinal)
                ? originalRaw
                : null;
            var airDate = ScheduleCalendarParser.SanitizeAirDate(subject.Date);
            var posterUrl = ScheduleCalendarParser.SanitizePosterUrl(subject.PosterUrl);
            var rating = subject.Rating is double score && double.IsFinite(score) && score > 0
                ? score
                : (double?)null;
            var status = watchStatus.TryGetValue(subject.SubjectId, out var marked)
                ? marked
                : ScheduleStatus.None;
            result.Add(new ScheduleEntry(
                subject.SubjectId,
                title,
                originalTitle,
                ScheduleTime.IsoDateToWeekday(airDate) ?? 0,
                airDate.Length > 0 ? airDate : null,
                posterUrl,
                rating,
                subject.Rank is > 0 ? subject.Rank : null,
                subject.WatchingCount is > 0 ? subject.WatchingCount : null,
                null,
                null,
                status));
        }
        return result;
    }
}

/// <summary>合并本地观看计划与周表条目生成「已标记番剧」列表。</summary>
public static class ScheduleWatchMerge
{
    public static IReadOnlyList<ScheduleEntry> BuildMarkedEntries(
        IReadOnlyList<ScheduleWatch> watches,
        IReadOnlyList<ScheduleEntry> weekEntries,
        IReadOnlyList<ScheduleEntry>? seasonEntries = null)
    {
        if (watches is null || watches.Count == 0) return [];
        var weekBySubject = new Dictionary<long, ScheduleEntry>();
        foreach (var entry in weekEntries ?? [])
        {
            if (entry is null || entry.SubjectId <= 0) continue;
            weekBySubject.TryAdd(entry.SubjectId, entry);
        }
        foreach (var entry in seasonEntries ?? [])
        {
            if (entry is null || entry.SubjectId <= 0) continue;
            weekBySubject.TryAdd(entry.SubjectId, entry);
        }
        var result = new List<ScheduleEntry>();
        var seen = new HashSet<long>();
        foreach (var watch in watches)
        {
            if (watch is null || watch.SubjectId <= 0 || watch.Status == ScheduleStatus.None) continue;
            if (!seen.Add(watch.SubjectId)) continue;
            if (weekBySubject.TryGetValue(watch.SubjectId, out var entry))
            {
                result.Add(entry with { Status = watch.Status });
                continue;
            }
            result.Add(new ScheduleEntry(
                watch.SubjectId,
                watch.Title,
                null,
                ScheduleTime.IsValidWeekday(watch.AirWeekday) ? watch.AirWeekday : 0,
                null,
                null,
                null,
                null,
                null,
                watch.AnimeId,
                watch.TmdbId,
                watch.Status));
        }
        return result
            .OrderBy(entry => entry.Status)
            .ThenBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.SubjectId)
            .ToList();
    }
}

/// <summary>时间表详情纯逻辑：解析权威条目状态并组装元数据行，便于单元测试与 UI 复用。</summary>
public static class ScheduleDetailState
{
    public static ScheduleEntry? ResolveEntry(
        long subjectId,
        ScheduleEntry? listedEntry,
        ScheduleEntry? detailEntry,
        IReadOnlyList<ScheduleWatch>? watches)
    {
        if (subjectId <= 0) return null;
        if (listedEntry is not null && listedEntry.SubjectId == subjectId) return listedEntry;
        if (detailEntry is null) return null;
        var status = ScheduleStatus.None;
        if (watches is not null)
        {
            foreach (var watch in watches)
            {
                if (watch is null || watch.SubjectId != subjectId || watch.Status == ScheduleStatus.None) continue;
                status = watch.Status;
                break;
            }
        }
        return detailEntry.Status == status ? detailEntry : detailEntry with { Status = status };
    }

    public static string BuildMetaLine(ScheduleEntry? entry, BangumiScrapeSubject? subject,
        TmdbTvDetails? tmdb = null)
    {
        var parts = new List<string>();
        if (entry is not null && ScheduleTime.IsValidWeekday(entry.Weekday))
        {
            parts.Add(ScheduleTime.WeekdayLabel(entry.Weekday));
            if (entry.BroadcastLabel is { } time) parts.Add($"当地时间 {time} 放送");
        }
        var date = subject?.Date ?? entry?.AirDate;
        if (!string.IsNullOrWhiteSpace(date)) parts.Add($"首播 {date}");
        var platform = !string.IsNullOrWhiteSpace(subject?.Platform)
            ? subject.Platform
            : entry?.Platform;
        if (!string.IsNullOrWhiteSpace(platform)) parts.Add(platform.Trim());
        var rating = Positive(subject?.Rating) ?? Positive(entry?.Rating);
        if (rating is double score) parts.Add($"评分 {score:0.0}");
        if (Positive(tmdb?.VoteAverage) is double tmdbScore) parts.Add($"TMDB {tmdbScore:0.0}");
        if (subject?.EpisodeCount is int count && count > 0) parts.Add($"共 {count} 集");
        var rank = Positive(subject?.Rank) ?? Positive(entry?.Rank);
        if (rank is int rankValue) parts.Add($"排名 #{rankValue}");
        var watching = Positive(subject?.WatchingCount) ?? Positive(entry?.WatchingCount);
        if (watching is int watchingValue) parts.Add($"在看 {watchingValue}");
        if (entry is not null && entry.Status != ScheduleStatus.None)
        {
            parts.Add(ScheduleStatuses.Label(entry.Status));
        }
        if (parts.Count == 0) parts.Add("暂无更多信息");
        return string.Join(" · ", parts);
    }

    private static double? Positive(double? value) =>
        value is double number && double.IsFinite(number) && number > 0 ? number : null;

    private static int? Positive(int? value) =>
        value is int number && number > 0 ? number : null;
}

/// <summary>
/// Bangumi 官方 GET /calendar 响应解析：仅保留动画条目，校验字段边界与图片地址，
/// 按星期/在看人数/标题排序，并合并本地观看状态。格式错误抛出 FormatException。
/// </summary>
public static class ScheduleCalendarParser
{
    public const int MaxEntries = 5000;
    public const int MaxTitleChars = 500;
    internal const int MaxAirDateChars = 32;
    internal const int MaxPosterUrlChars = 2048;

    public static IReadOnlyList<ScheduleEntry> Parse(string json, IReadOnlyList<ScheduleWatch>? watches = null)
    {
        if (json is null) throw new ArgumentNullException(nameof(json));
        var watchBySubject = new Dictionary<long, ScheduleStatus>();
        if (watches is not null)
        {
            foreach (var watch in watches)
            {
                if (watch is null || watch.SubjectId <= 0 || watch.Status == ScheduleStatus.None) continue;
                watchBySubject.TryAdd(watch.SubjectId, watch.Status);
            }
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException ex)
        {
            throw new FormatException("Bangumi 时间表响应解析失败", ex);
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("Bangumi 时间表响应格式无效");
            }
            var entries = new List<ScheduleEntry>();
            var seen = new HashSet<long>();
            foreach (var day in document.RootElement.EnumerateArray())
            {
                if (entries.Count >= MaxEntries) break;
                if (day.ValueKind != JsonValueKind.Object) continue;
                if (!day.TryGetProperty("weekday", out var weekdayElement) ||
                    weekdayElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var dayWeekday = ToInt(GetLong(weekdayElement, "id"));
                if (dayWeekday is null || !ScheduleTime.IsValidWeekday(dayWeekday.Value)) continue;
                if (!day.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (entries.Count >= MaxEntries) break;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var entry = ParseItem(item, dayWeekday.Value, watchBySubject);
                    if (entry is not null && seen.Add(entry.SubjectId)) entries.Add(entry);
                }
            }
            return Order(entries);
        }
    }

    internal static IReadOnlyList<ScheduleEntry> Order(IEnumerable<ScheduleEntry> entries) => entries
        .OrderBy(entry => entry.Weekday)
        .ThenByDescending(entry => entry.WatchingCount ?? 0)
        .ThenBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase)
        .ThenBy(entry => entry.SubjectId)
        .ToList();

    private static ScheduleEntry? ParseItem(
        JsonElement item,
        int weekday,
        Dictionary<long, ScheduleStatus> watchBySubject)
    {
        var subjectId = GetLong(item, "id") ?? 0;
        if (subjectId <= 0) return null;
        var type = GetLong(item, "type");
        if (type is not null and not 0 and not 2) return null;
        var name = SanitizeText(GetString(item, "name"), MaxTitleChars);
        var nameCn = SanitizeText(GetString(item, "name_cn"), MaxTitleChars);
        var title = nameCn.Length > 0 ? nameCn : name;
        if (title.Length == 0) return null;
        var originalTitle = nameCn.Length > 0 && name.Length > 0 &&
            !string.Equals(name, nameCn, StringComparison.Ordinal)
            ? name
            : null;
        var airDate = SanitizeText(GetString(item, "air_date"), MaxAirDateChars);
        var posterUrl = ParsePosterUrl(item);
        double? rating = null;
        int? rank = null;
        if (item.TryGetProperty("rating", out var ratingElement) &&
            ratingElement.ValueKind == JsonValueKind.Object)
        {
            var score = GetDouble(ratingElement, "score");
            if (score is double value && double.IsFinite(value) && value > 0) rating = value;
        }
        if (item.TryGetProperty("rank", out var rankElement) && rankElement.ValueKind == JsonValueKind.Number &&
            rankElement.TryGetInt32(out var rankValue) && rankValue > 0)
        {
            rank = rankValue;
        }
        int? watchingCount = null;
        if (item.TryGetProperty("collection", out var collection) &&
            collection.ValueKind == JsonValueKind.Object)
        {
            var doing = GetLong(collection, "doing");
            if (doing is > 0 and <= int.MaxValue) watchingCount = (int)doing.Value;
        }
        var status = watchBySubject.TryGetValue(subjectId, out var marked) ? marked : ScheduleStatus.None;
        return new ScheduleEntry(
            SubjectId: subjectId,
            Title: title,
            OriginalTitle: originalTitle,
            Weekday: weekday,
            AirDate: airDate.Length > 0 ? airDate : null,
            PosterUrl: posterUrl,
            Rating: rating,
            Rank: rank,
            WatchingCount: watchingCount,
            AnimeId: null,
            TmdbId: null,
            Status: status);
    }

    private static string? ParsePosterUrl(JsonElement item)
    {
        if (!item.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var field in new[] { "large", "common", "medium" })
        {
            var candidate = GetString(images, field);
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var sanitized = SanitizePosterUrl(candidate);
            if (sanitized is not null) return sanitized;
        }
        return null;
    }

    internal static string SanitizeAirDate(string? value) => SanitizeText(value, MaxAirDateChars);

    internal static string? SanitizePosterUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var trimmed = candidate.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxPosterUrlChars || trimmed.Any(char.IsControl))
        {
            return null;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }
        var endpoints = BangumiEndpointPolicy.Current;
        var mapped = endpoints.Preset == BangumiSourcePreset.Official
            ? trimmed
            : BangumiEndpointPolicy.MapImageUrl(trimmed, endpoints, GatewayConnectionPolicy.Snapshot);
        return mapped is not null && mapped.Length <= MaxPosterUrlChars ? mapped : null;
    }

    internal static string SanitizeText(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        Span<char> buffer = maxChars <= 512 ? stackalloc char[maxChars] : new char[maxChars];
        var count = 0;
        for (var i = 0; i < value.Length && count < maxChars; i++)
        {
            var ch = value[i];
            if (char.IsControl(ch)) continue;
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) continue;
                if (count + 2 > maxChars) break;
                buffer[count++] = ch;
                buffer[count++] = value[++i];
                continue;
            }
            if (char.IsLowSurrogate(ch)) continue;
            buffer[count++] = ch;
        }
        return new string(buffer[..count]).Trim();
    }

    private static int? ToInt(long? value) =>
        value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        return property.GetString();
    }

    private static long? GetLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        return property.TryGetInt64(out var value) ? value : null;
    }

    private static double? GetDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        return property.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
    }
}
