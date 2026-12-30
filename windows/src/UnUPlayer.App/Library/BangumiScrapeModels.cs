namespace UnUPlayer.App.Library;

/// <summary>在线刮削所需的 Bangumi 只读查询接口（生产实现为 <see cref="BangumiScrapeClient"/>）。</summary>
public interface IBangumiScrapeApi
{
    Task<IReadOnlyList<BangumiScrapeSubject>> SearchAsync(
        string? keyword,
        int limit = 10,
        CancellationToken ct = default);

    Task<BangumiScrapeSubject?> GetSubjectAsync(long subjectId, CancellationToken ct = default);
}

/// <summary>Bangumi 刮削候选/条目模型（只含展示与匹配所需字段，不含网络凭据）。</summary>
public sealed record BangumiScrapeSubject(
    long SubjectId,
    string Title,
    string? OriginalTitle,
    string? Date,
    string? Summary,
    double? Rating,
    string? PosterUrl,
    int? EpisodeCount,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Studios,
    int? Rank = null,
    int? WatchingCount = null,
    string? Platform = null,
    bool IsNsfw = false);

/// <summary>历史季度浏览结果：Subjects 已按上游顺序合并去重，Truncated 表示任一月达分页上限。</summary>
public sealed record BangumiSeasonFetchResult(
    IReadOnlyList<BangumiScrapeSubject> Subjects,
    bool Truncated);

/// <summary>Bangumi 在线详情正片剧集（仅 type=0 且整数 sort；用于时间表详情展示）。</summary>
public sealed record BangumiScrapeEpisode(
    long EpisodeId,
    double Sort,
    double? EpisodeNumber,
    string? Title,
    string? AirDate,
    string? Plot);
