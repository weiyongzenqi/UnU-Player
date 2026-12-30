using System.Globalization;
using System.Text;
using UnUPlayer.App.Library;

namespace UnUPlayer.App.Schedule;

/// <summary>时间表条目与本地番剧库的匹配来源，优先级从强到弱。</summary>
public enum ScheduleLibraryMatchSource
{
    BangumiSubject = 0,
    SeasonBangumi = 1,
    TitleHint = 2,
}

/// <summary>时间表条目匹配到的本地番剧库目标；TitleHint 为按标题推断的未确认候选。</summary>
public sealed record ScheduleLibraryMatch(
    string ShowId,
    string ShowTitle,
    int? Year,
    int SeasonCount,
    int EpisodeCount,
    int? SeasonNumber,
    long BangumiOffset,
    ScheduleLibraryMatchSource Source)
{
    public bool Confirmed => Source != ScheduleLibraryMatchSource.TitleHint;
}

/// <summary>
/// 本地番剧库匹配索引：按 Bangumi subject 绑定（show 级优先于 season bangumi.ini）匹配唯一目标，
/// 未命中时回退到唯一规范化标题候选（参考 Android 端标题兜底规则，需至少 4 个字符）；
/// 同一优先级命中多个目标时视为歧义不随机选择。
/// </summary>
public sealed class ScheduleLibraryIndex
{
    public const int MinTitleHintChars = 4;
    private readonly Dictionary<long, List<ScheduleLibraryMatch>> _confirmedBySubject;
    private readonly Dictionary<string, List<LibraryShowSummary>> _showsByNormalizedTitle;

    public static ScheduleLibraryIndex Empty { get; } = new([], []);

    private ScheduleLibraryIndex(
        Dictionary<long, List<ScheduleLibraryMatch>> confirmedBySubject,
        Dictionary<string, List<LibraryShowSummary>> showsByNormalizedTitle)
    {
        _confirmedBySubject = confirmedBySubject;
        _showsByNormalizedTitle = showsByNormalizedTitle;
    }

    public static ScheduleLibraryIndex Build(
        IReadOnlyList<LibraryShowSummary>? shows,
        IReadOnlyList<LibrarySeasonBangumiLink>? seasonLinks,
        IReadOnlySet<string>? disabledShowIds = null)
    {
        if (shows is null || shows.Count == 0) return Empty;
        var showById = new Dictionary<string, LibraryShowSummary>(StringComparer.Ordinal);
        var confirmed = new Dictionary<long, List<ScheduleLibraryMatch>>();
        var titleMap = new Dictionary<string, List<LibraryShowSummary>>(StringComparer.Ordinal);
        foreach (var show in shows)
        {
            if (show is null || string.IsNullOrWhiteSpace(show.Id) || string.IsNullOrWhiteSpace(show.Title)) continue;
            var showId = show.Id.Trim();
            if (!showById.TryAdd(showId, show)) continue;
            // 用户禁用任一季的 Bangumi 关联后，节目级 subject 不得再作为回落命中时间表。
            if (show.BangumiSubjectId is long subjectId && subjectId > 0 &&
                disabledShowIds?.Contains(showId) != true)
            {
                AddConfirmed(
                    confirmed,
                    subjectId,
                    ToMatch(show, null, 0, ScheduleLibraryMatchSource.BangumiSubject));
            }
            AddTitleIndex(titleMap, show);
        }
        if (seasonLinks is not null)
        {
            foreach (var link in seasonLinks)
            {
                if (link is null || link.SubjectId <= 0 || string.IsNullOrWhiteSpace(link.ShowId)) continue;
                if (!showById.TryGetValue(link.ShowId.Trim(), out var show)) continue;
                AddConfirmed(
                    confirmed,
                    link.SubjectId,
                    ToMatch(
                        show,
                        link.SeasonNumber > 0 ? link.SeasonNumber : null,
                        link.BangumiOffset,
                        ScheduleLibraryMatchSource.SeasonBangumi));
            }
        }
        return new ScheduleLibraryIndex(confirmed, titleMap);
    }

