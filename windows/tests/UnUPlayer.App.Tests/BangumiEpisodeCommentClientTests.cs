using System.Net;
using System.Text;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiEpisodeCommentClientTests
{
    [Fact]
    public async Task GetEpisodeCommentsSendsExpectedRequestAndParsesThreads()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(
                "https://next.bgm.tv/p1/episodes/1670640/comments",
                request.RequestUri!.AbsoluteUri);
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            Assert.StartsWith("UnU-Player/", request.Headers.UserAgent.ToString());
            return JsonResponse("""
                [
                  {
                    "id": 10,
                    "mainID": 1670640,
                    "creatorID": 8,
                    "content": "主楼 [b]粗体[/b] [spoiler]秘密[/spoiler]",
                    "createdAt": 1710000000,
                    "user": {
                      "id": 8,
                      "username": "u",
                      "nickname": "甲",
                      "sign": "签名",
                      "avatar": { "small": "https://lain.bgm.tv/pic/user/s/8.jpg" }
                    },
                    "replies": [
                      {
                        "id": 12,
                        "mainID": 1670640,
                        "creatorID": 10,
                        "content": "后回复并指 11",
                        "createdAt": 1710000020,
                        "relatedID": 11,
                        "user": {
                          "id": 10,
                          "nickname": "后",
                          "avatar": {
                            "small": "http://lain.bgm.tv/pic/user/s/10.jpg",
                            "medium": "https://lain.bgm.tv/pic/user/m/10.jpg"
                          }
                        }
                      },
                      {
                        "id": 11,
                        "mainID": 1670640,
                        "creatorID": 9,
                        "content": "回复主楼",
                        "createdAt": 1710000010,
                        "relatedID": 10,
                        "user": { "id": 9, "nickname": "前" }
                      },
                      { "id": 12, "mainID": 1670640, "content": "重复回复" },
                      { "id": 13, "mainID": 1670640, "content": "缺失用户且不可达", "relatedID": 999 },
                      {
                        "id": 15,
                        "mainID": 1670640,
                        "content": "自指回复",
                        "relatedID": 15,
                        "user": { "id": 11, "nickname": "自" }
                      }
                    ],
                    "reactions": [
                      { "value": 1, "users": [{}, {}] },
                      { "value": 2, "users": [{}] }
                    ]
                  },
                  { "id": 10, "mainID": 1670640, "content": "重复主楼" },
                  { "id": 0, "mainID": 1670640, "content": "非法主楼" },
                  { "id": "bad", "mainID": 1670640, "content": "坏主楼" },
                  {
                    "id": 14,
                    "mainID": 1670640,
                    "content": "",
                    "creator": { "id": 7, "nickname": "丙" },
                    "replies": []
                  }
                ]
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        var threads = await client.GetEpisodeCommentsAsync(1670640);

        Assert.Equal([10L, 14L], threads.Select(thread => thread.Id));
        var main = threads[0];
        Assert.Equal(8, main.Author.Id);
        Assert.Equal("甲", main.Author.DisplayName);
        Assert.Equal("签名", main.Author.Signature);
        Assert.Equal("https://lain.bgm.tv/pic/user/s/8.jpg", main.Author.AvatarUrl);
        Assert.Equal(1710000000, main.CreatedAtSeconds);
        Assert.Equal("主楼 粗体 [剧透内容]", main.Content);
        Assert.NotNull(main.RichContent);
        Assert.True(main.RichContent!.HasSpoiler);
        Assert.Contains(
            main.RichContent.Nodes,
            node => node is BangumiRichTextNode.Styled { Style: BangumiTextStyle.Bold });
        Assert.Equal(3, main.ReactionCount);
        Assert.Equal([12L, 11L, 13L, 15L], main.Replies.Select(reply => reply.Id));
        Assert.NotNull(main.Replies[0].RichContent);
        Assert.Equal("后回复并指 11", main.Replies[0].RichContent!.PlainText());
        Assert.Equal(11, main.Replies[0].RelatedCommentId);
        Assert.Equal("前", main.Replies[0].ReplyToAuthorName);
        Assert.Equal("https://lain.bgm.tv/pic/user/m/10.jpg", main.Replies[0].Author.AvatarUrl);
        Assert.Equal(10, main.Replies[1].RelatedCommentId);
        Assert.Null(main.Replies[1].ReplyToAuthorName);
        Assert.Equal(999, main.Replies[2].RelatedCommentId);
        Assert.Null(main.Replies[2].ReplyToAuthorName);
        Assert.Equal("Bangumi 用户", main.Replies[2].Author.DisplayName);
        Assert.Equal(15, main.Replies[3].RelatedCommentId);
        Assert.Null(main.Replies[3].ReplyToAuthorName);
        Assert.Equal("自", main.Replies[3].Author.DisplayName);
        Assert.Equal(7, threads[1].Author.Id);
        Assert.Equal("丙", threads[1].Author.DisplayName);
        Assert.Equal(string.Empty, threads[1].Content);
        Assert.Empty(threads[1].Replies);
        Assert.Equal(0, threads[1].ReactionCount);
    }

    [Fact]
    public async Task EpisodeCommentsValidateMainIdContractAndEmptyResponse()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/episodes/1/comments")) return JsonResponse("[]");
            if (path.EndsWith("/episodes/2/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": 999, "content": "错误集" }]""");
            }
            if (path.EndsWith("/episodes/3/comments"))
            {
                return JsonResponse("""
                    [{
                      "id": 1,
                      "mainID": 3,
                      "content": "主楼",
                      "replies": [{ "id": 2, "mainID": 999, "content": "跨集回复" }]
                    }]
                    """);
            }
            if (path.EndsWith("/episodes/4/comments"))
            {
                return JsonResponse("""[{ "id": 1, "content": "缺 mainID" }]""");
            }
            if (path.EndsWith("/episodes/5/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": "5", "content": "错类型" }]""");
            }
            if (path.EndsWith("/episodes/6/comments"))
            {
                return JsonResponse("""
                    [{
                      "id": 1,
                      "mainID": 6,
                      "content": "主楼",
                      "replies": [{ "id": 2, "main_id": 6, "content": "别名 mainID" }]
                    }]
                    """);
            }
            if (path.EndsWith("/episodes/7/comments")) return JsonResponse("""{ "bad": true }""");
            if (path.EndsWith("/episodes/8/comments")) return JsonResponse("not json");
            if (path.EndsWith("/episodes/9/comments"))
            {
                return JsonResponse("""
                    [
                      { "id": 1, "mainID": 9, "content": "首次" },
                      { "id": 1, "mainID": 999, "content": "重复项 mainID 错误" }
                    ]
                    """);
            }
            if (path.EndsWith("/episodes/10/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": 0, "content": "零 mainID" }]""");
            }
            if (path.EndsWith("/episodes/11/comments"))
            {
                return JsonResponse("""[{ "id": 1, "mainID": -1, "content": "负 mainID" }]""");
            }
            if (path.EndsWith("/episodes/12/comments"))
            {
                return JsonResponse("""
                    [{ "id": 1, "mainID": 12, "replies": [{ "id": 2, "mainID": 0, "content": "回复零" }] }]
                    """);
            }
            if (path.EndsWith("/episodes/13/comments"))
            {
                return JsonResponse("""
                    [{ "id": 1, "mainID": 13, "replies": [{ "id": 2, "mainID": -13, "content": "回复负" }] }]
                    """);
            }
            if (path.EndsWith("/episodes/14/comments"))
            {
                return JsonResponse("""
                    [{
                      "id": 1,
                      "main_id": 14,
                      "content": "线程别名",
                      "user": { "id": 1, "nickname": "甲" },
                      "reactions": [
                        { "users": [{}, {}, {}] },
                        { "users": "bad" },
                        { "users": [{}, {}] },
                        { "value": 1 }
                      ]
                    }]
                    """);
            }
            if (path.EndsWith("/episodes/15/comments"))
            {
                return JsonResponse("""
                    [{ "id": 1, "mainID": 15, "replies": [{ "id": 2, "content": "回复缺 mainID" }] }]
                    """);
            }
            if (path.EndsWith("/episodes/16/comments"))
            {
                return JsonResponse("""
                    [{ "id": 1, "mainID": 16, "replies": [{ "id": 2, "mainID": "16", "content": "回复类型错误" }] }]
                    """);
            }
            if (path.EndsWith("/episodes/17/comments"))
            {
                return JsonResponse("""
                    [{
                      "id": 1,
                      "mainID": 17,
                      "content": "主楼",
                      "user": { "id": 1, "nickname": "甲" },
                      "replies": [
                        {
                          "id": 2,
                          "mainID": 17,
                          "content": "别名指主楼",
                          "related_id": 1,
                          "user": { "id": 2, "nickname": "乙" }
                        },
                        {
                          "id": 3,
                          "mainID": 17,
                          "content": "负 relatedID",
                          "relatedID": -5,
                          "user": { "id": 3, "nickname": "丙" }
                        }
                      ]
                    }]
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetEpisodeCommentsAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetEpisodeCommentsAsync(-1));
        Assert.Empty(await client.GetEpisodeCommentsAsync(1));

        var threadMismatch = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(2));
        Assert.Contains("mainID 不一致", threadMismatch.Message);
        var replyMismatch = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(3));
        Assert.Contains("mainID 不一致", replyMismatch.Message);
        var missingMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(4));
        Assert.Contains("格式无效", missingMainId.Message);
        var invalidMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(5));
        Assert.Contains("格式无效", invalidMainId.Message);
        var aliased = await client.GetEpisodeCommentsAsync(6);
        Assert.Equal(2, Assert.Single(Assert.Single(aliased).Replies).Id);
        var wrongRootShape = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(7));
        Assert.Contains("格式无效", wrongRootShape.Message);
        var invalidJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(8));
        Assert.Contains("解析失败", invalidJson.Message);
        var duplicateMismatch = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(9));
        Assert.Contains("mainID 不一致", duplicateMismatch.Message);
        var zeroThreadMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(10));
        Assert.Contains("mainID 不一致", zeroThreadMainId.Message);
        var negativeThreadMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(11));
        Assert.Contains("mainID 不一致", negativeThreadMainId.Message);
        var zeroReplyMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(12));
        Assert.Contains("mainID 不一致", zeroReplyMainId.Message);
        var negativeReplyMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(13));
        Assert.Contains("mainID 不一致", negativeReplyMainId.Message);
        var aliasedThread = Assert.Single(await client.GetEpisodeCommentsAsync(14));
        Assert.Equal(1, aliasedThread.Id);
        Assert.Equal("线程别名", aliasedThread.Content);
        Assert.Equal(5, aliasedThread.ReactionCount);
        var missingReplyMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(15));
        Assert.Contains("格式无效", missingReplyMainId.Message);
        var invalidReplyMainId = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(16));
        Assert.Contains("格式无效", invalidReplyMainId.Message);
        var replyRelations = Assert.Single(await client.GetEpisodeCommentsAsync(17));
        Assert.Equal([2L, 3L], replyRelations.Replies.Select(reply => reply.Id));
        Assert.Equal(1, replyRelations.Replies[0].RelatedCommentId);
        Assert.Null(replyRelations.Replies[0].ReplyToAuthorName);
        Assert.Equal(0, replyRelations.Replies[1].RelatedCommentId);
        Assert.Null(replyRelations.Replies[1].ReplyToAuthorName);
    }

    [Fact]
    public async Task EpisodeCommentsClassifyTransportErrorsOversizeTimeoutDisposeAndCancellation()
    {
        StreamOversizeContent? countingOversize = null;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/episodes/11/comments")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/episodes/12/comments"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("plain text", Encoding.UTF8, "text/plain"),
                };
            }
            if (path.EndsWith("/episodes/13/comments"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new OversizeContent(BangumiCommentClient.MaxEpisodeCommentsResponseBytes + 1),
                };
            }
            if (path.EndsWith("/episodes/14/comments"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamOversizeContent(BangumiCommentClient.MaxEpisodeCommentsResponseBytes + 1),
                };
            }
            if (path.EndsWith("/episodes/15/comments")) return JsonResponse("not json");
            if (path.EndsWith("/episodes/16/comments"))
            {
                countingOversize = new StreamOversizeContent(BangumiCommentClient.MaxEpisodeCommentsResponseBytes * 4);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = countingOversize };
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        var notFound = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(11));
        Assert.Equal(404, notFound.StatusCode);
        Assert.Contains("HTTP 404", notFound.Message);
        var nonJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(12));
        Assert.Contains("非 JSON", nonJson.Message);
        var declaredOversize = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(13));
        Assert.Contains("过大", declaredOversize.Message);
        var streamedOversize = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(14));
        Assert.Contains("过大", streamedOversize.Message);
        var invalidJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(15));
        Assert.Contains("解析失败", invalidJson.Message);
        var limitedStreamError = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetEpisodeCommentsAsync(16));
        Assert.Contains("过大", limitedStreamError.Message);
        Assert.NotNull(countingOversize);
        var maxReads = (int)(BangumiCommentClient.MaxEpisodeCommentsResponseBytes / (16 * 1024)) + 2;
        Assert.InRange(countingOversize!.ReadCalls, 1, maxReads);
        Assert.InRange(
            countingOversize.BytesRead,
            1,
            BangumiCommentClient.MaxEpisodeCommentsResponseBytes + 16 * 1024);

        using var timeoutHandler = new BlockingHandler();
        using var timeoutHttp = new HttpClient(timeoutHandler);
        using var timeoutClient = new BangumiCommentClient(
            timeoutHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(50));
        var timeout = await Assert.ThrowsAsync<BangumiCommentApiException>(() => timeoutClient.GetEpisodeCommentsAsync(1));
        Assert.Contains("超时", timeout.Message);

        using var cancelHandler = new BlockingHandler();
        using var cancelHttp = new HttpClient(cancelHandler);
        using var cancelClient = new BangumiCommentClient(cancelHttp, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        using var cancelCts = new CancellationTokenSource();
        var pendingCancel = cancelClient.GetEpisodeCommentsAsync(1, cancelCts.Token);
        await cancelHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingCancel);

        using var disposeHandler = new BlockingHandler();
        using var disposeHttp = new HttpClient(disposeHandler);
        var disposeClient = new BangumiCommentClient(disposeHttp, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var pendingDispose = disposeClient.GetEpisodeCommentsAsync(1);
        await disposeHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        disposeClient.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pendingDispose);

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        using var canceledClient = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => canceledClient.GetEpisodeCommentsAsync(1, canceledCts.Token));
    }

    [Fact]
    public async Task SeparateEpisodeClientsShareRequestThrottle()
    {
        var timestamps = new List<long>();
        var handler = new StubHandler(_ =>
        {
            timestamps.Add(Environment.TickCount64);
            return JsonResponse("[]");
        });
        using var handlerScope = handler;
        using var http1 = new HttpClient(handler, disposeHandler: false);
        using var http2 = new HttpClient(handler, disposeHandler: false);
        using var first = new BangumiCommentClient(http1);
        using var second = new BangumiCommentClient(http2);
        await first.GetEpisodeCommentsAsync(1);
        await second.GetEpisodeCommentsAsync(1);
        await first.GetEpisodeCommentsAsync(2);
        Assert.Equal(3, timestamps.Count);
        for (var index = 1; index < timestamps.Count; index++)
        {
            var gap = timestamps[index] - timestamps[index - 1];
            Assert.True(gap >= 150, $"请求间隔过短: {gap}ms");
        }
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return JsonResponse("[]");
        }
    }

    private sealed class OversizeContent : HttpContent
    {
        public OversizeContent(long length)
        {
            Headers.ContentLength = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = Headers.ContentLength ?? 0;
            return true;
        }
    }

    private sealed class StreamOversizeContent : HttpContent
    {
        private readonly long _length;
        private OversizeReadStream? _readStream;

        public StreamOversizeContent(long length)
        {
            _length = length;
        }

        public int ReadCalls => _readStream?.ReadCalls ?? 0;

        public long BytesRead => _readStream?.BytesRead ?? 0;

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var buffer = new byte[64 * 1024];
            var remaining = _length;
            while (remaining > 0)
            {
                var count = (int)Math.Min(buffer.Length, remaining);
                await stream.WriteAsync(buffer.AsMemory(0, count));
                remaining -= count;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            _readStream = new OversizeReadStream(_length);
            return Task.FromResult<Stream>(_readStream);
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _readStream = new OversizeReadStream(_length);
            return Task.FromResult<Stream>(_readStream);
        }
    }

    private sealed class OversizeReadStream : Stream
    {
        private long _remaining;

        public OversizeReadStream(long length)
        {
            _remaining = length;
        }

        public int ReadCalls { get; private set; }

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, _remaining);
            if (read <= 0) return 0;
            ReadCalls++;
            BytesRead += read;
            Array.Clear(buffer, offset, read);
            _remaining -= read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, _remaining);
            if (read <= 0) return ValueTask.FromResult(0);
            ReadCalls++;
            BytesRead += read;
            buffer.Span[..read].Clear();
            _remaining -= read;
            return ValueTask.FromResult(read);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
