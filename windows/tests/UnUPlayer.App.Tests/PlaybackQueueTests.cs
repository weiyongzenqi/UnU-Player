using UnUPlayer.App.Media;
using UnUPlayer.App.Services;
using UnUPlayer.App.Smb;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackQueueTests
{
    private static PlayableMedia Media(string id, MediaSourceKind kind = MediaSourceKind.Local) =>
        new(
            Url: $@"D:\media\{id}.mp4",
            Title: id,
            SourceKind: kind,
            MediaKey: MediaKeys.Local($@"D:\media\{id}.mp4"));

    private static PlayableMedia MediaAt(string path, MediaSourceKind kind = MediaSourceKind.Local) =>
        new(
            Url: path,
            Title: Path.GetFileName(path),
            SourceKind: kind,
            MediaKey: "test:" + path);

    [Fact]
    public void LateSeasonCompletionCanOnlyMoveTheAlreadyScheduledNextEpisode()
    {
        var before = new PlaybackQueue([Media("2"), Media("3")], 0);
        var after = new PlaybackQueue([Media("1"), Media("2"), Media("3")], 1);
        Assert.Equal(2, PlaybackQueueAutoAdvance.RemapPending(before, 1, after));
        Assert.Null(PlaybackQueueAutoAdvance.RemapPending(before, 0, after));
        Assert.Null(PlaybackQueueAutoAdvance.RemapPending(before, 1, after.MoveTo(0)));
        Assert.Null(PlaybackQueueAutoAdvance.RemapPending(before, 1, new([Media("2"), Media("2b"), Media("3")], 0)));
        Assert.Null(PlaybackQueueAutoAdvance.RemapPending(before, 1, new([Media("2")], 0)));
    }

    [Fact]
    public void CreateWindowKeepsCurrentNearCenterAndBoundsSize()
    {
        var ordered = Enumerable.Range(0, 1200).Select(index => Media($"ep{index:0000}")).ToList();

        var middle = PlaybackQueue.CreateWindow(ordered, 700);
        Assert.Equal(PlaybackQueue.MaxItems, middle.Items.Count);
        Assert.Equal(250, middle.CurrentIndex);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep0700.mp4"), middle.Current.MediaKey);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep0450.mp4"), middle.Items[0].MediaKey);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep0949.mp4"), middle.Items[^1].MediaKey);
        Assert.True(middle.HasPrevious);
        Assert.True(middle.HasNext);

        var first = PlaybackQueue.CreateWindow(ordered, 0);
        Assert.Equal(0, first.CurrentIndex);
        Assert.False(first.HasPrevious);
        Assert.True(first.HasNext);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep0000.mp4"), first.Items[0].MediaKey);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep0499.mp4"), first.Items[^1].MediaKey);

        var last = PlaybackQueue.CreateWindow(ordered, 1199);
        Assert.Equal(499, last.CurrentIndex);
        Assert.True(last.HasPrevious);
        Assert.False(last.HasNext);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep1199.mp4"), last.Items[^1].MediaKey);

        var smallOrdered = ordered.Take(3).ToList();
        var small = PlaybackQueue.CreateWindow(smallOrdered, 1, maxItems: 500);
        Assert.Equal(3, small.Items.Count);
        Assert.Equal(1, small.CurrentIndex);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep0001.mp4"), small.Current.MediaKey);
    }

    [Fact]
    public void CreateWindowValidatesInputsAndClearsNestedQueues()
    {
        var ordered = Enumerable.Range(0, 4).Select(index => Media($"ep{index}")).ToList();
        Assert.Throws<ArgumentNullException>(() => PlaybackQueue.CreateWindow(null!, 0));
        Assert.Throws<ArgumentException>(() => PlaybackQueue.CreateWindow([], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackQueue.CreateWindow(ordered, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackQueue.CreateWindow(ordered, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackQueue.CreateWindow(ordered, 0, maxItems: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackQueue.CreateWindow(ordered, 0, maxItems: PlaybackQueue.MaxItems + 1));
        Assert.Throws<ArgumentException>(() => PlaybackQueue.CreateWindow([ordered[0], null!, ordered[2]], 0));
        Assert.Throws<ArgumentException>(() =>
            new PlaybackQueue(Enumerable.Range(0, PlaybackQueue.MaxItems + 1).Select(index => Media($"ep{index}")).ToList(), 0));

        var nested = ordered[0] with { Queue = new PlaybackQueue(ordered, 1) };
        var withHeaders = ordered[1] with { Headers = new Dictionary<string, string> { ["Authorization"] = "Basic secret" } };
        var queue = PlaybackQueue.CreateWindow([nested, withHeaders], 0);
        Assert.Null(queue.Items[0].Queue);
        Assert.Null(queue.Current.Queue);
        Assert.Null(queue.Items[1].Headers);
        Assert.NotNull(withHeaders.Headers);
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.MoveTo(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.MoveTo(queue.Items.Count));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.Select(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.Select(queue.Items.Count));
    }

    [Fact]
    public void MoveToAndSelectPreserveItemsAndPrepareDelegate()
    {
        var ordered = Enumerable.Range(0, 4).Select(index => Media($"ep{index}")).ToList();
        Func<PlayableMedia, CancellationToken, Task<PlayableMedia>> prepare =
            (item, _) => Task.FromResult(item with { Title = item.Title + "-prepared" });
        var queue = PlaybackQueue.CreateWindow(ordered, 1, prepare);

        var moved = queue.MoveTo(2);
        Assert.Equal(queue.Items.Count, moved.Items.Count);
        Assert.Equal(2, moved.CurrentIndex);
        Assert.Same(prepare, moved.PrepareItemAsync);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep0.mp4"), moved.Items[0].MediaKey);
        Assert.Equal(MediaKeys.Local(@"D:\media\ep3.mp4"), moved.Items[^1].MediaKey);

        var selected = queue.Select(2);
        Assert.Equal(ordered[2].MediaKey, selected.MediaKey);
        Assert.NotNull(selected.Queue);
        Assert.Equal(2, selected.Queue!.CurrentIndex);
        Assert.Equal(queue.Items.Count, selected.Queue.Items.Count);
        Assert.Same(prepare, selected.Queue.PrepareItemAsync);
        Assert.All(selected.Queue.Items, item => Assert.Null(item.Queue));
        Assert.Null(selected.Queue.Current.Queue);

        var prepared = ordered[2] with
        {
            Url = "https://example.invalid/prepared.mp4",
            Queue = queue,
            Headers = new Dictionary<string, string> { ["Authorization"] = "Basic secret" },
        };
        var replaced = queue.ReplaceItem(2, prepared);
        Assert.Same(prepare, replaced.PrepareItemAsync);
        Assert.Equal(queue.Items.Count, replaced.Items.Count);
        Assert.Equal(1, replaced.CurrentIndex);
        Assert.Equal("https://example.invalid/prepared.mp4", replaced.Items[2].Url);
        Assert.Null(replaced.Items[2].Queue);
        Assert.Null(replaced.Items[2].Headers);
        Assert.NotNull(prepared.Headers);
        Assert.Equal(ordered[0].MediaKey, replaced.Items[0].MediaKey);
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.ReplaceItem(queue.Items.Count, prepared));
        Assert.Throws<ArgumentNullException>(() => queue.ReplaceItem(0, null!));
    }

    [Fact]
    public void SelectQueueEntriesFiltersOrderDeduplicatesAndKeepsCurrent()
    {
        var directory = new MediaEntry("folder", "/folder", IsDirectory: true);
        var a = new MediaEntry("a.mp4", "/a.mp4", false);
        var b = new MediaEntry("b.MKV", "/b.mkv", false);
        var notes = new MediaEntry("notes.txt", "/notes.txt", false);
        var duplicate = new MediaEntry("a-copy.mp4", "/a.mp4", false);
        var c = new MediaEntry("c.mp4", "/c.mp4", false);
        var entries = new[] { directory, a, b, notes, duplicate, c };

        var selected = PlaybackQueueBuilder.SelectQueueEntries(a, entries);
        Assert.Equal(["/a.mp4", "/b.mkv", "/c.mp4"], selected.Select(entry => entry.Path));
        Assert.Same(a, selected[0]);

        var outside = new MediaEntry("z.mp4", "/z.mp4", false);
        var withOutside = PlaybackQueueBuilder.SelectQueueEntries(outside, entries);
        Assert.Equal(["/a.mp4", "/b.mkv", "/c.mp4", "/z.mp4"], withOutside.Select(entry => entry.Path));
        Assert.Same(outside, withOutside[^1]);

        var caseVariants = new[]
        {
            new MediaEntry("a1.mp4", "/A.mp4", false),
            new MediaEntry("a2.mp4", "/a.mp4", false),
        };
        Assert.Equal(2, PlaybackQueueBuilder.SelectQueueEntries(caseVariants[0], caseVariants, StringComparer.Ordinal).Count);
        Assert.Single(PlaybackQueueBuilder.SelectQueueEntries(caseVariants[0], caseVariants, StringComparer.OrdinalIgnoreCase));

        Assert.Throws<ArgumentException>(() => PlaybackQueueBuilder.SelectQueueEntries(directory, entries));
        Assert.Throws<ArgumentNullException>(() => PlaybackQueueBuilder.SelectQueueEntries(null!, entries));
        Assert.Throws<ArgumentNullException>(() => PlaybackQueueBuilder.SelectQueueEntries(a, null!));
    }

    [Fact]
    public void AutoAdvancePolicyOnlyContinuesOnEofWhenAllowedAndNoTransitionInFlight()
    {
        Assert.Equal(2, PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", 1, 3, PlaybackEndBehaviors.AutoNext, transitionInFlight: false));
        Assert.Equal(1, PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", 0, 2, "AUTONEXT", transitionInFlight: false));
        Assert.Null(PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", 1, 3, PlaybackEndBehaviors.Pause, transitionInFlight: false));
        Assert.Null(PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", 2, 3, PlaybackEndBehaviors.AutoNext, transitionInFlight: false));
        Assert.Null(PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", 1, 3, PlaybackEndBehaviors.AutoNext, transitionInFlight: true));
        Assert.Null(PlaybackQueueAutoAdvance.ResolveNextIndex("ERROR", 1, 3, PlaybackEndBehaviors.AutoNext, transitionInFlight: false));
        Assert.Null(PlaybackQueueAutoAdvance.ResolveNextIndex("STOP", 1, 3, PlaybackEndBehaviors.AutoNext, transitionInFlight: false));
        Assert.Null(PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", -1, 3, PlaybackEndBehaviors.AutoNext, transitionInFlight: false));
        Assert.Null(PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", 0, 0, PlaybackEndBehaviors.AutoNext, transitionInFlight: false));
        Assert.Equal(1, PlaybackQueueAutoAdvance.ResolveNextIndex("EOF", 0, 2, "bogus", transitionInFlight: false));
        Assert.True(PlaybackQueueAutoAdvance.ShouldAbortAutomaticTransition(true, PlaybackEndBehaviors.Pause));
        Assert.True(PlaybackQueueAutoAdvance.ShouldAbortAutomaticTransition(true, "pause"));
        Assert.False(PlaybackQueueAutoAdvance.ShouldAbortAutomaticTransition(true, PlaybackEndBehaviors.AutoNext));
        Assert.False(PlaybackQueueAutoAdvance.ShouldAbortAutomaticTransition(false, PlaybackEndBehaviors.Pause));
    }

    [Fact]
    public void WebDavQueueEntryKeepsReadableTitleMetadataAndEncodedPath()
    {
        const string encodedPath = "/%E7%AC%AC01%E8%AF%9D.mp4";
        var item = new PlayableMedia(
            Url: "https://example.invalid" + encodedPath,
            Title: "第一话",
            SourceKind: MediaSourceKind.WebDav,
            MediaKey: MediaKeys.WebDav("conn", encodedPath),
            TmdbId: 77,
            SeasonNumber: 2,
            EpisodeNumber: 3);

        Assert.True(PlaybackQueueBuilder.TryBuildWebDavQueueEntry(item, out var entry));
        Assert.Equal("第一话", entry.Name);
        Assert.Equal(encodedPath, entry.Path);
        Assert.Equal(77, entry.TmdbId);
        Assert.Equal(2, entry.SeasonNumber);
        Assert.Equal(3, entry.EpisodeNumber);

        Assert.True(PlaybackQueueBuilder.TryBuildWebDavQueueEntry(item with { Title = "  " }, out var fallback));
        Assert.Equal("第01话.mp4", fallback.Name);
        Assert.Equal(encodedPath, fallback.Path);

        Assert.True(PlaybackQueueBuilder.TryBuildWebDavQueueEntry(item with { Url = "https://example.invalid/x" }, out var viaKey));
        Assert.Equal("第一话", viaKey.Name);
        Assert.Equal(encodedPath, viaKey.Path);
        Assert.False(PlaybackQueueBuilder.TryBuildWebDavQueueEntry(
            item with { SourceKind = MediaSourceKind.Local },
            out _));
        Assert.False(PlaybackQueueBuilder.TryBuildWebDavQueueEntry(
            item with { MediaKey = "not-webdav" },
            out _));
    }

    [Fact]
    public async Task PrepareWebDavQueueItemRejectsMissingMediaKeyAndUnstableKeyEntries()
    {
        using var transport = new WebDavHttpTransport();
        var source = new WebDavSource("conn", "name", "https://example.invalid/dav", "user", "pass", transport);
        var overlongPath = "/" + new string('a', 4096);
        Assert.Throws<ArgumentException>(() =>
            source.CreateQueueItem(new MediaEntry("long.mp4", overlongPath, false)));

        var valid = source.CreateQueueItem(
            new MediaEntry("ep01.mp4", "/ep01.mp4", false, TmdbId: 1, SeasonNumber: 2, EpisodeNumber: 3));
        Assert.NotNull(valid.MediaKey);
        Assert.Null(valid.Headers);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            PlaybackQueueBuilder.PrepareBrowserQueueItemAsync(source, valid with { MediaKey = null }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PlaybackQueueBuilder.PrepareBrowserQueueItemAsync(source, valid with { MediaKey = "not-webdav" }, CancellationToken.None));
    }

    [Fact]
    public void BrowserQueueItemsAreCreatedLazilyWithoutFileOrNetworkProbes()
    {
        var root = TestFiles.CreateDirectory("queue-lazy-");
        try
        {
            var missing = Path.Combine(root, "missing.mp4");
            using var local = new LocalMediaSource(root);
            var localItem = local.CreateQueueItem(new MediaEntry("missing.mp4", missing, false, TmdbId: 5));
            Assert.Equal(missing, localItem.Url);
            Assert.Equal(MediaKeys.Local(missing), localItem.MediaKey);
            Assert.Equal("missing.mp4", localItem.Title);
            Assert.Equal(5, localItem.TmdbId);
            Assert.Null(localItem.Headers);

            using var smb = new SmbMediaSource("conn-1", "nas", @"\\server\share", string.Empty, string.Empty);
            var smbItem = smb.CreateQueueItem(new MediaEntry(
                "ep01.mkv",
                "/anime/ep01.mkv",
                false,
                SeasonNumber: 1,
                EpisodeNumber: 2));
            Assert.Equal(@"\\server\share\anime\ep01.mkv", smbItem.Url);
            Assert.Equal(MediaKeys.Smb("conn-1", "/anime/ep01.mkv"), smbItem.MediaKey);
            Assert.Equal("ep01.mkv", smbItem.Title);
            Assert.Equal(1, smbItem.SeasonNumber);
            Assert.Equal(2, smbItem.EpisodeNumber);
            Assert.Null(smbItem.Headers);
            Assert.Throws<ArgumentException>(() => local.CreateQueueItem(
                new MediaEntry("outside.mp4", Path.Combine(Path.GetDirectoryName(root)!, "outside.mp4"), false)));
            Assert.Throws<ArgumentException>(() => smb.CreateQueueItem(
                new MediaEntry("bad", "/anime/../outside.mp4", false)));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task PrepareBrowserQueueItemValidatesLocalAndPreservesIdentity()
    {
        var root = TestFiles.CreateDirectory("queue-prepare-");
        try
        {
            var path = Path.Combine(root, "第01话.mp4");
            File.WriteAllBytes(path, [1, 2, 3]);
            using var source = new LocalMediaSource(root);
            var entry = new MediaEntry(
                "第01话.mp4",
                path,
                false,
                TmdbId: 9,
                SeasonNumber: 2,
                EpisodeNumber: 3);
            var item = source.CreateQueueItem(entry) with { ShowOverrideKey = "tmdb:9" };
            Assert.Null(item.Headers);

            var prepared = await PlaybackQueueBuilder.PrepareBrowserQueueItemAsync(source, item, CancellationToken.None);
            Assert.Equal(path, prepared.Url);
            Assert.Equal(item.MediaKey, prepared.MediaKey);
            Assert.Equal("第01话.mp4", prepared.Title);
            Assert.Equal(9, prepared.TmdbId);
            Assert.Equal(2, prepared.SeasonNumber);
            Assert.Equal(3, prepared.EpisodeNumber);
            Assert.Equal("tmdb:9", prepared.ShowOverrideKey);
            Assert.Null(prepared.Headers);
            Assert.Null(prepared.Queue);

            File.Delete(path);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                PlaybackQueueBuilder.PrepareBrowserQueueItemAsync(source, item, CancellationToken.None));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task PrepareBrowserQueueItemForSmbDoesNotDependOnLiveSource()
    {
        var smb = new SmbMediaSource("conn-1", "nas", @"\\server\share", string.Empty, string.Empty);
        var item = smb.CreateQueueItem(new MediaEntry("ep01.mkv", "/anime/ep01.mkv", false));
        smb.Dispose();

        // 主窗口关闭来源会释放 SmbMediaSource；队列准备必须给出路径校验错误而不是 ObjectDisposedException。
        var wrongKey = item with { MediaKey = MediaKeys.Smb("other", "/anime/ep01.mkv") };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PlaybackQueueBuilder.PrepareBrowserQueueItemAsync(smb, wrongKey, CancellationToken.None));

        var wrongUrl = item with { Url = @"\\server\share\anime\other.mkv" };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PlaybackQueueBuilder.PrepareBrowserQueueItemAsync(smb, wrongUrl, CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            smb.PrepareQueuedItemAsync(item with { SourceKind = MediaSourceKind.Local }, CancellationToken.None));

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            smb.PrepareQueuedItemAsync(item, canceled.Token));
    }

    [Fact]
    public async Task BuildBrowserQueueResolvesSiblingsSkipsFailuresAndPreservesPreparedCurrent()
    {
        var entries = new[]
        {
            new MediaEntry("folder", "/folder", IsDirectory: true),
            new MediaEntry("a.mp4", "/a.mp4", false, TmdbId: 10, SeasonNumber: 1, EpisodeNumber: 1),
            new MediaEntry("b.mp4", "/b.mp4", false),
            new MediaEntry("c.mp4", "/c.mp4", false, TmdbId: 30, SeasonNumber: 2, EpisodeNumber: 3),
            new MediaEntry("notes.txt", "/notes.txt", false),
        };
        var current = entries[3];
        var headers = new Dictionary<string, string> { ["Authorization"] = "Basic secret" };
        var preparedCurrent = new PlayableMedia(
            Url: "https://example.invalid/prepared-c.mp4",
            Title: "prepared-c",
            SourceKind: MediaSourceKind.Local,
            MediaKey: "test:/c.mp4",
            Headers: headers,
            TmdbId: 30,
            SeasonNumber: 2,
            EpisodeNumber: 3);
        Func<PlayableMedia, CancellationToken, Task<PlayableMedia>> prepare =
            (item, _) => Task.FromResult(item with { Url = item.Url + "?prepared=1" });
        using var source = new FakeMediaSource("/b.mp4");

        var queue = PlaybackQueueBuilder.BuildBrowserQueue(
            source,
            entries,
            current,
            preparedCurrent,
            prepare,
            CancellationToken.None);

        Assert.Equal(["/a.mp4", "/c.mp4"], queue.Items.Select(item => item.MediaKey!["test:".Length..]));
        Assert.Equal(1, queue.CurrentIndex);
        Assert.Same(prepare, queue.PrepareItemAsync);
        Assert.Null(queue.Items[0].Queue);
        Assert.Equal("https://example.invalid/prepared-c.mp4", queue.Current.Url);
        Assert.Null(queue.Current.Headers);
        Assert.NotNull(preparedCurrent.Headers);
        Assert.Null(queue.Items[0].Headers);
        Assert.Equal(30, queue.Current.TmdbId);
        Assert.Equal(["/a.mp4", "/b.mp4"], source.QueueItemPaths);
        Assert.Equal(0, source.ResolvePlayMediaCalls);
        Assert.Equal("resolved-a.mp4", queue.Items[0].Title);
        Assert.Equal(10, queue.Items[0].TmdbId);
        Assert.Equal(1, queue.Items[0].SeasonNumber);
        Assert.Equal(1, queue.Items[0].EpisodeNumber);

        var selected = queue.Select(0);
        Assert.Equal("resolved-a.mp4", selected.Title);
        Assert.Equal(0, selected.Queue!.CurrentIndex);
        var prepared = await selected.Queue.PrepareItemAsync!(selected, CancellationToken.None);
        Assert.EndsWith("?prepared=1", prepared.Url);
    }

    [Fact]
    public void BuildBrowserQueueTrimsLargeDirectoriesBeforeBuildingSiblings()
    {
        var entries = Enumerable.Range(0, 700)
            .Select(index => new MediaEntry($"ep{index:0000}.mp4", $"/ep{index:0000}.mp4", false, TmdbId: index + 1))
            .ToList();
        var current = entries[600];
        var prepared = new PlayableMedia("prepared", "ep0600", MediaSourceKind.Local, MediaKey: "test:/ep0600.mp4");
        using var source = new FakeMediaSource();

        var queue = PlaybackQueueBuilder.BuildBrowserQueue(source, entries, current, prepared);

        Assert.Equal(PlaybackQueue.MaxItems, queue.Items.Count);
        Assert.Equal(400, queue.CurrentIndex);
        Assert.Same(prepared, queue.Current);
        Assert.Equal(499, source.QueueItemPaths.Count);
        Assert.Equal(0, source.ResolvePlayMediaCalls);
        Assert.DoesNotContain("/ep0600.mp4", source.QueueItemPaths);
        Assert.Equal("/ep0200.mp4", queue.Items[0].MediaKey!["test:".Length..]);
        Assert.Equal("/ep0699.mp4", queue.Items[^1].MediaKey!["test:".Length..]);
    }

    [Fact]
    public void BuildBrowserQueueHonorsCancellationAndSupportsCurrentOutsideEntries()
    {
        var current = new MediaEntry("z.mp4", "/z.mp4", false);
        var entries = new[] { new MediaEntry("a.mp4", "/a.mp4", false) };
        var prepared = new PlayableMedia("prepared-z", "z", MediaSourceKind.Local, MediaKey: "test:/z.mp4");
        using var source = new FakeMediaSource();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            PlaybackQueueBuilder.BuildBrowserQueue(source, entries, current, prepared, ct: canceled.Token));

        var queue = PlaybackQueueBuilder.BuildBrowserQueue(source, entries, current, prepared);
        Assert.Equal(["/a.mp4", "/z.mp4"], queue.Items.Select(item => item.MediaKey!["test:".Length..]));
        Assert.Equal(1, queue.CurrentIndex);
        Assert.Same(prepared, queue.Current);
        Assert.Equal(0, source.ResolvePlayMediaCalls);
    }

    private sealed class FakeMediaSource : MediaSource
    {
        private readonly HashSet<string> _failingPaths;

        public FakeMediaSource(params string[] failingPaths)
        {
            _failingPaths = new HashSet<string>(failingPaths, StringComparer.Ordinal);
        }

        public List<string> QueueItemPaths { get; } = [];
        public int ResolvePlayMediaCalls { get; private set; }
        public MediaSourceKind Kind => MediaSourceKind.Local;
        public string DisplayName => "fake";

        public PlayableMedia CreateQueueItem(MediaEntry entry)
        {
            QueueItemPaths.Add(entry.Path);
            if (_failingPaths.Contains(entry.Path))
            {
                throw new ArgumentException("模拟单个兄弟项非法");
            }
            return new PlayableMedia(
                Url: "resolved" + entry.Path,
                Title: "resolved-" + entry.Name,
                SourceKind: Kind,
                MediaKey: "test:" + entry.Path,
                Headers: new Dictionary<string, string> { ["Authorization"] = "Basic secret" },
                TmdbId: entry.TmdbId,
                SeasonNumber: entry.SeasonNumber,
                EpisodeNumber: entry.EpisodeNumber);
        }

        public Task<PlayableMedia> ResolvePlayMediaAsync(MediaEntry entry, CancellationToken ct = default)
        {
            ResolvePlayMediaCalls++;
            throw new InvalidOperationException("队列构造不应逐项解析媒体");
        }

        public Task<IReadOnlyList<MediaEntry>> ListFolderAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<MediaEntry>> ListFolderAllAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> TestConnectionAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> ReadTextFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DownloadToFileAsync(string path, string destinationPath, long maxBytes = long.MaxValue, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> DeleteFileAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
