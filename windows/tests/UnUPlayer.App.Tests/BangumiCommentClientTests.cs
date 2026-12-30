using System.Net;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiCommentClientTests
{
    [Fact]
    public async Task GetSubjectCommentsSendsExpectedRequestAndParsesPage()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(
                "https://next.bgm.tv/p1/subjects/400602/comments?limit=20&offset=40",
                request.RequestUri!.AbsoluteUri);
            Assert.Contains("application/json", request.Headers.Accept.ToString());
            Assert.StartsWith("UnU-Player/", request.Headers.UserAgent.ToString());
            return JsonResponse("""
                {
                  "data": [
                    {
                      "id": 101,
                      "comment": "[b]不错[/b]",
                      "user": { "id": 7, "username": "u", "nickname": "昵称", "sign": "签名" },
                      "rate": 9,
                      "type": 2,
                      "updatedAt": 1710000000
                    },
                    {
                      "id": 102,
                      "comment": "[img]https://lain.bgm.tv/a.png[/img]图",
                      "user": { "id": 8, "username": "user2" },
                      "rate": 11,
                      "type": 0,
                      "updated_at": 123
                    },
                    { "id": 102, "comment": "重复", "user": { "id": 9, "username": "dup" } },
                    { "id": 103, "comment": " \r\n ", "user": { "id": 10, "username": "blank" } },
                    { "id": 0, "comment": "坏 id" },
                    {
                      "id": 104,
                      "comment": "[mask]剧透[/mask]总结",
                      "rate": 0,
                      "type": 6,
                      "updatedAt": -5
                    }
                  ],
                  "total": 105
                }
                """);
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var page = await client.GetSubjectCommentsAsync(400602, 20, 40);

        Assert.Equal(105, page.Total);
        Assert.Equal(40, page.Offset);
        Assert.Equal(20, page.Limit);
        Assert.True(page.HasMore);
        Assert.Equal(60, page.NextOffset);
        Assert.Equal([101, 102, 104], page.Comments.Select(comment => comment.Id));

        var first = page.Comments[0];
        Assert.Equal("不错", first.Content);
        Assert.NotNull(first.RichContent);
        var firstStyled = Assert.IsType<BangumiRichTextNode.Styled>(first.RichContent!.Nodes[0]);
        Assert.Equal(BangumiTextStyle.Bold, firstStyled.Style);
        Assert.Equal(7, first.Author.Id);
        Assert.Equal("u", first.Author.Username);
        Assert.Equal("昵称", first.Author.Nickname);
        Assert.Equal("签名", first.Author.Signature);
        Assert.Equal("昵称", first.Author.DisplayName);
        Assert.Equal(9, first.Rating);
        Assert.Equal(2, first.CollectType);
        Assert.Equal(1710000000, first.UpdatedAtSeconds);

        var second = page.Comments[1];
        Assert.Equal("[图片]图", second.Content);
        Assert.NotNull(second.RichContent);
        Assert.Contains(
            second.RichContent!.Nodes,
            node => node is BangumiRichTextNode.ImagePlaceholder { Url: "https://lain.bgm.tv/a.png" });
        Assert.Equal("user2", second.Author.DisplayName);
        Assert.Null(second.Rating);
        Assert.Null(second.CollectType);
        Assert.Equal(123, second.UpdatedAtSeconds);

        var third = page.Comments[2];
        Assert.Equal("[剧透内容]总结", third.Content);
        Assert.Equal(0, third.Author.Id);
        Assert.Equal("Bangumi 用户", third.Author.DisplayName);
        Assert.Null(third.Author.Signature);
        Assert.Null(third.Rating);
        Assert.Null(third.CollectType);
        Assert.Equal(0, third.UpdatedAtSeconds);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ParsesAuthorAvatarWithPolicyFallback()
    {
        var handler = new StubHandler(_ => JsonResponse("""
            {
              "data": [
                {
                  "id": 1,
                  "comment": "a",
                  "user": {
                    "id": 7,
                    "avatar": {
                      "small": "https://lain.bgm.tv/pic/user/s/7.jpg",
                      "medium": "https://lain.bgm.tv/pic/user/m/7.jpg",
                      "large": "https://lain.bgm.tv/pic/user/l/7.jpg"
                    }
                  }
                },
                {
                  "id": 2,
                  "comment": "b",
                  "user": {
                    "id": 8,
                    "avatar": {
                      "small": "http://lain.bgm.tv/pic/user/s/8.jpg",
                      "medium": "https://lain.bgm.tv/pic/user/m/8.jpg",
                      "large": "https://evil.example.test/l.jpg"
                    }
                  }
                },
                {
                  "id": 3,
                  "comment": "c",
                  "user": {
                    "id": 9,
                    "avatar": {
                      "small": "https://lain.bgm.tv/pic/user/s/9.jpg#fragment",
                      "medium": "https://lain.bgm.tv:8443/pic/user/m/9.jpg",
                      "large": "https://lain.bgm.tv/pic/user/l/9.jpg\n"
                    }
                  }
                },
                { "id": 4, "comment": "d", "user": { "id": 10, "avatar": "not-object" } },
                {
                  "id": 5,
                  "comment": "e",
                  "user": {
                    "id": 11,
                    "avatar": {
                      "small": "https://lain.bgm.tv/pic/user/s/11.jpg ",
                      "medium": " https://lain.bgm.tv/pic/user/m/11.jpg?r=1 "
                    }
                  }
                },
                { "id": 6, "comment": "f", "user": { "id": 12 } }
              ],
              "total": 6
            }
            """));
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var page = await client.GetSubjectCommentsAsync(1);
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/s/7.jpg",
            page.Comments[0].Author.AvatarUrl);
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/m/8.jpg",
            page.Comments[1].Author.AvatarUrl);
        Assert.Null(page.Comments[2].Author.AvatarUrl);
        Assert.Null(page.Comments[3].Author.AvatarUrl);
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/s/11.jpg",
            page.Comments[4].Author.AvatarUrl);
        Assert.Null(page.Comments[5].Author.AvatarUrl);
    }

    [Fact]
    public async Task ClampsPagingAndMapsStatusesErrorsAndInvalidContracts()
    {
        var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            var subjectId = uri.AbsolutePath.Split('/')[^2];
            if (subjectId == "1") return JsonResponse("""{ "data": [], "total": 0 }""");
            if (subjectId == "2") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (subjectId == "3") return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (subjectId == "4") return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new OversizeContent(BangumiCommentClient.MaxResponseBytes + 1),
            };
            if (subjectId == "5") return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("plain text", Encoding.UTF8, "text/plain"),
            };
            if (subjectId == "6") return JsonResponse("not json");
            if (subjectId == "7") return JsonResponse("""{ "data": [], "total": -1 }""");
            if (subjectId == "8") return JsonResponse("""{ "data": [], "total": 1, "extra": true }""");
            if (subjectId == "9") return JsonResponse("""{ "data": [""" + string.Join(',', Enumerable.Repeat("""{"id": 1, "comment": "x"}""", 51)) + """], "total": 51 }""");
            if (subjectId == "10") throw new HttpRequestException("boom");
            return JsonResponse("""{ "data": [], "total": 0 }""");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetSubjectCommentsAsync(0));
        var clamped = await client.GetSubjectCommentsAsync(1, limit: 999, offset: -5);
        Assert.Empty(clamped.Comments);
        Assert.Equal(0, clamped.Total);
        Assert.False(clamped.HasMore);
        Assert.Equal(0, clamped.NextOffset);
        Assert.Contains("limit=50&offset=0", handler.Requests[0].RequestUri!.Query);

        var notFound = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(2));
        Assert.Equal(404, notFound.StatusCode);
        Assert.Contains("HTTP 404", notFound.Message);
        var serverError = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(3));
        Assert.Equal(500, serverError.StatusCode);
        var oversize = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(4));
        Assert.Contains("过大", oversize.Message);
        var nonJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(5));
        Assert.Contains("非 JSON", nonJson.Message);
        var invalidJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(6));
        Assert.Contains("解析失败", invalidJson.Message);
        var invalidTotal = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(7));
        Assert.Contains("格式无效", invalidTotal.Message);
        var extraFields = await client.GetSubjectCommentsAsync(8);
        Assert.Equal(1, extraFields.Total);
        Assert.Empty(extraFields.Comments);
        var tooMany = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(9));
        Assert.Contains("格式无效", tooMany.Message);
        var network = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectCommentsAsync(10));
        Assert.Contains("网络请求失败", network.Message);
        Assert.Null(network.StatusCode);

        using var canceledClient = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledClient.GetSubjectCommentsAsync(1, ct: cts.Token));
    }

    [Fact]
    public async Task SeparateDefaultClientsShareRequestThrottle()
    {
        var timestamps = new List<long>();
        var handler = new StubHandler(_ =>
        {
            timestamps.Add(Environment.TickCount64);
            return JsonResponse("""{ "data": [], "total": 0 }""");
        });
        using var handlerScope = handler;
        using var http1 = new HttpClient(handler, disposeHandler: false);
        using var http2 = new HttpClient(handler, disposeHandler: false);
        using var first = new BangumiCommentClient(http1);
        using var second = new BangumiCommentClient(http2);
        await first.GetSubjectCommentsAsync(1);
        await second.GetSubjectCommentsAsync(1);
        Assert.Equal(2, timestamps.Count);
        Assert.True(timestamps[1] - timestamps[0] >= 150, $"请求间隔过短: {timestamps[1] - timestamps[0]}ms");
    }

    [Fact]
    public async Task MapsTimeoutAndDisposalWithoutWaitingForServer()
    {
        using var timeoutHandler = new BlockingHandler();
        using var timeoutHttp = new HttpClient(timeoutHandler);
        using var timeoutClient = new BangumiCommentClient(
            timeoutHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(50));
        var timeout = await Assert.ThrowsAsync<BangumiCommentApiException>(() => timeoutClient.GetSubjectCommentsAsync(1));
        Assert.Contains("超时", timeout.Message);

        using var blockingHandler = new BlockingHandler();
        using var blockingHttp = new HttpClient(blockingHandler);
        var disposeClient = new BangumiCommentClient(blockingHttp, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var pending = disposeClient.GetSubjectCommentsAsync(1);
        await blockingHandler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        disposeClient.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposeClient.GetSubjectCommentsAsync(1));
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

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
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
            return JsonResponse("{}");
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
}
