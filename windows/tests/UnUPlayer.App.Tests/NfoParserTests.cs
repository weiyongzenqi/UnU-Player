using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class NfoParserTests
{
    [Fact]
    public void EmptyReleaseTagDoesNotClearPremiereDate()
    {
        const string date = "<premiered>2026-07-02</premiered><releasedate/>";
        Assert.Equal("2026-07-02", NfoParser.ParseSeasonNfo($"<season><seasonnumber>2</seasonnumber>{date}</season>")?.ReleaseDate);
        Assert.Equal("2026-07-02", NfoParser.ParseTvShowNfo($"<tvshow><title>样本</title>{date}</tvshow>")?.ReleaseDate);
    }

    [Fact]
    public void ParsesTvShowNfoAndIgnoresActorSubtree()
    {
        var nfo = NfoParser.ParseTvShowNfo(
            """
            <tvshow>
                <title>真实标题</title>
                <originaltitle>Test Anime</originaltitle>
                <year>2024</year>
                <tmdbid>111</tmdbid>
                <plot>简介</plot>
                <rating>8.5</rating>
                <releasedate>2024-01-01</releasedate>
                <genre>科幻</genre>
                <genre>冒险</genre>
                <studio>Studio X</studio>
                <studio>Studio Y</studio>
                <actor>
                    <name>演员 A</name>
                    <tmdbid>999</tmdbid>
                    <title>演员的其它作品</title>
                    <plot>坏简介</plot>
                </actor>
            </tvshow>
            """);
        Assert.NotNull(nfo);
        Assert.Equal("真实标题", nfo!.Title);
        Assert.Equal("Test Anime", nfo.OriginalTitle);
        Assert.Equal(2024, nfo.Year);
        Assert.Equal(111, nfo.TmdbId);
        Assert.Equal("简介", nfo.Plot);
        Assert.Equal(8.5, nfo.Rating);
        Assert.Equal("2024-01-01", nfo.ReleaseDate);
        Assert.Equal(["科幻", "冒险"], nfo.Genres);
        Assert.Equal(["Studio X", "Studio Y"], nfo.Studios);
    }

    [Fact]
    public void InvalidOrEmptyNfoReturnsNullAndRejectsDtd()
    {
        Assert.Null(NfoParser.ParseTvShowNfo("<tvshow><title></title></tvshow>"));
        Assert.Null(NfoParser.ParseTvShowNfo("不是XML"));
        Assert.Null(NfoParser.ParseTvShowNfo(null));
        Assert.Null(NfoParser.ParseSeasonNfo("<season><title>缺少季号</title></season>"));
        Assert.Null(NfoParser.ParseEpisodeNfo(""));
        var xxe = NfoParser.ParseTvShowNfo(
            """<!DOCTYPE tvshow [<!ENTITY xxe SYSTEM "file:///c:/windows/win.ini">]><tvshow><title>&xxe;</title><tmdbid>1</tmdbid></tvshow>""");
        Assert.Null(xxe);
    }

    [Fact]
    public void ParsesSeasonEpisodeAndBangumiIni()
    {
        var season = NfoParser.ParseSeasonNfo(
            """
            <season>
                <seasonnumber>2</seasonnumber>
                <title>第二季</title>
                <year>2025</year>
                <releasedate>2025-04-01</releasedate>
            </season>
            """);
        Assert.Equal(new SeasonNfo(2, "第二季", 2025, "2025-04-01"), season);

        var episode = NfoParser.ParseEpisodeNfo(
            """
            <episodedetails>
                <title>第一集</title>
                <plot>剧情</plot>
                <rating>7.5</rating>
                <year>2024</year>
                <aired>2024-01-01</aired>
                <episode>1</episode>
                <season>1</season>
                <runtime>24</runtime>
            </episodedetails>
            """);
        Assert.NotNull(episode);
        Assert.Equal("第一集", episode!.Title);
        Assert.Equal("剧情", episode.Plot);
        Assert.Equal(7.5, episode.Rating);
        Assert.Equal(2024, episode.Year);
        Assert.Equal("2024-01-01", episode.Aired);
        Assert.Equal(1, episode.Episode);
        Assert.Equal(1, episode.Season);
        Assert.Equal(24, episode.Runtime);

        var ini = NfoParser.ParseBangumiIni(
            """
            [其他]
            id=111
            [Bangumi]
            id=400602
            offset=2
            [后续]
            id=999
            """);
        Assert.Equal(new BangumiIni(400602, 2), ini);
        Assert.Null(NfoParser.ParseBangumiIni("[Bangumi]\noffset=1"));
        Assert.Equal(new BangumiIni(400602, 2), NfoParser.ParseBangumiIni("[Bangumi]\nid=400602\noffset=2\n"));
        Assert.Equal(new BangumiIni(5, 0), NfoParser.ParseBangumiIni("[bangumi]\nid=5"));
        Assert.Null(NfoParser.ParseBangumiIni(null));
    }
}
