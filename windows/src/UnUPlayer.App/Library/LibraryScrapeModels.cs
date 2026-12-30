namespace UnUPlayer.App.Library;

/// <summary>在线刮削写回库的元数据快照；PosterPath 为已落盘的本地海报路径（下载失败时为 null，保留旧海报）。</summary>
public sealed record LibraryScrapeUpdate(
    long BangumiSubjectId,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Plot,
    double? Rating,
    string? ReleaseDate,
    string? PosterPath,
    string? PosterUrl,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Studios,
    bool ManualMatch);

public enum LibraryScrapeOutcomeKind
{
    Applied,
    NoMatch,
    NotFound,
    Locked,
    Failed,
}

public sealed record LibraryScrapeOutcome(
    LibraryScrapeOutcomeKind Kind,
    long? SubjectId,
    string Message,
    bool PosterDownloaded);

public sealed record LibraryPosterDownloadResult(string? Path, bool Downloaded, string? Error);

public enum LibraryScrapeApplyStatus
{
    Applied,
    NotFound,
    Locked,
}

public sealed record LibraryScrapeApplyOutcome(LibraryScrapeApplyStatus Status, LibraryShowRecord? Show);
