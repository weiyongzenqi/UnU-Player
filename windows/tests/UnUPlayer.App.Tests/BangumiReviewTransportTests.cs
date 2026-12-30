using System.Net;
using System.Text;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiReviewTransportTests
{
    [Fact]
    public async Task ReviewRequestsClassifyHttpStreamingOversizeTimeoutDisposeAndCancellation()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/subjects/1/reviews")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/subjects/2/reviews"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("plain text", Encoding.UTF8, "text/plain"),
                };
            }
            if (path.EndsWith("/subjects/3/reviews"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new OversizeContent(BangumiCommentClient.MaxResponseBytes + 1),
                };
            }
            if (path.EndsWith("/subjects/4/reviews"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamOversizeContent(BangumiCommentClient.MaxResponseBytes + 1),
                };
            }
            if (path.EndsWith("/subjects/5/reviews")) return JsonResponse("not json");
            if (path.EndsWith("/blogs/6"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "text/plain"),
                };
            }
            if (path.EndsWith("/blogs/7"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamOversizeContent(BangumiCommentClient.MaxReviewDetailResponseBytes + 1),
                };
            }
            if (path.EndsWith("/blogs/8")) return JsonResponse("""{ "id": 8, "content": "正文" }""");
            if (path.EndsWith("/blogs/8/comments"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamOversizeContent(BangumiCommentClient.MaxReviewDetailResponseBytes + 1),
                };
            }
            if (path.EndsWith("/blogs/9")) return JsonResponse("""{ "id": 9, "content": "正文" }""");
            if (path.EndsWith("/blogs/9/comments"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "text/plain"),
                };
            }
            if (path.EndsWith("/blogs/10")) return JsonResponse("not json");
            if (path.EndsWith("/blogs/11")) return JsonResponse("""{ "id": 11, "content": "正文" }""");
            if (path.EndsWith("/blogs/11/comments")) return JsonResponse("not json");
            if (path.EndsWith("/blogs/12")) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (path.EndsWith("/blogs/13")) return JsonResponse("""{ "id": 13, "content": "正文" }""");
            if (path.EndsWith("/blogs/13/comments")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return JsonResponse("[]");
        });
        using var http = new HttpClient(handler);
        using var client = new BangumiCommentClient(http, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);

        var notFound = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(1));
        Assert.Equal(404, notFound.StatusCode);
        Assert.Contains("HTTP 404", notFound.Message);
        var nonJsonList = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(2));
        Assert.Contains("非 JSON", nonJsonList.Message);
        var declaredOversize = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(3));
        Assert.Contains("过大", declaredOversize.Message);
        var streamedOversize = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(4));
        Assert.Contains("过大", streamedOversize.Message);
        var invalidListJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetSubjectReviewsAsync(5));
        Assert.Contains("解析失败", invalidListJson.Message);

        var nonJsonBlog = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(6));
        Assert.Contains("非 JSON", nonJsonBlog.Message);
        var oversizedBlog = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(7));
        Assert.Contains("过大", oversizedBlog.Message);
        var oversizedComments = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(8));
        Assert.Contains("过大", oversizedComments.Message);
        var nonJsonComments = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(9));
        Assert.Contains("非 JSON", nonJsonComments.Message);
        var invalidBlogJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(10));
        Assert.Contains("长评详情响应解析失败", invalidBlogJson.Message);
        var invalidCommentsJson = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(11));
        Assert.Contains("长评回帖响应解析失败", invalidCommentsJson.Message);
        var blogHttpError = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(12));
        Assert.Equal(500, blogHttpError.StatusCode);
        var commentsHttpError = await Assert.ThrowsAsync<BangumiCommentApiException>(() => client.GetReviewDetailAsync(13));
        Assert.Equal(404, commentsHttpError.StatusCode);

        using var listTimeoutHandler = new BlockingHandler();
        using var listTimeoutHttp = new HttpClient(listTimeoutHandler);
        using var listTimeoutClient = new BangumiCommentClient(
            listTimeoutHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(50));
        var listTimeout = await Assert.ThrowsAsync<BangumiCommentApiException>(() => listTimeoutClient.GetSubjectReviewsAsync(1));
        Assert.Contains("超时", listTimeout.Message);

        using var blogTimeoutHandler = new BlockingHandler();
        using var blogTimeoutHttp = new HttpClient(blogTimeoutHandler);
        using var blogTimeoutClient = new BangumiCommentClient(
            blogTimeoutHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(50));
        var blogTimeout = await Assert.ThrowsAsync<BangumiCommentApiException>(() => blogTimeoutClient.GetReviewDetailAsync(11));
        Assert.Contains("超时", blogTimeout.Message);

        using var secondTimeoutHandler = new AfterFirstBlockingHandler();
        using var secondTimeoutHttp = new HttpClient(secondTimeoutHandler);
        using var secondTimeoutClient = new BangumiCommentClient(
            secondTimeoutHttp,
            BangumiCommentClient.DefaultBaseUrl,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(50));
        var secondTimeout = await Assert.ThrowsAsync<BangumiCommentApiException>(() => secondTimeoutClient.GetReviewDetailAsync(11));
        Assert.Contains("超时", secondTimeout.Message);
        Assert.Equal(2, secondTimeoutHandler.RequestCount);

        using var cancelHandler = new AfterFirstBlockingHandler();
        using var cancelHttp = new HttpClient(cancelHandler);
        using var cancelClient = new BangumiCommentClient(cancelHttp, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        using var cancelCts = new CancellationTokenSource();
        var pendingCancel = cancelClient.GetReviewDetailAsync(11, cancelCts.Token);
        await cancelHandler.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingCancel);
        Assert.Equal(2, cancelHandler.RequestCount);

        using var disposeHandler = new AfterFirstBlockingHandler();
        using var disposeHttp = new HttpClient(disposeHandler);
        var disposeClient = new BangumiCommentClient(disposeHttp, BangumiCommentClient.DefaultBaseUrl, TimeSpan.Zero);
        var pendingDispose = disposeClient.GetReviewDetailAsync(11);
        await disposeHandler.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        disposeClient.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pendingDispose);
        Assert.Equal(2, disposeHandler.RequestCount);
    }

    [Fact]
    public async Task ReviewClientsShareRequestThrottleAcrossListDetailAndInstances()
    {
        var timestamps = new List<long>();
        var handler = new StubHandler(request =>
        {
            timestamps.Add(Environment.TickCount64);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/subjects/1/reviews"))
            {
                return JsonResponse("""{ "data": [], "total": 0, "offset": 0, "limit": 20 }""");
            }
            if (path.EndsWith("/blogs/1")) return JsonResponse("""{ "id": 1, "uid": 1, "content": "正文" }""");
            if (path.EndsWith("/blogs/1/comments")) return JsonResponse("[]");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var handlerScope = handler;
        using var http1 = new HttpClient(handler, disposeHandler: false);
        using var http2 = new HttpClient(handler, disposeHandler: false);
        using var first = new BangumiCommentClient(http1);
        using var second = new BangumiCommentClient(http2);
        await first.GetSubjectReviewsAsync(1);
        await second.GetSubjectReviewsAsync(1);
        await first.GetReviewDetailAsync(1);
        Assert.Equal(4, timestamps.Count);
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
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return JsonResponse("{}");
        }
    }

    private sealed class AfterFirstBlockingHandler : HttpMessageHandler
    {
        private int _requestCount;

        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requestCount) == 1)
            {
                return JsonResponse("""{"id":11,"uid":1,"title":"标题","content":"正文"}""");
            }
            SecondStarted.TrySetResult();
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

        public StreamOversizeContent(long length)
        {
            _length = length;
        }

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

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new OversizeReadStream(_length));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new OversizeReadStream(_length));
        }
    }

    private sealed class OversizeReadStream : Stream
    {
        private long _remaining;

        public OversizeReadStream(long length)
        {
            _remaining = length;
        }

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
            Array.Clear(buffer, offset, read);
            _remaining -= read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, _remaining);
            if (read <= 0) return ValueTask.FromResult(0);
            buffer.Span[..read].Clear();
            _remaining -= read;
            return ValueTask.FromResult(read);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
