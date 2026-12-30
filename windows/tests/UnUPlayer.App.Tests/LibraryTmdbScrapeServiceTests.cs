using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryTmdbScrapeServiceTests
{
    [Fact]
    public async Task AutoEnrichUsesExistingTmdbIdDownloadsArtworkAndPreservesMetadataOnRescan()
    {
        var root = TestFiles.CreateDirectory("tmdb-enrich-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "本地标题", "Local Original", tmdbId: 123);
            var cacheDir = Path.Combine(root, "cache");
            var handler = new StubHandler(_ => PosterResponse([0xFF, 0xD8, 0xFF, 0xD9]));
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var api = new FakeTmdbApi
            {
                DetailsHandler = id => id == 123
                    ? new TmdbTvDetails(123, "TMDB 标题", "TMDB Original", "TMDB 简介", 8.8, "2024-04-01",
                        "/p.jpg", "/bd.jpg", ["动画"])
                    : null,
                ImagesHandler = _ => new TmdbTvImagePaths("/bd2.jpg", "/p2.jpg"),
                SeasonHandler = (_, _) => new TmdbSeasonImages(new Dictionary<int, string>(), "/s1.jpg", []),
            };

            Assert.Contains(
                show.Id,
                SourcesStore.ListLibraryShowsPendingTmdbScrape(
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    LibraryTmdbScrapeService.AutoMatchFailureRetryMs));
            var outcome = await LibraryTmdbScrapeService.EnrichShowAsync(show, api, cache);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.Equal(123, outcome.TmdbId);
            Assert.False(outcome.PosterDownloaded);
            Assert.Equal(0, api.SearchCalls);
            Assert.Equal(1, api.DetailsCalls);
            Assert.Contains(handler.Requests, url => url.EndsWith("/w1280/bd2.jpg", StringComparison.Ordinal));
            Assert.Contains(handler.Requests, url => url.EndsWith("/w500/s1.jpg", StringComparison.Ordinal));
            Assert.DoesNotContain(handler.Requests, url => url.Contains("/w500/p2.jpg", StringComparison.Ordinal));

            var saved = SourcesStore.GetLibraryShow(show.Id);
            Assert.NotNull(saved);
            Assert.Equal("本地标题", saved!.Title);
            Assert.Equal("本地简介", saved.Plot);
            Assert.Equal("poster.jpg", saved.PosterPath);
            Assert.Equal("local", saved.PosterSource);
            Assert.Equal(123, saved.TmdbId);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-123-backdrop.jpg"), saved.FanartPath);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-123-s1.jpg"), saved.Seasons.Single().SeasonPosterPath);
            var state = SourcesStore.GetLibraryTmdbScrapeState(show.Id);
            Assert.NotNull(state);
            Assert.True(state!.TmdbScrapedAtMs > 0);
            Assert.False(state.Locked);
            Assert.Empty(SourcesStore.ListLibraryShowsPendingTmdbScrape(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                LibraryTmdbScrapeService.AutoMatchFailureRetryMs));

            var rescan = new ScannedShow(
                ShowPath: Path.Combine(root, "show"),
                FolderName: "本地标题",
                Title: "本地标题",
                OriginalTitle: "Local Original",
                Year: 2024,
                Plot: "本地简介",
                Rating: null,
                ReleaseDate: "2024-04-01",
                TmdbId: null,
                PosterPath: null,
                FanartPath: null,
                ClearlogoPath: null,
                Genres: ["本地标签"],
                Studios: [],
                Seasons:
                [
                    new ScannedSeason(
                        SeasonNumber: 1,
                        Title: "第一季",
                        Year: 2024,
                        ReleaseDate: "2024-04-01",
                        SeasonPath: Path.Combine(root, "show", "S1"),
                        SeasonPosterPath: null,
                        Bangumi: null,
                        Episodes:
                        [
                            new ScannedEpisode(1, 1, Path.Combine(root, "show", "S1", "01.mkv"), "01.mkv",
                                "local:/show/S1/01.mkv", null, 10, "第一话", null, null, null, null, null),
                        ]),
                ],
                Complete: true,
                ScannedAtMs: 1700000001000);
            var rescanned = SourcesStore.UpsertScannedShow("lib-1", "local", rescan);
            Assert.NotNull(rescanned);
            Assert.Equal("本地标题", rescanned!.Title);
            Assert.Equal("poster.jpg", rescanned.PosterPath);
            Assert.Equal(123, rescanned.TmdbId);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-123-backdrop.jpg"), rescanned.FanartPath);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-123-s1.jpg"), rescanned.Seasons.Single().SeasonPosterPath);

            var localPosterRescan = rescan with
            {
                Seasons =
                [
                    rescan.Seasons[0] with { SeasonPosterPath = "local-season.jpg" },
                ],
            };
            var rescannedLocal = SourcesStore.UpsertScannedShow("lib-1", "local", localPosterRescan);
            Assert.NotNull(rescannedLocal);
            Assert.Equal("local-season.jpg", rescannedLocal!.Seasons.Single().SeasonPosterPath);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task RescanAndAutoEnrichmentRespectLocalFanartAndAllowRefreshAfterItsRemoval()
    {
        var root = TestFiles.CreateDirectory("tmdb-fanart-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var local = Path.Combine(root, "show", "FanArt.JPG");
            var cacheDir = Path.Combine(root, "cache");
            var online = Path.Combine(cacheDir, "tmdb-123-backdrop.jpg");
            Action? onDownload = null;
            var handler = new StubHandler(_ =>
            {
                onDownload?.Invoke();
                return PosterResponse([1]);
            });
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var api = new FakeTmdbApi
            {
                DetailsHandler = id => new TmdbTvDetails(id, "线上标题", null, null, null, null,
                    "/poster.jpg", "/backdrop.jpg", []),
            };

            var show = SeedShow(root, "本地标题", null, tmdbId: 123, fanartPath: local);
            Assert.Equal(local, show.FanartPath);
            var outcome = await LibraryTmdbScrapeService.EnrichShowAsync(show, api, cache);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.Empty(handler.Requests);
            Assert.Equal(0, api.ImageCalls);
            Assert.Equal(local, SourcesStore.GetLibraryShow(show.Id)!.FanartPath);

            // 不完整扫描不能据此删除图片，完整扫描则解除旧路径对自动补全的阻挡。
            var partial = SeedShow(root, "改名", null, complete: false);
            Assert.Equal(local, partial.FanartPath);
            var removed = SeedShow(root, "改名", null);
            Assert.Null(removed.FanartPath);
            Assert.Equal(123, removed.TmdbId);
            Assert.Equal("本地标题", removed.Title);
            await LibraryTmdbScrapeService.EnrichShowAsync(removed, api, cache);
            Assert.EndsWith("/w1280/backdrop.jpg", Assert.Single(handler.Requests), StringComparison.Ordinal);
            var restored = SeedShow(root, "改名", null);
            Assert.Equal(online, restored.FanartPath);

            // 旧快照完成下载前，本地重扫已发现新图，事务内必须再次检查。
            LibraryShowRecord? rescanned = null;
            onDownload = () => rescanned = SeedShow(root, "改名", null, fanartPath: local);
            var refreshed = await LibraryTmdbScrapeService.EnrichShowAsync(restored, api, cache);
            onDownload = null;
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, refreshed.Kind);
            Assert.NotNull(rescanned);
            Assert.Equal(local, rescanned.FanartPath);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal(local, SourcesStore.GetLibraryShow(show.Id)!.FanartPath);

            var manual = await LibraryTmdbScrapeService.MatchShowAsync(rescanned, api, cache, 123);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, manual.Kind);
            Assert.Equal(online, SourcesStore.GetLibraryShow(show.Id)!.FanartPath);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AutoEnrichSearchesByTitleDownloadsPosterFallbackAndMarksNoMatch()
    {
        var root = TestFiles.CreateDirectory("tmdb-enrich-search-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "示例番剧 第二季", "Sample Anime", posterPath: null);
            var cacheDir = Path.Combine(root, "cache");
            var handler = new StubHandler(_ => PosterResponse([1]));
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var api = new FakeTmdbApi
            {
                SearchHandler = (keyword, _) => keyword == "Sample Anime"
                    ? [new TmdbTvCandidate(200, "示例番剧", "Sample Anime", "2024-04-01", null)]
                    : [],
                DetailsHandler = id => id == 200
                    ? new TmdbTvDetails(200, "示例番剧", "Sample Anime", "简介", 8.0, "2024-04-01",
                        "/p.jpg", null, ["动画"])
                    : null,
                ImagesHandler = _ => new TmdbTvImagePaths(null, "/p.jpg"),
                SeasonHandler = (_, _) => new TmdbSeasonImages(new Dictionary<int, string>(), null, []),
            };

            var outcome = await LibraryTmdbScrapeService.EnrichShowAsync(show, api, cache);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.Equal(200, outcome.TmdbId);
            Assert.True(outcome.PosterDownloaded);
            Assert.Equal(1, api.SearchCalls);
            var saved = SourcesStore.GetLibraryShow(show.Id);
            Assert.NotNull(saved);
            Assert.Equal("示例番剧 第二季", saved!.Title);
            Assert.Equal(200, saved.TmdbId);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-200-poster.jpg"), saved.PosterPath);
            Assert.Equal("tmdb", saved.PosterSource);
            Assert.Equal("https://image.tmdb.org/t/p/w500/p.jpg", saved.PosterUrl);
            Assert.Equal(0L, saved.ScrapedAtMs);
            Assert.True(SourcesStore.GetLibraryTmdbScrapeState(show.Id)!.TmdbScrapedAtMs > 0);

            var other = SeedShow(root, "无匹配番剧", "No Match Show", folder: "show2");
            var noMatchApi = new FakeTmdbApi { SearchHandler = (_, _) => [] };
            var noMatch = await LibraryTmdbScrapeService.EnrichShowAsync(other, noMatchApi, cache);
            Assert.Equal(LibraryScrapeOutcomeKind.NoMatch, noMatch.Kind);
            var state = SourcesStore.GetLibraryTmdbScrapeState(other.Id);
            Assert.NotNull(state);
            Assert.True(state!.TmdbAutoMatchFailedAtMs > 0);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.DoesNotContain(
                other.Id,
                SourcesStore.ListLibraryShowsPendingTmdbScrape(
                    now,
                    LibraryTmdbScrapeService.AutoMatchFailureRetryMs));
            Assert.Contains(
                other.Id,
                SourcesStore.ListLibraryShowsPendingTmdbScrape(
                    now + LibraryTmdbScrapeService.AutoMatchFailureRetryMs + 1000,
                    LibraryTmdbScrapeService.AutoMatchFailureRetryMs));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManualMatchWritesMetadataLocksAndKeepsPosterOnDownloadFailure()
    {
        var root = TestFiles.CreateDirectory("tmdb-manual-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "本地标题", "Local Original");
            var cacheDir = Path.Combine(root, "cache");
            var handler = new StubHandler(request =>
                request.RequestUri!.AbsoluteUri.Contains("fail", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : PosterResponse([2]));
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var api = new FakeTmdbApi
            {
                DetailsHandler = id => id switch
                {
                    555 => new TmdbTvDetails(555, "TMDB 标题", "TMDB Original", "TMDB 简介", 9.1, "2025-01-02",
                        "/p.jpg", "/b.jpg", ["动画", "奇幻"]),
                    556 => new TmdbTvDetails(556, "新标题", null, null, null, "2025-02-03",
                        "/fail.jpg", null, []),
                    _ => null,
                },
                ImagesHandler = id => id == 555
                    ? new TmdbTvImagePaths("/b2.jpg", "/p2.jpg")
                    : new TmdbTvImagePaths(null, "/fail.jpg"),
                SeasonHandler = (_, _) => new TmdbSeasonImages(new Dictionary<int, string>(), "/s1.jpg", []),
            };

            var outcome = await LibraryTmdbScrapeService.MatchShowAsync(show, api, cache, 555);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.Equal(555, outcome.TmdbId);
            Assert.True(outcome.PosterDownloaded);
            var saved = SourcesStore.GetLibraryShow(show.Id);
            Assert.NotNull(saved);
            Assert.Equal("TMDB 标题", saved!.Title);
            Assert.Equal("TMDB Original", saved.OriginalTitle);
            Assert.Equal(2025, saved.Year);
            Assert.Equal("TMDB 简介", saved.Plot);
            Assert.Equal(9.1, saved.Rating);
            Assert.Equal("2025-01-02", saved.ReleaseDate);
            Assert.Equal(["动画", "奇幻"], saved.Genres);
            Assert.Equal(555, saved.TmdbId);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-555-poster.jpg"), saved.PosterPath);
            Assert.Equal("tmdb", saved.PosterSource);
            Assert.Equal("https://image.tmdb.org/t/p/w500/p2.jpg", saved.PosterUrl);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-555-backdrop.jpg"), saved.FanartPath);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-555-s1.jpg"), saved.Seasons.Single().SeasonPosterPath);
            Assert.True(saved.MatchLocked);
            Assert.True(saved.ScrapedAtMs > 0);
            var state = SourcesStore.GetLibraryTmdbScrapeState(show.Id);
            Assert.NotNull(state);
            Assert.True(state!.Locked);
            Assert.True(state.TmdbScrapedAtMs > 0);

            var auto = await LibraryTmdbScrapeService.EnrichShowAsync(saved, api, cache);
            Assert.Equal(LibraryScrapeOutcomeKind.Locked, auto.Kind);
            Assert.Equal(0, api.SearchCalls);
            Assert.Equal(1, api.DetailsCalls);
            Assert.Equal(
                LibraryScrapeApplyStatus.Locked,
                SourcesStore.ApplyLibraryTmdbEnrichmentChecked(show.Id, 777, null, null, null).Status);
            Assert.Equal(
                LibraryScrapeApplyStatus.NotFound,
                SourcesStore.ApplyLibraryTmdbEnrichmentChecked("missing", 777, null, null, null).Status);

            var rematch = await LibraryTmdbScrapeService.MatchShowAsync(saved, api, cache, 556);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, rematch.Kind);
            Assert.False(rematch.PosterDownloaded);
            Assert.Contains("保留原海报", rematch.Message);
            var savedAgain = SourcesStore.GetLibraryShow(show.Id);
            Assert.NotNull(savedAgain);
            Assert.Equal("新标题", savedAgain!.Title);
            Assert.Equal(556, savedAgain.TmdbId);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-555-poster.jpg"), savedAgain.PosterPath);
            Assert.Equal("tmdb", savedAgain.PosterSource);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-555-backdrop.jpg"), savedAgain.FanartPath);
            Assert.True(savedAgain.MatchLocked);

            var missing = await LibraryTmdbScrapeService.MatchShowAsync(savedAgain, api, cache, 999);
            Assert.Equal(LibraryScrapeOutcomeKind.NotFound, missing.Kind);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task PosterCacheDownloadsTmdbArtworkWithDistinctKeys()
    {
        var root = TestFiles.CreateDirectory("tmdb-poster-cache-");
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var handler = new StubHandler(_ => PosterResponse([0xFF, 0xD8, 0xFF, 0xD9]));
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var poster = await cache.DownloadTmdbPosterAsync(42, "https://image.tmdb.org/t/p/w500/p.jpg");
            var backdrop = await cache.DownloadTmdbBackdropAsync(42, "https://image.tmdb.org/t/p/w1280/b.jpg");
            var season = await cache.DownloadTmdbSeasonPosterAsync(42, 1, "https://image.tmdb.org/t/p/w500/s.jpg");
            Assert.True(poster.Downloaded);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-42-poster.jpg"), poster.Path);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-42-backdrop.jpg"), backdrop.Path);
            Assert.Equal(Path.Combine(cacheDir, "tmdb-42-s1.jpg"), season.Path);
            Assert.Equal(3, handler.Requests.Count);
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));
            var invalid = await cache.DownloadTmdbPosterAsync(42, "ftp://bad/x.jpg");
            Assert.False(invalid.Downloaded);
            Assert.Contains("地址无效", invalid.Error);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
            {
                _ = cache.DownloadTmdbSeasonPosterAsync(42, 100, "https://image.tmdb.org/t/p/w500/s.jpg");
            });
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CleanSearchKeywordAndScoreCandidateRejectWeakOrAmbiguousMatches()
    {
        Assert.Equal("示例番剧", LibraryTmdbScrapeService.CleanSearchKeyword(" 示例番剧 第二季 (2024) "));
        Assert.Equal("Sample Anime", LibraryTmdbScrapeService.CleanSearchKeyword("Sample Anime (2024)"));
        var record = new LibraryShowRecord(
            "id", "lib", "local", "folder", "/show", "示例番剧 第二季", null,
            2024, null, null, null, null, null, null, null, [], [], [], 0,
            null, null, null, 0, false);
        Assert.Equal(120, LibraryTmdbScrapeService.ScoreCandidate(
            record, new TmdbTvCandidate(1, "示例番剧", null, "2024-04-01", null)));
        Assert.Equal(0, LibraryTmdbScrapeService.ScoreCandidate(
            record, new TmdbTvCandidate(2, "示例番剧", null, "2020-04-01", null)));
        Assert.Equal(55, LibraryTmdbScrapeService.ScoreCandidate(
            record, new TmdbTvCandidate(3, "示例番剧特别篇", null, "2024-04-01", null)));
        Assert.Equal(0, LibraryTmdbScrapeService.ScoreCandidate(
            record, new TmdbTvCandidate(4, "完全无关", null, "2024-04-01", null)));

        var ambiguousApi = new FakeTmdbApi
        {
            SearchHandler = (_, _) =>
            [
                new TmdbTvCandidate(1, "示例番剧", null, "2024-04-01", null),
                new TmdbTvCandidate(2, "示例番剧", null, "2024-04-01", null),
            ],
        };
        Assert.Null(await LibraryTmdbScrapeService.FindAutoMatchAsync(ambiguousApi, record));

        var uniqueApi = new FakeTmdbApi
        {
            SearchHandler = (_, _) => [new TmdbTvCandidate(9, "完全无关", null, "2024-04-01", null)],
        };
        Assert.Null(await LibraryTmdbScrapeService.FindAutoMatchAsync(uniqueApi, record));
        var unique = await LibraryTmdbScrapeService.FindAutoMatchAsync(uniqueApi, record, uniqueAutoApply: true);
        Assert.Equal(9, unique!.TmdbId);
        var wrongYearApi = new FakeTmdbApi
        {
            SearchHandler = (_, _) => [new TmdbTvCandidate(10, "完全无关", null, "2020-04-01", null)],
        };
        Assert.Null(await LibraryTmdbScrapeService.FindAutoMatchAsync(wrongYearApi, record, uniqueAutoApply: true));
    }

    [Fact]
    public async Task AutoEnrichDownloadsTmdbEpisodeStillsPreservesLocalThumbsAndSkipsOffsetSeasons()
    {
        var root = TestFiles.CreateDirectory("tmdb-stills-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var cacheDir = Path.Combine(root, "cache");
            Directory.CreateDirectory(cacheDir);
            var localThumb = Path.Combine(root, "nfo-ep1.jpg");
            File.WriteAllBytes(localThumb, [0xFF, 0xD8, 0xFF, 0xD9]);
            var showPath = Path.Combine(root, "show");
            var scanned = new ScannedShow(
                ShowPath: showPath,
                FolderName: "show",
                Title: "示例番剧",
                OriginalTitle: "Sample",
                Year: 2024,
                Plot: "本地简介",
                Rating: null,
                ReleaseDate: "2024-04-01",
                TmdbId: 123,
                PosterPath: "poster.jpg",
                FanartPath: null,
                ClearlogoPath: null,
                Genres: ["动画"],
                Studios: [],
                Seasons:
                [
                    new ScannedSeason(
                        1, "第一季", 2024, "2024-04-01", Path.Combine(showPath, "S1"), null,
                        new BangumiIni(100, 0),
                        [
                            new ScannedEpisode(1, 1, Path.Combine(showPath, "S1", "01.mkv"), "01.mkv",
                                "local:/show/S1/01.mkv", localThumb, 10, "第一话", null, null, null, null, null),
                            new ScannedEpisode(1, 2, Path.Combine(showPath, "S1", "02.mkv"), "02.mkv",
                                "local:/show/S1/02.mkv", null, 10, "第二话", null, null, null, null, null),
                        ]),
                    new ScannedSeason(
                        2, "第二季", 2025, "2025-04-01", Path.Combine(showPath, "S2"), null,
                        new BangumiIni(100, 2),
                        [
                            new ScannedEpisode(2, 1, Path.Combine(showPath, "S2", "01.mkv"), "01.mkv",
                                "local:/show/S2/01.mkv", null, 10, "第二季第一话", null, null, null, null, null),
                        ]),
                ],
                Complete: true,
                ScannedAtMs: 1700000000000);
            var stored = SourcesStore.UpsertScannedShow("lib-1", "local", scanned);
            Assert.NotNull(stored);
            var seeded = SourcesStore.GetLibraryShow(stored!.Id)!;

            var handler = new StubHandler(_ => PosterResponse([0xFF, 0xD8, 0xFF, 0xD9]));
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var seasonCalls = new List<(long TvId, int Season)>();
            var api = new FakeTmdbApi
            {
                DetailsHandler = id => id switch
                {
                    123 => new TmdbTvDetails(123, "线上标题", null, "简介", 8.0, "2024-04-01",
                        "/p.jpg", "/bd.jpg", ["动画"]),
                    999 => new TmdbTvDetails(999, "另版标题", null, "简介", 7.5, "2024-04-01",
                        "/p2.jpg", "/bd2.jpg", ["动画"]),
                    _ => null,
                },
                ImagesHandler = _ => new TmdbTvImagePaths("/bd.jpg", "/p.jpg"),
                SeasonHandler = (id, season) =>
                {
                    seasonCalls.Add((id, season));
                    return (id, season) switch
                    {
                        (123, 1) => new TmdbSeasonImages(
                            new Dictionary<int, string> { [1] = "/still1.jpg", [2] = "/still2.jpg" },
                            "/s1.jpg",
                            [
                                new TmdbSeasonEpisode(1, "第一话", "2024-04-01"),
                                new TmdbSeasonEpisode(2, "第二话", "2024-04-08"),
                            ]),
                        (123, 2) => new TmdbSeasonImages(
                            new Dictionary<int, string> { [1] = "/still-s2.jpg" }, "/s2.jpg", []),
                        _ => new TmdbSeasonImages(new Dictionary<int, string>(), null, []),
                    };
                },
            };

            var outcome = await LibraryTmdbScrapeService.EnrichShowAsync(seeded, api, cache);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.Contains(handler.Requests, url => url.EndsWith("/w500/still2.jpg", StringComparison.Ordinal));
            Assert.DoesNotContain(handler.Requests, url => url.Contains("still1.jpg", StringComparison.Ordinal));
            Assert.DoesNotContain(handler.Requests, url => url.Contains("still-s2.jpg", StringComparison.Ordinal));

            var saved = SourcesStore.GetLibraryShow(seeded.Id)!;
            var season1 = saved.Seasons.Single(season => season.SeasonNumber == 1);
            var season2 = saved.Seasons.Single(season => season.SeasonNumber == 2);
            Assert.True(season1.TmdbStillCheckedAtMs > 0);
            Assert.Equal(0, season2.TmdbStillCheckedAtMs);
            Assert.Equal(localThumb, season1.Episodes[0].ThumbPath);
            Assert.Null(season1.Episodes[0].TmdbStillPath);
            var expectedStill = Path.Combine(cacheDir, "tmdb-123-s1e2.jpg");
            Assert.Equal(expectedStill, season1.Episodes[1].TmdbStillPath);
            Assert.True(File.Exists(expectedStill));
            Assert.Null(season2.Episodes[0].TmdbStillPath);

            // 刷新窗口内再次补全不重复拉取季度图片列表。
            var callsAfterFirst = seasonCalls.Count;
            var second = await LibraryTmdbScrapeService.EnrichShowAsync(saved, api, cache);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, second.Kind);
            Assert.Equal(callsAfterFirst, seasonCalls.Count);
            Assert.Contains(
                SourcesStore.GetLibraryShow(seeded.Id)!.Seasons.Single(season => season.SeasonNumber == 1)
                    .Episodes[1].TmdbStillPath!, expectedStill);

            // 完整重扫保留已有集照与查询时间，不清掉在线集照路径。
            var rescan = scanned with { ScannedAtMs = 1700000001000 };
            var rescanned = SourcesStore.UpsertScannedShow("lib-1", "local", rescan);
            Assert.NotNull(rescanned);
            var rescannedShow = SourcesStore.GetLibraryShow(rescanned!.Id)!;
            var rescannedSeason1 = rescannedShow.Seasons.Single(season => season.SeasonNumber == 1);
            Assert.True(rescannedSeason1.TmdbStillCheckedAtMs > 0);
            Assert.Equal(expectedStill, rescannedSeason1.Episodes[1].TmdbStillPath);
            Assert.Equal(localThumb, rescannedSeason1.Episodes[0].ThumbPath);
            Assert.Null(rescannedSeason1.Episodes[0].TmdbStillPath);

            // 手动同 ID 重匹配：已有集照文件可复用，不重复下载。
            var manualSame = await LibraryTmdbScrapeService.MatchShowAsync(saved, api, cache, 123);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, manualSame.Kind);
            Assert.Equal(1, handler.Requests.Count(url => url.EndsWith("/w500/still2.jpg", StringComparison.Ordinal)));

            // 换 TMDB ID：清理旧坐标的集照路径并按新季度响应重写。
            var manualOther = await LibraryTmdbScrapeService.MatchShowAsync(saved, api, cache, 999);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, manualOther.Kind);
            var rematched = SourcesStore.GetLibraryShow(seeded.Id)!;
            Assert.Equal(999, rematched.TmdbId);
            Assert.Null(rematched.Seasons.Single(season => season.SeasonNumber == 1).Episodes[1].TmdbStillPath);
            Assert.Equal(0, rematched.Seasons.Single(season => season.SeasonNumber == 2).TmdbStillCheckedAtMs);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static LibraryShowRecord SeedShow(
        string root,
        string title,
        string? originalTitle,
        long? tmdbId = null,
        string? posterPath = "poster.jpg",
        string folder = "show",
        string? fanartPath = null,
        bool complete = true)
    {
        var showPath = Path.Combine(root, folder);
        var season = new ScannedSeason(
            SeasonNumber: 1,
            Title: "第一季",
            Year: 2024,
            ReleaseDate: "2024-04-01",
            SeasonPath: Path.Combine(showPath, "S1"),
            SeasonPosterPath: null,
            Bangumi: null,
            Episodes:
            [
                new ScannedEpisode(1, 1, Path.Combine(showPath, "S1", "01.mkv"), "01.mkv",
                    $"local:/{folder}/S1/01.mkv", null, 10, "第一话", null, null, null, null, null),
                new ScannedEpisode(1, 2, Path.Combine(showPath, "S1", "02.mkv"), "02.mkv",
                    $"local:/{folder}/S1/02.mkv", null, 10, "第二话", null, null, null, null, null),
            ]);
        var scanned = new ScannedShow(
            ShowPath: showPath,
            FolderName: title,
            Title: title,
            OriginalTitle: originalTitle,
            Year: 2024,
            Plot: "本地简介",
            Rating: null,
            ReleaseDate: "2024-04-01",
            TmdbId: tmdbId,
            PosterPath: posterPath,
            FanartPath: fanartPath,
            ClearlogoPath: null,
            Genres: ["本地标签"],
            Studios: [],
            Seasons: [season],
            Complete: complete,
            ScannedAtMs: 1700000000000);
        var stored = SourcesStore.UpsertScannedShow("lib-1", "local", scanned);
        Assert.NotNull(stored);
        return SourcesStore.GetLibraryShow(stored!.Id)!;
    }

    private static HttpResponseMessage PosterResponse(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class FakeTmdbApi : ITmdbScrapeApi
    {
        public Func<string, int?, IReadOnlyList<TmdbTvCandidate>>? SearchHandler { get; init; }
        public Func<long, TmdbTvDetails?>? DetailsHandler { get; init; }
        public Func<long, TmdbTvImagePaths>? ImagesHandler { get; init; }
        public Func<long, int, TmdbSeasonImages>? SeasonHandler { get; init; }
        public int SearchCalls { get; private set; }
        public int DetailsCalls { get; private set; }
        public int ImageCalls { get; private set; }
        public int SeasonCalls { get; private set; }

        public Task<IReadOnlyList<TmdbTvCandidate>> SearchTvAsync(
            string? query,
            int? year = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SearchCalls++;
            return Task.FromResult(SearchHandler?.Invoke((query ?? string.Empty).Trim(), year) ?? []);
        }

        public Task<TmdbTvDetails?> FetchTvDetailsAsync(long tvId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            DetailsCalls++;
            return Task.FromResult(DetailsHandler?.Invoke(tvId));
        }

        public Task<TmdbTvImagePaths> FetchTvImagePathsAsync(long tvId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            ImageCalls++;
            return Task.FromResult(ImagesHandler?.Invoke(tvId) ?? new TmdbTvImagePaths(null, null));
        }

        public Task<TmdbSeasonImages> FetchSeasonImagesAsync(
            long tvId,
            int seasonNumber,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SeasonCalls++;
            return Task.FromResult(
                SeasonHandler?.Invoke(tvId, seasonNumber) ??
                new TmdbSeasonImages(new Dictionary<int, string>(), null, []));
        }

        public string ImageUrl(string path, string size = "w780") =>
            $"https://image.tmdb.org/t/p/{size}{path}";
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(_responder(request));
        }
    }
}
