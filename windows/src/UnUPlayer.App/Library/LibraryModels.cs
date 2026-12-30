using UnUPlayer.App.Library;

namespace UnUPlayer.App.Library;

public sealed record LibraryEpisodeRecord(
    string Id,
    string SeasonId,
    int SeasonNumber,
    int EpisodeNumber,
    string VideoPath,
    string VideoName,
    string? MediaKey,
    string? ThumbPath,
    long FileSize,
    string? Title,
    string? Plot,
    double? Rating,
    int? Year,
    string? Aired,
    int? Runtime)
{
    /// <summary>TMDB 单集在线剧照缓存路径；独立于本地/源端 thumb_path，不覆盖已有源图。</summary>
    public string? TmdbStillPath { get; init; }
}

public sealed record LibrarySeasonRecord(
    string Id,
    string ShowId,
    int SeasonNumber,
    string? Title,
    int? Year,
    string? ReleaseDate,
    string SeasonPath,
    string? SeasonPosterPath,
    BangumiIni? Bangumi,
    IReadOnlyList<LibraryEpisodeRecord> Episodes)
{
    /// <summary>最近一次成功拉取本季 TMDB 集照列表的时间；0 表示尚未查询。</summary>
    public long TmdbStillCheckedAtMs { get; init; }

    /// <summary>本季有效 Bangumi 关联来源：manual/auto/scanned/disabled/none。</summary>
    internal string BangumiLinkSource { get; init; } = LibrarySeasonBangumiLinkPolicy.SourceNone;

    /// <summary>本季 bangumi_offset（即使关闭自动关联也保留，供编辑与 TMDB 映射判断）。</summary>
    internal int BangumiLinkOffset { get; init; }

    /// <summary>来源 bangumi.ini 解析到的 subject；手动覆盖时仍保留用于恢复。</summary>
    internal long? ScannedBangumiSubjectId { get; init; }

    /// <summary>持久化覆盖表中的 subject（手动或导入的自动关联）；无覆盖行为 null。</summary>
    internal long? OverrideBangumiSubjectId { get; init; }

    internal long BangumiLinkUpdatedAtMs { get; init; }

    internal bool HasBangumiLinkOverride { get; init; }
}

public sealed record LibraryShowRecord(
    string Id,
    string LibraryId,
    string SourceKind,
    string FolderName,
    string ShowPath,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Plot,
    double? Rating,
    string? ReleaseDate,
    long? TmdbId,
    string? PosterPath,
    string? FanartPath,
    string? ClearlogoPath,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Studios,
    IReadOnlyList<LibrarySeasonRecord> Seasons,
    long ScannedAtMs,
    long? BangumiSubjectId,
    string? PosterSource,
    string? PosterUrl,
    long ScrapedAtMs,
    bool MatchLocked)
{
    internal bool IsScanPreview { get; init; }
    internal bool IsAnchorScan { get; init; }
    // 远程图片使用源 NFO 的编号。手动或在线匹配后的展示编号不参与缓存定位。
    internal long? SourceNfoTmdbId { get; init; }
}

public sealed record LibraryShowSummary(
    string Id,
    string LibraryId,
    string SourceKind,
    string Title,
    string? OriginalTitle,
    int? Year,
    long? TmdbId,
    string? PosterPath,
    IReadOnlyList<string> Genres,
    int SeasonCount,
    int EpisodeCount,
    long ScannedAtMs,
    long? BangumiSubjectId,
    long ScrapedAtMs,
    bool MatchLocked)
{
    internal bool IsScanPreview { get; init; }
    internal int ReleaseMonth { get; init; }
    internal long? SourceNfoTmdbId { get; init; }
    internal int? SingleSeason { get; init; }
    internal bool IsHidden { get; init; }
    internal bool IsFavorite { get; init; }
    internal bool IsAnchorScan { get; init; }
    internal bool HasPlot { get; init; }
    internal bool HasPoster { get; init; }
    internal string? ShowPath { get; init; }
    internal string? LocalRoot { get; init; }
    internal string? PosterUrl { get; init; }
    // 墙上的首选图可以来自某一季。总海报与头图保留各自的来源，加载时分别核验。
    internal int? PosterSeasonNumber { get; init; }
    internal string? SeasonFolderPath { get; init; }
    internal string? DefaultPosterPath { get; init; }
    internal string? FanartPath { get; init; }
}

/// <summary>屏蔽/删除番剧记录：按库与番剧路径防止重新扫描入库，可在设置中恢复。</summary>
public sealed record LibraryBlockedRecord(
    long Id,
    string LibraryId,
    string LibraryName,
    string ShowPath,
    string Title,
    long? TmdbId,
    long BlockedAtMs);

/// <summary>本地番剧季通过 bangumi.ini 绑定的 Bangumi subject 链接（供时间表本地库匹配查询）。</summary>
public sealed record LibrarySeasonBangumiLink(
    string ShowId,
    long SubjectId,
    int SeasonNumber,
    long BangumiOffset);
