using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryPosterCacheTests
{
    [Fact]
    public void TryGetCachedPathFindsKnownExtensionsAndRejectsInvalidArguments()
    {
        var root = TestFiles.CreateDirectory("library-poster-lookup-");
        try
        {
            Assert.Null(LibraryPosterCache.TryGetCachedPath(root, 42));
            Assert.Null(LibraryPosterCache.TryGetCachedPath(root, 0));
            Assert.Null(LibraryPosterCache.TryGetCachedPath("baddir", 42));
            var path = Path.Combine(root, "bangumi-42.png");
            File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
            Assert.Equal(path, LibraryPosterCache.TryGetCachedPath(root, 42));
            Assert.Null(LibraryPosterCache.TryGetCachedPath(root, 43));
            File.WriteAllBytes(Path.Combine(root, "bangumi-43.gif"), [0x47]);
            Assert.Null(LibraryPosterCache.TryGetCachedPath(root, 43));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task TmdbEpisodeStillUsesOwnedCacheNameAndCanBeLookedUp()
    {
        var root = TestFiles.CreateDirectory("library-poster-still-");
        try
        {
            var cacheDir = Path.Combine(root, "posters");
            using var http = new HttpClient(new StubHandler(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]),
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                return response;
            }));
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);
            var downloaded = await cache.DownloadTmdbEpisodeStillAsync(
                123, 2, 7, "https://image.tmdb.org/t/p/w500/still.jpg");
            Assert.True(downloaded.Downloaded);
            var expected = Path.Combine(cacheDir, "tmdb-123-s2e7.jpg");
            Assert.Equal(expected, downloaded.Path);
            Assert.True(PosterCacheDirectory.IsOwned("tmdb-123-s2e7.jpg"));
            Assert.False(PosterCacheDirectory.IsOwned("tmdb-123-s2e7e1.jpg"));
            Assert.False(PosterCacheDirectory.IsOwned("tmdb-123-s100e1.jpg"));
            Assert.Equal(expected, LibraryPosterCache.TryGetCachedTmdbEpisodeStillPath(cacheDir, 123, 2, 7));
            Assert.Null(LibraryPosterCache.TryGetCachedTmdbEpisodeStillPath(cacheDir, 123, 2, 8));
            Assert.Null(LibraryPosterCache.TryGetCachedTmdbEpisodeStillPath(cacheDir, 0, 2, 7));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                cache.DownloadTmdbEpisodeStillAsync(123, 100, 1, "https://image.tmdb.org/t/p/w500/still.jpg"));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                cache.DownloadTmdbEpisodeStillAsync(123, 1, -1, "https://image.tmdb.org/t/p/w500/still.jpg"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task DownloadsImageAtomicallyReplacesOtherExtensionAndRejectsBadResponses()
    {
        var root = TestFiles.CreateDirectory("library-poster-cache-");
        try
        {
            var cacheDir = Path.Combine(root, "posters");
            var deliver = true;
            using var http = new HttpClient(new StubHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (!deliver) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (path.EndsWith("redirect.jpg", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.Found)
                    {
                        Headers = { Location = new Uri("https://lain.bgm.tv/elsewhere.jpg") },
                    };
                }
                if (path.EndsWith("text.jpg", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("<html>not image</html>"),
                    };
                }
                if (path.EndsWith("oversize.jpg", StringComparison.Ordinal))
                {
                    var oversize = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new FixedLengthContent(9L * 1024 * 1024),
                    };
                    oversize.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    return oversize;
                }
                if (path.EndsWith("streaming.jpg", StringComparison.Ordinal))
                {
                    var streaming = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new RepeatingContent(64 * 1024),
                    };
                    streaming.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    return streaming;
                }
                if (path.EndsWith("empty.jpg", StringComparison.Ordinal))
                {
                    var empty = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent([]),
                    };
                    empty.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    return empty;
                }
                var bytes = path.EndsWith("second.png", StringComparison.Ordinal)
                    ? new byte[] { 0x89, 0x50, 0x4E, 0x47 }
                    : new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes),
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue(
                    path.EndsWith("second.png", StringComparison.Ordinal) ? "image/png" : "image/jpeg");
                return response;
            }));
            using var cache = new LibraryPosterCache(cacheDir, http, TimeSpan.Zero);

            var first = await cache.DownloadAsync(42, "https://lain.bgm.tv/pic/cover/l/first.jpg");
            Assert.True(first.Downloaded);
            Assert.Null(first.Error);
            var jpgPath = Path.Combine(cacheDir, "bangumi-42.jpg");
            Assert.Equal(jpgPath, first.Path);
            Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, await File.ReadAllBytesAsync(jpgPath));
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));

            // 重新下载为 PNG：新文件发布后清理旧扩展名。
            var second = await cache.DownloadAsync(42, "https://lain.bgm.tv/pic/cover/l/second.png");
            Assert.True(second.Downloaded);
            var pngPath = Path.Combine(cacheDir, "bangumi-42.png");
            Assert.Equal(pngPath, second.Path);
            Assert.True(File.Exists(pngPath));
            Assert.False(File.Exists(jpgPath));
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));

            Assert.False((await cache.DownloadAsync(1, "ftp://example.test/a.jpg")).Downloaded);
            Assert.False((await cache.DownloadAsync(1, "https://user:pass@example.test/a.jpg")).Downloaded);
            var redirect = await cache.DownloadAsync(2, "https://lain.bgm.tv/redirect.jpg");
            Assert.True(redirect.Downloaded);
            Assert.True(File.Exists(redirect.Path));
            var text = await cache.DownloadAsync(1, "https://lain.bgm.tv/text.jpg");
            Assert.False(text.Downloaded);
            Assert.Contains("格式", text.Error);
            var oversize = await cache.DownloadAsync(1, "https://lain.bgm.tv/oversize.jpg");
            Assert.False(oversize.Downloaded);
            Assert.Contains("大小", oversize.Error);
            var streaming = await cache.DownloadAsync(1, "https://lain.bgm.tv/streaming.jpg");
            Assert.False(streaming.Downloaded);
            Assert.Contains("大小", streaming.Error);
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));
            var empty = await cache.DownloadAsync(1, "https://lain.bgm.tv/empty.jpg");
            Assert.False(empty.Downloaded);
            Assert.Contains("为空", empty.Error);
            deliver = false;
            var missing = await cache.DownloadAsync(1, "https://lain.bgm.tv/missing.jpg");
            Assert.False(missing.Downloaded);
            Assert.Contains("404", missing.Error);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                cache.DownloadAsync(0, "https://lain.bgm.tv/a.jpg"));
            Assert.Empty(Directory.GetFiles(cacheDir, "*.part"));
            Assert.False(File.Exists(Path.Combine(cacheDir, "bangumi-1.jpg")));
            cache.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                cache.DownloadAsync(1, "https://lain.bgm.tv/a.jpg"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task DisposeWhileDownloadInFlightCancelsAndThrowsObjectDisposed()
    {
        var root = TestFiles.CreateDirectory("library-poster-dispose-");
        try
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cache = new LibraryPosterCache(Path.Combine(root, "posters"), new HttpClient(new BlockingHandler(entered)), TimeSpan.Zero);
            var download = cache.DownloadAsync(1, "https://lain.bgm.tv/a.jpg");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cache.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => download);
            cache.Dispose();
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private sealed class RepeatingContent : HttpContent
    {
        private readonly int _chunkSize;

        public RepeatingContent(int chunkSize)
        {
            _chunkSize = chunkSize;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new RepeatStream(_chunkSize));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class RepeatStream : Stream
    {
        private readonly byte[] _buffer;

        public RepeatStream(int size)
        {
            _buffer = new byte[size];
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

        public override int Read(byte[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(count, _buffer.Length);
            _buffer.AsSpan(0, toCopy).CopyTo(buffer.AsSpan(offset, toCopy));
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var toCopy = Math.Min(buffer.Length, _buffer.Length);
            _buffer.AsSpan(0, toCopy).CopyTo(buffer.Span);
            return ValueTask.FromResult(toCopy);
        }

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
