using System.Collections.Concurrent;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryDirectoryLookaheadTests
{
    [Theory]
    [InlineData(MediaSourceKind.WebDav, 8, 3)]
    [InlineData(MediaSourceKind.WebDav, 2, 2)]
    [InlineData(MediaSourceKind.WebDav, 1, 1)]
    [InlineData(MediaSourceKind.Smb, 4, 1)]
    public async Task ListingsOverlapWithinWindowButPublishInOrder(MediaSourceKind kind, int width, int expected)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new Fixture(kind)
        {
            BeforeList = (path, ct) => path == "/root/A" ? release.Task.WaitAsync(ct) : Task.CompletedTask,
        };
        var scan = LocalLibraryScanner.ScanAsync(source, Request(kind, width));
        // 根目录同步返回，首个目录挂起。预取可以完成，但不提前读相邻节目的 NFO。
        try
        {
            Assert.Equal(new[] { "/root", "/root/A", "/root/B", "/root/C" }.Take(expected + 1), source.Listings);
            Assert.Empty(source.Headers);
        }
        finally { release.TrySetResult(); }
        var result = await scan;
        Assert.Empty(result.Errors);
        Assert.Equal(new[] { "A", "B", "C", "D" }, result.Shows.Select(show => show.FolderName));
        Assert.Equal(new[] { "/root/A", "/root/B", "/root/C", "/root/D" }, source.Headers);
        Assert.Equal(5, source.Listings.Count);
        Assert.Equal(5, result.ScannedDirectories);
    }

    [Fact]
    public async Task CancellationDrainsAllPendingRequests()
    {
        using var cancellation = new CancellationTokenSource();
        using var source = new Fixture
        {
            BeforeList = (_, ct) => Task.Delay(Timeout.Infinite, ct),
        };
        var scan = LocalLibraryScanner.ScanAsync(source, Request(), cancellation.Token);
        var started = source.Listings.Count;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.Equal(4, started);
        Assert.Equal(0, source.Active);
    }

    [Fact]
    public async Task DepthLimitCancelsUnconsumedSiblingRequests()
    {
        using var source = new Fixture
        {
            ChildUnderFirst = true,
            BeforeList = (path, ct) => path == "/root/A" ? Task.CompletedTask : Task.Delay(Timeout.Infinite, ct),
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await LocalLibraryScanner.ScanAsync(source, Request() with { MaxDepth = 1 }, timeout.Token);
        Assert.True(result.DepthExceeded);
        Assert.Equal(new[] { "/root", "/root/A", "/root/B", "/root/C" }, source.Listings);
        Assert.Equal(0, source.Active);
    }

    [Fact]
    public async Task FailedListingIsObservedOnceAndRemainsBlocking()
    {
        using var source = new Fixture
        {
            BeforeList = (path, _) => path == "/root/B" ? throw new IOException() : Task.CompletedTask,
        };
        var result = await LocalLibraryScanner.ScanAsync(source, Request());
        Assert.Single(result.Errors);
        Assert.False(result.OnlyMetadataErrors);
        Assert.Equal(new[] { "A", "C", "D" }, result.Shows.Select(show => show.FolderName));
        Assert.Single(source.Listings, path => path == "/root/B");
    }

    [Fact]
    public async Task DirectoryBudgetCountsEachRequestOnceAndSkipsKnownShows()
    {
        using var source = new Fixture();
        var result = await LocalLibraryScanner.ScanAsync(source, Request() with
        {
            MaxDepth = 1,
            MaxDirectories = 3,
            KnownShowPaths = new HashSet<string> { "/root/B" },
        });
        Assert.True(result.Stopped);
        Assert.Equal(new[] { "/root", "/root/A", "/root/C" }, source.Listings);
        Assert.Equal(new[] { "A", "C" }, result.Shows.Select(show => show.FolderName));
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, "/root/season01-poster.jpg")]
    [InlineData(true, false, "/root/Season%201/poster.jpg")]
    public async Task DirectEpisodesDoNotDownloadTheShowPosterAgain(bool nested, bool explicitPoster, string? expected)
    {
        using var source = new Fixture { SingleShow = true, Nested = nested, ExplicitPoster = explicitPoster };
        var result = await LocalLibraryScanner.ScanAsync(source, Request());
        Assert.Empty(result.Errors);
        var show = Assert.Single(result.Shows);
        Assert.Equal(expected, Assert.Single(show.Seasons).SeasonPosterPath);
        var cache = TestFiles.CreateDirectory("nfo-poster-");
        try
        {
            var root = new RemoteLibraryRoot("test", source.Kind, "测试", "/root");
            var cached = await new RemoteLibraryArtwork(root, source, cache).CacheAsync(result.Shows, default);
            Assert.NotNull(Assert.Single(cached).PosterPath);
            Assert.Single(source.Downloads, path => path == "/root/poster.jpg");
            Assert.Equal(expected is null ? 1 : 2, source.Downloads.Count);
            if (expected is not null) Assert.Contains(expected, source.Downloads);
        }
        finally { TestFiles.TryDeleteDirectory(cache); }
    }

    private static LibraryScanRequest Request(MediaSourceKind kind = MediaSourceKind.WebDav, int width = 3) =>
        new("test", kind, "test", "/root")
        {
            RemotePolicy = new RemoteScanPolicy(new LibrarySettings { ScanConcurrency = width }),
        };

    private sealed class Fixture(MediaSourceKind kind = MediaSourceKind.WebDav) : MediaSource
    {
        public string DisplayName => "测试";
        public MediaSourceKind Kind => kind;
        public ConcurrentQueue<string> Listings { get; } = new();
        public ConcurrentQueue<string> Headers { get; } = new();
        public ConcurrentQueue<string> Downloads { get; } = new();
        public Func<string, CancellationToken, Task>? BeforeList { get; init; }
        public bool SingleShow { get; init; }
        public bool ChildUnderFirst { get; init; }
        public bool Nested { get; init; }
        public bool ExplicitPoster { get; init; }
        private int _active;
        public int Active => Volatile.Read(ref _active);

        public async Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default)
        {
            path = path.TrimEnd('/');
            Listings.Enqueue(path);
            MediaEntry Folder(string name) => new(name, path + "/" +
                (kind == MediaSourceKind.WebDav ? Uri.EscapeDataString(name) + "/" : name), true);
            MediaEntry FileEntry(string name) => new(name, path + "/" + name, false);
            if (!SingleShow && path == "/root") return [Folder("D"), Folder("C"), Folder("B"), Folder("A")];
            if (BeforeList is { } before)
            {
                Interlocked.Increment(ref _active);
                try { await before(path, ct); }
                finally { Interlocked.Decrement(ref _active); }
            }
            if (ChildUnderFirst && path == "/root/A") return [Folder("Child")];
            if (Nested && path == "/root") return [FileEntry("tvshow.nfo"), FileEntry("poster.jpg"), Folder("Season 1")];
            var entries = new List<MediaEntry> { FileEntry("poster.jpg"), FileEntry("S01E01.mkv") };
            entries.Add(FileEntry(Nested ? "season.nfo" : "tvshow.nfo"));
            if (ExplicitPoster) entries.Add(FileEntry("season01-poster.jpg"));
            return entries;
        }

        public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default)
        {
            if (path.EndsWith("/season.nfo", StringComparison.Ordinal))
                return Task.FromResult<string?>("<season><seasonnumber>1</seasonnumber></season>");
            Headers.Enqueue(path[..path.LastIndexOf('/')]);
            return Task.FromResult<string?>("<tvshow><title>节目</title></tvshow>");
        }

        public Task<bool> DownloadToFileAsync(string path, string destinationPath, long maxBytes = long.MaxValue,
            CancellationToken ct = default)
        {
            Downloads.Enqueue(path);
            File.WriteAllBytes(destinationPath, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            return Task.FromResult(true);
        }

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
