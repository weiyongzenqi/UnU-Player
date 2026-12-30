using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryScanScrapeBatchTests : IDisposable
{
    private readonly string _data = TestFiles.CreateDirectory("scan-privacy-data-");
    private readonly string _media = TestFiles.CreateDirectory("scan-privacy-media-");

    public LibraryScanScrapeBatchTests() => Reopen();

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

    private string AddShow(string name, bool nfo)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_media, name)).FullName;
        File.WriteAllBytes(Path.Combine(dir, "S01E01.mkv"), []);
        if (nfo) File.WriteAllText(Path.Combine(dir, "tvshow.nfo"), $"<tvshow><title>{name}</title></tvshow>");
        return dir;
    }

    private static LibraryScanScrapeBatch EnabledBatch() =>
        new(new LibrarySettings { ScrapeAnchorsAfterScan = true }, default);

    [Fact]
    public async Task MixedScanOnlyOffersCurrentAnchorsAndRequiresConsentAtStart()
    {
        AddShow("来源", true);
        AddShow("锚点", false);
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Automatic, []);
        var outcome = await target.ScanAsync(default);
        Assert.Equal(2, outcome.StoredShows);
        Reopen();
        var wall = SourcesStore.ListLibraryShows();
        var anchor = Assert.Single(wall, item => item.IsAnchorScan);
        var nfo = Assert.Single(wall, item => !item.IsAnchorScan);
        Assert.Equal("来源", nfo.Title);
        Assert.Equal("锚点", anchor.Title);
        Assert.Equal(anchor.Id, Assert.Single(outcome.AnchorShowIds));
        var settings = new LibrarySettings();
        using var lazy = new LibraryScanScrapeBatch(settings, default);
        settings.ScrapeAnchorsAfterScan = true;
        lazy.Include(target, outcome);
        Assert.False(lazy.HasCandidates);
        settings.RecognizeAnime = false;
        using var offline = new LibraryScanScrapeBatch(settings, default);
        offline.Include(target, outcome);
        Assert.False(offline.HasCandidates);
        using var batch = EnabledBatch();
        batch.Include(target, outcome);
        Assert.True(batch.Accepts(anchor));
        Assert.True(batch.Accepts(SourcesStore.GetLibraryShow(anchor.Id)!));
        Assert.False(batch.Accepts(nfo));
        Assert.False(batch.Accepts(SourcesStore.GetLibraryShow(nfo.Id)!));
        Assert.False(batch.Accepts(anchor with { MatchLocked = true }));
        batch.Revoke();
        Assert.True(batch.Token.IsCancellationRequested);
        Assert.False(batch.Accepts(anchor));
    }

    [Fact]
    public void ScrapeTriggerModesGatePostScanBatchAndPreserveLegacySwitch()
    {
        using var lazy = new LibraryScanScrapeBatch(new LibrarySettings(), default);
        using var legacy = new LibraryScanScrapeBatch(new LibrarySettings { ScrapeAnchorsAfterScan = true }, default);
        using var anchorOnly = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAnchorOnly }, default);
        using var scanAll = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        Assert.False(lazy.ScanAll);
        Assert.False(legacy.ScanAll);
        Assert.False(anchorOnly.ScanAll);
        Assert.True(scanAll.ScanAll);
        var settings = new LibrarySettings { ScrapeTriggerMode = " invalid ", ScrapeAnchorsAfterScan = true };
        settings.Normalize();
        Assert.Equal(LibraryScrapeTrigger.ScanAnchorOnly, settings.ScrapeTriggerMode);
        Assert.True(settings.ScrapeAnchorsAfterScan);
        settings.ScrapeTriggerMode = LibraryScrapeTrigger.Lazy;
        settings.ScrapeAnchorsAfterScan = true;
        settings.Normalize();
        Assert.Equal(LibraryScrapeTrigger.Lazy, settings.ScrapeTriggerMode);
        Assert.False(settings.ScrapeAnchorsAfterScan);
        settings.ScrapeConcurrency = 9;
        settings.Normalize();
        Assert.Equal(1, settings.ScrapeConcurrency);
    }

    [Fact]
    public async Task ScanAllCoversExistingAnchorsAfterIncrementalAndStillExcludesNfo()
    {
        AddShow("旧锚点", false);
        var target = LibraryScanTarget.AddLocal(_media, "全面补", LibraryScanMode.Automatic, []);
        Assert.Single((await target.ScanAsync(default)).AnchorShowIds);
        AddShow("新锚点", false);
        AddShow("元数据来源", true);
        using var batch = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        var incremental = await target.ScanAsync(default, incremental: true);
        Assert.Single(incremental.AnchorShowIds);
        batch.Include(target, incremental);
        Assert.True(batch.HasCandidates);
        var shows = SourcesStore.ListLibraryShows();
        Assert.Equal(3, shows.Count);
        var anchors = shows.Where(item => item.IsAnchorScan).ToList();
        Assert.Equal(2, anchors.Count);
        Assert.All(anchors, item => Assert.True(batch.Accepts(item)));
        var nfo = Assert.Single(shows, item => !item.IsAnchorScan);
        Assert.False(batch.Accepts(nfo));

        using var unchanged = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        var second = await target.ScanAsync(default, incremental: true);
        Assert.Equal(0, second.StoredShows);
        unchanged.Include(target, second);
        Assert.True(unchanged.HasCandidates);
        Assert.All(anchors, item => Assert.True(unchanged.Accepts(item)));

        using var anchorOnly = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAnchorOnly }, default);
        anchorOnly.Include(target, second);
        Assert.False(anchorOnly.HasCandidates);

        using var warningOnly = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        warningOnly.Include(target, new LocalLibraryScanOutcome(
            false, 0, 0, 0, 0, ["仅元数据警告，已保留原库"], 0) { CanBackfillAfterWarnings = true });
        Assert.True(warningOnly.HasCandidates);
        Assert.All(anchors, item => Assert.True(warningOnly.Accepts(item)));
        using var hardFailed = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        hardFailed.Include(target, new LocalLibraryScanOutcome(
            false, 0, 0, 0, 0, ["远程目录读取失败，已保留原库"], 0));
        Assert.False(hardFailed.HasCandidates);
        using var partialFailure = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        partialFailure.Include(target, new LocalLibraryScanOutcome(
            false, 1, 1, 0, 1, ["读取目录失败，已保留原库"], 0));
        Assert.False(partialFailure.HasCandidates);
        using var stopped = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        stopped.Include(target, new LocalLibraryScanOutcome(true, 0, 0, 0, 0, [], 0));
        Assert.False(stopped.HasCandidates);
    }

    [Fact]
    public async Task LocalMetadataWarningStillAllowsScanAllBackfill()
    {
        AddShow("旧锚点", false);
        var target = LibraryScanTarget.AddLocal(_media, "全面补", LibraryScanMode.Automatic, []);
        var first = await target.ScanAsync(default);
        var anchorId = Assert.Single(first.AnchorShowIds);
        var bad = Directory.CreateDirectory(Path.Combine(_media, "坏元数据")).FullName;
        File.WriteAllBytes(Path.Combine(bad, "S01E01.mkv"), []);
        File.WriteAllText(Path.Combine(bad, "tvshow.nfo"), "<tvshow><title></title></tvshow>");
        using var batch = new LibraryScanScrapeBatch(
            new LibrarySettings { ScrapeTriggerMode = LibraryScrapeTrigger.ScanAll }, default);
        var incremental = await target.ScanAsync(default, incremental: true);
        Assert.Equal(0, incremental.StoredShows);
        Assert.Contains("tvshow.nfo", string.Join("", incremental.Errors));
        Assert.True(incremental.CanBackfillAfterWarnings);
        batch.Include(target, incremental);
        Assert.True(batch.HasCandidates);
        Assert.True(batch.Accepts(SourcesStore.GetLibraryShow(anchorId)!));
    }

    [Fact]
    public async Task ScrapeSummaryProjectsActualShowPosterAndWhitespacePlot()
    {
        AddShow("投影测试", false);
        var target = LibraryScanTarget.AddLocal(_media, "投影", LibraryScanMode.Automatic, []);
        var outcome = await target.ScanAsync(default);
        var id = Assert.Single(outcome.AnchorShowIds);
        var initial = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.False(initial.HasPlot);
        Assert.False(initial.HasPoster);

        SourcesStore.UpdateImportedShowArtwork(id, null, "/cache/fanart.jpg");
        var fanart = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.Equal("/cache/fanart.jpg", fanart.PosterPath);
        Assert.False(fanart.HasPoster);
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(fanart, scanAll: true));

        SourcesStore.UpdateImportedShowArtwork(id, "/cache/poster.jpg", null);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_data, "library.db")};Pooling=False"))
        {
            db.Open();
            using var update = db.CreateCommand();
            update.CommandText = """
                UPDATE library_shows
                SET tmdb_id = 123, scraped_at = 1000, plot = char(9) || char(10) || char(13) || ' '
                WHERE id = @id;
                """;
            update.Parameters.AddWithValue("@id", id);
            update.ExecuteNonQuery();
        }
        var projected = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.True(projected.HasPoster);
        Assert.Equal(123L, projected.TmdbId);
        Assert.False(projected.HasPlot);
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(projected, scanAll: true));
        Assert.True(LibraryScrapePending.NeedsBangumiScrape(SourcesStore.GetLibraryShow(id)!, scanAll: true));

        using (var db = new SqliteConnection($"Data Source={Path.Combine(_data, "library.db")};Pooling=False"))
        {
            db.Open();
            using var update = db.CreateCommand();
            update.CommandText = "UPDATE library_shows SET plot = '正常简介' WHERE id = @id;";
            update.Parameters.AddWithValue("@id", id);
            update.ExecuteNonQuery();
        }
        var withPlot = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.True(withPlot.HasPlot);
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(withPlot, scanAll: true));
        Assert.False(LibraryScrapePending.NeedsBangumiScrape(SourcesStore.GetLibraryShow(id)!, scanAll: true));
    }

    [Fact]
    public async Task IncrementalScanDoesNotReplayOldAnchorsOrClassifyNfoByTitle()
    {
        AddShow("旧锚点", false);
        var target = LibraryScanTarget.AddLocal(_media, "混合", LibraryScanMode.Automatic, []);
        var original = await target.ScanAsync(default);
        Assert.Single(original.AnchorShowIds);
        AddShow("新锚点", false);
        AddShow("同名元数据", true);
        using var batch = EnabledBatch();
        batch.Include(target, await target.ScanAsync(default, incremental: true));
        var anchor = Assert.Single(SourcesStore.ListLibraryShows(), item => batch.Accepts(item));
        Assert.Equal("新锚点", anchor.Title);
        var nfo = target.Edit("仅来源", LibraryScanMode.Nfo, []);
        Assert.False(SourcesStore.GetLibraryShow(anchor.Id)!.IsAnchorScan);
        using var stale = EnabledBatch();
        stale.Include(nfo, original);
        Assert.False(stale.HasCandidates);
        using var incremental = EnabledBatch();
        incremental.Include(nfo, await nfo.ScanAsync(default, incremental: true));
        Assert.False(incremental.HasCandidates);
        Assert.DoesNotContain(SourcesStore.ListLibraryShows(), item => item.IsAnchorScan);
    }

    [Fact]
    public async Task ExistingLibraryWithoutProvenanceDoesNotGainNetworkPermission()
    {
        AddShow("已有", false);
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Anchor, []);
        Assert.Single((await target.ScanAsync(default)).AnchorShowIds);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_data, "library.db")};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE library_scan_anchors;";
            command.ExecuteNonQuery();
        }
        Reopen();
        var old = Assert.Single(SourcesStore.ListLibraryShows());
        Assert.False(old.IsAnchorScan);
        Assert.False(SourcesStore.GetLibraryShow(old.Id)!.IsAnchorScan);
        Assert.Empty((await target.ScanAsync(default, incremental: true)).AnchorShowIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullNfoRescanReplacesOldAutomaticMetadataAndKeepsManualLocks(bool manual)
    {
        var directory = AddShow("原名", false);
        var target = LibraryScanTarget.AddLocal(_media, "测试", LibraryScanMode.Automatic, []);
        var initial = await target.ScanAsync(default);
        var id = Assert.Single(initial.AnchorShowIds);
        var update = new LibraryScrapeUpdate(42, "在线", null, 2022, "旧简介", null, null,
            "old.jpg", "https://example.invalid/poster", [], [], manual);
        Assert.NotNull(SourcesStore.ApplyLibraryScrape(id, update));
        if (!manual)
            SourcesStore.ApplyLibraryTmdbEnrichmentChecked(id, 88, null, null, "cached.jpg", [new(1, "season.jpg")]);
        File.WriteAllText(Path.Combine(directory, "tvshow.nfo"),
            "<tvshow><title>本地标题</title><plot>新简介</plot><tmdbid>123</tmdbid></tvshow>");
        Assert.Empty((await target.ScanAsync(default)).AnchorShowIds);
        var show = SourcesStore.GetLibraryShow(id)!;
        Assert.False(show.IsAnchorScan);
        Assert.Equal(manual, show.MatchLocked);
        if (manual)
        {
            Assert.Equal("在线", show.Title);
            Assert.Equal(42, show.BangumiSubjectId);
            return;
        }
        Assert.Equal("本地标题", show.Title);
        Assert.Equal("新简介", show.Plot);
        Assert.Equal(123, show.TmdbId);
        Assert.Null(show.PosterUrl);
        Assert.Null(show.PosterPath);
        Assert.Null(show.FanartPath);
        Assert.Null(Assert.Single(show.Seasons).SeasonPosterPath);
        Assert.Null(show.BangumiSubjectId);
        Assert.Equal(0, show.ScrapedAtMs);
        Assert.Equal(0, SourcesStore.GetLibraryTmdbScrapeState(id)!.TmdbScrapedAtMs);
    }
}
