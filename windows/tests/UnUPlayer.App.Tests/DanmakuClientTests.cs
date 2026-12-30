using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Danmaku;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuClientTests
{
    [Fact]
    public void SignatureMatchesKnownVector()
    {
        var signature = DandanplaySignature.Compute("app123", 1700000000, "/api/v2/match", "secret");
        Assert.Equal("HGhTNERCXDHN3KCWqDhlBF7LLfJBaw7KaYH9qYG4k/Q=", signature);
    }

    [Fact]
    public async Task FileHashUsesMd5OfFirstBytes()
    {
        await using var shortStream = new MemoryStream(Encoding.UTF8.GetBytes("abc"));
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72",
            await DanmakuFileHash.ComputeHashAsync(shortStream, maxBytes: 1024));

        await using var truncatedStream = new MemoryStream(Encoding.UTF8.GetBytes("abcdef"));
        Assert.Equal("e2fc714c4727ee9395f324cd2e7f331f",
            await DanmakuFileHash.ComputeHashAsync(truncatedStream, maxBytes: 4));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var emptyStream = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DanmakuFileHash.ComputeHashAsync(emptyStream, maxBytes: 10, cts.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => DanmakuFileHash.ComputeAsync(" "));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            DanmakuFileHash.ComputeHashAsync(new MemoryStream([1]), maxBytes: 0));
    }

    [Fact]
    public void BiliXmlParserParsesEntriesSortsAndRejectsInvalid()
    {
        var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <i>
              <chatserver>chat.bilibili.com</chatserver>
              <d p="2.5,4,25,16711680,1,0,user,1">底部 &amp; &lt;标签&gt;</d>
              <d p="0.5,5,18,255,1,0,user,2">顶部</d>
              <d p="1.0,6,18,0,1,0,user,3">逆向</d>
              <d p="1.2,99,18,255,1,0,user,4">未知模式</d>
              <d p="bad,1,25,0,1,0,u,5">坏时间</d>
              <d p="-1,1,25,0,1,0,u,6">负时间</d>
              <d p="1,1,25">字段不足</d>
              <d p="3,1,25,0">  </d>
            </i>
            """;
        var entries = BiliXmlParser.Parse(xml);
        Assert.Equal(4, entries.Count);
        Assert.Equal(0.5, entries[0].TimeSec);
        Assert.Equal(DanmakuMode.Top, entries[0].Mode);
        Assert.Equal("顶部", entries[0].Text);
        Assert.Equal(18, entries[0].FontSize);
        Assert.Equal(DanmakuSource.Bilibili, entries[0].Source);

        Assert.Equal(DanmakuMode.Reverse, entries[1].Mode);
        Assert.Equal(DanmakuMode.Scroll, entries[2].Mode);
        Assert.Equal(2.5, entries[3].TimeSec);
        Assert.Equal(DanmakuMode.Bottom, entries[3].Mode);
        Assert.Equal("底部 & <标签>", entries[3].Text);
        Assert.Equal(16711680, entries[3].Color);

        Assert.Empty(BiliXmlParser.Parse(""));
        Assert.Throws<InvalidDataException>(() =>
            BiliXmlParser.Parse("""<!DOCTYPE x [<!ENTITY e "boom">]><i><d p="1,1,25,0">&e;</d></i>"""));
        Assert.Throws<InvalidDataException>(() => BiliXmlParser.Parse("<i><d p=\"1,1,25,0\">unterminated"));
    }

    [Fact]
    public async Task ClientSignsMatchRequestAndParsesResponse()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.dandanplay.net/api/v2/match", request.RequestUri!.AbsoluteUri);
            Assert.Equal("app123", Header(request, "X-AppId"));
            Assert.Equal("1700000000", Header(request, "X-Timestamp"));
            Assert.Equal("HGhTNERCXDHN3KCWqDhlBF7LLfJBaw7KaYH9qYG4k/Q=", Header(request, "X-Signature"));
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            Assert.StartsWith("UnU-Player/", request.Headers.UserAgent.ToString());
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var json = JsonDocument.Parse(body);
            Assert.Equal("示例 - 01.mkv", json.RootElement.GetProperty("fileName").GetString());
            Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", json.RootElement.GetProperty("fileHash").GetString());
            Assert.Equal(1024, json.RootElement.GetProperty("fileSize").GetInt64());
            Assert.Equal("hashAndFileName", json.RootElement.GetProperty("matchMode").GetString());
            return JsonResponse("""
                {
                  "isMatched": true,
                  "matches": [
                    { "episodeId": 123, "animeId": 456, "animeTitle": "示例番", "episodeTitle": "第1话", "shift": 0 },
                    { "episodeId": 0, "animeId": 1, "animeTitle": "坏条目", "episodeTitle": "", "shift": 0 }
                  ],
                  "errorCode": 0,
                  "success": true
                }
                """);
        });
        using var client = CreateClient(handler, appId: "app123", secret: "secret");
        var response = await client.MatchAsync("示例 - 01.mkv", "D41D8CD98F00B204E9800998ECF8427E", 1024);
        Assert.True(response.IsMatched);
        var match = Assert.Single(response.Matches);
        Assert.Equal(123, match.EpisodeId);
        Assert.Equal(456, match.AnimeId);
        Assert.Equal("示例番", match.AnimeTitle);
        Assert.Equal("第1话", match.EpisodeTitle);
        Assert.Null(response.ErrorMessage);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ClientFetchesCommentsSignsPathWithoutQueryAndSorts()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.dandanplay.net/api/v2/comment/123?withRelated=true&chConvert=1",
                request.RequestUri!.AbsoluteUri);
            var expected = DandanplaySignature.Compute("app123", 1700000000, "/api/v2/comment/123", "secret");
            Assert.Equal(expected, Header(request, "X-Signature"));
            return JsonResponse("""
                {
                  "count": 3,
                  "comments": [
                    { "cid": 1, "p": "2,5,16711680,uid", "m": "  top text  " },
                    { "cid": 2, "p": "0.5,4,16777215,uid", "m": "bottom" },
                    { "cid": 3, "p": "bad", "m": "skip" },
                    { "cid": 4, "p": "1,1,99999999,uid", "m": "" }
                  ]
                }
                """);
        });
        using var client = CreateClient(handler, appId: "app123", secret: "secret");
        var comments = await client.GetCommentsAsync(123);
        Assert.Equal(2, comments.Count);
        Assert.Equal(0.5, comments[0].TimeSec);
        Assert.Equal(DanmakuMode.Bottom, comments[0].Mode);
        Assert.Equal("bottom", comments[0].Text);
        Assert.Equal(2, comments[1].TimeSec);
        Assert.Equal(DanmakuMode.Top, comments[1].Mode);
        Assert.Equal(16711680, comments[1].Color);
        Assert.Equal("  top text  ", comments[1].Text);
        Assert.Equal(DanmakuSource.Dandanplay, comments[1].Source);
        Assert.Null(comments[1].FontSize);
    }

    [Fact]
    public async Task ClientSupportsProxyModeAndSearchEndpoints()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal("Bearer proxy-secret", Header(request, "Authorization"));
            Assert.Null(Header(request, "X-AppId"));
            Assert.Null(Header(request, "X-Signature"));
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/api/v2/search/anime" => JsonResponse("""
                    { "success": true, "animes": [
                        { "animeId": 10, "animeTitle": "番名", "type": "tvseries", "typeDescription": "TV",
                          "bangumiId": "400602", "imageUrl": "https://img/x.jpg", "startDate": "2024-04-01",
                          "episodeCount": 12, "rating": 8.2, "intro": "简介" },
                        { "animeId": 0, "animeTitle": "无效" }
                    ] }
                    """),
                "/api/v2/search/episodes" => JsonResponse("""
                    { "success": true, "animes": [
                        { "animeId": 20, "animeTitle": "TMDB 番", "type": "tvseries",
                          "episodes": [
                            { "episodeId": 201, "episodeTitle": "第1话", "episodeNumber": "1", "airDate": "2024-04-01" },
                            { "episodeId": 202, "episodeTitle": "第2话", "episodeNumber": 2 }
                          ] }
                    ] }
                    """),
                "/api/v2/bangumi/30" => JsonResponse("""
                    { "success": true, "bangumi": {
                        "animeId": 30, "animeTitle": "番", "imageUrl": "https://img/b.jpg",
                        "episodes": [ { "episodeId": 301, "episodeTitle": "第1话", "episodeNumber": "1" } ],
                        "relateds": [ { "animeId": 31, "animeTitle": "续作", "imageUrl": "https://img/r.jpg",
                                        "rating": 7.5, "startDate": "2025-01-01" } ]
                    } }
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        using var client = new DandanplayClient(
            appId: string.Empty,
            appSecret: string.Empty,
            httpClient: new HttpClient(handler),
            proxyApiKey: "proxy-secret",
            minRequestInterval: TimeSpan.Zero,
            unixTimeSeconds: () => 1700000000);

        var search = await client.SearchAnimeAsync("番 名");
        var anime = Assert.Single(search.Animes);
        Assert.Equal(10, anime.AnimeId);
        Assert.Equal("番名", anime.AnimeTitle);
        Assert.Equal("400602", anime.BangumiId);
        Assert.Equal(12, anime.EpisodeCount);
        Assert.Equal(8.2, anime.Rating);
        Assert.Equal("https://api.dandanplay.net/api/v2/search/anime?keyword=%E7%95%AA%20%E5%90%8D",
            handler.Requests[0].RequestUri!.AbsoluteUri);

        var episodes = await client.SearchEpisodesByTmdbAsync(55);
        var tmdbAnime = Assert.Single(episodes.Animes);
        Assert.Equal(2, tmdbAnime.Episodes.Count);
        Assert.Equal("1", tmdbAnime.Episodes[0].EpisodeNumber);
        Assert.Equal("2", tmdbAnime.Episodes[1].EpisodeNumber);
        Assert.Equal("55", handler.Requests[1].RequestUri!.Query.TrimStart('?').Split('=')[1]);

        var bangumi = await client.GetBangumiAsync(30);
        Assert.NotNull(bangumi.Bangumi);
        Assert.Equal("番", bangumi.Bangumi!.AnimeTitle);
        var related = Assert.Single(bangumi.Bangumi.Relateds);
        Assert.Equal(31, related.AnimeId);
        Assert.Equal(7.5, related.Rating);

        Assert.Empty((await client.SearchAnimeAsync(" ")).Animes);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ClientValidatesInputsErrorsOversizeAndDispose()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/404", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path.EndsWith("/500", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            if (path.EndsWith("/999", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new FixedLengthContent(5L * 1024 * 1024),
                };
            }
            return JsonResponse("not json");
        });

        Assert.Throws<ArgumentException>(() => new DandanplayClient("", "", new HttpClient(handler)));
        Assert.Throws<ArgumentException>(() => new DandanplayClient("a", "b", new HttpClient(handler), "ftp://x"));
        Assert.Throws<ArgumentException>(() => new DandanplayClient("a", "b", new HttpClient(handler),
            "https://user:pass@example.test"));

        using var client = CreateClient(handler, appId: "app123", secret: "secret");
        await Assert.ThrowsAsync<ArgumentException>(() => client.MatchAsync(" ", new string('a', 32), 1));
        await Assert.ThrowsAsync<ArgumentException>(() => client.MatchAsync("a.mkv", "bad", 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.MatchAsync("a.mkv", new string('a', 32), -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetCommentsAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SearchEpisodesByTmdbAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetBangumiAsync(0));

        var malformed = await Assert.ThrowsAsync<DandanplayApiException>(() => client.GetCommentsAsync(1));
        Assert.Null(malformed.StatusCode);
        var notFound = await Assert.ThrowsAsync<DandanplayApiException>(() => client.GetCommentsAsync(404));
        Assert.Equal(404, notFound.StatusCode);
        Assert.Contains("404", notFound.Message);
        var serverError = await Assert.ThrowsAsync<DandanplayApiException>(() => client.GetCommentsAsync(500));
        Assert.Equal(500, serverError.StatusCode);
        var oversize = await Assert.ThrowsAsync<DandanplayApiException>(() => client.GetCommentsAsync(999));
        Assert.NotNull(oversize);

        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetCommentsAsync(1));
    }

    [Fact]
    public async Task ClientMapsResponseStreamIOExceptionToApiException()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ThrowingContent(),
        });
        using var client = CreateClient(handler, appId: "app123", secret: "secret");
        var failure = await Assert.ThrowsAsync<DandanplayApiException>(() => client.SearchAnimeAsync("示例"));
        Assert.Contains("网络请求失败", failure.Message);
        Assert.Null(failure.StatusCode);
    }

    [Fact]
    public async Task DisposeWhileQueuedOnRequestGateCancelsBothRequests()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BlockingHandler(entered);
        var client = new DandanplayClient(
            "app123",
            "secret",
            httpClient: new HttpClient(handler),
            minRequestInterval: TimeSpan.FromSeconds(60),
            unixTimeSeconds: () => 1700000000);
        var first = client.SearchAnimeAsync("first");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = client.SearchAnimeAsync("second");
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => second);
        client.Dispose();
    }

    private static DandanplayClient CreateClient(
        HttpMessageHandler handler,
        string appId,
        string secret) =>
        new(
            appId,
            secret,
            httpClient: new HttpClient(handler),
            minRequestInterval: TimeSpan.Zero,
            unixTimeSeconds: () => 1700000000);

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class FixedLengthContent : HttpContent
    {
        private readonly long _length;

        public FixedLengthContent(long length)
        {
            _length = length;
            Headers.ContentLength = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }

    private sealed class ThrowingContent : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingReadStream());

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("connection reset"));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered;

        public BlockingHandler(TaskCompletionSource entered)
        {
            _entered = entered;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_responder(request));
        }
    }
}
