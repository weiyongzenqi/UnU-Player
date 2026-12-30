using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryShowMaintenanceTests
{
    [Fact]
    public void BlockedShowIsHiddenFromWallSkippedByScanAndRestorable()
    {
        var root = TestFiles.CreateDirectory("library-blocked-data-");
        var mediaRoot = TestFiles.CreateDirectory("library-blocked-media-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var showDir = Path.Combine(mediaRoot, "待屏蔽番剧");
            Directory.CreateDirectory(showDir);
            var (source, _) = SourcesStore.AddLocalFolder(mediaRoot);
            var scanned = MinimalShow(showDir, "待屏蔽番剧");
            var stored = SourcesStore.UpsertScannedShow(source.Id, "local", scanned);
            Assert.NotNull(stored);
            Assert.Single(SourcesStore.ListLibraryShows(source.Id));

            Assert.True(SourcesStore.BlockLibraryShow(stored!.Id));
            Assert.Empty(SourcesStore.ListLibraryShows(source.Id));
            Assert.Empty(SourcesStore.ListLibraryShowsPendingTmdbScrape(long.MaxValue, 0));
            Assert.NotNull(SourcesStore.GetLibraryShow(stored.Id));
            var blocked = Assert.Single(SourcesStore.ListBlockedLibraryShows(source.Id));
            Assert.Equal(showDir, blocked.ShowPath);
            Assert.Equal("待屏蔽番剧", blocked.Title);

            // 屏蔽期间即使同一路径再次写入扫描结果也不会入库或更新。
            Assert.Null(SourcesStore.UpsertScannedShow(source.Id, "local", scanned with
            {
                Title = "不应写入",
                ScannedAtMs = 1700000001000,
            }));
            Assert.Equal("待屏蔽番剧", SourcesStore.GetLibraryShow(stored.Id)!.Title);

            Assert.True(SourcesStore.UnblockLibraryShow(blocked.Id));
            Assert.Single(SourcesStore.ListLibraryShows(source.Id));
            Assert.Empty(SourcesStore.ListBlockedLibraryShows(source.Id));

            Assert.True(SourcesStore.DeleteLibraryShowAndBlock(stored.Id));
            Assert.Null(SourcesStore.GetLibraryShow(stored.Id));
            Assert.Single(SourcesStore.ListBlockedLibraryShows(source.Id));
            Assert.Null(SourcesStore.UpsertScannedShow(source.Id, "local", scanned));

            Assert.True(SourcesStore.RemoveSource(source.Id));
            Assert.Empty(SourcesStore.ListBlockedLibraryShows(null));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
            TestFiles.TryDeleteDirectory(mediaRoot);
        }
    }

    [Fact]
    public async Task SingleShowRefreshKeepsOnlineMetadataAndRestoreNfoClearsIt()
    {
        var dataRoot = TestFiles.CreateDirectory("library-refresh-data-");
        var mediaRoot = TestFiles.CreateDirectory("library-refresh-media-");
        var (options, previousRoot, previousPortable) = AppPathsState.Capture();
        try
        {
            AppPaths.RestoreState(new LaunchOptions(), dataRoot, false);
            SettingsStore.ResetForTests();
            SettingsStore.LoadFrom(dataRoot);
            SourcesStore.ResetForTests();
            SourcesStore.Configure(dataRoot);
            var showDir = Path.Combine(mediaRoot, "示例番剧");
            var seasonDir = Path.Combine(showDir, "Season 1");
            Directory.CreateDirectory(seasonDir);
            File.WriteAllText(Path.Combine(showDir, "tvshow.nfo"), "<tvshow><title>示例番剧</title></tvshow>");
            File.WriteAllBytes(Path.Combine(showDir, "poster.jpg"), [1]);
            File.WriteAllText(Path.Combine(seasonDir, "season.nfo"),
                "<season><seasonnumber>1</seasonnumber></season>");
            File.WriteAllText(Path.Combine(seasonDir, "示例 - 01.mkv"), "");
            var otherDir = Path.Combine(mediaRoot, "其他番剧");
            var otherSeason = Path.Combine(otherDir, "Season 1");
            Directory.CreateDirectory(otherSeason);
            File.WriteAllText(Path.Combine(otherDir, "tvshow.nfo"), "<tvshow><title>其他番剧</title></tvshow>");
            File.WriteAllText(Path.Combine(otherSeason, "season.nfo"),
                "<season><seasonnumber>1</seasonnumber></season>");
            File.WriteAllText(Path.Combine(otherSeason, "其他 - 01.mkv"), "");
            var (source, _) = SourcesStore.AddLocalFolder(mediaRoot);
            var target = LibraryScanTarget.Add(source, mediaRoot, "本地", LibraryScanMode.Nfo, []);
            var scan = await target.ScanAsync(default);
            Assert.Equal(2, scan.StoredShows);
            var show = SourcesStore.GetLibraryShow(
                SourcesStore.ListLibraryShows(source.Id).Single(item => item.Title == "示例番剧").Id)!;
            var applied = SourcesStore.ApplyLibraryScrapeChecked(show.Id, new LibraryScrapeUpdate(
                BangumiSubjectId: 777,
                Title: "在线标题",
                OriginalTitle: "Online Original",
                Year: 2024,
                Plot: "在线简介",
                Rating: 8.5,
                ReleaseDate: "2024-04-01",
                PosterPath: null,
                PosterUrl: "https://example.invalid/poster.jpg",
                Genres: ["科幻"],
                Studios: ["Studio"],
                ManualMatch: true));
            Assert.Equal(LibraryScrapeApplyStatus.Applied, applied.Status);
            File.WriteAllText(Path.Combine(seasonDir, "示例 - 02.mkv"), "");

            var refreshed = await LibraryShowMaintenanceService.RefreshAsync(show.Id, LibraryShowRefreshMode.Refresh);

            Assert.True(refreshed.Success, refreshed.Message);
            Assert.Equal(2, refreshed.Episodes);
            var afterRefresh = SourcesStore.GetLibraryShow(show.Id)!;
            Assert.Equal("在线标题", afterRefresh.Title);
            Assert.Equal(777, afterRefresh.BangumiSubjectId);
            Assert.True(afterRefresh.MatchLocked);
            Assert.True(afterRefresh.ScrapedAtMs > 0);
            Assert.Equal(2, afterRefresh.Seasons.Single().Episodes.Count);
            Assert.Equal(2, SourcesStore.ListLibraryShows(source.Id).Count);

            File.WriteAllText(Path.Combine(showDir, "tvshow.nfo"), "<tvshow><title>NFO标题</title></tvshow>");
            var restored = await LibraryShowMaintenanceService.RefreshAsync(show.Id, LibraryShowRefreshMode.RestoreNfo);

            Assert.True(restored.Success, restored.Message);
            var afterRestore = SourcesStore.GetLibraryShow(show.Id)!;
            Assert.Equal("NFO标题", afterRestore.Title);
            Assert.Null(afterRestore.BangumiSubjectId);
            Assert.Null(afterRestore.PosterUrl);
            Assert.Equal(0, afterRestore.ScrapedAtMs);
            Assert.False(afterRestore.MatchLocked);
            Assert.Equal(Path.Combine(showDir, "poster.jpg"), afterRestore.PosterPath);
            Assert.Equal(2, SourcesStore.ListLibraryShows(source.Id).Count);
        }
        finally
        {
            SourcesStore.ResetForTests();
            SettingsStore.ResetForTests();
            AppPathsState.Restore(options, previousRoot, previousPortable);
            TestFiles.TryDeleteDirectory(dataRoot);
            TestFiles.TryDeleteDirectory(mediaRoot);
        }
    }

    [Fact]
    public async Task ClearCacheRefreshClearsImagesResetsHiddenAndKeepsOnlineIdentity()
    {
        var dataRoot = TestFiles.CreateDirectory("library-clear-cache-data-");
        var mediaRoot = TestFiles.CreateDirectory("library-clear-cache-media-");
        var (options, previousRoot, previousPortable) = AppPathsState.Capture();
        try
        {
            AppPaths.RestoreState(new LaunchOptions(), dataRoot, false);
            SettingsStore.ResetForTests();
            SettingsStore.LoadFrom(dataRoot);
            SourcesStore.ResetForTests();
            SourcesStore.Configure(dataRoot);
            var showDir = Path.Combine(mediaRoot, "清缓存番剧");
            var seasonDir = Path.Combine(showDir, "Season 1");
            Directory.CreateDirectory(seasonDir);
            File.WriteAllText(Path.Combine(showDir, "tvshow.nfo"), "<tvshow><title>清缓存番剧</title></tvshow>");
            File.WriteAllText(Path.Combine(seasonDir, "season.nfo"),
                "<season><seasonnumber>1</seasonnumber></season>");
            File.WriteAllText(Path.Combine(seasonDir, "示例 - 01.mkv"), "");
            var (source, _) = SourcesStore.AddLocalFolder(mediaRoot);
            var target = LibraryScanTarget.Add(source, mediaRoot, "本地", LibraryScanMode.Nfo, []);
            Assert.Equal(1, (await target.ScanAsync(default)).StoredShows);
            var show = SourcesStore.GetLibraryShow(SourcesStore.ListLibraryShows(source.Id).Single().Id)!;
            var cacheDir = AppPaths.LibraryPosterCacheDir;
            Directory.CreateDirectory(cacheDir);
            var cachedPoster = Path.Combine(cacheDir, "bangumi-777.jpg");
            File.WriteAllBytes(cachedPoster, [1, 2, 3]);
            var applied = SourcesStore.ApplyLibraryScrapeChecked(show.Id, new LibraryScrapeUpdate(
                BangumiSubjectId: 777,
                Title: "在线标题",
                OriginalTitle: null,
                Year: 2024,
                Plot: "在线简介",
                Rating: 8.5,
                ReleaseDate: null,
                PosterPath: cachedPoster,
                PosterUrl: "https://example.invalid/poster.jpg",
                Genres: [],
                Studios: [],
                ManualMatch: true));
            Assert.Equal(LibraryScrapeApplyStatus.Applied, applied.Status);
            var key = new LibraryEntryKey(show.Id, show.LibraryId, show.ShowPath);
            Assert.True(SourcesStore.SetLibraryPreference([key], LibraryPreference.Hidden, true));
            Assert.True(SourcesStore.ListLibraryShows(source.Id).Single().IsHidden);

            var result = await LibraryShowMaintenanceService.RefreshAsync(show.Id, LibraryShowRefreshMode.ClearCache);

            Assert.True(result.Success, result.Message);
            Assert.True(result.RemovedCacheFiles >= 1);
            Assert.False(File.Exists(cachedPoster));
            var after = SourcesStore.GetLibraryShow(show.Id)!;
            Assert.Equal("在线标题", after.Title);
            Assert.Equal(777, after.BangumiSubjectId);
            Assert.True(after.MatchLocked);
            Assert.Null(after.PosterPath);
            Assert.False(SourcesStore.ListLibraryShows(source.Id).Single().IsHidden);
            Assert.Single(after.Seasons.Single().Episodes);
        }
        finally
        {
            SourcesStore.ResetForTests();
            SettingsStore.ResetForTests();
            AppPathsState.Restore(options, previousRoot, previousPortable);
            TestFiles.TryDeleteDirectory(dataRoot);
            TestFiles.TryDeleteDirectory(mediaRoot);
        }
    }

    private static ScannedShow MinimalShow(string showPath, string title) => new(
        ShowPath: showPath,
        FolderName: title,
        Title: title,
        OriginalTitle: null,
        Year: 2024,
        Plot: null,
        Rating: null,
        ReleaseDate: null,
        TmdbId: null,
        PosterPath: null,
        FanartPath: null,
        ClearlogoPath: null,
        Genres: [],
        Studios: [],
        Seasons:
        [
            new ScannedSeason(
                1,
                "第一季",
                2024,
                null,
                Path.Combine(showPath, "S1"),
                null,
                null,
                [new ScannedEpisode(1, 1, Path.Combine(showPath, "S1", "01.mkv"), "01.mkv",
                    null, null, 1, null, null, null, null, null, null)]),
        ],
        Complete: true,
        ScannedAtMs: 1700000000000);
}
