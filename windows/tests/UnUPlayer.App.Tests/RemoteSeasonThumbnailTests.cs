using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class RemoteSeasonThumbnailTests : IDisposable
{
    private readonly string _data = TestFiles.CreateDirectory("remote-season-thumbs-");
    private string Cache => Path.Combine(_data, "cache", "library", "posters");
    private readonly LibraryScanTarget _target;
    private readonly LibraryShowRecord _show;
    private LibrarySeasonRecord Season => _show.Seasons.Single();

    public RemoteSeasonThumbnailTests()
    {
        SourcesStore.ResetForTests();
        SourcesStore.Configure(_data);
        var source = SourcesStore.AddWebDavSource("测试", "https://example.invalid/dav", "", "").Record;
        _target = LibraryScanTarget.Add(source, "/anime", "测试", LibraryScanMode.Nfo, []);
        _show = Publish();
    }

    public void Dispose()
    {
        SourcesStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_data);
    }

    private LibraryShowRecord Publish()
    {
        var root = _target.Remote!;
        var episodes = new[] { 26, 27 }.Select(number =>
        {
            var name = $"E{number}.mkv";
            var path = "/anime/A/S2/" + name;
            return new ScannedEpisode(2, number, path, name,
                LibraryScanRules.ComputeMediaKey(root.Kind, root.SourceId, path),
                null, 123, null, null, null, null, null, null);
        }).ToArray();
        var season = new ScannedSeason(2, null, null, null, "/anime/A/S2/", null, null, episodes);
        var show = new ScannedShow("/anime/A/", "A", "节目", null, null, null, null, null, null, null,
            null, null, [], [], [season], true, 12345) { MetadataMode = LibraryScanMode.Nfo };
        SourcesStore.PublishRemoteLibrary(root, [show], default);
        return SourcesStore.GetLibraryShow(Assert.Single(SourcesStore.ListLibraryShows()).Id)!;
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task EmptyStateRequiresAllVideosAndNoMatchingImages(bool complete, bool lastHasImage, bool expected)
    {
        var source = new Fixture { Complete = complete, LastHasImage = lastHasImage, FirstImageExtension = null };
        using var loader = new RemoteSeasonThumbnails(_show, Season, _ => source, Cache);
        Assert.False(loader.NoMatchingThumbnails);
        Assert.Equal(0, source.Listings);
        Assert.Null(await loader.LoadAsync(Season.Episodes[0], default));
        Assert.Equal(expected, loader.NoMatchingThumbnails);
        Assert.Equal(1, source.Listings);
        Assert.Equal(0, source.Downloads);
    }

    [Fact]
    public async Task ListingFailureDoesNotClaimSeasonHasNoImages()
    {
        var source = new Fixture { Offline = true };
        using var loader = new RemoteSeasonThumbnails(_show, Season, _ => source, Cache);
        await Assert.ThrowsAsync<IOException>(() => loader.LoadAsync(Season.Episodes[0], default));
        Assert.False(loader.NoMatchingThumbnails);
        Assert.True(source.Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task LazyDownloadPersistsOwnedFilesAndReplacesEvictedReferences()
    {
        var source = new Fixture { LastHasImage = true };
        using var loader = new RemoteSeasonThumbnails(_show, Season, _ => source, Cache);
        var paths = await Task.WhenAll(Season.Episodes.Select(episode => loader.LoadAsync(episode, default)));
        Assert.Equal(1, source.Listings);
        Assert.Equal(2, source.Downloads);
        var current = SourcesStore.GetLibraryShow(_show.Id)!;
        var season = Assert.Single(current.Seasons);
        Assert.Same(current, RemoteLibraryArtwork.FilterThumbnailReferences(current, Cache));
        Assert.All(season.Episodes, episode =>
        {
            Assert.NotNull(episode.ThumbPath);
            Assert.Equal(paths[episode.EpisodeNumber - 26], RemoteLibraryArtwork.Resolve(Cache, episode.ThumbPath!,
                current.LibraryId, current.ShowPath, $"s2e{episode.EpisodeNumber}"));
        });
        File.Delete(paths[0]!);
        var replacement = new Fixture { FirstImageExtension = ".webp" };
        using var retry = new RemoteSeasonThumbnails(current, season, _ => replacement, Cache);
        var repaired = await retry.LoadAsync(season.Episodes[0], default);
        Assert.NotNull(repaired);
        Assert.NotEqual(paths[0], repaired);
        Assert.Equal(repaired, SourcesStore.GetLibraryShow(_show.Id)!.Seasons.Single().Episodes[0].ThumbPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingDownloadCannotPublishIntoReplacedSeasonOrRemovedLibrary(bool remove)
    {
        var source = new Fixture { PauseDownload = true };
        using var loader = new RemoteSeasonThumbnails(_show, Season, _ => source, Cache);
        var pending = loader.LoadAsync(Season.Episodes[0], default);
        try
        {
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (remove) Assert.True(_target.Remove());
            else Assert.NotEqual(Season.Id, Publish().Seasons.Single().Id);
        }
        finally { source.Release.TrySetResult(); }
        Assert.Null(await pending);
        if (!remove)
            Assert.Null(SourcesStore.GetLibraryShow(_show.Id)!.Seasons.Single().Episodes[0].ThumbPath);
    }

    [Fact]
    public async Task RejectsChangedEpisodeAndCancelsOutstandingDownload()
    {
        var source = new Fixture { PauseDownload = true };
        using var loader = new RemoteSeasonThumbnails(_show, Season, _ => source, Cache);
        var episode = Season.Episodes[0];
        Assert.Null(await loader.LoadAsync(episode with { MediaKey = null }, default));
        Assert.Equal(0, source.Listings);
        Assert.Null(await loader.LoadAsync(episode with { EpisodeNumber = 1 }, default));
        Assert.Equal(0, source.Downloads);
        var loading = loader.LoadAsync(episode, default);
        await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        loader.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        await source.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(SourcesStore.GetLibraryShow(_show.Id)!.Seasons.Single().Episodes[0].ThumbPath);
    }

    private sealed class Fixture : MediaSource
    {
        public MediaSourceKind Kind => MediaSourceKind.WebDav;
        public string DisplayName => "测试";
        public bool Complete { get; init; } = true;
        public bool Offline { get; init; }
        public bool LastHasImage { get; init; }
        public bool PauseDownload { get; init; }
        public string? FirstImageExtension { get; init; } = ".jpg";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Listings { get; private set; }
        private int _downloads;
        public int Downloads => Volatile.Read(ref _downloads);

        public Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default)
        {
            Listings++;
            if (Offline) throw new IOException();
            MediaEntry FileEntry(string name) => new(name, path.TrimEnd('/') + "/" + name, false);
            var entries = new List<MediaEntry> { FileEntry("E26.mkv"), FileEntry("unrelated-thumb.jpg") };
            if (Complete) entries.Add(FileEntry("E27.mkv"));
            if (FirstImageExtension is not null) entries.Add(FileEntry("E26-thumb" + FirstImageExtension));
            if (LastHasImage) entries.Add(FileEntry("E27-thumb.jpeg"));
            return Task.FromResult<IReadOnlyList<MediaEntry>>(entries);
        }

        public async Task<bool> DownloadToFileAsync(string path, string target, long maxBytes = long.MaxValue,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _downloads);
            Started.TrySetResult();
            if (PauseDownload) await Release.Task.WaitAsync(ct);
            await File.WriteAllBytesAsync(target, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="), ct);
            return true;
        }

        public void Dispose() => Disposed.TrySetResult();
        public Task<bool> TestConnectionAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public PlayableMedia CreateQueueItem(MediaEntry entry) => throw new NotSupportedException();
    }
}
