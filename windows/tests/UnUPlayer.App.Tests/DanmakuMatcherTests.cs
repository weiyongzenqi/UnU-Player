using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Danmaku;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuMatcherTests
{
    [Fact]
    public async Task TmdbDatabaseAndPathMatchingSelectSeasonAndEpisode()
    {
        var handler = BuildHandler();
        using var client = CreateClient(handler);
        var matcher = new DanmakuMatcher(client);
        var config = new DanmakuMatchConfig(DanmakuMatcher.ParseMatchOrder(DanmakuMatcher.DefaultMatchOrderText));

        var database = await matcher.MatchAsync(
            "Show.S02E02.mkv",
            "/media/Show.S02E02.mkv",
            config,
            databaseTmdbId: 42,
            seasonHint: 2,
            episodeHint: 2);
        Assert.NotNull(database);
        Assert.Equal(1102, database!.EpisodeId);
        Assert.Equal(11, database.AnimeId);
        Assert.Equal(DanmakuMatchMethod.TmdbDatabase, database.MatchMethod);
        Assert.Equal(["GET /api/v2/search/episodes?tmdbId=42", "GET /api/v2/bangumi/11"], handler.Seen);

        handler.Seen.Clear();
        var byPath = await matcher.MatchByPriorityAsync(
            "Show.S02E03.mkv",
            "/media/Show.tmdb=42.S02E03.mkv",
            config,
            databaseTmdbId: null,
            seasonHint: 2,
            episodeHint: 3);
        Assert.NotNull(byPath);
        Assert.Equal(1103, byPath!.EpisodeId);
        Assert.Equal(DanmakuMatchMethod.TmdbPath, byPath.MatchMethod);
        Assert.Equal(["GET /api/v2/search/episodes?tmdbId=42", "GET /api/v2/bangumi/11"], handler.Seen);
    }

    [Fact]
    public async Task HashMatchingUsesProviderAndFallsBackToFilenameSearch()
    {
        var handler = BuildHandler();
        using var client = CreateClient(handler);
        var matcher = new DanmakuMatcher(client);

        var hashConfig = new DanmakuMatchConfig([DanmakuMatchMethod.Hash]);
        var hashed = await matcher.MatchAsync(
            "hash.mkv",
            "/media/hash.mkv",
            hashConfig,
            hashProvider: _ => Task.FromResult<(long, string)?>((123, "D41D8CD98F00B204E9800998ECF8427E")));
        Assert.NotNull(hashed);
        Assert.Equal(900, hashed!.EpisodeId);
        Assert.Equal(2, hashed.Shift);
        Assert.Equal(DanmakuMatchMethod.Hash, hashed.MatchMethod);
        Assert.Equal(["POST /api/v2/match"], handler.Seen);

        handler.Seen.Clear();
        var fallback = await matcher.MatchAsync(
            "[LoliHouse] 义妹生活 S01E03-反射与修正.mkv",
            "/media/[LoliHouse] 义妹生活 S01E03-反射与修正.mkv",
            hashConfig,
            hashProvider: _ => Task.FromResult<(long, string)?>((123, new string('0', 32))));
        Assert.NotNull(fallback);
        Assert.Equal(2003, fallback!.EpisodeId);
        Assert.Equal(20, fallback.AnimeId);
        Assert.Equal(DanmakuMatchMethod.FilenameSearch, fallback.MatchMethod);
        Assert.Equal(
            [
                "POST /api/v2/match",
                "GET /api/v2/search/anime?keyword=%E4%B9%89%E5%A6%B9%E7%94%9F%E6%B4%BB",
                "GET /api/v2/bangumi/20",
            ],
            handler.Seen);
    }

    [Fact]
    public async Task PreferHashDoesNotFallBackToFilenameSearch()
    {
        var handler = BuildHandler();
        using var client = CreateClient(handler);
        var matcher = new DanmakuMatcher(client);
        var config = new DanmakuMatchConfig([DanmakuMatchMethod.Hash]);

        var noHash = await matcher.MatchAsync(
            "义妹生活 S01E01.mkv",
            "/media/义妹生活 S01E01.mkv",
            config,
            hashProvider: null,
            preferHash: true);
        Assert.Null(noHash);
        Assert.Empty(handler.Seen);

        var miss = await matcher.MatchAsync(
            "义妹生活 S01E01.mkv",
            "/media/义妹生活 S01E01.mkv",
            config,
            hashProvider: _ => Task.FromResult<(long, string)?>((123, new string('0', 32))),
            preferHash: true);
        Assert.Null(miss);
        Assert.Equal(["POST /api/v2/match"], handler.Seen);
    }

    [Fact]
    public async Task OffsetAndOrdinalEpisodeLocationWorks()
    {
        var handler = BuildHandler();
        using var client = CreateClient(handler);
        var matcher = new DanmakuMatcher(client);

        var offsetMatch = await matcher.MatchByTmdbAsync(
            77,
            "分段番.S02E04.mkv",
            season: 2,
            episodeHint: 4,
            bangumiEpisodeOffset: -11,
            matchMethod: DanmakuMatchMethod.TmdbDatabase);
        Assert.NotNull(offsetMatch);
        Assert.Equal(4004, offsetMatch!.EpisodeId);
        Assert.Equal(40, offsetMatch.AnimeId);

        var ordinal = await matcher.MatchByAnimeIdAsync(
            animeId: 40,
            "x.mkv",
            episodeHint: null,
            episodeOrdinalHint: 2);
        Assert.NotNull(ordinal);
        Assert.Equal(4002, ordinal!.EpisodeId);

        var noFileNameFallback = DanmakuMatcher.LocateEpisode(
            [
                new DandanplayEpisode(1, "E1", "1", null),
                new DandanplayEpisode(2, "E2", "2", null),
            ],
            "x S01E02.mkv",
            episodeHint: 5,
            bangumiEpisodeOffset: 2,
            allowFileNameFallback: false);
        Assert.Null(noFileNameFallback);
        var positiveOffset = DanmakuMatcher.LocateEpisode(
            [
                new DandanplayEpisode(1, "E1", "1", null),
                new DandanplayEpisode(2, "E2", "2", null),
            ],
            "x S01E02.mkv",
            episodeHint: 3,
            bangumiEpisodeOffset: 2,
            allowFileNameFallback: false);
        Assert.Equal(1, positiveOffset!.EpisodeId);
        var reverseEpisodes = new[]
        {
            new DandanplayEpisode(1, "E1", "1", null),
            new DandanplayEpisode(2, "E2", "2", null),
            new DandanplayEpisode(3, "E3", "3", null),
            new DandanplayEpisode(4, "E4", "4", null),
        };
        var reverseOffset = DanmakuMatcher.LocateEpisode(
            reverseEpisodes,
            "x S01E15.mkv",
            episodeHint: 15,
            bangumiEpisodeOffset: -11,
            allowReverseOffset: true,
            allowFileNameFallback: false);
        Assert.Equal(4, reverseOffset!.EpisodeId);
        var reverseDisabled = DanmakuMatcher.LocateEpisode(
            reverseEpisodes,
            "x S01E15.mkv",
            episodeHint: 15,
            bangumiEpisodeOffset: -11,
            allowReverseOffset: false,
            allowFileNameFallback: false);
        Assert.Null(reverseDisabled);
    }

    [Fact]
    public async Task ResolveAnimeIdByBangumiSubjectPrefersBridgeAndSeasonArbitration()
    {
        var handler = BuildHandler();
        using var client = CreateClient(handler);
        var matcher = new DanmakuMatcher(client);
        var bridged = await matcher.ResolveAnimeIdByBangumiSubjectAsync(400602, ["示例番"]);
        Assert.Equal(50, bridged);

        handler.Seen.Clear();
        var arbitrated = await matcher.ResolveAnimeIdByBangumiSubjectAsync(999999, ["示例番"], seasonHint: 2);
        Assert.Equal(11, arbitrated);
    }

    [Fact]
    public void UtilityRulesMatchExpectedSemantics()
    {
        Assert.Equal(
            [DanmakuMatchMethod.TmdbDatabase, DanmakuMatchMethod.TmdbPath, DanmakuMatchMethod.Hash],
            DanmakuMatcher.ParseMatchOrder("TMDB_DATABASE,TMDB_PATH,HASH"));
        Assert.Equal([DanmakuMatchMethod.Hash], DanmakuMatcher.ParseMatchOrder("hash,unknown"));
        Assert.Empty(DanmakuMatcher.ParseMatchOrder(" "));

        Assert.Equal(2, DanmakuMatcher.ExtractExplicitSeason("进击的巨人 第二季"));
        Assert.Equal(3, DanmakuMatcher.ExtractExplicitSeason("Show Season 3"));
        Assert.Equal(2, DanmakuMatcher.ExtractExplicitSeason("Show 2nd Season"));
        Assert.Equal(4, DanmakuMatcher.ExtractExplicitSeason("Show S04"));
        Assert.Null(DanmakuMatcher.ExtractExplicitSeason("Show"));

        var unmarked = new DandanplayAnime(1, "示例番", "tvseries", []);
        var second = new DandanplayAnime(2, "示例番 第二季", "tvseries", []);
        Assert.Null(DanmakuMatcher.SelectAnimeForSeason([unmarked], 2));
        Assert.Same(unmarked, DanmakuMatcher.SelectAnimeForSeason([unmarked], 1));
        Assert.Same(second, DanmakuMatcher.SelectAnimeForSeason([second], 2));
        Assert.Same(unmarked, DanmakuMatcher.SelectAnimeForSeason([second, unmarked], 1));
        Assert.Same(second, DanmakuMatcher.SelectAnimeForSeason([second, unmarked], 2));
        Assert.Null(DanmakuMatcher.SelectAnimeForSeason(
            [unmarked, new DandanplayAnime(3, "另一部", "tvseries", [])], 1));
        Assert.Same(second, DanmakuMatcher.SelectAnimeForSeason([second], null));

        Assert.Equal("义妹生活", DanmakuMatcher.CleanSearchKeyword("[LoliHouse] 义妹生活 S01E03-反射与修正.mkv"));
        Assert.Equal("Attack.on.Titan", DanmakuMatcher.CleanSearchKeyword("Attack.on.Titan"));
        Assert.Equal("示例番", DanmakuMatcher.CleanSearchKeyword("示例番 1080p 第3话.mkv"));
        Assert.Equal(string.Empty, DanmakuMatcher.CleanSearchKeyword(" "));

        Assert.Equal(12345, DanmakuMatcher.ExtractTmdbId("C:/x/tmdb=12345.mkv", DanmakuMatcher.DefaultTmdbIdPattern));
        Assert.Equal(55, DanmakuMatcher.ExtractTmdbId("tmdbid-55", DanmakuMatcher.DefaultTmdbIdPattern));
        Assert.Null(DanmakuMatcher.ExtractTmdbId("no id", DanmakuMatcher.DefaultTmdbIdPattern));
        Assert.Null(DanmakuMatcher.ExtractTmdbId(
            "tmdb=1",
            "(?=tmdb)tmdb=(\\d+)"));
        Assert.Null(DanmakuMatcher.ExtractTmdbId("tmdb=1", new string('a', 65)));
        Assert.True(DanmakuMatcher.IsValidTmdbMatchPattern(DanmakuMatcher.DefaultTmdbIdPattern));
        Assert.False(DanmakuMatcher.IsValidTmdbMatchPattern("(?=x)x"));
        Assert.False(DanmakuMatcher.IsValidTmdbMatchPattern(new string('a', 65)));
    }

    private static DandanplayClient CreateClient(HttpMessageHandler handler) =>
        new(
            "app123",
            "secret",
            httpClient: new HttpClient(handler),
            minRequestInterval: TimeSpan.Zero,
            unixTimeSeconds: () => 1700000000);

    private static StubHandler BuildHandler() => new(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = request.RequestUri.Query;
        if (path == "/api/v2/match")
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var json = JsonDocument.Parse(body);
            var hash = json.RootElement.GetProperty("fileHash").GetString();
            if (hash == "d41d8cd98f00b204e9800998ecf8427e")
            {
                return JsonResponse("""
                    { "isMatched": true, "matches": [
                        { "episodeId": 900, "animeId": 800, "animeTitle": "哈希番", "episodeTitle": "第1话", "shift": 2 }
                    ] }
                    """);
            }
            return JsonResponse("""{ "isMatched": false, "matches": [] }""");
        }
        if (path == "/api/v2/search/episodes")
        {
            if (query.Contains("tmdbId=42", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    { "success": true, "animes": [
                        { "animeId": 10, "animeTitle": "示例番 第一季", "type": "tvseries" },
                        { "animeId": 11, "animeTitle": "示例番 第二季", "type": "tvseries" },
                        { "animeId": 12, "animeTitle": "示例番 剧场版", "type": "movie" }
                    ] }
                    """);
            }
            if (query.Contains("tmdbId=77", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    { "success": true, "animes": [
                        { "animeId": 40, "animeTitle": "分段番 第二季", "type": "tvseries" }
                    ] }
                    """);
            }
            return JsonResponse("""{ "success": true, "animes": [] }""");
        }
        if (path == "/api/v2/search/anime")
        {
            if (request.RequestUri.Query.Contains("keyword=%E7%A4%BA%E4%BE%8B%E7%95%AA", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    { "success": true, "animes": [
                        { "animeId": 50, "animeTitle": "示例番", "bangumiId": "400602" },
                        { "animeId": 10, "animeTitle": "示例番 第一季" },
                        { "animeId": 11, "animeTitle": "示例番 第二季" }
                    ] }
                    """);
            }
            return JsonResponse("""
                { "success": true, "animes": [
                    { "animeId": 20, "animeTitle": "义妹生活" }
                ] }
                """);
        }
        if (path.StartsWith("/api/v2/bangumi/", StringComparison.Ordinal))
        {
            var idText = path["/api/v2/bangumi/".Length..];
            if (idText == "11")
            {
                return JsonResponse("""
                    { "success": true, "bangumi": { "animeId": 11, "animeTitle": "示例番 第二季", "episodes": [
                        { "episodeId": 1101, "episodeTitle": "E1", "episodeNumber": "1" },
                        { "episodeId": 1102, "episodeTitle": "E2", "episodeNumber": "2" },
                        { "episodeId": 1103, "episodeTitle": "E3", "episodeNumber": "3" }
                    ] } }
                    """);
            }
            if (idText == "20")
            {
                return JsonResponse("""
                    { "success": true, "bangumi": { "animeId": 20, "animeTitle": "义妹生活", "episodes": [
                        { "episodeId": 2001, "episodeTitle": "E1", "episodeNumber": "1" },
                        { "episodeId": 2002, "episodeTitle": "E2", "episodeNumber": "2" },
                        { "episodeId": 2003, "episodeTitle": "E3", "episodeNumber": "3" }
                    ] } }
                    """);
            }
            if (idText == "40")
            {
                return JsonResponse("""
                    { "success": true, "bangumi": { "animeId": 40, "animeTitle": "分段番 第二季", "episodes": [
                        { "episodeId": 4001, "episodeTitle": "E12", "episodeNumber": "12" },
                        { "episodeId": 4002, "episodeTitle": "E13", "episodeNumber": "13" },
                        { "episodeId": 4003, "episodeTitle": "E14", "episodeNumber": "14" },
                        { "episodeId": 4004, "episodeTitle": "E15", "episodeNumber": "15" }
                    ] } }
                    """);
            }
            return JsonResponse("""{ "success": true, "bangumi": null }""");
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<string> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Seen.Add($"{request.Method.Method} {uri.AbsolutePath}{uri.Query}");
            return Task.FromResult(_responder(request));
        }
    }
}
