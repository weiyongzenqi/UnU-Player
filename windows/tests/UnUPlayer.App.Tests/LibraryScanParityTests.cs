using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

/// <summary>以 Android ScrapedLibraryScanner 的目录结构、季号继承与集号分配规则为对照。</summary>
public sealed class LibraryScanParityTests : IDisposable
{
    private readonly string _root = TestFiles.CreateDirectory("library-parity-");
    private const string ShowNfo = "<tvshow><title>春日</title></tvshow>";

    private void Add(string relative, string content = "")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<LibraryScanResult> Scan(LibraryScanMode mode)
    {
        using var source = new LocalMediaSource(_root, strictListing: true);
        return await LocalLibraryScanner.ScanAsync(source,
            new LibraryScanRequest("library", source.Kind, null, _root, mode, ["cover.jpg"]));
    }

    [Theory]
    [InlineData(LibraryScanMode.Nfo)]
    [InlineData(LibraryScanMode.Automatic)]
    public async Task TrailerWrapperKeepsNestedShowAndDoesNotConsumeItsSeason(LibraryScanMode mode)
    {
        Add("春日/tvshow.nfo", ShowNfo);
        Add("春日/Season 1/S01E01.mkv");
        Add("春日/Season 2/S02E01-trailer.mkv");
        Add("春日/Season 2/冬日/tvshow.nfo", "<tvshow><title>冬日</title></tvshow>");
        Add("春日/Season 2/冬日/01.mkv");
        Add("春日/Season 3/预告片.MP4");
        Add("春日/Season 3/poster.jpg");

        var scan = await Scan(mode);
        Assert.Empty(scan.Errors);
        Assert.Equal(2, scan.FoundEpisodes);
        Assert.All(scan.Shows, show => Assert.True(show.Complete));
        Assert.Equal(1, Assert.Single(Assert.Single(scan.Shows, s => s.Title == "春日").Seasons).SeasonNumber);
        Assert.Equal(2, Assert.Single(Assert.Single(scan.Shows, s => s.Title == "冬日").Seasons).SeasonNumber);
    }

    [Fact]
    public async Task AnchorLeafUsesActualFileSeasonEvenWhenUnderCalendarQuarter()
    {
        Add("2026年第3季度新番/春日/春日.S02E01.mkv");
        Add("2026年第3季度新番/春日/春日.S02E02.mkv");
        var scan = await Scan(LibraryScanMode.Anchor);
        Assert.Empty(scan.Errors);
        Assert.Equal(2, Assert.Single(Assert.Single(scan.Shows).Seasons).SeasonNumber);
    }

    [Theory]
    [InlineData(LibraryScanMode.Nfo, 0)]
    [InlineData(LibraryScanMode.Nfo, 2)]
    [InlineData(LibraryScanMode.Automatic, 3)]
    public async Task DirectEpisodeNfoDeterminesSeasonAndPosterWhenFilenameDoesNot(LibraryScanMode mode, int number)
    {
        Add("春日/tvshow.nfo", ShowNfo);
        Add("春日/01.mkv");
        Add("春日/02.mkv");
        Add("春日/02.nfo", $"<episodedetails><season>{number}</season><episode>2</episode></episodedetails>");
        var poster = $"season{number:00}-poster.jpg";
        Add("春日/" + poster);
        var scan = await Scan(mode);
        Assert.Empty(scan.Errors);
        var season = Assert.Single(Assert.Single(scan.Shows).Seasons);
        Assert.Equal(number, season.SeasonNumber);
        Assert.All(season.Episodes, episode => Assert.Equal(number, episode.SeasonNumber));
        Assert.EndsWith(poster, season.SeasonPosterPath);
        Add("春日/01.nfo", "<episodedetails><season>9</season></episodedetails>");
        var conflict = await Scan(mode);
        Assert.NotEmpty(conflict.Errors);
        Assert.False(Assert.Single(conflict.Shows).Complete);
    }

