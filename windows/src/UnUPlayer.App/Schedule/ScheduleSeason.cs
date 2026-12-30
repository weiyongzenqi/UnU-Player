using System.Globalization;
using UnUPlayer.App.Library;

namespace UnUPlayer.App.Schedule;

/// <summary>时间表历史季度坐标：仅接受 2000..2100 年的 1/4/7/10 月起始季度。</summary>
public readonly record struct ScheduleQuarter(int Year, int Month);

/// <summary>
/// 时间表历史季度纯逻辑：季度命名/回退、官方目录条目映射卡片与剧场版过滤。
/// 数据源为 Bangumi 官方 GET /v0/subjects?type=2&amp;year&amp;month（与 Android 网关 /sn 的上游字段同构）。
/// </summary>
public static class ScheduleSeason
{
    public const int MinYear = 2000;
    public const int MaxYear = 2100;
    public const string TheatricalPlatform = "剧场";
    public const int DefaultRecentQuarterCount = 3;

    public static bool IsValidQuarter(int year, int month) =>
        year is >= MinYear and <= MaxYear && month is 1 or 4 or 7 or 10;

    public static int QuarterStartMonth(int month)
    {
        if (month is < 1 or > 12) throw new ArgumentOutOfRangeException(nameof(month));
        return (month - 1) / 3 * 3 + 1;
    }

    public static ScheduleQuarter CurrentQuarter(DateTimeOffset localNow)
    {
        if (localNow.Year < MinYear) return new ScheduleQuarter(MinYear, 1);
        if (localNow.Year > MaxYear) return new ScheduleQuarter(MaxYear, 10);
        return new ScheduleQuarter(localNow.Year, QuarterStartMonth(localNow.Month));
    }

    /// <summary>选季对话框可选年份：从当前季度所在年倒序到 MinYear；越界时间钳制到合法范围。</summary>
    public static IReadOnlyList<int> BuildSelectableYears(DateTimeOffset localNow)
    {
        var current = CurrentQuarter(localNow);
        var years = new List<int>(current.Year - MinYear + 1);
        for (var year = current.Year; year >= MinYear; year--) years.Add(year);
        return years;
    }

    public static ScheduleQuarter PreviousQuarter(ScheduleQuarter quarter)
    {
        if (quarter.Month == 1) return new ScheduleQuarter(quarter.Year - 1, 10);
        return new ScheduleQuarter(quarter.Year, quarter.Month - 3);
    }

    /// <summary>最近季度列表：当前季在前，随后逐季回退；用于顶栏季度快捷切换。</summary>
    public static IReadOnlyList<ScheduleQuarter> BuildRecentQuarters(
        DateTimeOffset localNow,
        int recentCount = DefaultRecentQuarterCount)
    {
        if (recentCount < 0) throw new ArgumentOutOfRangeException(nameof(recentCount));
        var result = new List<ScheduleQuarter>(recentCount + 1);
        var cursor = CurrentQuarter(localNow);
        result.Add(cursor);
        for (var index = 0; index < recentCount; index++)
        {
            cursor = PreviousQuarter(cursor);
            if (cursor.Year < MinYear) break;
            result.Add(cursor);
        }
        return result;
    }

    public static string QuarterName(int month) => month switch
    {
        1 => "冬",
        4 => "春",
        7 => "夏",
        10 => "秋",
        _ => string.Empty,
    };

    public static string ChipLabel(int year, int quarterMonth) =>
        $"{year.ToString(CultureInfo.InvariantCulture)} {QuarterName(quarterMonth)}";

    public static string TitleLabel(int year, int quarterMonth) =>
        $"{year.ToString(CultureInfo.InvariantCulture)}年{QuarterName(quarterMonth)}季番";

