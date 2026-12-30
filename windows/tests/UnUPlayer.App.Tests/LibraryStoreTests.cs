using Microsoft.Data.Sqlite;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryStoreTests
{
    [Fact]
    public async Task WallPicksHighestSeasonWithArtworkAndFallsBackWithoutChangingDetails()
    {
        var root = TestFiles.CreateDirectory("wall-season-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var folder = Directory.CreateDirectory(Path.Combine(root, "show")).FullName;
            var main = Path.Combine(folder, "poster.jpg");
            var backdrop = Path.Combine(folder, "fanart.jpg");
            var first = Path.Combine(folder, "season01-poster.jpg");
            var third = Path.Combine(folder, "season03-poster.jpg");
            foreach (var path in new[] { main, backdrop, first, third }) File.WriteAllBytes(path, [1]);
            var scanned = BuildShow("分季", folder, true, [4, 3, 1]);
            var stored = SourcesStore.UpsertScannedShow("library", "local", scanned with
            {
                PosterPath = main, FanartPath = backdrop,
                Seasons = scanned.Seasons.Select(s => s with
                {
                    SeasonPosterPath = s.SeasonNumber switch { 1 => first, 3 => third, _ => null },
                }).ToArray(),
            });
            Assert.NotNull(stored);
            var summary = Assert.Single(SourcesStore.ListLibraryShows("library", preferSeason: true)) with { LocalRoot = root };
            Assert.Equal(3, summary.PosterSeasonNumber);
            Assert.Equal(third, summary.PosterPath);
            Assert.Equal(main, summary.DefaultPosterPath);
            Assert.Equal(main, SourcesStore.GetLibraryShow(stored.Id)!.PosterPath);
            var disabled = Assert.Single(SourcesStore.ListLibraryShows(null, preferSeason: false));
            Assert.Null(disabled.PosterSeasonNumber);
            Assert.Equal(main, disabled.PosterPath);
            Task<string?> Find(LibraryShowSummary item) =>
                LibraryWallPosters.FindAsync(item, Path.Combine(root, "cache"), null, default);
            Assert.Equal(third, await Find(summary));
            Assert.Equal(main, await Find(summary with { PosterPath = first }));
            File.Delete(third);
            Assert.Equal(main, await Find(summary));
            File.Delete(main);
            Assert.Equal(backdrop, await Find(summary));
            Assert.Null(await Find(summary with { FanartPath = first }));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void UpsertsShowsSeasonsEpisodesAndQueriesSummariesAndDetails()
    {
        var root = TestFiles.CreateDirectory("library-store-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var scanned = BuildShow("示例番剧", "/root/show", complete: true);
            var stored = SourcesStore.UpsertScannedShow("lib-1", "local", scanned);
            Assert.NotNull(stored);
            Assert.Equal("示例番剧", stored!.Title);
            Assert.Equal(12345, stored.TmdbId);
            Assert.Equal(["科幻", "冒险"], stored.Genres);
            var season = Assert.Single(stored.Seasons);
            Assert.Equal(1, season.SeasonNumber);
            Assert.Equal(new BangumiIni(400602, 2), season.Bangumi);
            Assert.Equal(2, season.Episodes.Count);
            Assert.Equal(1, season.Episodes[0].EpisodeNumber);
            Assert.Equal("第一话", season.Episodes[0].Title);
            Assert.Equal("local:/root/show/S1/01.mkv", season.Episodes[0].MediaKey);

            var summaries = SourcesStore.ListLibraryShows("lib-1");
            var summary = Assert.Single(summaries);
            Assert.Equal("示例番剧", summary.Title);
            Assert.Equal(1, summary.SeasonCount);
            Assert.Equal(2, summary.EpisodeCount);
            Assert.Equal("poster.jpg", summary.DefaultPosterPath);
            Assert.Equal(["科幻", "冒险"], summary.Genres);

            var loaded = SourcesStore.GetLibraryShow(stored.Id);
            Assert.NotNull(loaded);
            Assert.Equal("season01-poster.jpg", loaded!.Seasons.Single().SeasonPosterPath);
            Assert.Equal(2, loaded.Seasons.Single().Episodes.Count);
            Assert.Equal(12.5, loaded.Rating);
            Assert.Equal("2024-04-01", loaded.ReleaseDate);
            Assert.Empty(SourcesStore.ListLibraryShows("other-lib"));
            Assert.Null(SourcesStore.GetLibraryShow("missing"));
            var seasonLink = Assert.Single(SourcesStore.ListLibrarySeasonBangumiLinks());
            Assert.Equal(stored.Id, seasonLink.ShowId);
            Assert.Equal(400602, seasonLink.SubjectId);
            Assert.Equal(1, seasonLink.SeasonNumber);
            Assert.Equal(2, seasonLink.BangumiOffset);
            var scheduleMatch = ScheduleLibraryService.LoadIndexSafe().Resolve(new ScheduleEntry(
                400602, "示例番剧", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None));
            Assert.NotNull(scheduleMatch);
            Assert.Equal(stored.Id, scheduleMatch!.ShowId);
            Assert.Equal(ScheduleLibraryMatchSource.SeasonBangumi, scheduleMatch.Source);

            using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "library.db")};Pooling=False"))
            {
                connection.Open();
                using var version = connection.CreateCommand();
                version.CommandText = "PRAGMA user_version;";
                Assert.Equal(12L, Convert.ToInt64(version.ExecuteScalar()));
                using var count = connection.CreateCommand();
                count.CommandText = "SELECT (SELECT COUNT(*) FROM library_seasons), (SELECT COUNT(*) FROM library_episodes);";
                using var reader = count.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal(2, reader.GetInt32(1));
            }
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void IncompleteRescanMergesSuccessfulSeasonsAndKeepsOldFailedSeason()
    {
        var root = TestFiles.CreateDirectory("library-store-partial-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var initial = BuildShow("示例番剧", "/root/show", complete: true, seasonNumbers: [1, 2]);
            var stored = SourcesStore.UpsertScannedShow("lib-1", "local", initial);
            Assert.NotNull(stored);

            var partial = BuildShow("示例番剧", "/root/show", complete: false, seasonNumbers: [1], season1EpisodeTitle: "更新后的第一话");
            var merged = SourcesStore.UpsertScannedShow("lib-1", "local", partial);
            Assert.NotNull(merged);
            Assert.Equal([1, 2], merged!.Seasons.Select(season => season.SeasonNumber));
            Assert.Equal("更新后的第一话", merged.Seasons[0].Episodes[0].Title);
            Assert.Equal("第二季标题", merged.Seasons[1].Title);

            // 全新番剧扫描不完整时不入库，等待下次重试。
            var newPartial = BuildShow("新番剧", "/root/new", complete: false, seasonNumbers: [1]) with
            {
                ShowPath = "/root/new",
            };
            Assert.Null(SourcesStore.UpsertScannedShow("lib-1", "local", newPartial));
            Assert.DoesNotContain(SourcesStore.ListLibraryShows("lib-1"), item => item.Title == "新番剧");
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void RemovesStaleShowsAndClearsLibrary()
    {
        var root = TestFiles.CreateDirectory("library-store-remove-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            SourcesStore.UpsertScannedShow("lib-1", "local", BuildShow("保留番", "/root/keep", true));
            SourcesStore.UpsertScannedShow("lib-1", "local", BuildShow("移除番", "/root/gone", true));
            SourcesStore.UpsertScannedShow("lib-2", "local", BuildShow("别的库", "/root/other", true));
            SourcesStore.UpsertShowOverride("show:lib-1:/root/keep", """{"danmakuOpacity":0.5}""", 1);
            SourcesStore.UpsertShowOverride("show:lib-1:/root/gone", """{"danmakuOpacity":0.5}""", 1);
            SourcesStore.UpsertShowOverride("tmdb:12345", """{"danmakuFontSize":30}""", 1);

            Assert.Equal(1, SourcesStore.RemoveLibraryShowsNotIn("lib-1", ["/root/keep"]));
            Assert.Equal(["保留番"], SourcesStore.ListLibraryShows("lib-1").Select(item => item.Title));
            Assert.Single(SourcesStore.ListLibraryShows("lib-2"));
            Assert.Null(SourcesStore.GetShowOverride("show:lib-1:/root/gone"));
            Assert.NotNull(SourcesStore.GetShowOverride("show:lib-1:/root/keep"));
            Assert.NotNull(SourcesStore.GetShowOverride("tmdb:12345"));

            Assert.Equal(1, SourcesStore.ClearLibrary("lib-1"));
            Assert.Empty(SourcesStore.ListLibraryShows("lib-1"));
            Assert.Single(SourcesStore.ListLibraryShows("lib-2"));
            Assert.Null(SourcesStore.GetShowOverride("show:lib-1:/root/keep"));
            // lib-2 仍引用同一 TMDB，跨库共享覆盖不得被清理。
            Assert.NotNull(SourcesStore.GetShowOverride("tmdb:12345"));
            Assert.Equal(0, SourcesStore.ClearLibrary("lib-1"));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScannedShow("", "local", BuildShow("坏", "/x", true)));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertScannedShow("lib-1", "local",
                BuildShow("坏", "/x", true) with { ShowPath = "/bad\u0001path" }));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void AppliesScrapeMetadataLocksManualMatchAndRescanPreservesScrapedFields()
    {
        var root = TestFiles.CreateDirectory("library-store-scrape-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var stored = SourcesStore.UpsertScannedShow("lib-1", "local", BuildShow("示例番剧", "/root/show", true));
            Assert.NotNull(stored);
            Assert.Null(stored!.BangumiSubjectId);
            Assert.Equal("local", stored.PosterSource);
            Assert.Equal(0, stored.ScrapedAtMs);
            Assert.False(stored.MatchLocked);

            var autoUpdate = new LibraryScrapeUpdate(
                BangumiSubjectId: 400602,
                Title: "示例番剧 在线",
                OriginalTitle: "Sample Anime",
                Year: 2024,
                Plot: "在线简介",
                Rating: 8.2,
                ReleaseDate: "2024-04-02",
                PosterPath: "/cache/library/posters/bangumi-400602.jpg",
                PosterUrl: "https://lain.bgm.tv/pic/cover/l/a.jpg",
                Genres: ["科幻"],
                Studios: ["Studio B"],
                ManualMatch: false);
            var applied = SourcesStore.ApplyLibraryScrape(stored.Id, autoUpdate);
            Assert.NotNull(applied);
            Assert.Equal(stored.Id, applied!.Id);
            Assert.Equal("示例番剧 在线", applied.Title);
            Assert.Equal("Sample Anime", applied.OriginalTitle);
            Assert.Equal("在线简介", applied.Plot);
            Assert.Equal(8.2, applied.Rating);
            Assert.Equal("2024-04-02", applied.ReleaseDate);
            Assert.Equal("/cache/library/posters/bangumi-400602.jpg", applied.PosterPath);
            Assert.Equal("bangumi", applied.PosterSource);
            Assert.Equal("https://lain.bgm.tv/pic/cover/l/a.jpg", applied.PosterUrl);
            Assert.Equal(400602, applied.BangumiSubjectId);
            Assert.True(applied.ScrapedAtMs > 0);
            Assert.False(applied.MatchLocked);
            Assert.Equal(["科幻"], applied.Genres);
            Assert.Equal(["Studio B"], applied.Studios);
            var summary = Assert.Single(SourcesStore.ListLibraryShows("lib-1"));
            Assert.Equal(400602, summary.BangumiSubjectId);
            Assert.Equal(applied.ScrapedAtMs, summary.ScrapedAtMs);
            Assert.False(summary.MatchLocked);

            var manual = SourcesStore.ApplyLibraryScrape(stored.Id, autoUpdate with
            {
                BangumiSubjectId = 123,
                Title = "手动标题",
                PosterPath = null,
                PosterUrl = null,
                ManualMatch = true,
            });
            Assert.NotNull(manual);
            Assert.Equal("手动标题", manual!.Title);
            Assert.True(manual.MatchLocked);
            Assert.Equal(123, manual.BangumiSubjectId);
            // 未下载新海报时保留旧海报路径与来源。
            Assert.Equal("/cache/library/posters/bangumi-400602.jpg", manual.PosterPath);
            Assert.Equal("bangumi", manual.PosterSource);

            var blockedAuto = SourcesStore.ApplyLibraryScrapeChecked(stored.Id, autoUpdate with
            {
                BangumiSubjectId = 999,
                Title = "不应覆盖",
                ManualMatch = false,
            });
            Assert.Equal(LibraryScrapeApplyStatus.Locked, blockedAuto.Status);
            Assert.Null(blockedAuto.Show);
            Assert.Null(SourcesStore.ApplyLibraryScrape(stored.Id, autoUpdate with
            {
                BangumiSubjectId = 999,
                Title = "不应覆盖",
                ManualMatch = false,
            }));
            Assert.Equal("手动标题", SourcesStore.GetLibraryShow(stored.Id)!.Title);

            var rescanned = SourcesStore.UpsertScannedShow("lib-1", "local",
                BuildShow("本地新标题", "/root/show", true, season1EpisodeTitle: "重扫第一话"));
            Assert.NotNull(rescanned);
            Assert.Equal(stored.Id, rescanned!.Id);
            Assert.Equal("手动标题", rescanned.Title);
            Assert.Equal("Sample Anime", rescanned.OriginalTitle);
            Assert.Equal("在线简介", rescanned.Plot);
            Assert.Equal(8.2, rescanned.Rating);
            Assert.Equal("/cache/library/posters/bangumi-400602.jpg", rescanned.PosterPath);
            Assert.Equal("bangumi", rescanned.PosterSource);
            Assert.Equal(123, rescanned.BangumiSubjectId);
            Assert.True(rescanned.MatchLocked);
            Assert.Equal(manual.ScrapedAtMs, rescanned.ScrapedAtMs);
            // 剧集内容仍来自重扫。
            Assert.Equal("重扫第一话", rescanned.Seasons.Single().Episodes[0].Title);

            Assert.Null(SourcesStore.ApplyLibraryScrape("missing", autoUpdate));
            Assert.Throws<ArgumentException>(() => SourcesStore.ApplyLibraryScrape(stored.Id, autoUpdate with
            {
                BangumiSubjectId = 0,
            }));
            Assert.Throws<ArgumentException>(() => SourcesStore.ApplyLibraryScrape(stored.Id, autoUpdate with
            {
                Title = " ",
            }));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ListsSeasonBangumiLinksFiltersInvalidIdsAndOrdersBySeasonNumber()
    {
        var root = TestFiles.CreateDirectory("library-links-order-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var baseShow = BuildShow("排序番", "/root/order", complete: true, seasonNumbers: [4, 2, 5, 3, 1]);
            var seasons = baseShow.Seasons
                .Select(season => season with
                {
                    Bangumi = season.SeasonNumber switch
                    {
                        1 => new BangumiIni(900, 2),
                        2 => new BangumiIni(800, -1),
                        3 => new BangumiIni(-7, 0),
                        4 => new BangumiIni(0, 0),
                        _ => null,
                    },
                })
                .ToList();
            var stored = SourcesStore.UpsertScannedShow("lib-1", "local", baseShow with { Seasons = seasons });
            Assert.NotNull(stored);

            var links = SourcesStore.ListLibrarySeasonBangumiLinks();
            Assert.Equal(2, links.Count);
            Assert.Equal([1, 2], links.Select(link => link.SeasonNumber));
            Assert.Equal([900L, 800L], links.Select(link => link.SubjectId));
            Assert.Equal([2L, -1L], links.Select(link => link.BangumiOffset));
            Assert.All(links, link => Assert.Equal(stored!.Id, link.ShowId));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ListsSeasonBangumiLinksOrdersByShowIdAcrossShows()
    {
        var root = TestFiles.CreateDirectory("library-links-cross-order-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            // 先初始化 schema，再用固定 show id 直接写入，避免随机 GUID 让跨 show 排序断言失真。
            Assert.Empty(SourcesStore.ListLibraryShows());
            using (var connection = new SqliteConnection(
                $"Data Source={Path.Combine(root, "library.db")};Pooling=False"))
            {
                connection.Open();
                foreach (var showId in new[] { "show-z", "show-a", "show-m" })
                {
                    using var insertShow = connection.CreateCommand();
                    insertShow.CommandText = """
                        INSERT INTO library_shows
                            (id, library_id, source_kind, folder_name, show_path, title, scanned_at, created_at, updated_at)
                        VALUES (@id, 'lib-1', 'local', @id, @path, @id, 1, 1, 1);
                        """;
                    insertShow.Parameters.AddWithValue("@id", showId);
                    insertShow.Parameters.AddWithValue("@path", "/root/" + showId);
                    insertShow.ExecuteNonQuery();
                }
                var seasonRows = new[]
                {
                    ("z-2", "show-z", 2, 702L),
                    ("z-1", "show-z", 1, 701L),
                    ("m-2", "show-m", 2, 602L),
                    ("m-1", "show-m", 1, 601L),
                    ("a-2", "show-a", 2, 502L),
                    ("a-1", "show-a", 1, 501L),
                };
                foreach (var (id, showId, seasonNumber, subjectId) in seasonRows)
                {
                    using var insertSeason = connection.CreateCommand();
                    insertSeason.CommandText = """
                        INSERT INTO library_seasons
                            (id, show_id, season_number, season_path, bangumi_id, bangumi_offset)
                        VALUES (@id, @show, @number, @path, @bangumi, 0);
                        """;
                    insertSeason.Parameters.AddWithValue("@id", id);
                    insertSeason.Parameters.AddWithValue("@show", showId);
                    insertSeason.Parameters.AddWithValue("@number", seasonNumber);
                    insertSeason.Parameters.AddWithValue("@path", $"/root/{showId}/S{seasonNumber}");
                    insertSeason.Parameters.AddWithValue("@bangumi", subjectId);
                    insertSeason.ExecuteNonQuery();
                }
            }

            var links = SourcesStore.ListLibrarySeasonBangumiLinks();
            Assert.Equal(
                ["show-a", "show-a", "show-m", "show-m", "show-z", "show-z"],
                links.Select(link => link.ShowId));
            Assert.Equal([1, 2, 1, 2, 1, 2], links.Select(link => link.SeasonNumber));
            Assert.Equal(
                [501L, 502L, 601L, 602L, 701L, 702L],
                links.Select(link => link.SubjectId));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void TryLoadIndexReportsFailureAndReturnsEmptyWhenStoreUnavailable()
    {
        var root = TestFiles.CreateDirectory("schedule-library-fail-");
        try
        {
            SourcesStore.ResetForTests();
            Directory.CreateDirectory(Path.Combine(root, "library.db"));
            SourcesStore.Configure(root);

            Assert.False(ScheduleLibraryService.TryLoadIndex(out var index));
            Assert.Same(ScheduleLibraryIndex.Empty, index);
            Assert.Null(index.Resolve(new ScheduleEntry(
                400602, "示例番剧", null, 1, null, null, null, null, null, null, null, ScheduleStatus.None)));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static ScannedShow BuildShow(
        string title,
        string showPath,
        bool complete,
        int[]? seasonNumbers = null,
        string? season1EpisodeTitle = null)
    {
        seasonNumbers ??= [1];
        var seasons = new List<ScannedSeason>();
        foreach (var number in seasonNumbers)
        {
            var episodeTitle = number == 1 && season1EpisodeTitle is not null ? season1EpisodeTitle : "第一话";
            seasons.Add(new ScannedSeason(
                number,
                number == 2 ? "第二季标题" : "第一季",
                2024,
                "2024-04-01",
                $"{showPath}/S{number}",
                number == 1 ? "season01-poster.jpg" : null,
                number == 1 ? new BangumiIni(400602, 2) : null,
                [
                    new ScannedEpisode(
                        number,
                        number == 1 ? 1 : 2,
                        $"{showPath}/S{number}/01.mkv",
                        "01.mkv",
                        $"local:{showPath}/S{number}/01.mkv",
                        number == 1 ? "01-thumb.jpg" : null,
                        123,
                        episodeTitle,
                        "剧情",
                        7.5,
                        2024,
                        "2024-04-01",
                        24),
                    new ScannedEpisode(
                        number,
                        number == 1 ? 2 : 3,
                        $"{showPath}/S{number}/02.mkv",
                        "02.mkv",
                        $"local:{showPath}/S{number}/02.mkv",
                        null,
                        456,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null),
                ]));
        }
        return new ScannedShow(
            ShowPath: showPath,
            FolderName: title,
            Title: title,
            OriginalTitle: "Original",
            Year: 2024,
            Plot: "简介",
            Rating: 12.5,
            ReleaseDate: "2024-04-01",
            TmdbId: 12345,
            PosterPath: "poster.jpg",
            FanartPath: null,
            ClearlogoPath: null,
            Genres: ["科幻", "冒险"],
            Studios: ["Studio A"],
            Seasons: seasons,
            Complete: complete,
            ScannedAtMs: 1700000000000);
    }
}