    [Fact]
    public async Task AutomaticUsesDirectorySeasonForPlainVideosAndReservesExplicitNfoEpisode()
    {
        Add("春日/tvshow.nfo", ShowNfo);
        Add("春日/2.第二季/01.mkv");
        Add("春日/2.第二季/01.nfo",
            "<episodedetails><title>开场</title><season>2</season><episode>3</episode></episodedetails>");
        Add("春日/2.第二季/SP.webm");
        Add("春日/2.第二季/春日 第03话.MP4");
        Add("春日/2.第二季/春日.S02E03.mkv");
        Add("春日/2.第二季/bangumi.ini", "[Bangumi]\nid=400602\noffset=2\n");

        var automatic = await Scan(LibraryScanMode.Automatic);
        Assert.Empty(automatic.Errors);
        var season = Assert.Single(Assert.Single(automatic.Shows).Seasons);
        Assert.Equal(2, season.SeasonNumber);
        Assert.Equal(new BangumiIni(400602, 2), season.Bangumi);
        Assert.Equal([3, 4, 5, 6], season.Episodes.Select(e => e.EpisodeNumber));
        Assert.Equal("开场", season.Episodes[0].Title);
        Assert.Equal("SP.webm", season.Episodes[1].VideoName);
        var strict = await Scan(LibraryScanMode.Nfo);
        Assert.NotEmpty(strict.Errors);
        Assert.False(Assert.Single(strict.Shows).Complete);
    }

    [Theory]
    [InlineData("春日.S01E02.mkv", "")]
    [InlineData("01.nfo", "<episodedetails><season>1</season></episodedetails>")]
    [InlineData("season.nfo", "<season>")]
    public async Task AutomaticNeverOverridesContradictorySeasonEvidence(string name, string content)
    {
        Add("春日/tvshow.nfo", ShowNfo);
        Add("春日/Season 2/01.mkv");
        Add("春日/Season 2/" + name, content);
        var scan = await Scan(LibraryScanMode.Automatic);
        Assert.NotEmpty(scan.Errors);
        Assert.False(Assert.Single(scan.Shows).Complete);
    }

    [Theory]
    [InlineData("春日/冬日 第2季", false)]
    [InlineData("春日/冬日 第2季", true)]
    [InlineData("冬日/Season 2", false)]
    [InlineData("第2季/冬日", false)]
    public async Task AutomaticRejectsContradictorySeasonInStandaloneOrNestedProgram(string folder, bool hasShowNfo)
    {
        Add("春日/tvshow.nfo", ShowNfo);
        Add("春日/Season 1/S01E01.mkv");
        Add(folder + "/冬日.S01E01.mkv");
        if (hasShowNfo) Add(folder + "/tvshow.nfo", "<tvshow><title>冬日</title></tvshow>");
        var scan = await Scan(LibraryScanMode.Automatic);
        Assert.NotEmpty(scan.Errors);
        var program = Assert.Single(scan.Shows, show => show.Complete);
        Assert.Equal("春日", program.Title);
        Assert.Equal("S01E01.mkv", Assert.Single(Assert.Single(program.Seasons).Episodes).VideoName);
    }

    [Fact]
    public async Task AutomaticUsesFilenameWhenThereIsNoDirectorySeason()
    {
        Add("春日/春日.S02E01.mkv");
        Add("冬日/tvshow.nfo", "<tvshow><title>冬日</title></tvshow>");
        Add("冬日/冬日.S02E01.mkv");
        var scan = await Scan(LibraryScanMode.Automatic);
        Assert.Empty(scan.Errors);
        Assert.Equal(2, scan.Shows.Count);
        Assert.All(scan.Shows, show => Assert.Equal(2, Assert.Single(show.Seasons).SeasonNumber));
    }

    [Theory]
    [InlineData(LibraryScanMode.Anchor)]
    [InlineData(LibraryScanMode.Automatic)]
    public async Task CoverAndCollectionDoNotHideIndependentShowsOrImposeCalendarQuarter(LibraryScanMode mode)
    {
        Add("2026年第3季度新番/cover.jpg");
        Add("2026年第3季度新番/甲 第2季/01.mkv");
        Add("2026年第3季度新番/B The Beginning/COVER.JPG");
        Add("2026年第3季度新番/B The Beginning/B The Beginning - 01.mkv");
        Add("2026年第3季度新番/B The Beginning/B The Beginning - 02.mkv");
        Add("2026年第3季度新番/春日/[BDRip] 春日 第十二季 完结/无集号.rmvb");

        var scan = await Scan(mode);
        Assert.Empty(scan.Errors);
        Assert.Equal(3, scan.Shows.Count);
        Assert.Equal(4, scan.FoundEpisodes);
        var anchored = Assert.Single(scan.Shows, s => s.Title == "B The Beginning");
        Assert.EndsWith("COVER.JPG", anchored.PosterPath);
        Assert.Equal(1, Assert.Single(anchored.Seasons).SeasonNumber);
        Assert.Equal(2, Assert.Single(Assert.Single(scan.Shows, s => s.Title == "甲 第2季").Seasons).SeasonNumber);
        Assert.Equal(12, Assert.Single(Assert.Single(scan.Shows, s => s.Title == "春日").Seasons).SeasonNumber);
    }

    public void Dispose() => TestFiles.TryDeleteDirectory(_root);
}
