namespace UnUPlayer.App.Library;

/// <summary>TMDB 在线刮削所需的只读查询接口（生产实现为 <see cref="TmdbGatewayClient"/>）。</summary>
public interface ITmdbScrapeApi
{
    Task<IReadOnlyList<TmdbTvCandidate>> SearchTvAsync(
        string? query,
        int? year = null,
        CancellationToken ct = default);

    Task<TmdbTvDetails?> FetchTvDetailsAsync(long tvId, CancellationToken ct = default);

    Task<TmdbTvImagePaths> FetchTvImagePathsAsync(long tvId, CancellationToken ct = default);

    Task<TmdbSeasonImages> FetchSeasonImagesAsync(
        long tvId,
        int seasonNumber,
        CancellationToken ct = default);

    string ImageUrl(string path, string size = "w780");
}

/// <summary>在线季海报写回项：Path 为已落盘的本地缓存路径。</summary>
public sealed record LibraryTmdbSeasonPosterUpdate(int SeasonNumber, string PosterPath);

/// <summary>TMDB 单集剧照写回项：StillPath 为已落盘的本地缓存路径，null 表示当前无可用在线剧照。</summary>
public sealed record LibraryTmdbEpisodeStillUpdate(int EpisodeNumber, string? StillPath);

/// <summary>
/// 单季 TMDB 集照查询结果：CheckedAtMs 记录成功拉取该季集照列表的时间，
/// 即使 TMDB 暂未提供剧照也按该时间建立刷新窗口。
/// </summary>
public sealed record LibraryTmdbSeasonStillsUpdate(
    int SeasonNumber,
    long CheckedAtMs,
    IReadOnlyList<LibraryTmdbEpisodeStillUpdate> Episodes);

/// <summary>TMDB 手动匹配写回库的元数据快照；PosterPath/FanartPath 为空时保留既有本地图片。</summary>
public sealed record LibraryTmdbScrapeUpdate(
    long TmdbId,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Plot,
    double? Rating,
    string? ReleaseDate,
    string? PosterPath,
    string? PosterUrl,
    string? FanartPath,
    IReadOnlyList<string> Genres);

public sealed record LibraryTmdbScrapeOutcome(
    LibraryScrapeOutcomeKind Kind,
    long? TmdbId,
    string Message,
    bool PosterDownloaded);

/// <summary>番剧的 TMDB 匹配状态：手动锁定、最近完成时间与自动匹配失败时间。</summary>
public sealed record LibraryTmdbScrapeState(
    string ShowId,
    long? TmdbId,
    bool Locked,
    long TmdbScrapedAtMs,
    long TmdbAutoMatchFailedAtMs);
