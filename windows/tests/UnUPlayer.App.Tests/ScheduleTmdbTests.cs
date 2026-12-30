using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ScheduleTmdbTests
{
    [Fact]
    public void TmdbEpisodeNumberMapsOnlyPositiveIntegers()
    {
        Assert.Equal(12, ScheduleTmdb.ScheduleTmdbEpisodeNumber(12.0));
        Assert.Null(ScheduleTmdb.ScheduleTmdbEpisodeNumber(12.5));
        Assert.Null(ScheduleTmdb.ScheduleTmdbEpisodeNumber(double.PositiveInfinity));
        Assert.Null(ScheduleTmdb.ScheduleTmdbEpisodeNumber(0));
        Assert.Null(ScheduleTmdb.ScheduleTmdbEpisodeNumber(-1));
    }

    [Fact]
    public void MappedEpisodeNumberRestoresLocalCoordinateBeforeTmdbOffset()
    {
        Assert.Equal(12, ScheduleTmdb.ScheduleMappedTmdbEpisodeNumber(12.0, 1.0, -11, -11));
        Assert.Equal(24, ScheduleTmdb.ScheduleMappedTmdbEpisodeNumber(24.0, 13.0, -11, -11));
        Assert.Equal(24, ScheduleTmdb.ScheduleMappedTmdbEpisodeNumber(24.0, 24.0, -11, -11));
        Assert.Null(ScheduleTmdb.ScheduleMappedTmdbEpisodeNumber(12.0, 2.0, -11, -11));
        Assert.Equal(7, ScheduleTmdb.ScheduleMappedTmdbEpisodeNumber(5.0, null, 2, 0));
        Assert.Null(ScheduleTmdb.ScheduleMappedTmdbEpisodeNumber(0.0, null, 0, 0));
    }

    [Fact]
    public void IdentityRequiresReleaseWindowOrTitleIntersection()
    {
        Assert.True(ScheduleTmdb.IsIdentityCompatible(
            confirmedLocalIdentity: false,
            bangumiTitle: "【我推的孩子】 第二季",
            bangumiOriginalTitle: "【推しの子】 第2期",
            bangumiAirDate: "2024-07-03",
            tmdbTitle: "【我推的孩子】",
            tmdbOriginalTitle: "【推しの子】",
            tmdbFirstAirDate: "2023-04-12"));
        Assert.False(ScheduleTmdb.IsIdentityCompatible(
            confirmedLocalIdentity: false,
            bangumiTitle: "无职转生 第三季",
            bangumiOriginalTitle: "無職転生III",
            bangumiAirDate: "2026-07-04",
            tmdbTitle: "BBC 怪奇档案",
            tmdbOriginalTitle: "BBC Weird Files",
            tmdbFirstAirDate: "2006-05-20"));
        Assert.False(ScheduleTmdb.IsIdentityCompatible(
            confirmedLocalIdentity: false,
            bangumiTitle: "无职转生 第三季",
            bangumiOriginalTitle: "無職転生III",
            bangumiAirDate: "2026-07-04",
            tmdbTitle: "无职转生",
            tmdbOriginalTitle: "無職転生III",
            tmdbFirstAirDate: "2006-05-20"));
        Assert.True(ScheduleTmdb.IsIdentityCompatible(
            confirmedLocalIdentity: true,
            bangumiTitle: "无职转生 第三季",
            bangumiOriginalTitle: null,
            bangumiAirDate: "2026-07-04",
            tmdbTitle: "完全不同",
            tmdbOriginalTitle: null,
            tmdbFirstAirDate: "2006-05-20"));
    }

    [Fact]
    public void SeasonInferenceUsesConfirmedSeasonExplicitTitleOrReleaseWindow()
    {
        Assert.Equal(4, ScheduleTmdb.InferSeasonNumber(4, "测试番剧 第二季", "Test Season 2", "2026-07-01", "2020-01-01"));
        Assert.Equal(2, ScheduleTmdb.InferSeasonNumber(null, "测试番剧 第2期", "Test 2nd Season", "2026-07-01", "2020-01-01"));
        Assert.Equal(3, ScheduleTmdb.InferSeasonNumber(null, "测试番剧", "Test Season III", null, null));
        Assert.Equal(1, ScheduleTmdb.InferSeasonNumber(null, "测试番剧 第二季", null, "2026-07-03", "2026-07-01"));
        Assert.Null(ScheduleTmdb.InferSeasonNumber(null, "测试番剧 新章", null, "2026-07-03", "2020-01-01"));
    }

    [Fact]
    public void DetailMetaLineAppendsTmdbRatingWithoutChangingLegacyOutput()
    {
        var entry = new ScheduleEntry(
            100, "测试番剧", null, 1, "2026-01-05", null, 7.0, 120, 5000, null, null,
            ScheduleStatus.Watching);
        var subject = new BangumiScrapeSubject(100, "测试番剧", null, "2026-01-05", null, 7.0, null, 12, [], []);
        Assert.Equal(
            "周一 · 首播 2026-01-05 · 评分 7.0 · TMDB 8.6 · 共 12 集 · 排名 #120 · 在看 5000 · 在看",
            ScheduleDetailState.BuildMetaLine(entry, subject,
                new TmdbTvDetails(123, "测试番剧", null, null, 8.6, "2026-01-05", null, null, [])));
        Assert.Equal(
            "周一 · 首播 2026-01-05 · 评分 7.0 · 排名 #120 · 在看 5000 · 在看",
            ScheduleDetailState.BuildMetaLine(entry, null));
    }
}
