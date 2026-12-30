using System.Net;
using System.Net.Http;
using UnUPlayer.App.Library;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryPosterCacheCoordinationTests : IDisposable
{
    private const string Url = "https://example.test/cover.jpg";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly string _root = TestFiles.CreateDirectory("poster-coordination-");
    private string DirectoryPath => Path.Combine(_root, "cache", "library", "posters");

    [Fact]
    public async Task WallRepairsOnlyVerifiedCachedPostersAndThrottlesRepeatedDecodeFailures()
    {
        Directory.CreateDirectory(DirectoryPath);
        var path = Path.Combine(DirectoryPath, "bangumi-42.jpg");
        File.WriteAllBytes(path, [9]);
        var show = new LibraryShowSummary("show", "library", "local", "番剧", null, null, null,
            path, [], 1, 1, 0, 42, 0, false)
            { PosterUrl = "https://lain.bgm.tv/pic/cover/l/42.jpg", IsAnchorScan = true };
        var handler = new Handler();
        using var http = new HttpClient(handler);
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero);
        var repairs = new LibraryWallPosterRepairs();
        Task<string?> Find(LibraryShowSummary item, LibraryPosterCache? client) =>
            LibraryWallPosters.FindAsync(item, DirectoryPath, client, CancellationToken.None, repairs);
        Assert.Equal(path, await Find(show, cache));
        repairs.Decoded(path, false);
        Assert.Equal(path, await Find(show, null));
        Assert.Equal(path, await Find(show with { IsAnchorScan = false }, cache));
        Assert.Equal(path, await Find(show with { PosterUrl = Url }, cache));
        Assert.Null(await Find(show with { BangumiSubjectId = 8 }, cache));
        Assert.Equal(0, handler.Count);
        Assert.Equal(path, await Find(show, cache));
        Assert.Equal(1, handler.Count);
        Assert.Equal(4, new FileInfo(path).Length);
        repairs.Decoded(path, false);
        Assert.Equal(path, await Find(show, cache));
        Assert.Equal(1, handler.Count);
        Assert.True(repairs.TryRetry(path, Environment.TickCount64 + 300_000));
        repairs.Decoded(path, true);
        Assert.False(repairs.TryRetry(path, Environment.TickCount64 + 600_000));
    }

    [Fact]
    public async Task NewerExtensionWinsWhenReaderPreventsDeletingOldFile()
    {
        Directory.CreateDirectory(DirectoryPath);
        var old = Path.Combine(DirectoryPath, "bangumi-9.jpg");
        File.WriteAllBytes(old, [1]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        using var reader = File.Open(old, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var http = new HttpClient(new Handler(mediaType: "image/png"));
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero);
        var result = await cache.DownloadAsync(9, Url);
        Assert.True(result.Downloaded);
        Assert.True(File.Exists(old));
        Assert.Equal(Path.Combine(DirectoryPath, "bangumi-9.png"), result.Path);
        var empty = Path.Combine(DirectoryPath, "bangumi-9.webp");
        File.WriteAllBytes(empty, []);
        File.SetLastWriteTimeUtc(empty, DateTime.UtcNow.AddDays(1));
        Assert.Equal(result.Path, LibraryPosterCache.TryGetCachedPath(DirectoryPath, 9));
    }

    [Fact]
    public async Task SameRequestAcrossInstancesSurvivesOwnerDisposalAndIndependentWaiterCancellation()
    {
        var handler = new Handler(blockFirst: true);
        using var http = new HttpClient(handler);
        using var owner = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero);
        using var other = new LibraryPosterCache(DirectoryPath + Path.DirectorySeparatorChar, http, TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        var first = owner.DownloadAsync(1, Url);
        await handler.Entered.Task.WaitAsync(Timeout);
        var canceled = other.DownloadAsync(1, Url, cts.Token);
        var surviving = other.DownloadAsync(1, Url);
        cts.Cancel();
        owner.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Timeout));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.WaitAsync(Timeout));
        handler.Release.TrySetResult();
        Assert.True((await surviving.WaitAsync(Timeout)).Downloaded);
        Assert.Equal(1, handler.Count);
        Assert.Equal(LibraryPosterCache.TryGetCachedPath(DirectoryPath, 1), (await surviving).Path);
    }

    [Fact]
    public async Task LastWaiterCancelsTransferAndRetryCanStartImmediately()
    {
        var handler = new Handler(blockFirst: true, observeCancellation: true);
        using var http = new HttpClient(handler);
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero);
        using var cts = new CancellationTokenSource();
        var first = cache.DownloadAsync(2, Url, cts.Token);
        await handler.Entered.Task.WaitAsync(Timeout);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        Assert.True((await cache.DownloadAsync(2, Url)).Downloaded);
        await handler.Canceled.Task.WaitAsync(Timeout);
        Assert.Equal(2, handler.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateResponseCannotOverwriteAfterClearOrChangeOfUrl(bool clear)
    {
        var handler = new Handler(blockFirst: true);
        using var http = new HttpClient(handler);
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero);
        var first = cache.DownloadTmdbSeasonPosterAsync(123, 0, Url);
        await handler.Entered.Task.WaitAsync(Timeout);
        if (clear) AppCacheManager.ClearAll(_root);
        var next = await cache.DownloadTmdbSeasonPosterAsync(123, 0, clear ? Url : Url + "?updated").WaitAsync(Timeout);
        handler.Release.TrySetResult();
        Assert.False((await first.WaitAsync(Timeout)).Downloaded);
        Assert.True(next.Downloaded);
        Assert.Equal(next.Path, LibraryPosterCache.TryGetCachedTmdbPath(DirectoryPath, 123, seasonNumber: 0));
        Assert.Null(LibraryPosterCache.TryGetCachedTmdbPath(DirectoryPath, 123, backdrop: true));
        Assert.Equal(2, handler.Count);
        Assert.Equal(2, File.ReadAllBytes(next.Path!)[0]);
        Assert.Empty(Directory.EnumerateFiles(DirectoryPath, "*.part"));
    }

    [Fact]
    public async Task InFlightPublicationReadsLatestBudgetAndUnrelatedClearDoesNotCancelIt()
    {
        var handler = new Handler(blockFirst: true);
        using var http = new HttpClient(handler);
        var limit = 16;
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero, () => Volatile.Read(ref limit));
        var pending = cache.DownloadAsync(1, Url);
        await handler.Entered.Task.WaitAsync(Timeout);
        Directory.CreateDirectory(DirectoryPath);
        var previous = Path.Combine(DirectoryPath, "bangumi-2.jpg");
        File.WriteAllBytes(previous, new byte[8]);
        AppCacheManager.ClearSelected(_root, ["mpv"]);
        Volatile.Write(ref limit, 8);
        handler.Release.TrySetResult();
        Assert.True((await pending.WaitAsync(Timeout)).Downloaded);
        Assert.False(File.Exists(previous));
        Assert.Equal(4, AppCacheManager.Inspect(_root).TotalBytes);
        Assert.Equal(4, AppCacheManager.ClearSelected(_root, ["posters"]).RemovedBytes);
    }

    [Fact]
    public async Task SelectedPosterCleanupCancelsPendingPublicationBeforeFirstFileExists()
    {
        var handler = new Handler(blockFirst: true);
        using var http = new HttpClient(handler);
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero);
        var pending = cache.DownloadAsync(7, Url);
        await handler.Entered.Task.WaitAsync(Timeout);
        AppCacheManager.ClearSelected(_root, ["posters"]);
        handler.Release.TrySetResult();
        Assert.False((await pending.WaitAsync(Timeout)).Downloaded);
        Assert.Equal(0, AppCacheManager.Inspect(_root).TotalFiles);
    }

    [Fact]
    public async Task CapacityAndManualClearOnlyRemoveOwnedImagesAndEvictedKeysCanReload()
    {
        Directory.CreateDirectory(DirectoryPath);
        var unrelated = new[] { "my.jpg", "bangumi-0.jpg", "tmdb-1-s100.png", "bangumi-4.part", "tmdb-1.webp" };
        foreach (var file in unrelated) File.WriteAllBytes(Path.Combine(DirectoryPath, file), new byte[30]);
        var old = Path.Combine(DirectoryPath, "bangumi-8.jpg");
        File.WriteAllBytes(old, new byte[6]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        using var http = new HttpClient(new Handler());
        using var one = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero, maxCacheBytes: 10);
        using var two = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero, maxCacheBytes: 10);
        Assert.True((await one.DownloadTmdbBackdropAsync(5, Url)).Downloaded);
        Assert.True((await two.DownloadTmdbPosterAsync(5, Url)).Downloaded);
        Assert.Null(LibraryPosterCache.TryGetCachedPath(DirectoryPath, 8));
        Assert.NotNull(LibraryPosterCache.TryGetCachedTmdbPath(DirectoryPath, 5));
        Assert.NotNull(LibraryPosterCache.TryGetCachedTmdbPath(DirectoryPath, 5, backdrop: true));
        Assert.Equal(8, AppCacheManager.Inspect(_root).TotalBytes);
        Assert.True((await one.DownloadAsync(8, Url)).Downloaded);
        Assert.NotNull(LibraryPosterCache.TryGetCachedPath(DirectoryPath, 8));
        Assert.Equal(8, AppCacheManager.ClearAll(_root).RemovedBytes);
        Assert.Null(LibraryPosterCache.TryGetCachedPath(DirectoryPath, 8));
        Assert.All(unrelated, name => Assert.True(File.Exists(Path.Combine(DirectoryPath, name))));
    }

    [Fact]
    public async Task ConcurrentPublishRespectsSharedBudgetAndLeavesNoPartialFiles()
    {
        using var http = new HttpClient(new Handler());
        using var one = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero, maxCacheBytes: 16);
        using var two = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero, maxCacheBytes: 16);
        var results = await Task.WhenAll(Enumerable.Range(1, 30)
            .Select(id => (id % 2 == 0 ? one : two).DownloadAsync(id, Url)));
        Assert.All(results, result => Assert.True(result.Downloaded));
        Assert.InRange(AppCacheManager.Inspect(_root).TotalBytes, 4L, 16L);
        Assert.Empty(Directory.EnumerateFiles(DirectoryPath, "*.part"));
    }

    [Fact]
    public void ImportedImagePublishHonorsCapacityAndReplacesActiveDownload()
    {
        Directory.CreateDirectory(DirectoryPath);
        var old = Path.Combine(DirectoryPath, "tmdb-9-s99.webp");
        File.WriteAllBytes(old, new byte[6]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        var directory = PosterCacheDirectory.For(DirectoryPath);
        var temp = Path.Combine(DirectoryPath, "bangumi-7.jpg.import.part");
        File.WriteAllBytes(temp, new byte[8]);
        var destination = Path.Combine(DirectoryPath, "bangumi-7.jpg");
        directory.PublishImported("bangumi-7", temp, destination, 8, () => 10, CancellationToken.None);
        Assert.True(File.Exists(destination));
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(temp));
        Assert.Equal(8, AppCacheManager.Inspect(_root).TotalBytes);

        var stale = Path.Combine(DirectoryPath, "bangumi-8.png");
        File.WriteAllBytes(stale, new byte[2]);
        var replacementTemp = Path.Combine(DirectoryPath, "bangumi-8.updated.part");
        File.WriteAllBytes(replacementTemp, new byte[3]);
        var replacement = Path.Combine(DirectoryPath, "bangumi-8.jpg");
        directory.PublishImported("bangumi-8", replacementTemp, replacement, 3, () => 10, CancellationToken.None);
        Assert.True(File.Exists(replacement));
        Assert.False(File.Exists(stale));

        var tooLarge = Path.Combine(DirectoryPath, "bangumi-10.jpg.import.part");
        File.WriteAllBytes(tooLarge, new byte[11]);
        Assert.Throws<IOException>(() =>
            directory.PublishImported("bangumi-10", tooLarge, Path.Combine(DirectoryPath, "bangumi-10.jpg"), 11,
                () => 10, CancellationToken.None));
    }

    [Fact]
    public async Task ImportedImagePublishInvalidatesInFlightDownloadOfSameKey()
    {
        Directory.CreateDirectory(DirectoryPath);
        var handler = new Handler(blockFirst: true);
        using var http = new HttpClient(handler);
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero);
        var pending = cache.DownloadAsync(7, Url);
        await handler.Entered.Task.WaitAsync(Timeout);
        var temp = Path.Combine(DirectoryPath, "bangumi-7.import.part");
        File.WriteAllBytes(temp, [9]);
        var destination = Path.Combine(DirectoryPath, "bangumi-7.jpg");
        PosterCacheDirectory.For(DirectoryPath).PublishImported(
            "bangumi-7", temp, destination, 1, () => 1024, CancellationToken.None);
        handler.Release.TrySetResult();
        Assert.False((await pending.WaitAsync(Timeout)).Downloaded);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(destination));
        Assert.Empty(Directory.EnumerateFiles(DirectoryPath, "*.part"));
    }

    [Fact]
    public void SameKeyOldExtensionIsNotCountedAgainstNewImageBudget()
    {
        Directory.CreateDirectory(DirectoryPath);
        var old = Path.Combine(DirectoryPath, "bangumi-3.png");
        File.WriteAllBytes(old, new byte[2]);
        var temp = Path.Combine(DirectoryPath, "bangumi-3.import.part");
        File.WriteAllBytes(temp, new byte[10]);
        var destination = Path.Combine(DirectoryPath, "bangumi-3.jpg");
        PosterCacheDirectory.For(DirectoryPath).PublishImported(
            "bangumi-3", temp, destination, 10, () => 10, CancellationToken.None);
        Assert.True(File.Exists(destination));
        Assert.False(File.Exists(old));
        Assert.Equal(10, AppCacheManager.Inspect(_root).TotalBytes);
    }

    [Fact]
    public void LockedOldExtensionResidualRemainsInCapacityAccounting()
    {
        Directory.CreateDirectory(DirectoryPath);
        var old = Path.Combine(DirectoryPath, "bangumi-4.png");
        File.WriteAllBytes(old, new byte[4]);
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var directory = PosterCacheDirectory.For(DirectoryPath);
            var firstTemp = Path.Combine(DirectoryPath, "bangumi-4.import.part");
            File.WriteAllBytes(firstTemp, new byte[10]);
            var first = Path.Combine(DirectoryPath, "bangumi-4.jpg");
            directory.PublishImported("bangumi-4", firstTemp, first, 10, () => 20, CancellationToken.None);
            Assert.True(File.Exists(old));
            Assert.True(File.Exists(first));

            var secondTemp = Path.Combine(DirectoryPath, "bangumi-5.import.part");
            File.WriteAllBytes(secondTemp, new byte[8]);
            var second = Path.Combine(DirectoryPath, "bangumi-5.jpg");
            directory.PublishImported("bangumi-5", secondTemp, second, 8, () => 20, CancellationToken.None);
            Assert.True(File.Exists(second));
            Assert.False(File.Exists(first));
            Assert.True(File.Exists(old));
        }
        Assert.Equal(12, AppCacheManager.Inspect(_root).TotalBytes);
    }

    [Fact]
    public async Task LockedOldExtensionResidualCountsForDownloadCapacity()
    {
        Directory.CreateDirectory(DirectoryPath);
        var old = Path.Combine(DirectoryPath, "bangumi-4.png");
        File.WriteAllBytes(old, new byte[4]);
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var http = new HttpClient(new Handler(length: 10));
            using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero, maxCacheBytes: 20);
            var first = await cache.DownloadAsync(4, Url);
            Assert.True(first.Downloaded);
            Assert.True(File.Exists(first.Path));
            var second = await cache.DownloadAsync(5, Url);
            Assert.True(second.Downloaded);
            Assert.False(File.Exists(first.Path));
            Assert.True(File.Exists(second.Path));
            Assert.True(File.Exists(old));
        }
        Assert.Equal(14, AppCacheManager.Inspect(_root).TotalBytes);
    }

    [Fact]
    public async Task LockedVictimPreventsOverBudgetPublicationAndCanBeRetried()
    {
        Directory.CreateDirectory(DirectoryPath);
        var old = Path.Combine(DirectoryPath, "tmdb-1-s99.webp");
        File.WriteAllBytes(old, new byte[6]);
        using var http = new HttpClient(new Handler());
        using var cache = new LibraryPosterCache(DirectoryPath, http, TimeSpan.Zero, maxCacheBytes: 8);
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False((await cache.DownloadAsync(2, Url)).Downloaded);
            Assert.Null(LibraryPosterCache.TryGetCachedPath(DirectoryPath, 2));
            Assert.Empty(Directory.EnumerateFiles(DirectoryPath, "*.part"));
        }
        Assert.True((await cache.DownloadAsync(2, Url)).Downloaded);
        Assert.False(File.Exists(old));
    }

    public void Dispose() => TestFiles.TryDeleteDirectory(_root);

    private sealed class Handler(bool blockFirst = false, bool observeCancellation = false,
        string mediaType = "image/jpeg", int length = 4) : HttpMessageHandler
    {
        internal int Count;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var ordinal = Interlocked.Increment(ref Count);
            if (blockFirst && ordinal == 1)
            {
                Entered.TrySetResult();
                try
                {
                    await Release.Task.WaitAsync(Timeout, observeCancellation ? ct : CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    Canceled.TrySetResult();
                    throw;
                }
            }
            var body = new byte[length];
            for (var i = 0; i < body.Length; i++) body[i] = i == 0 ? (byte)ordinal : (byte)(i - 1);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
                {
                    Headers = { ContentType = new(mediaType) },
                },
            };
        }
    }
}
