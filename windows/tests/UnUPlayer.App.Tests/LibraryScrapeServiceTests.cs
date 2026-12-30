using System.Net;
using System.Net.Http;
using System.Text;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryScrapeServiceTests
{
    [Fact]
    public async Task AutoScrapeMatchesDetailAppliesMetadataAndCachesPoster()
    {
        var root = TestFiles.CreateDirectory("library-scrape-auto-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "本地标题", "Sample Anime");
            var cacheDir = Path.Combine(root, "cache", "library", "posters");
            var handler = new StubHandler(_ => PosterResponse([0xFF, 0xD8, 0xFF, 0xD9]));
            using var http = new HttpClient(handler);
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var api = new FakeApi
            {
                SearchHandler = keyword =>
                {
                    Assert.Equal("Sample Anime", keyword);
                    return
                    [
                        Subject(101, "其他动画", "Other Anime"),
                        Subject(100, "示例番剧", "Sample Anime"),
                    ];
                },
                SubjectHandler = id => id == 100
                    ? Subject(100, "示例番剧", "Sample Anime") with
                    {
                        Date = "2024-04-01",
                        Summary = "在线简介",
                        Rating = 8.5,
                        PosterUrl = "https://lain.bgm.tv/pic/cover/l/100.jpg",
                        EpisodeCount = 2,
                        Tags = ["科幻", "冒险"],
                        Studios = ["Studio A"],
                    }
                    : null,
            };

            var outcome = await LibraryScrapeService.ScrapeShowAsync(show, api, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.Equal(100, outcome.SubjectId);
            Assert.True(outcome.PosterDownloaded);
            Assert.Contains("已匹配：示例番剧", outcome.Message);
            Assert.Equal(1, api.SearchCalls);
            Assert.Equal(1, api.GetSubjectCalls);
            var expectedPoster = Path.Combine(cacheDir, "bangumi-100.jpg");
            Assert.True(File.Exists(expectedPoster));
            Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, await File.ReadAllBytesAsync(expectedPoster));
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));

            var saved = SourcesStore.GetLibraryShow(show.Id);
            Assert.NotNull(saved);
            Assert.Equal("示例番剧", saved!.Title);
            Assert.Equal("Sample Anime", saved.OriginalTitle);
            Assert.Equal(2024, saved.Year);
            Assert.Equal("在线简介", saved.Plot);
            Assert.Equal(8.5, saved.Rating);
            Assert.Equal("2024-04-01", saved.ReleaseDate);
            Assert.Equal(["科幻", "冒险"], saved.Genres);
            Assert.Equal(["Studio A"], saved.Studios);
            Assert.Equal(expectedPoster, saved.PosterPath);
            Assert.Equal("bangumi", saved.PosterSource);
            Assert.Equal("https://lain.bgm.tv/pic/cover/l/100.jpg", saved.PosterUrl);
            Assert.Equal(100, saved.BangumiSubjectId);
            Assert.True(saved.ScrapedAtMs > 0);
            Assert.False(saved.MatchLocked);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AutoScrapeRejectsWeakAndAmbiguousCandidates()
    {
        var root = TestFiles.CreateDirectory("library-scrape-nomatch-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "示例番剧", "Sample Anime");
            using var http = new HttpClient(new StubHandler(_ => PosterResponse([1])));
            using var cache = new LibraryPosterCache(Path.Combine(root, "cache"), http, TimeSpan.Zero);

            var weakApi = new FakeApi
            {
                SearchHandler = _ => [Subject(200, "完全无关", "Unrelated")],
            };
            var weak = await LibraryScrapeService.ScrapeShowAsync(show, weakApi, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.NoMatch, weak.Kind);
            Assert.Equal(0, weakApi.GetSubjectCalls);
            Assert.Equal("示例番剧", SourcesStore.GetLibraryShow(show.Id)!.Title);

            var ambiguousApi = new FakeApi
            {
                SearchHandler = _ =>
                [
                    Subject(301, "示例番剧", "Sample Anime"),
                    Subject(302, "示例番剧", "Sample Anime"),
                ],
            };
            var ambiguous = await LibraryScrapeService.ScrapeShowAsync(show, ambiguousApi, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.NoMatch, ambiguous.Kind);
            Assert.Equal(0, ambiguousApi.GetSubjectCalls);
            Assert.True(ambiguousApi.SearchCalls >= 1);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManualScrapeLocksMatchAndKeepsExistingPoster()
    {
        var root = TestFiles.CreateDirectory("library-scrape-manual-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "本地标题", "Local Original");
            using var http = new HttpClient(new StubHandler(_ => PosterResponse([1])));
            using var cache = new LibraryPosterCache(Path.Combine(root, "cache"), http, TimeSpan.Zero);
            var api = new FakeApi
            {
                SearchHandler = _ => throw new InvalidOperationException("手动匹配不应搜索"),
                SubjectHandler = id => id == 555
                    ? Subject(555, "不同标题", originalTitle: null, date: null, posterUrl: null, episodes: null) with
                    {
                        Summary = null,
                        Rating = null,
                        Tags = [],
                        Studios = [],
                    }
                    : null,
            };

            var outcome = await LibraryScrapeService.ScrapeShowAsync(
                show, api, cache, manual: true, manualSubjectId: 555);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.False(outcome.PosterDownloaded);
            Assert.Contains("无海报", outcome.Message);
            Assert.Equal(0, api.SearchCalls);
            var saved = SourcesStore.GetLibraryShow(show.Id);
            Assert.NotNull(saved);
            Assert.Equal("不同标题", saved!.Title);
            Assert.Null(saved.OriginalTitle);
            Assert.Null(saved.Year);
            Assert.Null(saved.Plot);
            Assert.Null(saved.Rating);
            Assert.Equal("poster.jpg", saved.PosterPath);
            Assert.Equal("local", saved.PosterSource);
            Assert.Equal(555, saved.BangumiSubjectId);
            Assert.True(saved.MatchLocked);

            var locked = await LibraryScrapeService.ScrapeShowAsync(saved, api, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.Locked, locked.Kind);
            Assert.Equal(0, api.SearchCalls);

            var notFound = await LibraryScrapeService.ScrapeShowAsync(saved, api, cache, manual: true, manualSubjectId: 999);
            Assert.Equal(LibraryScrapeOutcomeKind.NotFound, notFound.Kind);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task PosterFailureStillAppliesMetadataAndKeepsOldPoster()
    {
        var root = TestFiles.CreateDirectory("library-scrape-poster-fail-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "本地标题", "Sample Anime");
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            using var cache = new LibraryPosterCache(Path.Combine(root, "cache"), http, TimeSpan.Zero);
            var api = new FakeApi
            {
                SearchHandler = keyword => keyword == "Sample Anime"
                    ? [Subject(100, "示例番剧", "Sample Anime")]
                    : [],
                SubjectHandler = id => Subject(100, "示例番剧", "Sample Anime") with
                {
                    PosterUrl = "https://lain.bgm.tv/pic/cover/l/100.jpg",
                    EpisodeCount = 2,
                },
            };

            var outcome = await LibraryScrapeService.ScrapeShowAsync(show, api, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, outcome.Kind);
            Assert.False(outcome.PosterDownloaded);
            Assert.Contains("保留原海报", outcome.Message);
            var saved = SourcesStore.GetLibraryShow(show.Id);
            Assert.NotNull(saved);
            Assert.Equal("示例番剧", saved!.Title);
            Assert.Equal("poster.jpg", saved.PosterPath);
            Assert.Equal("local", saved.PosterSource);
            Assert.Equal(100, saved.BangumiSubjectId);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ScoreCandidateHandlesSeasonMarkersYearCompatibilityAndWeakMatches()
    {
        var record = new LibraryShowRecord(
            "id", "lib", "local", "folder", "/show", "示例番剧 第二季", null,
            2024, null, null, null, null, null, null, null, [], [], [], 0,
            null, null, null, 0, false);

        Assert.Equal(100, LibraryScrapeService.ScoreCandidate(record, Subject(1, "示例番剧", null, "2024-04-01", null, null)));
        Assert.Equal(0, LibraryScrapeService.ScoreCandidate(record, Subject(2, "示例番剧", null, "2020-04-01", null, null)));
        // 仅包含关系不参与自动匹配，年份/集数加成也不叠加。
        Assert.Equal(55, LibraryScrapeService.ScoreCandidate(record, Subject(3, "示例番剧特别篇", null, "2024-04-01", null, null)));
        Assert.Equal(0, LibraryScrapeService.ScoreCandidate(record, Subject(4, "完全无关", null, "2024-04-01", null, null)));
        Assert.Null(LibraryScrapeService.ParseYear("bad"));
        Assert.Equal(2024, LibraryScrapeService.ParseYear("2024-04-01"));
        Assert.Equal("示例番剧", LibraryScrapeService.NormalizeTitle(" 示例番剧！第二季 ", stripSeasonMarkers: true));
        Assert.Equal("示例番剧第二季", LibraryScrapeService.NormalizeTitle(" 示例番剧！第二季 ", stripSeasonMarkers: false));
    }

    [Fact]
    public async Task ContainsMatchWithYearAndEpisodeBonusesIsNotAutoMatched()
    {
        var root = TestFiles.CreateDirectory("library-scrape-contains-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "进击的巨人外传", "进击的巨人外传");
            using var http = new HttpClient(new StubHandler(_ => PosterResponse([1])));
            using var cache = new LibraryPosterCache(Path.Combine(root, "cache"), http, TimeSpan.Zero);
            var api = new FakeApi
            {
                SearchHandler = _ => [Subject(400, "进击的巨人", "进击的巨人", "2024-04-01", null, 2)],
                SubjectHandler = _ => throw new InvalidOperationException("不应拉取条目详情"),
            };
            var outcome = await LibraryScrapeService.ScrapeShowAsync(show, api, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.NoMatch, outcome.Kind);
            Assert.Equal(0, api.GetSubjectCalls);
            Assert.Equal("进击的巨人外传", SourcesStore.GetLibraryShow(show.Id)!.Title);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AutoScrapeCannotOverwriteConcurrentManualLockAndCancelSkipsWrite()
    {
        var root = TestFiles.CreateDirectory("library-scrape-lock-race-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var staleShow = SeedShow(root, "示例番剧", "Sample Anime");
            var manual = SourcesStore.ApplyLibraryScrapeChecked(staleShow.Id, new LibraryScrapeUpdate(
                BangumiSubjectId: 555,
                Title: "手动标题",
                OriginalTitle: null,
                Year: null,
                Plot: null,
                Rating: null,
                ReleaseDate: null,
                PosterPath: null,
                PosterUrl: null,
                Genres: [],
                Studios: [],
                ManualMatch: true));
            Assert.Equal(LibraryScrapeApplyStatus.Applied, manual.Status);
            Assert.False(staleShow.MatchLocked);

            using var http = new HttpClient(new StubHandler(_ => PosterResponse([1])));
            using var cache = new LibraryPosterCache(Path.Combine(root, "cache"), http, TimeSpan.Zero);
            var api = new FakeApi
            {
                SearchHandler = keyword => keyword == "Sample Anime"
                    ? [Subject(100, "示例番剧", "Sample Anime")]
                    : [],
                SubjectHandler = id => Subject(100, "示例番剧", "Sample Anime") with
                {
                    PosterUrl = "https://lain.bgm.tv/pic/cover/l/100.jpg",
                    EpisodeCount = 2,
                },
            };
            var outcome = await LibraryScrapeService.ScrapeShowAsync(staleShow, api, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.Locked, outcome.Kind);
            Assert.False(outcome.PosterDownloaded);
            var saved = SourcesStore.GetLibraryShow(staleShow.Id);
            Assert.NotNull(saved);
            Assert.Equal("手动标题", saved!.Title);
            Assert.Equal(555, saved.BangumiSubjectId);
            Assert.True(saved.MatchLocked);

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                LibraryScrapeService.ScrapeShowAsync(staleShow, api, cache, manual: false, ct: canceled.Token));
            Assert.Equal("手动标题", SourcesStore.GetLibraryShow(staleShow.Id)!.Title);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task UniqueAutoApplyAcceptsSingleYearCompatibleCandidateOnlyWhenEnabled()
    {
        var root = TestFiles.CreateDirectory("library-scrape-unique-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var show = SeedShow(root, "未知译名", "Unknown Title");
            using var http = new HttpClient(new StubHandler(_ => PosterResponse([1])));
            using var cache = new LibraryPosterCache(Path.Combine(root, "cache"), http, TimeSpan.Zero);
            var matchingYear = new FakeApi
            {
                SearchHandler = _ => [Subject(500, "完全不同的标题", "Different Title", "2024-04-01")],
                SubjectHandler = id => id == 500
                    ? Subject(500, "完全不同的标题", "Different Title", "2024-04-01")
                    : null,
            };
            var disabled = await LibraryScrapeService.ScrapeShowAsync(show, matchingYear, cache, manual: false);
            Assert.Equal(LibraryScrapeOutcomeKind.NoMatch, disabled.Kind);
            var enabled = await LibraryScrapeService.ScrapeShowAsync(
                show, matchingYear, cache, manual: false, uniqueAutoApply: true);
            Assert.Equal(LibraryScrapeOutcomeKind.Applied, enabled.Kind);
            Assert.Equal(500, enabled.SubjectId);

            var wrongYear = new FakeApi
            {
                SearchHandler = _ => [Subject(501, "完全不同的标题", "Different Title", "2010-04-01")],
                SubjectHandler = _ => throw new InvalidOperationException("年份不符时不应拉取条目详情"),
            };
            var rejected = await LibraryScrapeService.ScrapeShowAsync(
                show, wrongYear, cache, manual: false, uniqueAutoApply: true);
            Assert.Equal(LibraryScrapeOutcomeKind.NoMatch, rejected.Kind);
            Assert.Equal(0, wrongYear.GetSubjectCalls);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static LibraryShowRecord SeedShow(string root, string title, string? originalTitle)
    {
        var season = new ScannedSeason(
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
                new ScannedEpisode(1, 2, Path.Combine(root, "show", "S1", "02.mkv"), "02.mkv",
                    "local:/show/S1/02.mkv", null, 10, "第二话", null, null, null, null, null),
            ]);
        var scanned = new ScannedShow(
            ShowPath: Path.Combine(root, "show"),
            FolderName: title,
            Title: title,
            OriginalTitle: originalTitle,
            Year: 2024,
            Plot: "本地简介",
            Rating: null,
            ReleaseDate: "2024-04-01",
            TmdbId: null,
            PosterPath: "poster.jpg",
            FanartPath: null,
            ClearlogoPath: null,
            Genres: ["本地标签"],
            Studios: [],
            Seasons: [season],
            Complete: true,
            ScannedAtMs: 1700000000000);
        var stored = SourcesStore.UpsertScannedShow("lib-1", "local", scanned);
        Assert.NotNull(stored);
        return SourcesStore.GetLibraryShow(stored!.Id)!;
    }

    private static BangumiScrapeSubject Subject(
        long id,
        string title,
        string? originalTitle,
        string? date = "2024-04-01",
        string? posterUrl = "https://lain.bgm.tv/pic/cover/l/a.jpg",
        int? episodes = 2) =>
        new(id, title, originalTitle, date, "简介", 8.0, posterUrl, episodes, ["科幻"], ["Studio A"]);

    private static HttpResponseMessage PosterResponse(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class FakeApi : IBangumiScrapeApi
    {
        public Func<string, IReadOnlyList<BangumiScrapeSubject>>? SearchHandler { get; init; }
        public Func<long, BangumiScrapeSubject?>? SubjectHandler { get; init; }
        public int SearchCalls { get; private set; }
        public int GetSubjectCalls { get; private set; }

        public Task<IReadOnlyList<BangumiScrapeSubject>> SearchAsync(
            string? keyword,
            int limit = 10,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SearchCalls++;
            return Task.FromResult(SearchHandler?.Invoke((keyword ?? string.Empty).Trim()) ?? []);
        }

        public Task<BangumiScrapeSubject?> GetSubjectAsync(long subjectId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            GetSubjectCalls++;
            return Task.FromResult(SubjectHandler?.Invoke(subjectId));
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
