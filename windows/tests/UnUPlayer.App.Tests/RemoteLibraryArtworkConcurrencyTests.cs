using System.Collections.Concurrent;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class RemoteLibraryArtworkConcurrencyTests : IDisposable
{
    private readonly string _cache = TestFiles.CreateDirectory("remote-artwork-");
    private static readonly byte[] Header = [0xff, 0xd8, 0xff, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    public void Dispose() => TestFiles.TryDeleteDirectory(_cache);

    private RemoteLibraryArtwork Create(Fixture source) =>
        new(new RemoteLibraryRoot("source", source.Kind, "测试", "/anime") { RootId = "root" }, source, _cache);

    private static ScannedShow Show(int index, int thumbs = 0)
    {
        var path = $"/anime/A{index}";
        var episodes = Enumerable.Range(1, Math.Max(1, thumbs)).Select(number =>
            new ScannedEpisode(1, number, $"{path}/{number}.mkv", $"{number}.mkv", null,
                thumbs > 0 ? $"{path}/{number}.jpg" : null, 0, null, null, null, null, null, null)).ToArray();
        var season = new ScannedSeason(1, null, null, null, path, null, null, episodes);
        return new ScannedShow(path, $"A{index}", $"A{index}", null, null, null, null, null, null,
            $"{path}/poster.jpg", null, null, [], [], [season], true, 1);
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav, 3)]
    [InlineData(MediaSourceKind.Smb, 1)]
    public async Task PostersPrecedeOtherImagesAndPreviewUpdatesStayOrdered(MediaSourceKind kind, int width)
    {
        var started = new ConcurrentQueue<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var exceeded = 0;
        using var source = new Fixture(kind, async (path, target, _, ct) =>
        {
            started.Enqueue(path);
            var count = Interlocked.Increment(ref active);
            if (count > width) Interlocked.Exchange(ref exceeded, 1);
            if (count == width) ready.TrySetResult();
            try
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                File.WriteAllBytes(target, Header);
                return true;
            }
            finally { Interlocked.Decrement(ref active); }
        });
        var shows = Enumerable.Range(1, 5).Select(i => Show(i, 2)).ToArray();
        var previews = new List<LibraryScanProgress>();
        var reporter = new LibraryScanReporter(new("source", kind, "source", "/anime"), previews.Add);
        foreach (var show in shows) reporter.ShowScanned(show);
        previews.Clear();
        var artwork = Create(source);
        var output = await artwork.CacheAsync(shows, default, reporter);
        Assert.False(artwork.Missing);
        Assert.True(ready.Task.IsCompletedSuccessfully);
        Assert.Equal(0, exceeded);
        Assert.Equal(0, active);
        Assert.Equal(15, started.Count);
        Assert.All(started.Take(shows.Length), path => Assert.EndsWith("/poster.jpg", path));
        Assert.Equal(shows.Select(show => show.Title), output.Select(show => show.Title));
        Assert.Equal(output.Select(show => show.PosterPath), previews.Select(item => item.Preview!.PosterPath));
        Assert.All(output, show =>
        {
            Assert.True(File.Exists(show.PosterPath));
            Assert.All(Assert.Single(show.Seasons).Episodes, episode => Assert.True(File.Exists(episode.ThumbPath)));
        });
        await Create(source).CacheAsync(shows, default);
        Assert.Equal(15, started.Count);
    }

    [Fact]
    public async Task AStragglerDoesNotBlockTheNextTransferOrReorderThePreviews()
    {
        var fourth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWaitedForFourth = false;
        using var source = new Fixture(MediaSourceKind.WebDav, async (path, target, _, ct) =>
        {
            if (path == "/anime/A1/poster.jpg")
            {
                await fourth.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                firstWaitedForFourth = true;
            }
            if (path == "/anime/A4/poster.jpg") fourth.TrySetResult();
            File.WriteAllBytes(target, Header);
            return true;
        });
        var shows = Enumerable.Range(1, 12).Select(i => Show(i)).ToArray();
        var events = new List<LibraryScanProgress>();
        var reporter = new LibraryScanReporter(new("source", source.Kind, "source", "/anime"), events.Add);
        var output = await Create(source).CacheAsync(shows, default, reporter);
        Assert.True(firstWaitedForFourth);
        Assert.Equal(shows.Select(show => show.Title), events.Select(item => item.Preview!.Title));
        Assert.Equal(Enumerable.Range(1, shows.Length), events.Select(item => item.CachedPosters));
        Assert.All(output, item => Assert.True(File.Exists(item.PosterPath)));
        reporter.PosterCached(shows[0], output[0].PosterPath!);
        Assert.Equal(shows.Length, events[^1].CachedPosters);
    }

    [Fact]
    public async Task DeferredThumbnailsKeepCachedFilesAndDoNotCompeteWithBackdrops()
    {
        var downloads = new ConcurrentQueue<string>();
        using var source = new Fixture(MediaSourceKind.WebDav, (path, target, _, _) =>
        {
            downloads.Enqueue(path);
            File.WriteAllBytes(target, Header);
            return Task.FromResult(true);
        });
        var shows = Enumerable.Range(1, 54).Select(i => Show(i, i <= 45 ? 13 : 12) with
        {
            FanartPath = $"/anime/A{i}/fanart.jpg",
        }).ToArray();
        var cache = Create(source);
        var cold = await cache.CacheAsync(shows, default, thumbnailBudget: 24);
        Assert.Null(cache.Warning);
        Assert.Equal(54 * 2 + 24, downloads.Count);
        Assert.All(downloads.Take(54), path => Assert.EndsWith("poster.jpg", path));
        Assert.All(downloads.Skip(54).Take(54), path => Assert.EndsWith("fanart.jpg", path));
        Assert.Equal(693, cold.Sum(show => show.Seasons[0].Episodes.Count));
        downloads.Clear();
        var warm = await Create(source).CacheAsync(shows, default, thumbnailBudget: 0);
        Assert.Empty(downloads);
        Assert.Equal(24, warm.Sum(show => show.Seasons[0].Episodes.Count(e => File.Exists(e.ThumbPath))));
    }

    [Fact]
    public async Task DemandLoadingStillWorksAfterScrollingCancelsManyItems()
    {
        using var source = new Fixture(MediaSourceKind.WebDav, (path, target, _, ct) =>
        {
            if (path.EndsWith("cancel.jpg")) throw new OperationCanceledException(ct);
            File.WriteAllBytes(target, Header);
            return Task.FromResult(true);
        });
        var loader = new RemoteLibraryArtwork(new("test", source.Kind, "测试", "/anime"), source, _cache, onDemand: true);
        for (var i = 0; i < 20; i++)
            Assert.Null(await loader.GetAsync("/anime/A", $"s1e{i}", "/anime/A/cancel.jpg", default));
        Assert.True(File.Exists(await loader.GetAsync("/anime/A", "s1e21", "/anime/A/next.jpg", default)));
    }

    [Fact]
    public async Task LeavingWallDoesNotCancelSharedWebDavCoverForDetails()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var server = new LocalHttpServer(_ =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return new TestResponse(200, "OK", "RIFF1234WEBP");
        });
        using var transport = new WebDavHttpTransport();
        using var source = new WebDavSource("source", "测试", server.Origin + "/dav", "", "", transport, TimeSpan.Zero);
        var artwork = new RemoteLibraryArtwork(new("source", source.Kind, "测试", "/anime"), source, _cache);
        using var leave = new CancellationTokenSource();
        var wall = artwork.GetAsync("/anime/A", "poster", "/anime/A/poster.jpg", leave.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var detail = artwork.GetAsync("/anime/A", "poster", "/anime/A/poster.jpg", default);
        leave.Cancel();
        release.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wall);
        Assert.True(File.Exists(await detail));
        Assert.Single(server.Requests);
        Assert.False(artwork.Missing);
    }

    [Fact]
    public async Task MissingWebDavPostersDoNotConsumeByteBudgetForLaterShows()
    {
        await using var server = new LocalHttpServer(request => request.Path == "/dav/anime/A21/poster.jpg"
            ? new TestResponse(200, "OK", "RIFF1234WEBP")
            : new TestResponse(404, "Not Found"));
        using var transport = new WebDavHttpTransport();
        using var source = new WebDavSource("source", "测试", server.Origin + "/dav", "", "", transport, TimeSpan.Zero);
        var artwork = new RemoteLibraryArtwork(new("source", source.Kind, "测试", "/anime"), source, _cache);
        var output = await artwork.CacheAsync(Enumerable.Range(1, 21).Select(i => Show(i)).ToArray(), default);
        Assert.Equal(21, server.Requests.Count);
        Assert.Contains("传输或保存失败 20 张", artwork.Warning);
        Assert.DoesNotContain("跳过", artwork.Warning);
        Assert.True(File.Exists(output.Last().PosterPath));
        Assert.Empty(Directory.EnumerateFiles(_cache, "*.part"));
    }

    [Fact]
    public async Task WebDavCountsOnlyReadResponseBytesEvenWhenTemporaryFileIsDeleted()
    {
        await using var server = new LocalHttpServer(request => request.Path switch
        {
            "/dav/oversize" => new TestResponse(200, "OK", "123456789"),
            "/dav/unknown" => new TestResponse(200, "OK", "123456789", OmitContentLength: true),
            "/dav/partial" => new TestResponse(200, "OK", "123",
                new() { ["Content-Length"] = "5" }, OmitContentLength: true),
            _ => new TestResponse(404, "Not Found"),
        });
        using var transport = new WebDavHttpTransport();
        using var source = new WebDavSource("source", "测试", server.Origin + "/dav", "", "", transport, TimeSpan.Zero);
        foreach (var (path, expected) in new[] { ("/missing", 0), ("/oversize", 0), ("/unknown", 6), ("/partial", 3) })
        {
            var meter = new DownloadMeter(6);
            var success = await ((IMeteredDownloadSource)source).DownloadMeteredAsync(
                path, Path.Combine(_cache, "target"), 5, meter, default);
            Assert.False(success);
            Assert.Equal(expected, meter.Received);
            Assert.Empty(Directory.EnumerateFiles(_cache));
        }
    }

    [Fact]
    public async Task InterruptedTransfersConsumeReadBytesAndSmallSuccessesReturnUnusedBytes()
    {
        var limits = new ConcurrentQueue<long>();
        using var source = new MeteredFixture((path, target, limit, meter) =>
        {
            limits.Enqueue(limit);
            if (path is not ("/anime/A16/poster.jpg" or "/anime/A17/poster.jpg"))
            {
                meter.Record((int)limit);
                throw new IOException("模拟已收到数据后的连接中断");
            }
            meter.Record(Header.Length);
            File.WriteAllBytes(target, Header);
            return Task.FromResult(true);
        });
        var artwork = Create(source);
        var output = await artwork.CacheAsync(Enumerable.Range(1, 22).Select(i => Show(i)).ToArray(), default);
        Assert.True(artwork.Missing);
        Assert.Equal(18, limits.Count);
        Assert.Contains("传输或保存失败 16 张", artwork.Warning);
        Assert.Contains("跳过 4 张", artwork.Warning);
        Assert.Equal(LibraryPosterCache.MaxPosterBytes - 2 * Header.Length, limits.Last());
        Assert.Equal(128L * 1024 * 1024, limits.Take(15).Sum() + 2 * Header.Length + limits.Last());
        Assert.True(File.Exists(output[15].PosterPath));
        Assert.True(File.Exists(output[16].PosterPath));
        Assert.Null(output[17].PosterPath);
    }

    [Fact]
    public async Task JoiningOneDownloadOnlyConsumesOneRequest()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var source = new Fixture(MediaSourceKind.WebDav, async (_, target, _, ct) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            File.WriteAllBytes(target, Header);
            return true;
        });
        var artwork = Create(source);
        var waiters = Enumerable.Range(0, 512).Select(_ =>
            artwork.GetAsync("/anime/A", "poster", "/anime/A/poster.jpg", default)).ToArray();
        release.SetResult();
        Assert.All(await Task.WhenAll(waiters), path => Assert.NotNull(path));
        Assert.NotNull(await artwork.GetAsync("/anime/B", "poster", "/anime/B/poster.jpg", default));
        Assert.Equal(2, calls);
        Assert.Null(artwork.Warning);
    }

    [Fact]
    public async Task RequestLimitAppliesAcrossPosterAndThumbnailBatches()
    {
        var calls = 0;
        using var source = new Fixture(MediaSourceKind.WebDav, (_, target, _, _) =>
        {
            Interlocked.Increment(ref calls);
            File.WriteAllBytes(target, Header);
            return Task.FromResult(true);
        });
        var artwork = Create(source);
        var output = Assert.Single(await artwork.CacheAsync([Show(1, 514)], default));
        Assert.True(artwork.Missing);
        Assert.Equal(512, calls);
        var episodes = Assert.Single(output.Seasons).Episodes;
        Assert.NotNull(episodes[510].ThumbPath);
        Assert.All(episodes.Skip(511), episode => Assert.Null(episode.ThumbPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAndCacheClearDrainTransfersAndRemovePartFiles(bool cancelScan)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var finished = 0;
        using var source = new Fixture(MediaSourceKind.WebDav, async (_, target, _, ct) =>
        {
            File.WriteAllBytes(target, Header);
            if (Interlocked.Increment(ref started) == 3) ready.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); return true; }
            finally { Interlocked.Increment(ref finished); }
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var artwork = Create(source);
        var work = artwork.CacheAsync([Show(1), Show(2), Show(3)], cancel.Token);
        await ready.Task.WaitAsync(cancel.Token);
        if (cancelScan)
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        }
        else
        {
            PosterCacheDirectory.For(_cache).Clear(() => { });
            Assert.All(await work, show => Assert.Null(show.PosterPath));
            Assert.True(artwork.Missing);
        }
        Assert.Equal(3, finished);
        Assert.Empty(Directory.EnumerateFiles(_cache));
    }

    private sealed class MeteredFixture(Func<string, string, long, DownloadMeter, Task<bool>> read)
        : Fixture(MediaSourceKind.WebDav, (_, _, _, _) => throw new NotSupportedException()), IMeteredDownloadSource
    {
        public Task<bool> DownloadMeteredAsync(string path, string destinationPath, long maxBytes,
            DownloadMeter meter, CancellationToken ct) => read(path, destinationPath, maxBytes, meter);
    }

    private class Fixture(MediaSourceKind kind,
        Func<string, string, long, CancellationToken, Task<bool>> download) : MediaSource
    {
        public string DisplayName => "测试";
        public MediaSourceKind Kind => kind;
        public Task<bool> DownloadToFileAsync(string path, string destinationPath, long maxBytes = long.MaxValue,
            CancellationToken ct = default) => download(path, destinationPath, maxBytes, ct);
        public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public PlayableMedia CreateQueueItem(MediaEntry entry) => throw new NotSupportedException();
        public Task<bool> TestConnectionAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
