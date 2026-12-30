using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryScrapePendingTests
{
    private static LibraryShowSummary Summary(
        long scrapedAt = 100, long? tmdbId = 123, string? posterPath = "poster.jpg",
        bool hasPlot = true, bool hasPoster = true) =>
        new("show", "lib", "local", "番剧", null, 2024, tmdbId, posterPath, [], 1, 12, 1, null, scrapedAt, false)
        {
            HasPlot = hasPlot,
            HasPoster = hasPoster,
        };

    [Fact]
    public void ScanAllRequiresPlotPosterAndTmdbIdentity()
    {
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(Summary(), scanAll: true));
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(Summary(), scanAll: false));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Summary(scrapedAt: 0), scanAll: false));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Summary(hasPlot: false), scanAll: true));
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(Summary(hasPlot: false), scanAll: false));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Summary(tmdbId: null), scanAll: true));
        // 展示用 PosterPath 可能是季海报或头图回退，不能视为存在总海报。
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Summary(posterPath: "fanart.jpg", hasPoster: false), scanAll: true));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Summary(posterPath: null, hasPoster: false), scanAll: true));
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(Summary(hasPoster: true), scanAll: true));
    }

    [Fact]
    public void FullRecordScanAllChecksPlotPosterAndTmdbId()
    {
        static LibraryShowRecord Record(string? plot = "简介", long? tmdbId = 123, string? poster = "poster.jpg",
            long scrapedAt = 100) =>
            new("id", "lib", "local", "folder", "/show", "标题", null, 2024, plot, null, null, tmdbId, poster,
                null, null, [], [], [], 1, null, null, null, scrapedAt, false);
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(Record(), scanAll: true));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Record(plot: " "), scanAll: true));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Record(tmdbId: null), scanAll: true));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Record(poster: null), scanAll: true));
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(Record(plot: null), scanAll: false));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(Record(scrapedAt: 0), scanAll: false));
    }
}