    public IReadOnlyList<ScheduleEntry> Apply(IReadOnlyList<ScheduleEntry>? entries)
    {
        if (entries is null || entries.Count == 0) return entries ?? [];
        var result = new List<ScheduleEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry is null) continue;
            result.Add(entry with { LibraryMatch = Resolve(entry) });
        }
        return result;
    }

    public ScheduleLibraryMatch? Resolve(ScheduleEntry? entry)
    {
        if (entry is null) return null;
        return ResolveConfirmed(entry.SubjectId) ?? ResolveTitleHint(entry);
    }

    private ScheduleLibraryMatch? ResolveConfirmed(long subjectId)
    {
        if (subjectId <= 0 || !_confirmedBySubject.TryGetValue(subjectId, out var matches) ||
            matches.Count == 0)
        {
            return null;
        }
        var bestPriority = int.MaxValue;
        foreach (var match in matches)
        {
            var priority = PriorityOf(match.Source);
            if (priority < bestPriority) bestPriority = priority;
        }
        var targets = new Dictionary<string, ScheduleLibraryMatch>(StringComparer.Ordinal);
        foreach (var match in matches)
        {
            if (PriorityOf(match.Source) != bestPriority) continue;
            targets[TargetKey(match)] = match;
        }
        return targets.Count == 1 ? targets.Values.First() : null;
    }

    private ScheduleLibraryMatch? ResolveTitleHint(ScheduleEntry entry)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        AddCandidate(entry.Title);
        AddCandidate(entry.OriginalTitle);
        if (candidates.Count == 0) return null;
        LibraryShowSummary? matched = null;
        foreach (var candidate in candidates)
        {
            if (!_showsByNormalizedTitle.TryGetValue(candidate, out var localShows)) continue;
            foreach (var show in localShows)
            {
                if (matched is not null && !string.Equals(matched.Id, show.Id, StringComparison.Ordinal))
                {
                    return null;
                }
                matched ??= show;
            }
        }
        return matched is null
            ? null
            : ToMatch(matched, null, 0, ScheduleLibraryMatchSource.TitleHint);

        void AddCandidate(string? value)
        {
            var normalized = NormalizeTitle(value);
            if (normalized.Length >= MinTitleHintChars) candidates.Add(normalized);
        }
    }

    private static void AddConfirmed(
        Dictionary<long, List<ScheduleLibraryMatch>> map,
        long subjectId,
        ScheduleLibraryMatch match)
    {
        if (!map.TryGetValue(subjectId, out var list))
        {
            list = [];
            map[subjectId] = list;
        }
        var key = TargetKey(match);
        if (list.Any(existing => existing.Source == match.Source && TargetKey(existing) == key)) return;
        list.Add(match);
    }

    private static void AddTitleIndex(
        Dictionary<string, List<LibraryShowSummary>> map,
        LibraryShowSummary show)
    {
        AddNormalized(show.Title);
        AddNormalized(show.OriginalTitle);

        void AddNormalized(string? title)
        {
            var normalized = NormalizeTitle(title);
            if (normalized.Length < MinTitleHintChars) return;
            if (!map.TryGetValue(normalized, out var list))
            {
                list = [];
                map[normalized] = list;
            }
            if (!list.Any(existing => string.Equals(existing.Id, show.Id, StringComparison.Ordinal)))
            {
                list.Add(show);
            }
        }
    }

    private static ScheduleLibraryMatch ToMatch(
        LibraryShowSummary show,
        int? seasonNumber,
        long bangumiOffset,
        ScheduleLibraryMatchSource source) =>
        new(
            show.Id.Trim(),
            show.Title.Trim(),
            show.Year is int year && year > 0 ? year : null,
            Math.Max(0, show.SeasonCount),
            Math.Max(0, show.EpisodeCount),
            seasonNumber,
            bangumiOffset,
            source);

    private static string TargetKey(ScheduleLibraryMatch match) =>
        string.Concat(
            match.ShowId,
            "\u001f",
            match.SeasonNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            "\u001f",
            match.BangumiOffset.ToString(CultureInfo.InvariantCulture));

    private static int PriorityOf(ScheduleLibraryMatchSource source) => source switch
    {
        ScheduleLibraryMatchSource.BangumiSubject => 0,
        ScheduleLibraryMatchSource.SeasonBangumi => 1,
        _ => 2,
    };

    /// <summary>标题归一化：小写、仅保留字母数字并去掉末尾 season1/第1季（与 Android 端规则一致）。</summary>
    public static string NormalizeTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) builder.Append(ch);
        }
        var result = builder.ToString();
        if (result.EndsWith("season1", StringComparison.Ordinal)) result = result[..^7];
        if (result.EndsWith("第1季", StringComparison.Ordinal)) result = result[..^3];
        return result;
    }
}

/// <summary>本地库匹配的卡片与详情文案纯逻辑。</summary>
public static class ScheduleLibraryMatchText
{
    public static string CardLabel(ScheduleLibraryMatch match)
    {
        var prefix = match.Confirmed ? "本地库" : "本地库候选";
        if (match.SeasonNumber is int season && season > 0)
        {
            return $"{prefix}：{match.ShowTitle} 第 {season} 季";
        }
        return $"{prefix}：{match.ShowTitle}";
    }

    public static string DetailLine(ScheduleLibraryMatch match)
    {
        var title = match.Confirmed
            ? $"本地库：{match.ShowTitle}"
            : $"本地库候选：{match.ShowTitle}（按标题匹配，未确认）";
        var parts = new List<string> { title };
        if (match.Year is int year && year > 0) parts.Add(year.ToString(CultureInfo.InvariantCulture));
        if (match.SeasonNumber is int season && season > 0)
        {
            parts.Add($"第 {season} 季");
        }
        else if (match.SeasonCount > 0)
        {
            parts.Add($"{match.SeasonCount} 季");
        }
        if (match.EpisodeCount > 0) parts.Add($"{match.EpisodeCount} 集");
        return string.Join(" · ", parts);
    }

    /// <summary>本地剧集面板的季度提示：匹配季缺失时说明回退到的季度，多季 show 级匹配说明当前默认季度。</summary>
    public static string? LocalSeasonNotice(
        ScheduleLibraryMatch? match,
        LibraryShowRecord? show,
        LibrarySeasonRecord? season)
    {
        if (match is null || !match.Confirmed || show is null || season is null) return null;
        if (match.SeasonNumber is int matched && matched > 0 &&
            show.Seasons.All(candidate => candidate.SeasonNumber != matched))
        {
            return $"匹配的第 {matched} 季不在本地库，当前显示第 {season.SeasonNumber} 季";
        }
        if (match.SeasonNumber is null && show.Seasons.Count > 1)
        {
            return $"本地库包含多季，当前显示第 {season.SeasonNumber} 季";
        }
        return null;
    }
}
