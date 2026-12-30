using System.Diagnostics;
using System.Text.Json;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryScanProgressTests : IDisposable
{
    private readonly string _data = TestFiles.CreateDirectory("scan-progress-");
    private string Cache => Path.Combine(_data, "cache", "library", "posters");

    public LibraryScanProgressTests()
    {
        SourcesStore.ResetForTests();
        SourcesStore.Configure(_data);
    }

    public void Dispose()
    {
        SourcesStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_data);
    }

    [Fact]
    public async Task LocalProgressCountsOnlyPlayableCompleteShowsAndSkipsKnownPaths()
    {
        var root = Directory.CreateDirectory(Path.Combine(_data, "media")).FullName;
        void Add(string name, string file, string text = "")
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(folder, file), text);
        }
        const string nfo = "<tvshow><title>节目</title></tvshow>";
        Add("A", "tvshow.nfo", nfo);
        Add("A", "poster.jpg");
        Add("A", "01.mkv");
        Add("A", "02.mkv");
        Add("B", "01.mkv");
        Add("C", "tvshow.nfo", nfo);
        Add("D", "tvshow.nfo", nfo);
        Add("D", "01.mkv");
        Add("D/Season 2", "season.nfo", "<season>");
        Add("D/Season 2", "S02E01.mkv");
        var target = LibraryScanTarget.AddLocal(root, "本地", LibraryScanMode.Automatic, []);
        var events = new List<LibraryScanProgress>();
        var result = await target.ScanAsync(default, progress: events.Add);
        Assert.NotEmpty(result.Errors);
        Assert.Equal(Enumerable.Range(1, result.ScannedDirectories),
            events.Where(item => item.Preview is null).Select(item => item.Directories));
        var previews = events.Where(item => item.Preview is not null).ToArray();
        Assert.Equal(2, previews.Length);
        Assert.Equal((1, 2), (previews[0].Shows, previews[0].Episodes));
        Assert.Equal((2, 3), (previews[1].Shows, previews[1].Episodes));
        Assert.NotEqual(previews[0].Preview!.Id, previews[1].Preview!.Id);
        Assert.Equal(Path.Combine(root, "A", "poster.jpg"), previews[0].Preview!.PosterPath);
        var stored = SourcesStore.ListLibraryShows();
        foreach (var item in previews)
        {
            var preview = item.Preview!;
            var show = Assert.Single(stored, row => row.ShowPath == preview.ShowPath);
            Assert.True(preview.IsScanPreview);
            Assert.False(show.IsScanPreview);
            Assert.Equal(target.SourceId, preview.LibraryId);
            Assert.Equal("local", preview.SourceKind);
            Assert.Equal(root, preview.LocalRoot);
            Assert.Equal(show.EpisodeCount, preview.EpisodeCount);
            Assert.Equal(show.Title, preview.Title);
        }
        events.Clear();
        await target.ScanAsync(default, incremental: true, progress: events.Add);
        Assert.All(events, item => Assert.Null(item.Preview));
    }

    [Fact]
    public async Task CancelFromPreviewPreventsPublishAndObserverFailureDoesNotBlockRetry()
    {
        var root = Directory.CreateDirectory(Path.Combine(_data, "media")).FullName;
        File.WriteAllText(Path.Combine(root, "01.mkv"), "");
        var target = LibraryScanTarget.AddLocal(root, "本地", LibraryScanMode.Anchor, []);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => target.ScanAsync(cancellation.Token,
            progress: item => { if (item.Preview is not null) cancellation.Cancel(); }));
        Assert.Empty(SourcesStore.ListLibraryShows());
        var next = await target.ScanAsync(default, progress: _ => throw new InvalidOperationException());
        Assert.Empty(next.Errors);
        Assert.Equal(1, next.StoredShows);
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav, "webdav")]
    [InlineData(MediaSourceKind.Smb, "smb")]
    public async Task RemotePosterRefreshUsesOneDownloadAndStablePreviewId(MediaSourceKind kind, string expected)
    {
        var root = RemoteRoot(kind);
        using var fixture = new Fixture(kind);
        var events = new List<LibraryScanProgress>();
        var result = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default, progress: events.Add);
        Assert.Empty(result.Errors);
        Assert.Equal(1, fixture.Downloads);
        Assert.Equal(1, fixture.Listings);
        var stored = Assert.Single(SourcesStore.ListLibraryShows());
        var previews = events.Where(item => item.Preview is not null).ToArray();
        Assert.Equal(2, previews.Length);
        var before = previews[0].Preview!;
        var after = previews[1].Preview!;
        Assert.Equal(before.Id, after.Id);
        Assert.StartsWith("scan:", before.Id);
        Assert.DoesNotContain("private", before.Id);
        Assert.Equal(stored.ShowPath, before.ShowPath);
        Assert.Equal(stored.Id, SourcesStore.FindPublishedShowId(after));
        Assert.Null(SourcesStore.FindPublishedShowId(after with { ScannedAtMs = after.ScannedAtMs + 1 }));
        Assert.Null(SourcesStore.FindPublishedShowId(after with { SourceNfoTmdbId = (after.SourceNfoTmdbId ?? 0) + 1 }));
        Assert.Null(SourcesStore.FindPublishedShowId(stored));
        Assert.Equal(root.SourceId, before.LibraryId);
        Assert.Equal(expected, before.SourceKind);
        Assert.Null(before.LocalRoot);
        Assert.Null(before.PosterPath);
        Assert.Null(after.PosterUrl);
        Assert.Equal(stored.PosterPath, after.PosterPath);
        Assert.Equal(Cache, Path.GetDirectoryName(after.PosterPath));
        Assert.True(File.Exists(after.PosterPath));
        Assert.All(previews, item => Assert.Equal((1, 1, 1), (item.Directories, item.Shows, item.Episodes)));
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav, 4, false)]
    [InlineData(MediaSourceKind.WebDav, 1, true)]
    [InlineData(MediaSourceKind.Smb, 4, false)]
    public async Task NfoPosterAndReadOnlyDetailAreAvailableBeforeNextShowCompletes(
        MediaSourceKind kind, int concurrency, bool incremental)
    {
        var root = RemoteRoot(kind, LibraryScanMode.Nfo);
        var buffer = new LibraryScanBuffer();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poster = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LibraryShowRecord? opened = null;
        using var fixture = new Fixture(kind)
        {
            BeforeSecondShow = token =>
            {
                second.TrySetResult();
                return release.Task.WaitAsync(token);
            },
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scan = RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, timeout.Token, incremental,
            progress =>
            {
                buffer.Report(progress);
                if (progress.Preview is { PosterPath: null } item) opened ??= buffer.ReadPreview(item.Id).Show;
                if (progress.Preview?.PosterPath is not null) poster.TrySetResult();
            }, new RemoteScanPolicy(new LibrarySettings { ScanConcurrency = concurrency }));
        try
        {
            await Task.WhenAll(second.Task, poster.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(scan.IsCompleted);
            Assert.Empty(SourcesStore.ListLibraryShows());
            Assert.Null(buffer.Read(false).Previews);
            var preview = Assert.Single(buffer.Read(true).Previews!);
            Assert.True(preview.IsScanPreview);
            Assert.True(File.Exists(preview.PosterPath));
            Assert.Equal(preview.PosterPath, await LibraryWallPosters.FindAsync(preview, Cache, null, default));
            var (detail, localRoot) = buffer.ReadPreview(preview.Id);
            Assert.Null(localRoot);
            Assert.Equal(preview.PosterPath, detail!.PosterPath);
            Assert.Empty(Assert.Single(Assert.Single(detail.Seasons).Episodes).VideoPath);
            Assert.NotNull(opened);
            Assert.Null(opened.PosterPath);
            var updated = buffer.WithLatestPoster(opened);
            Assert.Equal(preview.PosterPath, updated.PosterPath);
            Assert.Same(opened.Seasons, updated.Seasons);
            Assert.Same(updated, buffer.WithLatestPoster(updated));
            var stale = opened with { ScannedAtMs = opened.ScannedAtMs - 1 };
            Assert.Same(stale, buffer.WithLatestPoster(stale));
            var published = opened with { IsScanPreview = false };
            Assert.Same(published, buffer.WithLatestPoster(published));
        }
        finally
        {
            release.TrySetResult();
            await scan;
        }
        Assert.Empty((await scan).Errors);
        Assert.Equal(2, fixture.Downloads);
        Assert.Equal(2, buffer.Read(true).Previews!.Count);
        var stored = SourcesStore.ListLibraryShows();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, row => Assert.True(File.Exists(row.PosterPath)));
    }

    [Fact]
    public async Task SlowOrFailedPostersDoNotBlockNfoPreviewsOrRepeatDuringFinalBatch()
    {
        const int total = 48;
        var root = RemoteRoot(MediaSourceKind.WebDav, LibraryScanMode.Nfo);
        var firstDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allRecognized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<LibraryScanProgress>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var fixture = new Fixture(root.Kind)
        {
            ShowCount = total,
            BeforeSecondShow = token => firstDownload.Task.WaitAsync(token),
            Download = async token =>
            {
                firstDownload.TrySetResult();
                // 首图一直等待到最后一部完成。队列饱和也必须继续扫描，不能等图片让出空间。
                await allRecognized.Task.WaitAsync(token);
                return false;
            },
        };
        var result = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, timeout.Token,
            progress: item =>
            {
                events.Add(item);
                if (item.Shows == total) allRecognized.TrySetResult();
            }, policy: new RemoteScanPolicy(new LibrarySettings { ScanConcurrency = 2 }));
        Assert.Equal(total, result.StoredShows);
        Assert.Equal(total, fixture.Downloads);
        Assert.Contains($"失败 {total} 张", Assert.Single(result.Errors));
        Assert.Equal(Enumerable.Range(1, total), events.Where(x => x.Preview is not null).Select(x => x.Shows));
        Assert.All(events, item => Assert.Null(item.Preview?.PosterPath));
    }

    [Fact]
    public async Task CancellationDrainsOverlappingWebDavPosterAndListingBeforeReturning()
    {
        var root = RemoteRoot(MediaSourceKind.WebDav, LibraryScanMode.Nfo);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stopped = 0;
        async Task BlockAsync(TaskCompletionSource signal, CancellationToken token)
        {
            signal.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Interlocked.Increment(ref stopped); }
        }
        using var fixture = new Fixture(root.Kind)
        {
            BeforeSecondShow = token => BlockAsync(listing, token),
            Download = async token => { await BlockAsync(download, token); return false; },
        };
        var scan = RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, cancellation.Token,
            progress: _ => { }, policy: new RemoteScanPolicy(new LibrarySettings { ScanConcurrency = 2 }));
        try { await Task.WhenAll(listing.Task, download.Task).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        }
        Assert.Equal(2, stopped);
        Assert.Empty(SourcesStore.ListLibraryShows());
    }

    [Theory]
    [InlineData("directory", "远程目录读取失败")]
    [InlineData("tvshow.nfo", "节目文件 tvshow.nfo 读取失败")]
    [InlineData("season.nfo", "季文件 season.nfo 读取失败")]
    [InlineData("S01E01.nfo", "单集 NFO 读取失败")]
    [InlineData("broken", "季文件 season.nfo 无法解析")]
    public async Task RemoteErrorsIdentifyStageWithoutPathOrExceptionDetails(string failure, string stage)
    {
        var root = RemoteRoot(MediaSourceKind.WebDav);
        using var fixture = new Fixture(root.Kind, failure);
        var result = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default);
        var error = Assert.Single(result.Errors);
        Assert.Contains(stage, error);
        Assert.DoesNotContain("private", error);
        Assert.DoesNotContain("secret", error);
        Assert.Equal(0, fixture.Downloads);
        Assert.Empty(SourcesStore.ListLibraryShows());
    }

    [Theory]
    [InlineData(MediaSourceKind.WebDav, 4)]
    [InlineData(MediaSourceKind.Smb, 1)]
    [InlineData(MediaSourceKind.Local, 1)]
    public async Task OnlyWebDavBatchesEpisodeReadsAndMergesInVideoOrder(MediaSourceKind kind, int width)
    {
        var gates = Enumerable.Range(0, 9).Select(_ =>
            new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var started = 0;
        using var fixture = new Fixture(kind)
        {
            ReadEpisode = (number, _) =>
            {
                Interlocked.Increment(ref started);
                return gates[number - 1].Task;
            },
        };
        var scan = ScanEpisodesAsync(fixture);
        var firstBatch = Volatile.Read(ref started);
        // 逆序完成。相同 NFO 集号必须留给文件名排序靠前的剧集。
        for (var i = gates.Length - 1; i >= 0; i--)
            gates[i].SetResult($"<episodedetails><title>第{i + 1}集</title><episode>1</episode></episodedetails>");
        var result = await scan;
        Assert.Equal(width, firstBatch);
        Assert.Equal(gates.Length, started);
        Assert.Empty(result.Errors);
        var episodes = Assert.Single(Assert.Single(result.Shows).Seasons).Episodes;
        Assert.Equal(gates.Length, episodes.Count);
        for (var i = 0; i < episodes.Count; i++)
        {
            Assert.Equal($"S01E{i + 1:00}.mkv", episodes[i].VideoName);
            Assert.Equal($"第{i + 1}集", episodes[i].Title);
            Assert.Equal(i + 1, episodes[i].EpisodeNumber);
        }
    }

    [Fact]
    public void RemoteScanSettingsPreserveDefaultsAndNormalizeInvalidValues()
    {
        var context = SettingsJsonContext.Default.AppSettings;
        var settings = JsonSerializer.Deserialize("{}", context)!;
        var library = settings.Library;
        Assert.Equal((4, 16, 600, 0), (library.ScanConcurrency, library.ScanDepth, library.ScanTimeoutSeconds, library.ScanRequestIntervalMs));
        library.ScanConcurrency = 8;
        library.ScanDepth = 13;
        library.ScanTimeoutSeconds = 1800;
        library.ScanRequestIntervalMs = 100;
        var saved = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, context), context)!.Library;
        saved.Normalize();
        Assert.Equal((8, 13, 1800, 100), (saved.ScanConcurrency, saved.ScanDepth, saved.ScanTimeoutSeconds, saved.ScanRequestIntervalMs));
        var invalid = JsonSerializer.Deserialize("""
            {"library":{"scanConcurrency":"bad","scanDepth":-1,"scanTimeoutSeconds":99999,"scanRequestIntervalMs":2100}}
            """, context)!.Library;
        invalid.Normalize();
        Assert.Equal((4, 16, 600, 2000), (invalid.ScanConcurrency, invalid.ScanDepth, invalid.ScanTimeoutSeconds, invalid.ScanRequestIntervalMs));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    public async Task RemoteScanningUsesOneConcurrencySnapshot(int width)
    {
        var root = RemoteRoot(MediaSourceKind.WebDav);
        var settings = new LibrarySettings { ScanConcurrency = width };
        var policy = new RemoteScanPolicy(settings);
        settings.ScanConcurrency = 4;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        using var fixture = new Fixture(root.Kind)
        {
            ReadEpisode = async (number, ct) =>
            {
                Interlocked.Increment(ref started);
                await gate.Task.WaitAsync(ct);
                return $"<episodedetails><episode>{number}</episode></episodedetails>";
            },
        };
        var scan = RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default, policy: policy);
        var first = Volatile.Read(ref started);
        gate.TrySetResult();
        var result = await scan;
        Assert.Equal(width, first);
        Assert.Equal(9, result.Episodes);
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData(MediaSourceKind.Smb)]
    [InlineData(MediaSourceKind.WebDav)]
    public async Task RequestSpacingIncludesListingMetadataAndUncachedPoster(MediaSourceKind kind)
    {
        var root = RemoteRoot(kind);
        using var fixture = new Fixture(kind);
        var policy = new RemoteScanPolicy(new LibrarySettings { ScanRequestIntervalMs = 25 });
        var watch = Stopwatch.StartNew();
        var result = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default, policy: policy);
        Assert.Empty(result.Errors);
        Assert.Equal(1, fixture.Downloads);
        // 一次目录、三份 NFO、一次海报，共四个起始间隔。
        Assert.True(watch.ElapsedMilliseconds >= 99);
    }

    [Fact]
    public async Task TimeoutAndCallerCancellationDuringThrottleKeepStoredShow()
    {
        var root = RemoteRoot(MediaSourceKind.WebDav);
        using var original = new Fixture(root.Kind);
        await RemoteLibraryScanner.ScanAndPublishAsync(root, original, Cache, default);
        var row = Assert.Single(SourcesStore.ListLibraryShows());
        var before = SourcesStore.GetLibraryShow(row.Id)!.Seasons.Single();
        using var fixture = new Fixture(root.Kind);
        var slow = new LibrarySettings { ScanRequestIntervalMs = 2000 };
        var policy = new RemoteScanPolicy(slow) { Timeout = TimeSpan.FromMilliseconds(80) };
        var result = await RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, default, policy: policy);
        Assert.Contains("超时", Assert.Single(result.Errors));
        Assert.Equal(0, result.RemovedShows);
        using var cancel = new CancellationTokenSource();
        var pending = RemoteLibraryScanner.ScanAndPublishAsync(root, fixture, Cache, cancel.Token, policy: new RemoteScanPolicy(slow));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, fixture.Downloads);
        Assert.Equal(before.Id, SourcesStore.GetLibraryShow(row.Id)!.Seasons.Single().Id);
    }

    [Fact]
    public async Task WebDavStartsFifthReadBeforeSlowFourthFinishes()
    {
        var fifth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new Fixture(MediaSourceKind.WebDav)
        {
            ReadEpisode = async (number, ct) =>
            {
                if (number == 4) await slow.Task.WaitAsync(ct);
                if (number == 5) fifth.TrySetResult();
                return $"<episodedetails><episode>{number}</episode></episodedetails>";
            },
        };
        var scan = ScanEpisodesAsync(fixture);
        try { await fifth.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
        finally { slow.TrySetResult(); }
        Assert.Empty((await scan).Errors);
    }

    [Fact]
    public async Task WebDavCancellationDrainsCurrentBatchWithoutStartingTheNext()
    {
        using var cancel = new CancellationTokenSource();
        var started = 0;
        var finished = 0;
        using var fixture = new Fixture(MediaSourceKind.WebDav)
        {
            ReadEpisode = async (_, ct) =>
            {
                Interlocked.Increment(ref started);
                try { await Task.Delay(Timeout.Infinite, ct); return null; }
                finally { Interlocked.Increment(ref finished); }
            },
        };
        var scan = ScanEpisodesAsync(fixture, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.Equal(4, started);
        Assert.Equal(started, finished);
    }

    [Fact]
    public async Task WebDavMalformedOptionalNfoUsesFilename()
    {
        using var malformed = new Fixture(MediaSourceKind.WebDav)
        {
            ReadEpisode = (_, _) => Task.FromResult<string?>("<broken>"),
        };
        var fallback = await ScanEpisodesAsync(malformed);
        Assert.Empty(fallback.Errors);
        Assert.Equal(Enumerable.Range(1, 9),
            Assert.Single(Assert.Single(fallback.Shows).Seasons).Episodes.Select(item => item.EpisodeNumber));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task WebDavReadFailureBlocksPartialPublishEvenAfterSeasonConflict(int unreadable)
    {
        var started = 0;
        using var conflict = new Fixture(MediaSourceKind.WebDav)
        {
            ReadEpisode = (number, _) =>
            {
                Interlocked.Increment(ref started);
                if (number == unreadable) throw new IOException("secret");
                return Task.FromResult<string?>("<episodedetails><season>2</season></episodedetails>");
            },
        };
        var failed = await ScanEpisodesAsync(conflict);
        Assert.Equal(4, started);
        Assert.False(failed.OnlyMetadataErrors);
        Assert.False(Assert.Single(failed.Shows).Complete);
        var expected = new[] { "远程单集 NFO 读取失败", "远程番剧季号冲突" };
        if (unreadable == 4) Array.Reverse(expected);
        Assert.Equal(expected, failed.Errors.Select(error => error.Message));
    }

    private static Task<LibraryScanResult> ScanEpisodesAsync(Fixture fixture, CancellationToken ct = default) =>
        LocalLibraryScanner.ScanAsync(fixture, new LibraryScanRequest("source", fixture.Kind, "source",
            fixture.Kind == MediaSourceKind.Local ? @"D:\Season1" : "/Season1", LibraryScanMode.Automatic), ct);

    private static RemoteLibraryRoot RemoteRoot(MediaSourceKind kind, LibraryScanMode mode = LibraryScanMode.Automatic)
    {
        var source = kind == MediaSourceKind.WebDav
            ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav", "", "").Record
            : SourcesStore.AddSmbSource("远程", @"\\nas\anime", "", "").Record;
        // 使用仅供节目封面的锚点，避免同目录的 poster.jpg 同时被识别为季海报。
        return LibraryScanTarget.Add(source, "/private", "节目", mode, ["cover.jpg"]).Remote!;
    }

    private sealed class Fixture(MediaSourceKind kind, string? failure = null) : MediaSource
    {
        public string DisplayName => "测试";
        public MediaSourceKind Kind => kind;
        public int Listings { get; private set; }
        private int _downloads;
        public int Downloads => Volatile.Read(ref _downloads);
        public int ShowCount { get; init; } = 2;
        public Func<int, CancellationToken, Task<string?>>? ReadEpisode { get; init; }
        public Func<CancellationToken, Task>? BeforeSecondShow { get; init; }
        public Func<CancellationToken, Task<bool>>? Download { get; init; }

        public Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default)
        {
            Listings++;
            if (failure == "directory") throw new IOException("secret");
            if (BeforeSecondShow is not null && path.TrimEnd('/') == "/private")
            {
                var suffix = kind == MediaSourceKind.WebDav ? "/" : "";
                return Task.FromResult<IReadOnlyList<MediaEntry>>(Enumerable.Range(1, ShowCount)
                    .Select(i => new MediaEntry($"Show{i:000}", $"/private/Show{i:000}" + suffix, true)).ToArray());
            }
            MediaEntry FileEntry(string name) => new(name, path.TrimEnd('/') + "/" + name, false);
            if (ReadEpisode is not null)
            {
                var entries = new List<MediaEntry> { FileEntry("tvshow.nfo") };
                for (var i = 9; i >= 1; i--)
                {
                    entries.Add(FileEntry($"S01E{i:00}.mkv"));
                    entries.Add(FileEntry($"S01E{i:00}.nfo"));
                }
                return Task.FromResult<IReadOnlyList<MediaEntry>>(entries);
            }
            return ListShowAsync();
            async Task<IReadOnlyList<MediaEntry>> ListShowAsync()
            {
                if (BeforeSecondShow is not null && path.TrimEnd('/') == "/private/Show002")
                    await BeforeSecondShow(ct);
                return [FileEntry("tvshow.nfo"), FileEntry("season.nfo"), FileEntry("S01E01.nfo"),
                    FileEntry("S01E01.mkv"), FileEntry("cover.jpg")];
            }
        }

        public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default)
        {
            var name = Path.GetFileName(path);
            if (ReadEpisode is not null && name.StartsWith("S01E", StringComparison.Ordinal))
                return ReadEpisode(int.Parse(name.AsSpan(4, 2)), ct);
            if (failure == name) throw new IOException("secret");
            return Task.FromResult<string?>(name switch
            {
                "tvshow.nfo" => "<tvshow><title>节目</title></tvshow>",
                "season.nfo" when failure == "broken" => "<season>",
                "season.nfo" => "<season><seasonnumber>1</seasonnumber></season>",
                "S01E01.nfo" => "<episodedetails><episode>1</episode></episodedetails>",
                _ => null,
            });
        }

        public Task<bool> DownloadToFileAsync(string path, string destinationPath, long maxBytes = long.MaxValue,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _downloads);
            if (Download is not null) return Download(ct);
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
