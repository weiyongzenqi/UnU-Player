namespace UnUPlayer.App.Library;

public enum BangumiEpisodeMapStatus
{
    Mapped,
    InvalidLocalEpisode,
    NotFound,
    Conflict,
}

public sealed record BangumiEpisodeMapResult(
    BangumiEpisodeMapStatus Status,
    BangumiScrapeEpisode? Episode)
{
    public bool IsMapped => Status == BangumiEpisodeMapStatus.Mapped && Episode is not null;
}

/// <summary>
/// 本地剧集号到 Bangumi 正片剧集的只读映射：调用方必须传入已按 type=0 过滤的正片剧集列表；
/// 负漂移换算优先并回落原集号，正偏移不换算，匹配多集视为冲突。
/// </summary>
public static class BangumiEpisodeMapper
{
    public static BangumiEpisodeMapResult Map(
        long localEpisodeNumber,
        IReadOnlyList<BangumiScrapeEpisode> remoteEpisodes,
        long bangumiOffset = 0)
    {
        ArgumentNullException.ThrowIfNull(remoteEpisodes);
        if (localEpisodeNumber <= 0)
        {
            return new BangumiEpisodeMapResult(BangumiEpisodeMapStatus.InvalidLocalEpisode, null);
        }
        List<BangumiScrapeEpisode>? matches = null;
        if (bangumiOffset < 0)
        {
            var shifted = localEpisodeNumber + bangumiOffset;
            if (shifted > 0) matches = MatchesFor(shifted, remoteEpisodes);
        }
        if (matches is null || matches.Count == 0)
        {
            matches = MatchesFor(localEpisodeNumber, remoteEpisodes);
        }
        return matches.Count switch
        {
            0 => new BangumiEpisodeMapResult(BangumiEpisodeMapStatus.NotFound, null),
            1 => new BangumiEpisodeMapResult(BangumiEpisodeMapStatus.Mapped, matches[0]),
            _ => new BangumiEpisodeMapResult(BangumiEpisodeMapStatus.Conflict, null),
        };
    }

    private static List<BangumiScrapeEpisode> MatchesFor(
        long coordinate,
        IReadOnlyList<BangumiScrapeEpisode> remoteEpisodes)
    {
        var matches = new List<BangumiScrapeEpisode>();
        foreach (var episode in remoteEpisodes)
        {
            if (episode is null || episode.EpisodeId <= 0) continue;
            var number = episode.EpisodeNumber;
            if (number is not double value ||
                double.IsNaN(value) ||
                double.IsInfinity(value) ||
                value <= 0 ||
                value >= long.MaxValue ||
                value % 1.0 != 0.0)
            {
                continue;
            }
            if ((long)value == coordinate) matches.Add(episode);
        }
        return matches;
    }
}
