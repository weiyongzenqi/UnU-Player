using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryCrossPlatformTests : IDisposable
{
    private readonly string _data = TestFiles.CreateDirectory("cross-platform-data-");
    private readonly string _media = TestFiles.CreateDirectory("cross-platform-media-");

    public LibraryCrossPlatformTests()
    {
        SourcesStore.ResetForTests();
        SourcesStore.Configure(_data);
    }

    public void Dispose()
    {
        SourcesStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_data);
        TestFiles.TryDeleteDirectory(_media);
    }

    [Theory]
    [InlineData(LibraryScanMode.Nfo, true)]
    [InlineData(LibraryScanMode.Nfo, false)]
    [InlineData(LibraryScanMode.Automatic, true)]
    [InlineData(LibraryScanMode.Automatic, false)]
    public async Task RedundantShowNfoInSeasonCannotSplitOrEraseTheSeason(LibraryScanMode mode, bool hasSeasonNfo)
    {
        var show = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(show, "Season 1")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(show, "Season 2")).FullName;
        Directory.CreateDirectory(Path.Combine(second, "字幕"));
        const string title = "<tvshow><title>春日</title></tvshow>";
        File.WriteAllText(Path.Combine(show, "tvshow.nfo"), title);
        File.WriteAllText(Path.Combine(first, "S01E01.mkv"), "");
        File.WriteAllText(Path.Combine(second, "S02E01.mkv"), "");
        if (hasSeasonNfo)
            File.WriteAllText(Path.Combine(second, "season.nfo"), "<season><seasonnumber>2</seasonnumber></season>");

        var target = LibraryScanTarget.AddLocal(_media, "番剧", mode, []);
        Assert.Equal(2, (await target.ScanAsync(default)).Episodes);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        foreach (var xml in new[] { "<tvshow>", title })
        {
            File.WriteAllText(Path.Combine(second, "TVSHOW.NFO"), xml);
            var result = await target.ScanAsync(default);
            if (mode == LibraryScanMode.Automatic && xml != title)
            {
                Assert.NotEmpty(result.Errors);
                Assert.Equal(0, result.StoredShows);
                Assert.Equal(0, result.RemovedShows);
            }
            else
            {
                Assert.Empty(result.Errors);
                Assert.Equal(1, result.StoredShows);
            }
            Assert.Equal(id, Assert.Single(SourcesStore.ListLibraryShows()).Id);
            var seasons = SourcesStore.GetLibraryShow(id)!.Seasons;
            Assert.Equal([1, 2], seasons.Select(season => season.SeasonNumber));
            Assert.Equal("S02E01.mkv", Assert.Single(seasons[1].Episodes).VideoName);
        }
    }

    [Theory]
    [InlineData("冬日")]
    [InlineData("春日")]
    public async Task AddingSeasonMetadataCannotMergeDistinctProgramsWithDifferentTmdbIds(string childTitle)
    {
        var parent = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(parent, "Season 1")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "Season 2")).FullName;
        File.WriteAllText(Path.Combine(parent, "tvshow.nfo"), "<tvshow><title>春日</title><tmdbid>1</tmdbid></tvshow>");
        File.WriteAllText(Path.Combine(first, "S01E01.mkv"), "");
        File.WriteAllText(Path.Combine(child, "tvshow.nfo"), $"<tvshow><title>{childTitle}</title><tmdbid>2</tmdbid></tvshow>");
        File.WriteAllText(Path.Combine(child, "S02E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "番剧", LibraryScanMode.Automatic, []);

        (string Id, string? Key) ReadEpisode(string path, long tmdb, int seasonNumber, string file)
        {
            var summary = Assert.Single(SourcesStore.ListLibraryShows(), show => show.ShowPath == path);
            var show = Assert.IsType<LibraryShowRecord>(SourcesStore.GetLibraryShow(summary.Id));
            Assert.Equal(tmdb, show.TmdbId);
            var season = Assert.Single(show.Seasons);
            Assert.Equal(seasonNumber, season.SeasonNumber);
            var episode = Assert.Single(season.Episodes);
            Assert.Equal(file, episode.VideoPath);
            Assert.NotNull(episode.MediaKey);
            return (show.Id, episode.MediaKey);
        }
        (string Id, string? Key) ReadParent() => ReadEpisode(parent, 1, 1, Path.Combine(first, "S01E01.mkv"));
        (string Id, string? Key) ReadChild() => ReadEpisode(child, 2, 2, Path.Combine(child, "S02E01.mkv"));

        var initial = await target.ScanAsync(default);
        Assert.Empty(initial.Errors);
        Assert.Equal(2, initial.StoredShows);
        var before = (ReadParent(), ReadChild());
        File.WriteAllText(Path.Combine(child, "season.nfo"), "<season><seasonnumber>2</seasonnumber></season>");
        var refreshed = await target.ScanAsync(default);
        Assert.Empty(refreshed.Errors);
        Assert.Equal(2, refreshed.StoredShows);
        Assert.Equal(0, refreshed.RemovedShows);
        Assert.Equal(before, (ReadParent(), ReadChild()));

        // 两份身份文件冲突时，损坏一份不能让重扫退回到不安全的目录名归属。
        File.WriteAllText(Path.Combine(child, "tvshow.nfo"), "<tvshow>");
        var failed = await target.ScanAsync(default);
        Assert.NotEmpty(failed.Errors);
        Assert.Equal(0, failed.RemovedShows);
        Assert.Equal(before, (ReadParent(), ReadChild()));
    }

    [Fact]
    public async Task InvalidShowIdentityDoesNotPreventStandaloneImportOrChangeStrictNfoPrecedence()
    {
        var parent = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        var season = Directory.CreateDirectory(Path.Combine(parent, "Season 2")).FullName;
        File.WriteAllText(Path.Combine(parent, "tvshow.nfo"), "<tvshow><title>春日</title><tmdbid>0</tmdbid></tvshow>");
        File.WriteAllText(Path.Combine(season, "S02E01.mkv"), "");
        var automatic = LibraryScanTarget.AddLocal(_media, "番剧", LibraryScanMode.Automatic, []);
        Assert.Equal(1, (await automatic.ScanAsync(default)).StoredShows);
        Assert.Null(Assert.Single(SourcesStore.ListLibraryShows()).TmdbId);

        const string xml = """<tvshow><title>春日</title><uniqueid type="tmdb">2</uniqueid><tmdbid>1</tmdbid></tvshow>""";
        const string reversed = """<tvshow><title>春日</title><tmdbid>1</tmdbid><uniqueid type="tmdb">2</uniqueid></tvshow>""";
        foreach (var content in new[] { xml, reversed })
        {
            Assert.Equal(1, NfoParser.ParseTvShowNfo(content)!.TmdbId);
            File.WriteAllText(Path.Combine(parent, "tvshow.nfo"), content);
            Assert.Equal(1, (await automatic.ScanAsync(default)).StoredShows);
            Assert.Null(Assert.Single(SourcesStore.ListLibraryShows()).TmdbId);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvalidDeclaredIdentityCannotMergeSameNamedShows(bool hasSeasonNfo, bool damageParent)
    {
        var parent = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(parent, "Season 1")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "Season 2")).FullName;
        void WriteShow(string folder, string ids) =>
            File.WriteAllText(Path.Combine(folder, "tvshow.nfo"), $"<tvshow><title>春日</title>{ids}</tvshow>");
        WriteShow(parent, "<tmdbid>1</tmdbid>");
        WriteShow(child, "<tmdbid>2</tmdbid>");
        File.WriteAllText(Path.Combine(first, "S01E01.mkv"), "");
        File.WriteAllText(Path.Combine(child, "S02E01.mkv"), "");
        if (hasSeasonNfo)
            File.WriteAllText(Path.Combine(child, "season.nfo"), "<season><seasonnumber>2</seasonnumber></season>");
        var target = LibraryScanTarget.AddLocal(_media, "番剧", LibraryScanMode.Automatic, []);
        Assert.Equal(2, (await target.ScanAsync(default)).StoredShows);

        static (string Id, long? TmdbId, string EpisodeId, string? Key)[] ReadIndex() =>
            SourcesStore.ListLibraryShows().OrderBy(show => show.ShowPath).Select(show =>
            {
                var season = Assert.Single(SourcesStore.GetLibraryShow(show.Id)!.Seasons);
                var episode = Assert.Single(season.Episodes);
                return (show.Id, show.TmdbId, episode.Id, episode.MediaKey);
            }).ToArray();
        var before = ReadIndex();
        Assert.Equal(2, before.Length);
        var damaged = damageParent ? parent : child;
        foreach (var xml in new[]
        {
            "<tvshow><title>春日</title><tmdbid>0</tmdbid></tvshow>",
            "<tvshow><title>春日</title><tmdbid>-1</tmdbid></tvshow>",
            "<tvshow><title>春日</title><tmdbid/></tvshow>",
            """<tvshow><title>春日</title><uniqueid type="tmdb">无效</uniqueid></tvshow>""",
            """<tvshow><title>春日</title><tmdbid>1</tmdbid><uniqueid type="TMDB">2</uniqueid></tvshow>""",
            "<season><title>春日</title><seasonnumber>2</seasonnumber></season>",
        })
        {
            File.WriteAllText(Path.Combine(damaged, "tvshow.nfo"), xml);
            var failed = await target.ScanAsync(default);
            Assert.NotEmpty(failed.Errors);
            Assert.Equal(0, failed.StoredShows);
            Assert.Equal(0, failed.RemovedShows);
            Assert.Equal(before, ReadIndex());
        }

        // 有效来源与损坏字段的先后顺序不影响恢复，演员的 ID 不参与节目身份判定。
        WriteShow(parent, """<uniqueid type="tmdb">1</uniqueid><tmdbid>坏值</tmdbid>""");
        WriteShow(child, """<tmdbid>0</tmdbid><uniqueid type="tmdb">2</uniqueid><actor><tmdbid>1</tmdbid></actor>""");
        var recovered = await target.ScanAsync(default);
        Assert.Empty(recovered.Errors);
        Assert.Equal(2, recovered.StoredShows);
        Assert.Equal(0, recovered.RemovedShows);
        Assert.Equal(before.Select(show => (show.Id, show.TmdbId, show.Key)),
            ReadIndex().Select(show => (show.Id, show.TmdbId, show.Key)));
    }

    [Fact]
    public async Task ConflictingFilenameInIndependentNamedSeasonKeepsOriginalProgramAndItsSibling()
    {
        var show = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(show, "Season 1")).FullName;
        var independent = Directory.CreateDirectory(Path.Combine(show, "冬日 第2季")).FullName;
        File.WriteAllText(Path.Combine(show, "tvshow.nfo"), "<tvshow><title>春日</title></tvshow>");
        File.WriteAllText(Path.Combine(first, "S01E01.mkv"), "");
        File.WriteAllText(Path.Combine(independent, "冬日.S02E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "番剧", LibraryScanMode.Automatic, []);
        Assert.Equal(2, (await target.ScanAsync(default)).StoredShows);
        var id = Assert.Single(SourcesStore.ListLibraryShows(), show => show.ShowPath == independent).Id;
        LibraryEpisodeRecord Episode() => Assert.Single(Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons).Episodes);
        var original = Episode();
        Assert.Equal(2, original.SeasonNumber);
        File.WriteAllText(Path.Combine(independent, "冬日.S01E02.mkv"), "");
        var result = await target.ScanAsync(default);
        Assert.NotEmpty(result.Errors);
        Assert.Equal(0, result.RemovedShows);
        Assert.Equal(original.Id, Episode().Id);
        Assert.Equal(2, SourcesStore.ListLibraryShows().Count);
    }

    [Theory]
    [InlineData(LibraryScanMode.Nfo)]
    [InlineData(LibraryScanMode.Automatic)]
    public async Task TrailerOnlySeasonDoesNotBlockFirstImportOrUpdatesAndInvalidNfoStillProtectsOldEpisodes(
        LibraryScanMode mode)
    {
        var show = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        var first = Directory.CreateDirectory(Path.Combine(show, "Season 1")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(show, "Season 2")).FullName;
        File.WriteAllText(Path.Combine(show, "tvshow.nfo"), "<tvshow><title>春日</title></tvshow>");
        File.WriteAllText(Path.Combine(first, "S01E01.mkv"), "");
        File.WriteAllText(Path.Combine(second, "S02E01-trailer.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "番剧", mode, []);
        var initial = await target.ScanAsync(default);
        Assert.Empty(initial.Errors);
        Assert.Equal(1, initial.StoredShows);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        IReadOnlyList<LibraryEpisodeRecord> Episodes()
        {
            var season = Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons);
            Assert.Equal(1, season.SeasonNumber);
            return season.Episodes;
        }
        var original = Assert.Single(Episodes());
        Assert.Equal("S01E01.mkv", original.VideoName);

        File.WriteAllText(Path.Combine(first, "S01E02.mp4"), "");
        var updated = await target.ScanAsync(default);
        Assert.Empty(updated.Errors);
        Assert.Equal(2, updated.Episodes);
        Assert.Equal(new[] { "S01E01.mkv", "S01E02.mp4" }, Episodes().Select(item => item.VideoName));
        Assert.NotNull(original.MediaKey);
        Assert.Equal(original.MediaKey, Episodes()[0].MediaKey);
        var updatedId = Episodes()[0].Id;

        File.WriteAllText(Path.Combine(second, "season.nfo"), "<season>");
        File.WriteAllText(Path.Combine(first, "S01E03.mkv"), "");
        var broken = await target.ScanAsync(default);
        Assert.Contains(broken.Errors, message => message.Contains("season.nfo", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, broken.StoredShows);
        Assert.Equal(0, broken.RemovedShows);
        Assert.Equal(updatedId, Episodes()[0].Id);
        Assert.Equal(new[] { "S01E01.mkv", "S01E02.mp4" }, Episodes().Select(item => item.VideoName));
    }

    [Theory]
    [InlineData(LibraryScanMode.Nfo)]
    [InlineData(LibraryScanMode.Anchor)]
    [InlineData(LibraryScanMode.Automatic)]
    public async Task DecoratedSeasonImportsEveryAndroidVideoExtensionAndIgnoresNonVideos(LibraryScanMode mode)
    {
        // 独立列出 Android VideoFileFilter 的输入，避免与待测的 Windows 白名单同步漏项。
        string[] extensions = [
            "MP4", "mkv", "WebM", "avi", "mov", "flv", "m4v", "mpg", "mpeg",
            "M2TS", "ts", "mts", "vob", "ogv", "3gp", "wmv", "rm", "rmvb",
        ];
        var show = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        var season = Directory.CreateDirectory(Path.Combine(show, "[字幕组] 春日 第二季 [1080p]")).FullName;
        File.WriteAllText(Path.Combine(show, "TVSHOW.NFO"), "<tvshow><title>春日</title></tvshow>");
        var names = extensions.Select((ext, i) => $"春日.S02E{i + 1:00}.{ext}").ToArray();
        foreach (var name in names) File.WriteAllText(Path.Combine(season, name), "");
        File.WriteAllText(Path.Combine(season, "字幕组.tv"), "");
        File.WriteAllText(Path.Combine(season, "春日.S02E01.ass"), "");
        var target = LibraryScanTarget.AddLocal(_media, "番剧", mode, []);
        var scan = await target.ScanAsync(default);
        Assert.Empty(scan.Errors);
        var saved = SourcesStore.GetLibraryShow(Assert.Single(SourcesStore.ListLibraryShows()).Id)!;
        var indexed = Assert.Single(saved.Seasons);
        Assert.Equal(2, indexed.SeasonNumber);
        Assert.Equal(names, indexed.Episodes.Select(item => item.VideoName));
        Assert.Equal(Enumerable.Range(1, names.Length), indexed.Episodes.Select(item => item.EpisodeNumber));
    }

    [Fact]
    public async Task SpecialsUseCaseInsensitiveSidecarsAndExplicitNumbersBeforeFilenameHints()
    {
        var season = Directory.CreateDirectory(Path.Combine(_media, "Season 00")).FullName;
        File.WriteAllText(Path.Combine(_media, "TVSHOW.NFO"), """
            <tvshow><actor><title>演员</title><tmdbid>9</tmdbid></actor>
            <title>春日 &amp; 秋日</title><tmdbid>123</tmdbid><originaltitle>四季</originaltitle></tvshow>
            """);
        File.WriteAllText(Path.Combine(season, "SEASON.NFO"),
            "<season><seasonnumber>0</seasonnumber><title>特别篇</title></season>");
        File.WriteAllText(Path.Combine(season, "Bangumi.INI"), "[Bangumi]\nid=456\noffset=-1");
        File.WriteAllText(Path.Combine(season, "春日.第 3 話.mkv"), "");
        File.WriteAllText(Path.Combine(season, "春日.第 3 話.NFO"),
            "<episodedetails><title>花开</title><episode>7</episode><runtime>24</runtime></episodedetails>");
        File.WriteAllText(Path.Combine(season, "春日.【12】.mp4"), "");
        var target = LibraryScanTarget.AddLocal(_media, "特别篇", LibraryScanMode.Nfo, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var show = SourcesStore.GetLibraryShow(Assert.Single(SourcesStore.ListLibraryShows()).Id)!;
        Assert.Equal("春日 & 秋日", show.Title);
        Assert.Equal("四季", show.OriginalTitle);
        Assert.Equal(123L, show.TmdbId);
        var specials = Assert.Single(show.Seasons);
        Assert.Equal(0, specials.SeasonNumber);
        Assert.Equal("特别篇", specials.Title);
        Assert.Equal(new BangumiIni(456, -1), specials.Bangumi);
        Assert.Equal(new[] { 7, 12 }, specials.Episodes.Select(episode => episode.EpisodeNumber));
        Assert.Equal("花开", specials.Episodes[0].Title);
        Assert.Equal(24, specials.Episodes[0].Runtime);
    }
}
