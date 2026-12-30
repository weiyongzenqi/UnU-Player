using System.Net;
using System.Text;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiAvatarCacheTests
{
    [Fact]
    public async Task LoadsCachesAndSingleFlightsConcurrentRequests()
    {
        var requests = 0;
        var image = new byte[] { 1, 2, 3, 4 };
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return ImageResponse(image);
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var cache = new BangumiAvatarCache(http, TimeSpan.Zero);
        var url = "https://lain.bgm.tv/pic/user/s/1.jpg";
        var first = await cache.LoadAsync(url);
        var second = await cache.LoadAsync(url);
        Assert.Equal(image, first);
        Assert.Equal(image, second);
        Assert.Equal(1, requests);
        Assert.Equal(image, await cache.LoadAsync("https://LAIN.BGM.TV:443/pic/user/s/1.jpg"));
        Assert.Equal(1, requests);

        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingRequests = 0;
        var blockingHandler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref blockingRequests);
            return gate.Task.ContinueWith(
                task => task.Result,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        });
        var blockingHttp = new HttpClient(blockingHandler, disposeHandler: false);
        using var blockingCache = new BangumiAvatarCache(blockingHttp, TimeSpan.Zero);
        var blockingUrl = "https://lain.bgm.tv/pic/user/s/2.jpg";
        var pending = Enumerable.Range(0, 4).Select(_ => blockingCache.LoadAsync(blockingUrl)).ToList();
        await WaitUntilAsync(() => Volatile.Read(ref blockingRequests) == 1, TimeSpan.FromSeconds(5));
        gate.SetResult(ImageResponse(image));
        var results = await Task.WhenAll(pending);
        Assert.All(results, bytes => Assert.Equal(image, bytes));
        Assert.Equal(1, blockingRequests);
        blockingHttp.Dispose();
    }

    [Fact]
    public async Task RejectsIneligibleUrlsAndBadResponses()
    {
        var requestedPaths = new List<string>();
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (requestedPaths) requestedPaths.Add(path);
            return path switch
            {
                "/not-image" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("plain", Encoding.UTF8, "text/plain"),
                },
                "/declared-oversize" => ImageResponse(new byte[] { 1 }, BangumiAvatarCache.MaxAvatarBytes + 1),
                "/stream-oversize" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamOversizeContent(BangumiAvatarCache.MaxAvatarBytes + 1),
                },
                "/empty" => ImageResponse([]),
                "/not-found" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "/redirect" => new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://lain.bgm.tv/followed.png") },
                },
                "/network-error" => throw new HttpRequestException("offline"),
                _ => ImageResponse([9]),
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var cache = new BangumiAvatarCache(http, TimeSpan.Zero);

        Assert.Null(await cache.LoadAsync("https://evil.example.test/a.jpg"));
        Assert.Null(await cache.LoadAsync("not a url"));
        Assert.Empty(requestedPaths);

        Assert.Null(await cache.LoadAsync("https://lain.bgm.tv/not-image"));
        Assert.Null(await cache.LoadAsync("https://lain.bgm.tv/declared-oversize"));
        Assert.Null(await cache.LoadAsync("https://lain.bgm.tv/stream-oversize"));
        Assert.Null(await cache.LoadAsync("https://lain.bgm.tv/empty"));
        Assert.Null(await cache.LoadAsync("https://lain.bgm.tv/not-found"));
        Assert.Equal(new byte[] { 9 }, await cache.LoadAsync("https://lain.bgm.tv/redirect"));
        Assert.Null(await cache.LoadAsync("https://lain.bgm.tv/network-error"));
        Assert.Equal(8, requestedPaths.Count);
        Assert.Contains("/followed.png", requestedPaths);
    }

    [Fact]
    public void DefaultHandlerDisablesAutoRedirect()
    {
        using var handler = BangumiAvatarCache.CreateDefaultHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task EvictsLeastRecentlyUsedRatherThanOldestInserted()
    {
        var clock = 0L;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (counts)
            {
                counts[path] = counts.TryGetValue(path, out var count) ? count + 1 : 1;
            }
            return ImageResponse([1, (byte)path.Length]);
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var cache = new BangumiAvatarCache(
            http,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromMinutes(1),
            () => clock,
            maxEntries: 2);

        const string a = "https://lain.bgm.tv/a.png";
        const string b = "https://lain.bgm.tv/b.png";
        const string c = "https://lain.bgm.tv/c.png";
        Assert.NotNull(await cache.LoadAsync(a));
        clock = 10;
        Assert.NotNull(await cache.LoadAsync(b));
        clock = 20;
        Assert.NotNull(await cache.LoadAsync(a));
        clock = 30;
        Assert.NotNull(await cache.LoadAsync(c));
        Assert.Equal(1, counts["/a.png"]);
        Assert.Equal(1, counts["/b.png"]);
        Assert.Equal(1, counts["/c.png"]);

        clock = 40;
        Assert.NotNull(await cache.LoadAsync(a));
        Assert.Equal(1, counts["/a.png"]);
        clock = 50;
        Assert.NotNull(await cache.LoadAsync(b));
        Assert.Equal(2, counts["/b.png"]);
        Assert.Equal(1, counts["/c.png"]);
    }

    [Fact]
    public async Task RequestTimeoutStartsAfterThrottleSlotWait()
    {
        var handler = new StubHandler(_ => ImageResponse([5]));
        using var http = new HttpClient(handler, disposeHandler: false);
        using var cache = new BangumiAvatarCache(
            http,
            minRequestInterval: TimeSpan.FromMilliseconds(120),
            requestTimeout: TimeSpan.FromMilliseconds(40),
            cacheTtl: TimeSpan.FromMinutes(1),
            nowMs: () => 0,
            maxEntries: 4);
        Assert.NotNull(await cache.LoadAsync("https://lain.bgm.tv/first.png"));
        Assert.NotNull(await cache.LoadAsync("https://lain.bgm.tv/second.png"));
    }

    [Fact]
    public async Task CallerCancellationDoesNotCancelSharedSingleFlight()
    {
        var image = new byte[] { 1, 2, 3 };
        var requests = 0;
        var release = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref requests);
            return await release.Task.WaitAsync(cancellationToken);
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var cache = new BangumiAvatarCache(http, TimeSpan.Zero);
        const string url = "https://lain.bgm.tv/shared.png";
        using var cts = new CancellationTokenSource();
        var canceled = cache.LoadAsync(url, cts.Token);
        var shared = cache.LoadAsync(url);
        await WaitUntilAsync(() => Volatile.Read(ref requests) == 1, TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        release.SetResult(ImageResponse(image));
        Assert.Equal(image, await shared);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task CancelingLastWaiterCancelsQueuedFetch()
    {
        var requestedPaths = new List<string>();
        var handler = new StubHandler(request =>
        {
            lock (requestedPaths) requestedPaths.Add(request.RequestUri!.AbsolutePath);
            return ImageResponse([1]);
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var cache = new BangumiAvatarCache(
            http,
            minRequestInterval: TimeSpan.FromSeconds(5),
            requestTimeout: TimeSpan.FromSeconds(15),
            cacheTtl: TimeSpan.FromMinutes(1),
            nowMs: () => 0,
            maxEntries: 4);
        Assert.NotNull(await cache.LoadAsync("https://lain.bgm.tv/one.png"));
        using var cts = new CancellationTokenSource();
        var pending = cache.LoadAsync("https://lain.bgm.tv/two.png", cts.Token);
        await WaitUntilAsync(() => cache.InFlightRequestCount == 1, TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await WaitUntilAsync(() => cache.InFlightRequestCount == 0, TimeSpan.FromSeconds(5));
        Assert.Equal(["/one.png"], requestedPaths);
    }

    [Fact]
    public async Task ExpiresEntriesAndEvictsLeastRecentlyUsed()
    {
        var clock = 0L;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (counts)
            {
                counts[path] = counts.TryGetValue(path, out var count) ? count + 1 : 1;
            }
            return ImageResponse([1, (byte)path.Length]);
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var cache = new BangumiAvatarCache(
            http,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromMilliseconds(100),
            () => clock,
            maxEntries: 2);

        const string a = "https://lain.bgm.tv/a.png";
        const string b = "https://lain.bgm.tv/b.png";
        const string c = "https://lain.bgm.tv/c.png";
        Assert.NotNull(await cache.LoadAsync(a));
        clock = 10;
        Assert.NotNull(await cache.LoadAsync(b));
        clock = 20;
        Assert.NotNull(await cache.LoadAsync(c));
        Assert.Equal(1, counts["/a.png"]);
        Assert.Equal(1, counts["/b.png"]);
        Assert.Equal(1, counts["/c.png"]);

        clock = 30;
        Assert.NotNull(await cache.LoadAsync(a));
        Assert.Equal(2, counts["/a.png"]);

        clock = 40;
        Assert.NotNull(await cache.LoadAsync(a));
        Assert.Equal(2, counts["/a.png"]);
        clock = 129;
        Assert.NotNull(await cache.LoadAsync(a));
        Assert.Equal(2, counts["/a.png"]);
        clock = 130;
        Assert.NotNull(await cache.LoadAsync(a));
        Assert.Equal(3, counts["/a.png"]);
    }

    [Fact]
    public async Task HandlesCancellationTimeoutAndDisposal()
    {
        using (var timeoutCache = new BangumiAvatarCache(
            new HttpClient(new BlockingHandler(), disposeHandler: false),
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMinutes(1),
            () => 0,
            maxEntries: 4))
        {
            Assert.Null(await timeoutCache.LoadAsync("https://lain.bgm.tv/slow.png"));
        }

        using (var cancelCache = new BangumiAvatarCache(
            new HttpClient(new BlockingHandler(), disposeHandler: false),
            TimeSpan.Zero))
        {
            using var cts = new CancellationTokenSource();
            var pending = cancelCache.LoadAsync("https://lain.bgm.tv/cancel.png", cts.Token);
            await WaitUntilAsync(() => cancelCache.InFlightRequestCount == 1, TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }

        var disposeCache = new BangumiAvatarCache(
            new HttpClient(new BlockingHandler(), disposeHandler: false),
            TimeSpan.Zero);
        var disposing = disposeCache.LoadAsync("https://lain.bgm.tv/dispose.png");
        await WaitUntilAsync(() => disposeCache.InFlightRequestCount == 1, TimeSpan.FromSeconds(5));
        disposeCache.Dispose();
        Assert.Null(await disposing);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => disposeCache.LoadAsync("https://lain.bgm.tv/dispose.png"));
    }

    private static HttpResponseMessage ImageResponse(byte[] bytes, long? declaredLength = null)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        if (declaredLength is long length) content.Headers.ContentLength = length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException();
            await Task.Delay(5);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = (request, _) => Task.FromResult(handler(request));
        }

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        {
            _handler = (request, _) => handler(request);
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _handler(request, cancellationToken);
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return ImageResponse([1]);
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
            var buffer = new byte[16 * 1024];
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
