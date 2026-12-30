using System.Net;
using System.Net.Http;
using System.Text;
using UnUPlayer.App.Danmaku;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuServiceTests
{
    [Fact]
    public async Task LoadsMatchesFetchesCommentsAndUsesCacheOnSecondLoad()
    {
        var root = TestFiles.CreateDirectory("danmaku-service-");
        try
        {
            var handler = BuildHandler(commentStatus: HttpStatusCode.OK);
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(Path.Combine(root, "cache")));
            var config = new DanmakuMatchConfig([DanmakuMatchMethod.Hash]);
            var request = new DanmakuRequest(
                FileName: "a.mkv",
                UrlOrPath: "/media/a.mkv",
                Config: config,
                HashProvider: _ => Task.FromResult<(long, string)?>((123, new string('a', 32))));

            var first = await service.LoadAsync(request);
            Assert.NotNull(first.Match);
            Assert.Equal(900, first.Match!.EpisodeId);
            Assert.Equal(DanmakuMatchMethod.Hash, first.Match.MatchMethod);
            Assert.False(first.FromCache);
            Assert.Equal(2, first.Entries.Count);
            Assert.Equal(0.5, first.Entries[0].TimeSec);
            Assert.Equal("第一条", first.Entries[0].Text);
            Assert.Equal(2.0, first.Entries[1].TimeSec);
            Assert.Equal(
                ["POST /api/v2/match", "GET /api/v2/comment/900?withRelated=true&chConvert=1"],
                handler.Seen);

            handler.Seen.Clear();
            var second = await service.LoadAsync(request);
            Assert.NotNull(second.Match);
            Assert.True(second.FromCache);
            Assert.Equal(2, second.Entries.Count);
            Assert.Empty(handler.Seen);
            Assert.Equal(DanmakuMatchMethod.Hash, second.Match!.MatchMethod);
            Assert.False(File.Exists(DanmakuManualMatchCache.GetPath(root)));

            // 用户关闭哈希后不能命中旧映射，也不能改用文件名首项。
            var disabled = await service.LoadAsync(request with { Config = new DanmakuMatchConfig([]) });
            Assert.Null(disabled.Match);
            Assert.Empty(handler.Seen);
            // 结构化身份仍有优先权。该桩对 TMDB 返回 404，随后才允许使用缓存的哈希结果。
            var prioritized = await service.LoadAsync(request with
            {
                DatabaseTmdbId = 56,
                Config = new DanmakuMatchConfig([DanmakuMatchMethod.TmdbDatabase, DanmakuMatchMethod.Hash]),
            });
            Assert.True(prioritized.FromCache);
            Assert.Null(prioritized.Failure);
            Assert.Equal(["GET /api/v2/search/episodes?tmdbId=56"], handler.Seen);
            handler.Seen.Clear();
            await service.LoadAsync(request with { FileName = "renamed.mkv" });
            Assert.Equal(["POST /api/v2/match"], handler.Seen);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task LocalHashUsesOriginalNameAndSizeAndDoesNotGuessOnMiss()
    {
        var root = TestFiles.CreateDirectory("danmaku-local-match-");
        try
        {
            const string name = "[字幕组] 测试番剧 S01E11 第十一话~.mkv";
            var hash = new string('b', 32);
            const long size = 4_294_967_316L;
            string? payload = null;
            var matched = false;
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Get)
                    return JsonResponse("""{"comments":[{"p":"1.0,1,255,x","m":"弹幕"}]}""");
                payload = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(matched ? """{"isMatched":true,"matches":[{"episodeId":789}]}"""
                    : """{"isMatched":false,"matches":[{"episodeId":123}]}""");
            });
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(root));
            var request = new DanmakuRequest(name, Path.Combine(root, name),
                new DanmakuMatchConfig(DanmakuMatcher.ParseMatchOrder(DanmakuMatcher.DefaultMatchOrderText)),
                HashProvider: _ => Task.FromResult<(long, string)?>((size, hash)));
            var miss = await service.LoadAsync(request);
            Assert.Null(miss.Match);
            Assert.Null(miss.Failure);
            Assert.Equal(["POST /api/v2/match"], handler.Seen);
            using var json = System.Text.Json.JsonDocument.Parse(payload!);
            Assert.Equal(name, json.RootElement.GetProperty("fileName").GetString());
            Assert.Equal(size, json.RootElement.GetProperty("fileSize").GetInt64());
            Assert.Equal(hash, json.RootElement.GetProperty("fileHash").GetString());
            Assert.Equal("hashAndFileName", json.RootElement.GetProperty("matchMode").GetString());
            matched = true;
            handler.Seen.Clear();
            var result = await service.LoadAsync(request);
            Assert.Equal(789, result.Match!.EpisodeId);
            Assert.Equal(["POST /api/v2/match", "GET /api/v2/comment/789?withRelated=true&chConvert=1"], handler.Seen);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task HashRetryReusesFingerprintAndReportsTransportFailureSeparatelyFromMiss()
    {
        var root = TestFiles.CreateDirectory("danmaku-retry-");
        try
        {
            var hashes = 0;
            var calls = 0;
            var handler = new StubHandler(_ => (++calls) switch
            {
                1 => throw new TaskCanceledException("模拟传输超时"),
                2 => JsonResponse("""{"isMatched":true,"matches":[{"episodeId":87,"animeId":8}]}"""),
                3 => JsonResponse("""{"comments":[{"p":"1,1,255,u","m":"弹幕"}]}"""),
                _ => throw new HttpRequestException("secret"),
            });
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(root));
            var request = new DanmakuRequest("E1.mkv", "/E1.mkv", new DanmakuMatchConfig([DanmakuMatchMethod.Hash]),
                HashProvider: _ =>
                {
                    hashes++;
                    return Task.FromResult<(long, string)?>((123, new string('a', 32)));
                });
            var loaded = await service.LoadAsync(request);
            Assert.NotNull(loaded.Match);
            Assert.Null(loaded.Failure);
            Assert.Single(loaded.Entries);
            Assert.Equal(1, hashes);
            var failed = await service.LoadAsync(request with { FileName = "E2.mkv" });
            Assert.Null(failed.Match);
            Assert.NotNull(failed.Failure);
            Assert.DoesNotContain("secret", failed.Failure!.Message);
            Assert.Equal(2, hashes);
            Assert.Equal(5, calls);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task MatchRejectionsAndRetryAfterNeverTriggerImmediateRetry(int status)
    {
        var root = TestFiles.CreateDirectory("danmaku-rejected-");
        try
        {
            var handler = new StubHandler(_ =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)status);
                if (status == 503) response.Headers.TryAddWithoutValidation("Retry-After", "30");
                return response;
            });
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(root));
            var loaded = await service.LoadAsync(new DanmakuRequest("E1.mkv", "/E1.mkv",
                new DanmakuMatchConfig([DanmakuMatchMethod.Hash]),
                HashProvider: _ => Task.FromResult<(long, string)?>((123, new string('b', 32)))));
            Assert.Null(loaded.Match);
            Assert.Equal(status, loaded.Failure!.StatusCode);
            Assert.Single(handler.Seen);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CancelledHashReadCannotStartMatchingAfterItReturns()
    {
        var root = TestFiles.CreateDirectory("danmaku-cancel-hash-");
        try
        {
            using var cancellation = new CancellationTokenSource();
            var handler = BuildHandler(commentStatus: HttpStatusCode.OK);
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(root));
            var request = new DanmakuRequest("E1.mkv", "/E1.mkv",
                new DanmakuMatchConfig([DanmakuMatchMethod.Hash]), HashProvider: _ =>
                {
                    // 模拟不响应取消的底层读取在关闭弹幕后返回。
                    cancellation.Cancel();
                    return Task.FromResult<(long, string)?>((123, new string('a', 32)));
                });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadAsync(request, cancellation.Token));
            Assert.Empty(handler.Seen);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task HashRetryHonorsCancellation()
    {
        var root = TestFiles.CreateDirectory("danmaku-cancel-retry-");
        try
        {
            using var cancellation = new CancellationTokenSource();
            var handler = new StubHandler(_ =>
            {
                cancellation.Cancel();
                throw new HttpRequestException("断线");
            });
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(root));
            var request = new DanmakuRequest("E1.mkv", "/E1.mkv", new DanmakuMatchConfig([DanmakuMatchMethod.Hash]),
                HashProvider: _ => Task.FromResult<(long, string)?>((123, new string('b', 32))));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadAsync(request, cancellation.Token));
            Assert.Single(handler.Seen);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task SimultaneousCommentsKeepSourceOrderAfterCachingAndExpiredHashMatchesAreIgnored()
    {
        var root = TestFiles.CreateDirectory("danmaku-density-");
        try
        {
            var messages = Enumerable.Range(0, 60).Select(i => $"弹幕{i}").ToArray();
            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                comments = messages.Select(text => new { p = "5,1,255,x", m = text }),
            });
            using var client = CreateClient(new StubHandler(_ => JsonResponse(body)));
            var cache = new DanmakuCache(root);
            var service = new DanmakuService(client, cache);
            var request = new DanmakuRequest("", "", new DanmakuMatchConfig([]), ManualEpisodeId: 45);
            var loaded = await service.LoadAsync(request);
            var repeated = await service.LoadAsync(request);
            Assert.True(repeated.FromCache);
            Assert.Equal(messages, loaded.Entries.Select(entry => entry.Text));
            Assert.Equal(messages, repeated.Entries.Select(entry => entry.Text));

            var index = new DanmakuManualMatchCache(Path.Combine(root, "hash-matches.json"));
            index.Save("expired", new DanmakuManualMatchCacheEntry
            {
                EpisodeId = 45, MatchMethod = "hash",
                UpdatedAtMs = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds(),
            });
            Assert.Null(cache.FindHashMatch("expired"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task HandlesNoMatchCommentFailureCorruptCacheAndManualEpisode()
    {
        var root = TestFiles.CreateDirectory("danmaku-service-fail-");
        try
        {
            var cache = new DanmakuCache(Path.Combine(root, "cache"));
            var config = new DanmakuMatchConfig([DanmakuMatchMethod.Hash]);

            var noMatchHandler = BuildHandler(commentStatus: HttpStatusCode.OK);
            using (var client = CreateClient(noMatchHandler))
            {
                var service = new DanmakuService(client, cache);
                var none = await service.LoadAsync(new DanmakuRequest(
                    "a.mkv", "/media/a.mkv", config, PreferHash: true));
                Assert.Null(none.Match);
                Assert.Empty(none.Entries);
                Assert.False(none.FromCache);
                Assert.Empty(noMatchHandler.Seen);
            }

            var failHandler = BuildHandler(commentStatus: HttpStatusCode.InternalServerError);
            using (var client = CreateClient(failHandler))
            {
                var service = new DanmakuService(client, cache);
                var request = new DanmakuRequest(
                    "a.mkv", "/media/a.mkv", config,
                    HashProvider: _ => Task.FromResult<(long, string)?>((123, new string('a', 32))));
                var failed = await service.LoadAsync(request);
                Assert.NotNull(failed.Match);
                Assert.Empty(failed.Entries);
                Assert.False(failed.FromCache);
                Assert.NotNull(failed.Failure);
                Assert.Equal(500, failed.Failure!.StatusCode);
                Assert.Equal(2, failHandler.Seen.Count);
                var retry = await service.LoadAsync(request);
                Assert.NotNull(retry.Match);
                Assert.Empty(retry.Entries);
                Assert.Equal(4, failHandler.Seen.Count);

                // 损坏缓存回退重新拉取并写回有效缓存。
                var cachePath = cache.GetCachePath("dd:900");
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                await File.WriteAllTextAsync(cachePath, "{broken");
            }

            var okHandler = BuildHandler(commentStatus: HttpStatusCode.OK);
            using (var client = CreateClient(okHandler))
            {
                var service = new DanmakuService(client, cache);
                var request = new DanmakuRequest(
                    "a.mkv", "/media/a.mkv", config,
                    HashProvider: _ => Task.FromResult<(long, string)?>((123, new string('a', 32))));
                var recovered = await service.LoadAsync(request);
                Assert.False(recovered.FromCache);
                Assert.Equal(2, recovered.Entries.Count);
                var cached = await service.LoadAsync(request);
                Assert.True(cached.FromCache);
            }

            var manualHandler = BuildHandler(commentStatus: HttpStatusCode.OK);
            using (var client = CreateClient(manualHandler))
            {
                var service = new DanmakuService(client, cache);
                var manual = await service.LoadAsync(new DanmakuRequest(
                    "a.mkv",
                    "/media/a.mkv",
                    new DanmakuMatchConfig([]),
                    ManualEpisodeId: 555,
                    CacheKey: "manual:555"));
                Assert.NotNull(manual.Match);
                Assert.Equal(555, manual.Match!.EpisodeId);
                Assert.Equal(DanmakuMatchMethod.Manual, manual.Match.MatchMethod);
                Assert.Null(manual.Failure);
                Assert.Equal(["GET /api/v2/comment/555?withRelated=true&chConvert=1"], manualHandler.Seen);
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.LoadAsync(new DanmakuRequest(
                    "a.mkv", "/media/a.mkv", new DanmakuMatchConfig([]), ManualEpisodeId: 0)));
            }
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManualEpisodeApiFailureReportsFailureInsteadOfEmptySuccess()
    {
        var root = TestFiles.CreateDirectory("danmaku-service-manual-fail-");
        try
        {
            var handler = BuildHandler(commentStatus: HttpStatusCode.ServiceUnavailable);
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(Path.Combine(root, "cache")));
            var result = await service.LoadAsync(new DanmakuRequest(
                "a.mkv",
                "/media/a.mkv",
                new DanmakuMatchConfig([]),
                ManualEpisodeId: 556));
            Assert.NotNull(result.Match);
            Assert.Equal(556, result.Match!.EpisodeId);
            Assert.Equal(DanmakuMatchMethod.Manual, result.Match.MatchMethod);
            Assert.Empty(result.Entries);
            Assert.False(result.FromCache);
            Assert.NotNull(result.Failure);
            Assert.Equal(503, result.Failure!.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(result.Failure.Message));
            Assert.Equal(["GET /api/v2/comment/556?withRelated=true&chConvert=1"], handler.Seen);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManualRefreshKeepsPreviousCommentsUntilNonemptyReplacementArrives()
    {
        var root = TestFiles.CreateDirectory("danmaku-refresh-");
        try
        {
            var cache = new DanmakuCache(root);
            await cache.WriteAsync("dd:55", [new DanmakuEntry(0, DanmakuMode.Scroll, 1, "原弹幕", DanmakuSource.Dandanplay)]);
            var phase = 0;
            var handler = new StubHandler(_ => (++phase) switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                2 => JsonResponse("""{"comments":[]}"""),
                _ => JsonResponse("""{"comments":[{"p":"1,1,255,u","m":"新弹幕"}]}"""),
            });
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, cache);
            var original = new DanmakuRequest("", "", new DanmakuMatchConfig([]), ManualEpisodeId: 55);
            var refresh = original with { RefreshComments = true };
            Assert.NotNull((await service.LoadAsync(refresh)).Failure);
            Assert.Equal("原弹幕", Assert.Single((await service.LoadAsync(original)).Entries).Text);
            Assert.Empty((await service.LoadAsync(refresh)).Entries);
            Assert.Equal("原弹幕", Assert.Single((await service.LoadAsync(original)).Entries).Text);
            Assert.Equal("新弹幕", Assert.Single((await service.LoadAsync(refresh)).Entries).Text);
            Assert.Equal("新弹幕", Assert.Single((await service.LoadAsync(original)).Entries).Text);
            Assert.Equal(3, handler.Seen.Count);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CommentStreamFailureReturnsEmptyEntriesWithoutThrowing()
    {
        var root = TestFiles.CreateDirectory("danmaku-service-stream-");
        try
        {
            var handler = new StubHandler(request =>
            {
                Assert.Equal("/api/v2/comment/777", request.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ThrowingContent(),
                };
            });
            using var client = CreateClient(handler);
            var service = new DanmakuService(client, new DanmakuCache(Path.Combine(root, "cache")));
            var result = await service.LoadAsync(new DanmakuRequest(
                "a.mkv",
                "/media/a.mkv",
                new DanmakuMatchConfig([]),
                ManualEpisodeId: 777));
            Assert.NotNull(result.Match);
            Assert.Equal(777, result.Match!.EpisodeId);
            Assert.Empty(result.Entries);
            Assert.False(result.FromCache);
            Assert.NotNull(result.Failure);
            Assert.Null(result.Failure!.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(result.Failure.Message));
            Assert.Single(handler.Seen);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private static DandanplayClient CreateClient(HttpMessageHandler handler) =>
        new(
            "app123",
            "secret",
            httpClient: new HttpClient(handler),
            minRequestInterval: TimeSpan.Zero,
            unixTimeSeconds: () => 1700000000);

    private static StubHandler BuildHandler(HttpStatusCode commentStatus) => new(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v2/match")
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains(new string('a', 32), StringComparison.Ordinal))
            {
                return JsonResponse("""
                    { "isMatched": true, "matches": [
                        { "episodeId": 900, "animeId": 800, "animeTitle": "番", "episodeTitle": "第1话", "shift": 0 }
                    ] }
                    """);
            }
            return JsonResponse("""{ "isMatched": false, "matches": [] }""");
        }
        if (path.StartsWith("/api/v2/comment/", StringComparison.Ordinal))
        {
            if (commentStatus != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(commentStatus);
            }
            return JsonResponse("""
                { "count": 2, "comments": [
                    { "cid": 1, "p": "2.0,1,255,uid", "m": "第二条" },
                    { "cid": 2, "p": "0.5,5,16711680,uid", "m": "第一条" }
                ] }
                """);
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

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
