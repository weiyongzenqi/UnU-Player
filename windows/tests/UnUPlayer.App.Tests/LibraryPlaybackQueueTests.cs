using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryPlaybackQueueTests
{
    [Theory]
    [InlineData(MediaSourceKind.WebDav)]
    [InlineData(MediaSourceKind.Smb)]
    public async Task RemoteEpisodesArePreparedLazilyAndInvalidatedWhenRootChanges(MediaSourceKind kind)
    {
        var data = TestFiles.CreateDirectory("remote-library-playback-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(data);
            var webDav = kind == MediaSourceKind.WebDav;
            var source = webDav
                ? SourcesStore.AddWebDavSource("远程", "https://example.invalid/dav/", "", "").Record
                : SourcesStore.AddSmbSource("远程", @"\\nas\share", "", "").Record;
            Assert.True(SourcesStore.AddRemoteLibraryRoot(source, "/shows"));
            var folder = webDav ? "/shows/Some%20Show" : "/shows/Some Show";
            ScannedEpisode Scan(int number)
            {
                var path = $"{folder}/S1/E{number}.mkv";
                return new ScannedEpisode(1, number, path, $"E{number}.mkv",
                    LibraryScanRules.ComputeMediaKey(kind, source.Id, path), null, 1024,
                    null, null, null, null, null, null);
            }
            var scanned = new ScannedShow(folder, "Some Show", "示例", null, null, null, null, null,
                123, null, null, null, [], [],
                [new ScannedSeason(1, null, null, null, folder + "/S1", null, null, [Scan(1), Scan(2)])],
                true, 1700000000000);
            LibraryShowRecord Publish(ScannedShow? snapshot = null)
            {
                SourcesStore.PublishRemoteLibrary(Assert.Single(SourcesStore.ListRemoteLibraryRoots()), [snapshot ?? scanned], default);
                return SourcesStore.GetLibraryShow(Assert.Single(SourcesStore.ListLibraryShows()).Id)!;
            }
            var show = Publish();
            var episodes = Assert.Single(show.Seasons).Episodes;
            var calls = 0;
            var removeDuringPrepare = false;
            Task<PlayableMedia> Resolve(MediaSourceRecord expected, PlayableMedia item, CancellationToken ct)
            {
                calls++;
                Assert.Equal(source.Id, expected.Id);
                Assert.Empty(expected.SecretProtected);
                Assert.Empty(item.Url);
                Assert.Null(item.Headers);
                if (removeDuringPrepare) Assert.True(SourcesStore.RemoveRemoteLibraryRoot(source.Id, "/shows"));
                return Task.FromResult(item with
                {
                    Url = webDav ? "https://example.invalid/file?temporary=1" : @"\\nas\share\file.mkv",
                    Headers = new Dictionary<string, string> { ["Authorization"] = "temporary" }
                });
            }

            Assert.Throws<InvalidOperationException>(() => LibraryPlaybackQueue.BuildCurrent(show, episodes[0]));
            var current = await LibraryPlaybackQueue.PrepareCurrentAsync(show, episodes[0], default, Resolve);
            Assert.Equal(1, calls);
            Assert.Equal(kind, current.SourceKind);
            Assert.Equal("tmdb:123", current.ShowOverrideKey);
            Assert.Equal("E1.mkv", current.DanmakuFileName);
            Assert.Equal(Scan(1).MediaKey, current.MediaKey);
            Assert.NotEmpty(current.Url);
            var queue = Assert.IsType<PlaybackQueue>(current.Queue);
            Assert.Equal(2, queue.Items.Count);
            var prepare = queue.PrepareItemAsync!;
            // 模拟首播后重扫。即使重建了季记录，原队列也应能切到同一集。
            var refreshed = Publish();
            Assert.Equal(episodes[1].Id, refreshed.Seasons[0].Episodes[1].Id);
            var next = await prepare(queue.Items[1], default);
            Assert.Equal(2, calls);
            Assert.Equal(Scan(2).MediaKey, next.MediaKey);
            Assert.Same(queue, queue.ReplaceItem(1, next));
            Assert.All(queue.Items, item => { Assert.Empty(item.Url); Assert.Null(item.Headers); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                prepare(queue.Items[1], new CancellationToken(canceled: true)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                prepare(queue.Items[1] with { MediaKey = "local:C:/fake.mkv" }, default));
            Assert.Equal(2, calls);

            removeDuringPrepare = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => prepare(queue.Items[0], default));
            Assert.Equal(3, calls);
            Assert.True(SourcesStore.AddRemoteLibraryRoot(source, "/shows"));
            var rebuilt = Publish();
            await Assert.ThrowsAsync<InvalidOperationException>(() => prepare(queue.Items[1], default));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LibraryPlaybackQueue.PrepareCurrentAsync(show, episodes[0], default, Resolve));
            Assert.Equal(3, calls);

            removeDuringPrepare = false;
            var reopened = await LibraryPlaybackQueue.PrepareCurrentAsync(
                rebuilt, rebuilt.Seasons[0].Episodes[0], default, Resolve);
            var rebuiltQueue = Assert.IsType<PlaybackQueue>(reopened.Queue);
            Assert.Equal(4, calls);
            // 同一文件改集号后即使再改回，旧身份也不能复活。未改动的第一集仍可用。
            Publish(scanned with
            {
                Seasons = [scanned.Seasons[0] with { Episodes = [Scan(1), Scan(2) with { EpisodeNumber = 3 }] }]
            });
            var restored = Publish();
            Assert.Equal(rebuilt.Seasons[0].Episodes[0].Id, restored.Seasons[0].Episodes[0].Id);
            Assert.NotEqual(rebuilt.Seasons[0].Episodes[1].Id, restored.Seasons[0].Episodes[1].Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rebuiltQueue.PrepareItemAsync!(rebuiltQueue.Items[1], default));
            Assert.Equal(4, calls);

            var changed = webDav
                ? SourcesStore.UpdateWebDavSource(source.Id, "新来源", "https://other.invalid/dav/", "",
                    WebDavSecretChange.KeepExisting)
                : SourcesStore.UpdateSmbSource(source.Id, "新来源", @"\\other\share", "",
                    SmbSecretChange.KeepExisting);
            Assert.NotNull(changed);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rebuiltQueue.PrepareItemAsync!(rebuiltQueue.Items[0], default));
            Assert.Equal(4, calls);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(data);
        }
    }

    [Fact]
    public void BuildsCurrentEpisodeQueueWithSeasonContextAndMetadata()
    {
        var ep1 = Episode("ep-1", "season-1", 1, 1, "第一话", null);
        var ep2 = Episode("ep-2", "season-1", 1, 2, "第二话", "local:/custom/ep2.mkv");
        var season1 = Season("season-1", "show-1", 1, new BangumiIni(100, 0), ep1, ep2);
        var season2 = Season("season-2", "show-1", 2, null, Episode("ep-3", "season-2", 2, 1));
        var show = Show("show-1", "示例番剧", [season1, season2], tmdbId: 123);

        var current = LibraryPlaybackQueue.BuildCurrent(show, ep2);

        Assert.NotNull(current.Queue);
        Assert.Equal(2, current.Queue!.Items.Count);
        Assert.Equal(1, current.Queue.CurrentIndex);
        Assert.Equal("示例番剧 · S01E02 · 第二话", current.Title);
        Assert.Equal("local:/custom/ep2.mkv", current.MediaKey);
        Assert.Equal(@"D:\root\show\S1\E2.mkv", current.Url);
        Assert.Equal(123L, current.TmdbId);
        Assert.Equal(1L, current.SeasonNumber);
        Assert.Equal(2L, current.EpisodeNumber);
        Assert.Equal("tmdb:123", current.ShowOverrideKey);

        var orphan = Episode("orphan", "missing-season", 3, 4, "孤立", null);
        var orphanCurrent = LibraryPlaybackQueue.BuildCurrent(show, orphan);
        Assert.NotNull(orphanCurrent.Queue);
        Assert.Single(orphanCurrent.Queue!.Items);
        Assert.Equal(0, orphanCurrent.Queue.CurrentIndex);
        Assert.Equal("示例番剧 · S03E04 · 孤立", orphanCurrent.Title);
        Assert.Equal(@"D:\root\show\S3\E4.mkv", orphanCurrent.Url);
        Assert.Equal(@"local:D:\root\show\S3\E4.mkv", orphanCurrent.MediaKey);

        var blankTitle = Episode("ep-3", "", 1, 3, "   ", null);
        var blankCurrent = LibraryPlaybackQueue.BuildCurrent(show, blankTitle);
        Assert.NotNull(blankCurrent.Queue);
        Assert.Equal(3, blankCurrent.Queue!.Items.Count);
        Assert.Equal(2, blankCurrent.Queue.CurrentIndex);
        Assert.Equal("示例番剧 · S01E03", blankCurrent.Title);
        Assert.Equal(@"local:D:\root\show\S1\E3.mkv", blankCurrent.MediaKey);
    }

    [Fact]
    public void ResolvesInitialSeasonByNumberThenBangumiLinkThenLowestSeasonNumber()
    {
        var ep1 = Episode("ep-1", "season-1", 1, 1);
        var ep2 = Episode("ep-2", "season-2", 2, 1);
        var season1 = Season("season-1", "show-1", 1, null, ep1);
        var season2 = Season("season-2", "show-1", 2, new BangumiIni(100, 0), ep2);
        var show = Show("show-1", "示例番剧", [season2, season1]);

        Assert.Same(season1, LibraryPlaybackQueue.ResolveInitialSeason(show, preferredSeasonNumber: 1, bangumiSubjectId: 100));
        Assert.Same(season2, LibraryPlaybackQueue.ResolveInitialSeason(show, preferredSeasonNumber: 99, bangumiSubjectId: 100));
        Assert.Same(season2, LibraryPlaybackQueue.ResolveInitialSeason(show, preferredSeasonNumber: null, bangumiSubjectId: 100));
        Assert.Same(season1, LibraryPlaybackQueue.ResolveInitialSeason(show));
        Assert.Same(season1, LibraryPlaybackQueue.ResolveInitialSeason(show, preferredSeasonNumber: null, bangumiSubjectId: 0));
        Assert.Same(season1, LibraryPlaybackQueue.ResolveInitialSeason(show, preferredSeasonNumber: 99, bangumiSubjectId: 0));

        var emptyShow = Show("show-2", "空番剧", []);
        Assert.Null(LibraryPlaybackQueue.ResolveInitialSeason(emptyShow, preferredSeasonNumber: 1, bangumiSubjectId: 100));
    }

    private static LibraryShowRecord Show(
        string id,
        string title,
        IReadOnlyList<LibrarySeasonRecord> seasons,
        long? tmdbId = null) =>
        new(
            id,
            "lib-1",
            "local",
            title,
            @"D:\root\show",
            title,
            null,
            2024,
            null,
            null,
            null,
            tmdbId,
            null,
            null,
            null,
            [],
            [],
            seasons,
            1700000000000,
            null,
            null,
            null,
            0,
            false);

    private static LibrarySeasonRecord Season(
        string id,
        string showId,
        int number,
        BangumiIni? bangumi,
        params LibraryEpisodeRecord[] episodes) =>
        new(
            id,
            showId,
            number,
            null,
            2024,
            null,
            $@"D:\root\show\S{number}",
            null,
            bangumi,
            episodes);

    private static LibraryEpisodeRecord Episode(
        string id,
        string seasonId,
        int seasonNumber,
        int episodeNumber,
        string? title = null,
        string? mediaKey = null) =>
        new(
            id,
            seasonId,
            seasonNumber,
            episodeNumber,
            $@"D:\root\show\S{seasonNumber}\E{episodeNumber}.mkv",
            $"E{episodeNumber}.mkv",
            mediaKey,
            null,
            0,
            title,
            null,
            null,
            null,
            null,
            null);
}