    /// <summary>
    /// 把历史季度条目映射为时间表卡片：剔除 nsfw、非法 id/日期、标题为空与重复 subject；
    /// 首播日期推算星期，注入观看计划状态，按星期/在看人数/标题排序。
    /// </summary>
    public static IReadOnlyList<ScheduleEntry> BuildEntries(
        IReadOnlyList<BangumiScrapeSubject>? subjects,
        IReadOnlyList<ScheduleWatch>? watches = null)
    {
        if (subjects is null || subjects.Count == 0) return [];
        var watchBySubject = new Dictionary<long, ScheduleWatch>();
        if (watches is not null)
        {
            foreach (var watch in watches)
            {
                if (watch is null || watch.SubjectId <= 0) continue;
                watchBySubject.TryAdd(watch.SubjectId, watch);
            }
        }
        var result = new List<ScheduleEntry>(Math.Min(subjects.Count, ScheduleCalendarParser.MaxEntries));
        var seen = new HashSet<long>();
        foreach (var subject in subjects)
        {
            if (result.Count >= ScheduleCalendarParser.MaxEntries) break;
            if (subject is null || subject.SubjectId <= 0 || subject.IsNsfw) continue;
            var title = ScheduleCalendarParser.SanitizeText(subject.Title, ScheduleCalendarParser.MaxTitleChars);
            if (title.Length == 0) continue;
            var airDate = ScheduleCalendarParser.SanitizeAirDate(subject.Date);
            var weekday = ScheduleTime.IsoDateToWeekday(airDate);
            if (weekday is null) continue;
            if (!seen.Add(subject.SubjectId)) continue;
            var originalRaw = ScheduleCalendarParser.SanitizeText(
                subject.OriginalTitle,
                ScheduleCalendarParser.MaxTitleChars);
            var originalTitle = originalRaw.Length > 0 &&
                !string.Equals(originalRaw, title, StringComparison.Ordinal)
                ? originalRaw
                : null;
            var platform = ScheduleCalendarParser.SanitizeText(subject.Platform, 32);
            watchBySubject.TryGetValue(subject.SubjectId, out var watch);
            result.Add(new ScheduleEntry(
                subject.SubjectId,
                title,
                originalTitle,
                weekday.Value,
                airDate.Length > 0 ? airDate : null,
                ScheduleCalendarParser.SanitizePosterUrl(subject.PosterUrl),
                subject.Rating is double rating && double.IsFinite(rating) && rating > 0 ? rating : null,
                subject.Rank is > 0 ? subject.Rank : null,
                subject.WatchingCount is > 0 ? subject.WatchingCount : null,
                watch?.AnimeId,
                watch?.TmdbId,
                watch?.Status ?? ScheduleStatus.None,
                null,
                platform.Length > 0 ? platform : null));
        }
        return result
            .OrderBy(entry => entry.Weekday)
            .ThenByDescending(entry => entry.WatchingCount ?? 0)
            .ThenBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.SubjectId)
            .ToList();
    }

    public static IReadOnlyList<ScheduleEntry> FilterTheatrical(
        IReadOnlyList<ScheduleEntry>? entries,
        bool hideTheatrical)
    {
        if (entries is null || entries.Count == 0) return entries ?? [];
        if (!hideTheatrical) return entries;
        return entries.Where(entry => !entry.IsTheatrical).ToList();
    }

    /// <summary>
    /// 以当前观看计划（及尚未回收的会话内写入覆盖）重算条目标记状态；
    /// 未出现在观看计划中的条目标记为未标记，避免缓存快照保留过期状态。
    /// </summary>
    public static IReadOnlyList<ScheduleEntry> ApplyWatchStatuses(
        IReadOnlyList<ScheduleEntry>? entries,
        IReadOnlyList<ScheduleWatch>? watches,
        IReadOnlyDictionary<long, ScheduleLocalWatchWrite>? pendingWrites = null)
    {
        if (entries is null || entries.Count == 0) return entries ?? [];
        var statuses = new Dictionary<long, ScheduleStatus>();
        if (watches is not null)
        {
            foreach (var watch in watches)
            {
                if (watch is null || watch.SubjectId <= 0) continue;
                statuses[watch.SubjectId] = watch.Status;
            }
        }
        if (pendingWrites is not null)
        {
            foreach (var (subjectId, write) in pendingWrites)
            {
                if (subjectId > 0) statuses[subjectId] = write.Status;
            }
        }
        var result = new List<ScheduleEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry is null) continue;
            var status = statuses.TryGetValue(entry.SubjectId, out var known)
                ? known
                : ScheduleStatus.None;
            result.Add(status == entry.Status ? entry : entry with { Status = status });
        }
        return result;
    }

    /// <summary>
    /// 缓存超限时选择待淘汰季度：保留当前选中与当前快照，淘汰更新时间最早者；
    /// 时间相同按年月稳定排序，避免字典遍历顺序影响结果。
    /// </summary>
    public static ScheduleQuarter? SelectEvictionCandidate(
        IReadOnlyList<(ScheduleQuarter Quarter, long RefreshedAtMs)> snapshots,
        ScheduleQuarter? pinnedSelected,
        ScheduleQuarter? pinnedCurrent)
    {
        if (snapshots is null || snapshots.Count == 0) return null;
        ScheduleQuarter? candidate = null;
        long oldest = long.MaxValue;
        foreach (var (quarter, refreshedAtMs) in snapshots)
        {
            if (quarter == pinnedSelected || quarter == pinnedCurrent) continue;
            if (candidate is null ||
                refreshedAtMs < oldest ||
                (refreshedAtMs == oldest &&
                 (quarter.Year < candidate.Value.Year ||
                  (quarter.Year == candidate.Value.Year && quarter.Month < candidate.Value.Month))))
            {
                candidate = quarter;
                oldest = refreshedAtMs;
            }
        }
        return candidate;
    }
}

/// <summary>历史季度加载结果快照；Entries 保留全部映射条目，剧场版按设置显示时过滤。</summary>
public sealed record ScheduleSeasonSnapshot(
    int Year,
    int QuarterMonth,
    IReadOnlyList<ScheduleEntry> Entries,
    bool Truncated,
    long RefreshedAtMs)
{
    public ScheduleQuarter Quarter => new(Year, QuarterMonth);
}
