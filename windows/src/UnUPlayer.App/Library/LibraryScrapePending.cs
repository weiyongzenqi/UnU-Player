namespace UnUPlayer.App.Library;

/// <summary>在线刮削待补判定：未刮削的锚点番剧始终待补；全面补还覆盖缺简介、海报或 TMDB 身份的番剧。</summary>
internal static class LibraryScrapePending
{
    internal static bool NeedsBangumiScrape(LibraryShowSummary item, bool scanAll) =>
        item.ScrapedAtMs == 0 || (scanAll &&
            (!item.HasPlot ||
             item.TmdbId is null ||
             !item.HasPoster));

    internal static bool NeedsBangumiScrape(LibraryShowRecord item, bool scanAll) =>
        item.ScrapedAtMs == 0 || (scanAll &&
            (string.IsNullOrWhiteSpace(item.Plot) ||
             item.TmdbId is null ||
             string.IsNullOrWhiteSpace(item.PosterPath) && string.IsNullOrWhiteSpace(item.PosterUrl)));
}
