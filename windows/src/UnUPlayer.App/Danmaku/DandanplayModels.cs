namespace UnUPlayer.App.Danmaku;

public sealed record DandanplayMatchResult(
    long EpisodeId,
    long AnimeId,
    string AnimeTitle,
    string EpisodeTitle,
    int Shift);

public sealed record DandanplayMatchResponse(
    bool IsMatched,
    IReadOnlyList<DandanplayMatchResult> Matches,
    string? ErrorMessage);

public sealed record DandanplayEpisode(
    long EpisodeId,
    string EpisodeTitle,
    string? EpisodeNumber,
    string? AirDate);

public sealed record DandanplayAnime(
    long AnimeId,
    string AnimeTitle,
    string? Type,
    IReadOnlyList<DandanplayEpisode> Episodes);

public sealed record DandanplaySearchEpisodesResponse(IReadOnlyList<DandanplayAnime> Animes);

public sealed record DandanplayAnimeSummary(
    long AnimeId,
    string AnimeTitle,
    string? Type,
    string? TypeDescription,
    string? BangumiId,
    string? ImageUrl,
    string? StartDate,
    int? EpisodeCount,
    double? Rating,
    string? Intro);

public sealed record DandanplaySearchAnimeResponse(IReadOnlyList<DandanplayAnimeSummary> Animes);

public sealed record DandanplayRelated(
    long AnimeId,
    string AnimeTitle,
    string? ImageUrl,
    double? Rating,
    string? StartDate);

public sealed record DandanplayBangumi(
    long AnimeId,
    string AnimeTitle,
    string? ImageUrl,
    IReadOnlyList<DandanplayEpisode> Episodes,
    IReadOnlyList<DandanplayRelated> Relateds);

public sealed record DandanplayBangumiResponse(DandanplayBangumi? Bangumi);
