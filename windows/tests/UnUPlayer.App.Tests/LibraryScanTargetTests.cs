using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryScanTargetTests : IDisposable
{
    private readonly string _data = TestFiles.CreateDirectory("library-target-data-");
    private readonly string _media = TestFiles.CreateDirectory("library-target-media-");

    public LibraryScanTargetTests() => Reopen();

    private void Reopen()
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

    [Fact]
    public async Task ExplicitModesAndMixedScanSurviveRestartAndRemovalKeepsSource()
    {
        var source = SourcesStore.AddLocalFolder(_media).Record;
        Assert.Empty(LibraryScanTarget.Load());
        var first = Directory.CreateDirectory(Path.Combine(_media, "第一部")).FullName;
        var season = Directory.CreateDirectory(Path.Combine(first, "Season 1")).FullName;
        File.WriteAllText(Path.Combine(first, "tvshow.nfo"), "<tvshow><title>来自元数据</title></tvshow>");
        File.WriteAllText(Path.Combine(season, "season.nfo"), "<season><seasonnumber>1</seasonnumber></season>");
        File.WriteAllText(Path.Combine(season, "S01E01.mkv"), "");
        var second = Directory.CreateDirectory(Path.Combine(_media, "第二部")).FullName;
        var image = Path.Combine(second, "自定.JPG");
        File.WriteAllBytes(image, [1]);
        File.WriteAllText(Path.Combine(second, "02.mkv"), "");
        var nfo = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Nfo, []);
        Assert.Equal(1, (await nfo.ScanAsync(default)).StoredShows);
        Assert.Equal("来自元数据", Assert.Single(SourcesStore.ListLibraryShows()).Title);

        nfo.Edit(" 本地动漫 ", LibraryScanMode.Anchor, [" 自定.jpg ", "自定.JPG"]);
        Reopen();
        var anchor = Assert.Single(LibraryScanTarget.Load());
        Assert.Equal("本地动漫", anchor.Name);
        Assert.Equal(LibraryScanMode.Anchor, anchor.Mode);
        Assert.Equal("自定.jpg", Assert.Single(anchor.AnchorFilenames));
        Assert.False(nfo.IsCurrent());
        Assert.False(nfo.Remove());
        Assert.Throws<InvalidOperationException>(() => nfo.Edit("过期", LibraryScanMode.Nfo, []));
        Assert.Equal(2, (await anchor.ScanAsync(default)).StoredShows);
        var show = Assert.Single(SourcesStore.ListLibraryShows(), item => item.Title == "第二部");
        Assert.Equal(image, show.PosterPath);
        Assert.True(anchor.Contains(show));
        Assert.False(anchor.Contains(show with { ShowPath = null }));
        Assert.False(anchor.Contains(show with { ShowPath = @"..\错误" }));
        Assert.Contains(SourcesStore.ListLibraryShows(), item => item.Title == "第一部");
        var mixed = anchor.Edit("混合", LibraryScanMode.Automatic, []);
        Assert.Equal(2, (await mixed.ScanAsync(default)).StoredShows);
        Assert.Contains(SourcesStore.ListLibraryShows(), item => item.Title == "来自元数据");
        Assert.True(mixed.Remove());
        Reopen();
        Assert.Empty(LibraryScanTarget.Load());
        Assert.Empty(SourcesStore.ListLibraryShows());
        Assert.Equal(source.Id, Assert.Single(SourcesStore.ListSources()).Id);
        Assert.True(File.Exists(image));
        LibraryScanTarget.AddLocal(_media, "新库", LibraryScanMode.Nfo, []);
        using var local = new LocalMediaSource(_media);
        var snapshot = await LocalLibraryScanner.ScanAsync(local, new(source.Id, source.Kind, null, _media));
        Assert.Throws<InvalidOperationException>(() => SourcesStore.PublishLocalLibrary(mixed, snapshot, default));
        Assert.Empty(SourcesStore.ListLibraryShows());
    }

    [Fact]
    public async Task SwitchingFromAutomaticToNfoKeepsDirectEpisodeAndItsSidecar()
    {
        File.WriteAllText(Path.Combine(_media, "tvshow.nfo"), "<tvshow><title>节目</title></tvshow>");
        var video = Path.Combine(_media, "S01E01.mkv");
        File.WriteAllText(video, "");
        File.WriteAllText(Path.ChangeExtension(video, ".nfo"),
            "<episodedetails><title>开篇</title><episode>1</episode></episodedetails>");
        var auto = LibraryScanTarget.AddLocal(_media, "首播", LibraryScanMode.Automatic, []);
        Assert.Equal(1, (await auto.ScanAsync(default)).Episodes);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        var nfo = auto.Edit("首播", LibraryScanMode.Nfo, []);
        Assert.Equal(1, (await nfo.ScanAsync(default)).Episodes);
        var season = Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons);
        Assert.Equal(_media, season.SeasonPath);
        var episode = Assert.Single(season.Episodes);
        Assert.Equal(video, episode.VideoPath);
        Assert.Equal("开篇", episode.Title);
    }

    [Theory]
    [InlineData(LibraryScanMode.Anchor)]
    [InlineData(LibraryScanMode.Automatic)]
    public async Task AddingCategoryArtworkDoesNotReparentNamedSeasonOrLoseItsOverride(LibraryScanMode mode)
    {
        var category = Directory.CreateDirectory(Path.Combine(_media, "动漫")).FullName;
        var a = Directory.CreateDirectory(Path.Combine(category, "甲 第2季")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(category, "乙")).FullName;
        var episode = Path.Combine(a, "01.mkv");
        File.WriteAllText(episode, "");
        File.WriteAllText(Path.Combine(b, "01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "收藏", mode, ["folder.jpg"]);
        Assert.Equal(2, (await target.ScanAsync(default)).StoredShows);
        var id = Assert.Single(SourcesStore.ListLibraryShows(), show => show.ShowPath == a).Id;
        var key = $"show:{target.SourceId}:{a}";
        SourcesStore.UpsertShowOverride(key, """{"danmakuOpacity":0.5}""", 1);

        File.WriteAllBytes(Path.Combine(category, "folder.jpg"), [1]);
        var refreshed = await target.ScanAsync(default);
        Assert.Empty(refreshed.Errors);
        Assert.Equal(2, refreshed.StoredShows);
        Assert.Equal(0, refreshed.RemovedShows);
        var season = Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons);
        Assert.Equal(2, season.SeasonNumber);
        Assert.Equal(episode, Assert.Single(season.Episodes).VideoPath);
        Assert.NotNull(SourcesStore.GetShowOverride(key));
    }

    [Theory]
    [InlineData(LibraryScanMode.Nfo)]
    [InlineData(LibraryScanMode.Automatic)]
    public async Task BrokenSeasonDoesNotLetDirectVideoReplaceOldSeason(LibraryScanMode mode)
    {
        var showPath = Directory.CreateDirectory(Path.Combine(_media, "春日")).FullName;
        File.WriteAllText(Path.Combine(showPath, "tvshow.nfo"), "<tvshow><title>春日</title></tvshow>");
        var season = Directory.CreateDirectory(Path.Combine(showPath, "Season 1")).FullName;
        var seasonFile = Path.Combine(season, "season.nfo");
        File.WriteAllText(seasonFile, "<season><seasonnumber>1</seasonnumber></season>");
        var file = Path.Combine(season, "S01E01.mkv");
        File.WriteAllText(file, "");
        var target = LibraryScanTarget.AddLocal(_media, "节目", mode, []);
        Assert.Equal(1, (await target.ScanAsync(default)).StoredShows);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        LibraryEpisodeRecord Episode() => Assert.Single(Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons).Episodes);
        var episode = Episode();
        File.WriteAllText(Path.Combine(showPath, "02.mkv"), "");
        File.WriteAllText(seasonFile, "<season>");
        var result = await target.ScanAsync(default);
        Assert.NotEmpty(result.Errors);
        Assert.Equal(0, result.StoredShows);
        Assert.Equal(0, result.RemovedShows);
        Assert.Equal(file, Episode().VideoPath);
        Assert.Equal(episode.Id, Episode().Id);
    }

    [Fact]
    public async Task CategoryPosterAndTrailerDoNotHideSiblingShowsOrDiscardOverrides()
    {
        File.WriteAllText(Path.Combine(_media, "trailer.mkv"), "");
        var misleading = Directory.CreateDirectory(Path.Combine(_media, "Season 1")).FullName;
        File.WriteAllText(Path.Combine(misleading, "trailer.mkv"), "");
        File.WriteAllBytes(Path.Combine(_media, "folder.jpg"), [1]);
        var a = Directory.CreateDirectory(Path.Combine(_media, "A")).FullName;
        File.WriteAllText(Path.Combine(a, "01.mkv"), "");
        File.WriteAllBytes(Path.Combine(a, "a.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(a, "z.jpg"), [2]);
        var auto = LibraryScanTarget.AddLocal(_media, "番剧", LibraryScanMode.Automatic, ["folder.jpg"]);
        Assert.Equal(1, (await auto.ScanAsync(default)).StoredShows);
        var first = Assert.Single(SourcesStore.ListLibraryShows());
        var key = $"show:{auto.SourceId}:{a}";
        SourcesStore.UpsertShowOverride(key, """{"danmakuOpacity":0.5}""", 1);
        var b = Directory.CreateDirectory(Path.Combine(_media, "B")).FullName;
        File.WriteAllText(Path.Combine(b, "01.mkv"), "");
        Assert.Equal(1, (await auto.ScanAsync(default, incremental: true)).StoredShows);
        var anchor = auto.Edit("锚点", LibraryScanMode.Anchor, ["folder.jpg", "Z.JPG", "a.jpg"]);
        var scan = await anchor.ScanAsync(default);
        Assert.Empty(scan.Errors);
        Assert.Equal(2, scan.StoredShows);
        Assert.Equal(0, scan.RemovedShows);
        Assert.Equal(Path.Combine(a, "z.jpg"), SourcesStore.GetLibraryShow(first.Id)!.PosterPath);
        Assert.NotNull(SourcesStore.GetShowOverride(key));
        var changed = anchor.Edit("锚点", LibraryScanMode.Anchor, ["a.jpg", "Z.JPG", "folder.jpg"]);
        Assert.Equal(2, (await changed.ScanAsync(default)).StoredShows);
        Assert.Equal(Path.Combine(a, "a.jpg"), SourcesStore.GetLibraryShow(first.Id)!.PosterPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictingDirectAndSeasonDirectoriesCannotReplaceExistingEpisodes(bool hasNfo)
    {
        var a = Directory.CreateDirectory(Path.Combine(_media, "A")).FullName;
        var season = Path.Combine(a, "Season 1");
        if (hasNfo)
        {
            File.WriteAllText(Path.Combine(a, "tvshow.nfo"), "<tvshow><title>节目</title></tvshow>");
            Directory.CreateDirectory(season);
        }
        var video = hasNfo ? Path.Combine(season, "S01E01.mkv") : Path.Combine(a, "01.mkv");
        File.WriteAllText(video, "");
        var auto = LibraryScanTarget.AddLocal(_media, "番剧", LibraryScanMode.Automatic, []);
        Assert.Equal(1, (await auto.ScanAsync(default)).Episodes);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        string IndexedPath() => Assert.Single(Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons).Episodes).VideoPath;
        if (hasNfo)
        {
            File.WriteAllText(Path.Combine(a, "trailer.mkv"), "");
            Assert.Empty((await auto.ScanAsync(default)).Errors);
            Assert.Equal(video, IndexedPath());
            File.WriteAllText(Path.Combine(a, "02.mkv"), "");
        }
        else Directory.CreateDirectory(season);
        Assert.NotEmpty((await auto.ScanAsync(default)).Errors);
        Assert.Equal(video, IndexedPath());
    }

    [Fact]
    public async Task IncrementalAddsEpisodesAndShowsButOnlyFullScanRemovesOldOnes()
    {
        var target = LibraryScanTarget.AddLocal(_media, "新番", LibraryScanMode.Anchor, []);
        var known = Directory.CreateDirectory(Path.Combine(_media, "旧番")).FullName;
        var removed = Directory.CreateDirectory(Path.Combine(_media, "已移除")).FullName;
        File.WriteAllText(Path.Combine(known, "01.mkv"), "");
        File.WriteAllText(Path.Combine(removed, "01.mkv"), "");
        Assert.Equal(2, (await target.ScanAsync(default)).StoredShows);
        Directory.Delete(removed, recursive: true);
        File.WriteAllText(Path.Combine(known, "02.mkv"), "");
        var added = Directory.CreateDirectory(Path.Combine(_media, "新番")).FullName;
        File.WriteAllText(Path.Combine(added, "01.mkv"), "");
        var scan = await target.ScanAsync(default, incremental: true);
        Assert.Empty(scan.Errors);
        Assert.Equal(1, scan.StoredShows);
        Assert.Equal(1, scan.UpdatedShows);
        Assert.Equal(2, scan.Episodes);
        Assert.Single(scan.AnchorShowIds);
        Assert.Equal(3, scan.ScannedDirectories);
        Assert.Equal(0, scan.RemovedShows);
        var shows = SourcesStore.ListLibraryShows();
        Assert.Equal(3, shows.Count);
        Assert.Equal(2, Assert.Single(shows, show => show.Title == "旧番").EpisodeCount);
        var repeat = await target.ScanAsync(default, incremental: true);
        Assert.Equal(3, repeat.ScannedDirectories);
        Assert.Equal(0, repeat.StoredShows);
        Assert.Equal(0, repeat.UpdatedShows);
        Assert.Equal(0, repeat.Episodes);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            target.ScanAsync(new CancellationToken(true), incremental: true));
        Assert.Equal(3, SourcesStore.ListLibraryShows().Count);
        var full = await target.ScanAsync(default);
        Assert.Equal(1, full.RemovedShows);
        Assert.Equal(2, Assert.Single(SourcesStore.ListLibraryShows(), show => show.Title == "旧番").EpisodeCount);
    }

    [Theory]
    [InlineData(LibraryScanMode.Automatic)]
    [InlineData(LibraryScanMode.Anchor)]
    [InlineData(LibraryScanMode.Nfo)]
    public async Task IncrementalKeepsExistingIdentityAndLocksWhileAddingNewSeasonAndEpisode(LibraryScanMode mode)
    {
        File.WriteAllText(Path.Combine(_media, "tvshow.nfo"), "<tvshow><title>旧标题</title></tvshow>");
        File.WriteAllText(Path.Combine(_media, "S01E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "测试", mode, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        var original = SourcesStore.ApplyLibraryScrape(id, new LibraryScrapeUpdate(42, "锁定标题", null, null,
            "原简介", null, null, "poster.jpg", null, [], [], true))!;
        var first = Assert.Single(original.Seasons);
        File.WriteAllText(Path.Combine(_media, "S01E02.mkv"), "");
        var second = Directory.CreateDirectory(Path.Combine(_media, "Season 02")).FullName;
        File.WriteAllText(Path.Combine(second, "S02E01.mkv"), "");
        File.WriteAllText(Path.Combine(second, "S02E01.nfo"), "<episodedetails><title>归来</title></episodedetails>");
        var updates = new List<LibraryScanProgress>();
        var outcome = await target.ScanAsync(default, incremental: true, progress: updates.Add);
        Assert.Empty(outcome.Errors);
        Assert.Empty(outcome.AnchorShowIds);
        Assert.Equal((0, 1, 2), (outcome.StoredShows, outcome.UpdatedShows, outcome.Episodes));
        Assert.All(updates, item => Assert.Null(item.Preview));
        Assert.Equal((1, 2), (updates.Last().Shows, updates.Last().Episodes));
        var show = SourcesStore.GetLibraryShow(id)!;
        Assert.True(show.MatchLocked);
        Assert.Equal("锁定标题", show.Title);
        Assert.Equal(original.PosterPath, show.PosterPath);
        Assert.Equal(original.IsAnchorScan, show.IsAnchorScan);
        Assert.Equal(first.Id, show.Seasons[0].Id);
        Assert.Equal(first.Episodes[0], show.Seasons[0].Episodes[0]);
        Assert.Equal(2, show.Seasons[0].Episodes[1].EpisodeNumber);
        Assert.Equal(2, show.Seasons[1].SeasonNumber);
        if (mode != LibraryScanMode.Anchor) Assert.Equal("归来", Assert.Single(show.Seasons[1].Episodes).Title);
        Assert.Equal(0, (await target.ScanAsync(default, incremental: true)).UpdatedShows);
    }

    [Fact]
    public async Task FullScanReplacesReusedDirectoryWithoutCarryingLocksPreferencesOrEpisodes()
    {
        var nfo = Path.Combine(_media, "tvshow.nfo");
        File.WriteAllText(nfo, "<tvshow><title>原作</title><tmdbid>41</tmdbid></tvshow>");
        File.WriteAllText(Path.Combine(_media, "S01E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Nfo, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var previous = Assert.Single(SourcesStore.ListLibraryShows());
        var original = SourcesStore.GetLibraryShow(previous.Id)!;
        var entry = new LibraryEntryKey(previous.Id, previous.LibraryId, previous.ShowPath!);
        Assert.True(SourcesStore.SetLibraryPreference([entry], LibraryPreference.Favorite, true));
        Assert.True(SourcesStore.SetLibraryPreference([entry], LibraryPreference.Hidden, true));
        SourcesStore.ApplyLibraryTmdbScrapeChecked(previous.Id, new LibraryTmdbScrapeUpdate(
            42, "手动锁定", null, null, null, null, null, null, null, null, []));
        File.WriteAllText(nfo, "<tvshow><title>修订名</title><tmdbid>41</tmdbid></tvshow>");
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var revised = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.Equal(previous.Id, revised.Id);
        Assert.True(revised.IsHidden && revised.IsFavorite);
        Assert.Equal(42, revised.TmdbId);

        File.WriteAllText(nfo, "<tvshow><title>换剧</title><tmdbid>77</tmdbid></tvshow>");
        File.WriteAllText(Path.Combine(_media, "S01E02.mkv"), "");
        Assert.Contains("全量扫描", Assert.Single((await target.ScanAsync(default, incremental: true)).Errors));
        Assert.Equal(1, Assert.Single(SourcesStore.ListLibraryShows()).EpisodeCount);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        Reopen();
        var current = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.NotEqual(previous.Id, current.Id);
        Assert.Null(SourcesStore.GetLibraryShow(previous.Id));
        Assert.False(current.IsHidden || current.IsFavorite || current.MatchLocked);
        Assert.False(SourcesStore.SetLibraryPreference([entry], LibraryPreference.Hidden, true));
        Assert.Equal("换剧", current.Title);
        Assert.Equal(77, current.TmdbId);
        var episodes = Assert.Single(SourcesStore.GetLibraryShow(current.Id)!.Seasons).Episodes;
        Assert.Equal(2, episodes.Count);
        Assert.DoesNotContain(episodes, item => item.Id == original.Seasons.Single().Episodes.Single().Id);
        File.WriteAllText(Path.Combine(_media, "S01E03.mkv"), "");
        Assert.Equal(1, (await target.ScanAsync(default, incremental: true)).Episodes);
        Assert.Equal(3, Assert.Single(SourcesStore.GetLibraryShow(current.Id)!.Seasons).Episodes.Count);
    }

    [Fact]
    public async Task IncrementalUsesOriginalNfoIdentityAcrossManualTmdbMatchesAndRestart()
    {
        var header = Path.Combine(_media, "tvshow.nfo");
        File.WriteAllText(header, "<tvshow><title>原作</title><tmdbid>41</tmdbid></tvshow>");
        File.WriteAllText(Path.Combine(_media, "S01E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Nfo, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        SourcesStore.ApplyLibraryTmdbScrapeChecked(id, new LibraryTmdbScrapeUpdate(
            42, "手工匹配", null, null, null, null, null, null, null, null, []));
        Reopen();
        var old = SourcesStore.GetLibraryShow(id)!;
        Assert.Equal(42L, old.TmdbId);
        File.Delete(Path.Combine(_media, "S01E01.mkv"));
        File.WriteAllText(Path.Combine(_media, "S01E02.mkv"), "");
        File.WriteAllText(header, "<tvshow><title>另一部</title><tmdbid>42</tmdbid></tvshow>");
        var conflict = await target.ScanAsync(default, incremental: true);
        Assert.Contains("全量扫描", Assert.Single(conflict.Errors));
        Assert.Equal((0, 0, 0), (conflict.StoredShows, conflict.UpdatedShows, conflict.Episodes));
        Assert.Equal(old.Seasons.Single().Episodes.Single(), SourcesStore.GetLibraryShow(id)!.Seasons.Single().Episodes.Single());
        File.WriteAllText(header, "<tvshow><title>原作修订名</title><tmdbid>41</tmdbid></tvshow>");
        Assert.Equal(1, (await target.ScanAsync(default, incremental: true)).Episodes);
        var added = SourcesStore.GetLibraryShow(id)!;
        Assert.Equal(42L, added.TmdbId);
        Assert.Equal("手工匹配", added.Title);
        Assert.Equal(2, added.Seasons.Single().Episodes.Count);
    }

    [Theory]
    [InlineData("<title>别的作品</title>")]
    [InlineData("<title>原作</title><year>2025</year>")]
    [InlineData("<title>原作</title><tmdbid>1</tmdbid><uniqueid type='tmdb'>2</uniqueid>")]
    public async Task IncrementalRejectsContradictoryOrAmbiguousNfo(string fields)
    {
        var header = Path.Combine(_media, "tvshow.nfo");
        File.WriteAllText(header, "<tvshow><title>原作</title><year>2026</year></tvshow>");
        File.WriteAllText(Path.Combine(_media, "S01E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Nfo, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        File.WriteAllText(header, $"<tvshow>{fields}</tvshow>");
        File.WriteAllText(Path.Combine(_media, "S01E02.mkv"), "");
        Assert.Contains("全量扫描", Assert.Single((await target.ScanAsync(default, incremental: true)).Errors));
        Assert.Equal(1, Assert.Single(SourcesStore.ListLibraryShows()).EpisodeCount);
    }

    [Fact]
    public async Task IncrementalRequiresFullScanOnceForLegacyNfoWithoutSourceIdentity()
    {
        File.WriteAllText(Path.Combine(_media, "tvshow.nfo"), "<tvshow><title>原作</title></tvshow>");
        File.WriteAllText(Path.Combine(_media, "S01E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Nfo, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_data, "library.db")};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE library_scan_nfo;";
            command.ExecuteNonQuery();
        }
        Reopen();
        File.WriteAllText(Path.Combine(_media, "S01E02.mkv"), "");
        Assert.Contains("全量扫描", Assert.Single((await target.ScanAsync(default, incremental: true)).Errors));
        Assert.Equal(1, Assert.Single(SourcesStore.ListLibraryShows()).EpisodeCount);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        File.WriteAllText(Path.Combine(_media, "S01E03.mkv"), "");
        Assert.Equal(1, (await target.ScanAsync(default, incremental: true)).Episodes);
        Assert.Equal(3, Assert.Single(SourcesStore.ListLibraryShows()).EpisodeCount);
    }

    [Fact]
    public async Task IncrementalNeverRegistersAnExistingSeasonAsANewShow()
    {
        var season = Directory.CreateDirectory(Path.Combine(_media, "A", "Season 01")).FullName;
        File.WriteAllText(Path.Combine(season, "S01E01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Automatic, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var original = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.Equal("A", original.Title);
        File.WriteAllText(Path.Combine(season, "tvshow.nfo"), "<tvshow><title>独立节目</title></tvshow>");
        var conflict = await target.ScanAsync(default, incremental: true);
        Assert.Contains("全量扫描", Assert.Single(conflict.Errors));
        Assert.Equal((0, 0, 0), (conflict.StoredShows, conflict.UpdatedShows, conflict.Episodes));
        Assert.Equal(original.Id, Assert.Single(SourcesStore.ListLibraryShows()).Id);
    }

    [Fact]
    public async Task IncrementalFillsNumericGapWithoutRenumberingExistingFiles()
    {
        File.WriteAllText(Path.Combine(_media, "tvshow.nfo"), "<tvshow><title>新番</title></tvshow>");
        File.WriteAllText(Path.Combine(_media, "01.mkv"), "");
        File.WriteAllText(Path.Combine(_media, "03.mkv"), "");
        File.WriteAllText(Path.Combine(_media, "01.nfo"), "<episodedetails><season>3</season></episodedetails>");
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Nfo, []);
        Assert.Empty((await target.ScanAsync(default)).Errors);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        var before = SourcesStore.GetLibraryShow(id)!.Seasons.Single();
        Assert.Equal(3, before.SeasonNumber);
        Assert.Equal(3, before.Episodes[1].EpisodeNumber);
        File.WriteAllText(Path.Combine(_media, "02.mkv"), "");
        var addition = await target.ScanAsync(default, incremental: true);
        Assert.Empty(addition.Errors);
        Assert.Equal(1, addition.Episodes);
        var after = SourcesStore.GetLibraryShow(id)!.Seasons.Single();
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("02.mkv", after.Episodes[1].VideoName);
        Assert.Equal(before.Episodes[1], after.Episodes[2]);
    }

    [Fact]
    public async Task IncrementalRefusesConflictingEpisodesAndStaleOrCancelledScans()
    {
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Anchor, []);
        File.WriteAllText(Path.Combine(_media, "S01E01.mkv"), "");
        await target.ScanAsync(default);
        var id = Assert.Single(SourcesStore.ListLibraryShows()).Id;
        File.WriteAllText(Path.Combine(_media, "S01E02.mkv"), "");
        var request = new LibraryScanRequest(target.SourceId, target.Kind, null, _media, target.Mode)
            { Increment = SourcesStore.ReadLibraryIncrement(target.RootId, default) };
        using var source = new LocalMediaSource(_media);
        var snapshot = await LocalLibraryScanner.ScanAsync(source, request);
        Assert.Single(snapshot.Shows);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            SourcesStore.PublishLocalLibrary(target, snapshot, new CancellationToken(true), true));
        Assert.Single(SourcesStore.GetLibraryShow(id)!.Seasons.Single().Episodes);
        Assert.Equal(1, (await target.ScanAsync(default, incremental: true)).Episodes);
        Assert.Throws<InvalidOperationException>(() => SourcesStore.PublishLocalLibrary(target, snapshot, default, true));
        File.WriteAllText(Path.Combine(_media, "S01E01.mp4"), "");
        var conflict = await target.ScanAsync(default, incremental: true);
        Assert.NotEmpty(conflict.Errors);
        Assert.Equal(0, conflict.UpdatedShows);
        Assert.Equal(2, SourcesStore.GetLibraryShow(id)!.Seasons.Single().Episodes.Count);
    }

    [Fact]
    public void InvalidOrNestedRootsDoNotLeaveExtraSources()
    {
        var child = Directory.CreateDirectory(Path.Combine(_media, "子目录")).FullName;
        foreach (var filename in new[] { "../a.png", @"..\a.png", "a.exe", "x.jpg:abc.png", "a,b.jpg" })
            Assert.Throws<ArgumentException>(() => LibraryScanTarget.AddLocal(child, "测试", LibraryScanMode.Anchor, [filename]));
        Assert.Empty(SourcesStore.ListSources());
        LibraryScanTarget.AddLocal(child, "子库", LibraryScanMode.Anchor, []);
        Assert.Throws<InvalidOperationException>(() => LibraryScanTarget.AddLocal(_media, "父库", LibraryScanMode.Automatic, []));
        Assert.Single(SourcesStore.ListSources());
        var web = SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record;
        foreach (var path in new[] { "relative", "//server", "/a/%2F", "/a/%2e%2e", "/a/%252e%252e", "/a?token=x" })
            Assert.Throws<ArgumentException>(() => LibraryScanTarget.Add(web, path, "错误", LibraryScanMode.Nfo, []));
        var target = LibraryScanTarget.Add(web, "/动画 A", "自选", LibraryScanMode.Anchor, ["folder.jpg"]);
        Assert.Equal("/%E5%8A%A8%E7%94%BB%20A/", target.RootPath);
        Assert.Throws<InvalidOperationException>(() =>
            LibraryScanTarget.Add(web, target.RootPath + "child/", "重复", LibraryScanMode.Nfo, []));
        var sibling = LibraryScanTarget.Add(web, "/other", "其他", LibraryScanMode.Nfo, []);
        Assert.True(target.Remove());
        Assert.True(sibling.IsCurrent());
    }

    [Fact]
    public void VersionEightMigratesOnlyExistingRootsAndLocalSourcesOnce()
    {
        var local = SourcesStore.AddLocalFolder(_media).Record;
        var remote = SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record;
        SourcesStore.AddWebDavSource("未加入", "https://example.invalid/other", "", "");
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_data, "library.db")};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                ALTER TABLE library_roots RENAME TO remote_library_roots;
                ALTER TABLE remote_library_roots DROP COLUMN anchors;
                ALTER TABLE remote_library_roots DROP COLUMN name;
                ALTER TABLE remote_library_roots DROP COLUMN scan_mode;
                INSERT INTO remote_library_roots(id, source_id, root_path) VALUES ('old', @source, '/shows/');
                PRAGMA user_version = 8;
                """;
            command.Parameters.AddWithValue("@source", remote.Id);
            command.ExecuteNonQuery();
        }
        Reopen();
        var targets = LibraryScanTarget.Load();
        Assert.Equal(2, targets.Count);
        Assert.All(targets, target => Assert.Equal(LibraryScanMode.Automatic, target.Mode));
        Assert.Equal("old", Assert.Single(targets, item => item.SourceId == remote.Id).RootId);
        Assert.True(Assert.Single(targets, item => item.SourceId == local.Id).Remove());
        Reopen();
        Assert.Equal("/shows/", Assert.Single(LibraryScanTarget.Load()).RootPath);
    }
}
