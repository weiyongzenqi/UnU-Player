using UnUPlayer.App.Data;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerEpisodeQueueTests
{
    private static MediaServerEpisodeQueue Builder(MediaServerVendor vendor) => new(
        new("conn", vendor, "家庭服", "https://media.example.test", "srv", null, "user", "test"),
        new MediaServerConnectionService(new NoConnections(), () => throw new InvalidOperationException()));

    private sealed class NoConnections : IMediaServerConnectionStore
    {
        public IReadOnlyList<MediaServerConnection> LoadAll() => [];
        public void Add(MediaServerConnection connection, bool allowCleartext) => throw new NotSupportedException();
        public void Update(MediaServerConnection connection, bool allowCleartext) => throw new NotSupportedException();
        public void Remove(string id) => throw new NotSupportedException();
    }

    private static MediaServerItem Episode(int n) => new($"item-{n}", $"第 {n} 集", MediaServerItemKind.Episode,
        false, "Video", "mkv", 1200000, null, 2026, "节目", n, 2, null, new(150000, false, 10))
    {
        SeriesId = "series",
        SeasonId = "season",
    };

    private static PlayableMedia Prepared(MediaServerVendor vendor, int n) => new(
        "https://cdn.example.test/file?temporary", "示例", vendor.SourceKind(),
        MediaServerHistoryKeys.MediaKey(vendor, "srv", "user", $"item-{n}"),
        new Dictionary<string, string> { ["Authorization"] = "private" },
        MediaServerPlayback: new(vendor, "conn", "srv", "user", $"item-{n}", "source", "temporary",
            MediaServerPlayMethod.DirectPlay));

    [Theory]
    [InlineData(MediaServerVendor.Jellyfin)]
    [InlineData(MediaServerVendor.Emby)]
    public async Task QueueIsOrderedScopedAndDoesNotRetainPreparedFiles(MediaServerVendor vendor)
    {
        var selected = Episode(2) with { Overview = "当集内容" };
        var playback = Prepared(vendor, 2);
        var queue = Builder(vendor).Create(playback, selected,
        [
            Episode(10), selected, Episode(1), Episode(2), Episode(3) with { SeasonId = "other" },
            Episode(4) with { SeriesId = "other" }, Episode(5) with { ParentIndexNumber = 3 },
            Episode(6) with { Kind = MediaServerItemKind.Movie }, Episode(7) with { IsFolder = true },
            Episode(8) with { SeasonId = null },
        ]);
        Assert.Equal(new long?[] { 1, 2, 10 }, queue.Items.Select(i => i.EpisodeNumber));
        Assert.Equal(1, queue.CurrentIndex);
        Assert.Equal(150.0, queue.Current.InitialPositionSeconds);
        Assert.Equal(selected.Overview, queue.Current.ServerOverview);
        Assert.DoesNotContain(selected.Overview!, queue.Current.ToString());
        Assert.Null(queue.MoveTo(0).Current.ServerOverview);
        Assert.All(queue.Items, item =>
        {
            Assert.Empty(item.Url);
            Assert.Null(item.Headers);
            Assert.Null(item.MediaServerPlayback);
            Assert.Null(item.ExternalSubtitles);
        });
        Assert.Same(queue, queue.ReplaceItem(1, playback));
        Assert.Equal(playback.MediaKey, queue.Current.MediaKey);
        Assert.NotNull(queue.CompleteSeasonAsync);
        Assert.True(queue.HasPrevious);
        Assert.False(queue.HasNext);
        Assert.False(queue.MoveTo(2).HasPrevious);
        Assert.NotNull(queue.MoveTo(2).CompleteSeasonAsync);
        var prepare = queue.PrepareItemAsync!;
        // 删除来源、跨账号伪造媒体键和取消均不能退回已经使用过的播放地址。
        await Assert.ThrowsAsync<MediaServerException>(() => prepare(queue.Current, default));
        var wrongAccount = queue.Current with { MediaKey = MediaServerHistoryKeys.MediaKey(vendor, "srv", "another", "item-2") };
        await Assert.ThrowsAsync<MediaServerException>(() => prepare(wrongAccount, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepare(queue.Current, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(MediaServerVendor.Jellyfin)]
    [InlineData(MediaServerVendor.Emby)]
    public async Task MissingMiddleEpisodeCannotBeSkippedDuringOrAfterFailedLookup(MediaServerVendor vendor)
    {
        var builder = Builder(vendor);
        var partial = builder.Create(Prepared(vendor, 1), Episode(1), [Episode(1), Episode(3)]);
        static int? Next(PlaybackQueue queue) => PlaybackQueueAutoAdvance.ResolveNextIndex(
            "EOF", queue, queue.CurrentIndex, PlaybackEndBehaviors.AutoNext, false);
        Assert.False(partial.HasNext);
        Assert.Null(Next(partial));
        await Assert.ThrowsAsync<MediaServerException>(() => partial.CompleteSeasonAsync!(partial.Current, default));
        Assert.Null(Next(partial));
        var third = partial.MoveTo(1);
        Assert.False(third.HasPrevious);
        Assert.NotNull(third.CompleteSeasonAsync);
        var full = builder.Create(Prepared(vendor, 1), Episode(1), [Episode(3), Episode(1), Episode(2)], true);
        Assert.Equal(1, Next(full));
        Assert.Equal(2L, full.Items[1].EpisodeNumber);
        // 已经确认完整的季允许用户按服务端实际目录连播，缺少文件不影响切换。
        var onlyTwo = builder.Create(Prepared(vendor, 1), Episode(1), [Episode(1), Episode(3)], true);
        Assert.Equal(1, Next(onlyTwo));
    }

    [Fact]
    public async Task DelayedPageRestoresTheActualNeighborEvenWhenUserHasAlreadyMoved()
    {
        var vendor = MediaServerVendor.Emby;
        var builder = Builder(vendor);
        var first = builder.Create(Prepared(vendor, 1), Episode(1), [Episode(1), Episode(3)]);
        var delayed = new TaskCompletionSource<MediaServerPage<MediaServerItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = MediaServerEpisodeQueue.ReadPagesAsync("season", (query, _) =>
            query.StartIndex == 0
                ? Task.FromResult(new MediaServerPage<MediaServerItem>([Episode(1), Episode(3)], 0, query.Limit, 3, 2))
                : delayed.Task, default);
        Assert.False(lookup.IsCompleted);
        Assert.False(first.CanStep(1));
        var third = first.MoveTo(1);
        Assert.False(third.CanStep(-1));
        delayed.SetResult(new([Episode(2)], 2, 200, 3, 1));
        var (items, complete) = await lookup;
        Assert.True(complete);
        var completed = builder.Create(Prepared(vendor, 3), Episode(3), items, complete);
        Assert.True(completed.CanStep(-1));
        Assert.Equal(2L, completed.Items[completed.CurrentIndex - 1].EpisodeNumber);
        Assert.Null(completed.CompleteSeasonAsync);
    }

    [Fact]
    public void CompleteSeasonIsBoundedAndMovieDoesNotRequestSiblings()
    {
        var builder = Builder(MediaServerVendor.Jellyfin);
        var selected = Episode(610);
        var playback = Prepared(MediaServerVendor.Jellyfin, 610);
        var queue = builder.Create(playback, selected, Enumerable.Range(1, 650).Select(Episode), completeSeason: true);
        Assert.Null(queue.CompleteSeasonAsync);
        Assert.Equal(PlaybackQueue.MaxItems, queue.Items.Count);
        Assert.Equal(playback.MediaKey, queue.Current.MediaKey);
        Assert.True(queue.HasNext);
        Assert.True(queue.HasPrevious);
        var movie = builder.Create(playback, selected with { Kind = MediaServerItemKind.Movie }, [Episode(1), selected]);
        Assert.Single(movie.Items);
        Assert.Null(movie.CompleteSeasonAsync);
        Assert.NotNull(movie.PrepareItemAsync);
        Assert.NotNull(builder.Create(playback).CompleteSeasonAsync);
    }

    [Fact]
    public async Task EmptyLastPageCannotEraseAnEarlierGap()
    {
        foreach (int? total in new int?[] { null, 2, 3, 4 })
        {
            var (items, complete) = await MediaServerEpisodeQueue.ReadPagesAsync("season", (query, _) =>
                Task.FromResult(query.StartIndex == 0
                    ? new MediaServerPage<MediaServerItem>([Episode(1), Episode(3)], 0, query.Limit, 3, 2)
                    : new MediaServerPage<MediaServerItem>([], 2, query.Limit, total, 0)), default);
            Assert.False(complete);
            Assert.Equal(2, items.Count);
            var vendor = MediaServerVendor.Emby;
            Assert.False(Builder(vendor).Create(Prepared(vendor, 1), items[0], items, complete).HasNext);
        }
    }

    [Fact]
    public void ConflictingPageCountsStayIncompleteEvenIfTheyLaterAgree()
    {
        var progress = new SeasonPageProgress().Observe(new([Episode(1)], 0, 1, 3, 1), 0, 1);
        var changed = progress.Observe(new([Episode(2)], 1, 1, 2, 1), 1, 2);
        Assert.False(changed.Complete);
        Assert.False(changed.Observe(new([Episode(3)], 2, 1, 3, 1), 2, 3).Complete);
        Assert.True(progress.Observe(new([Episode(2), Episode(3)], 1, 2, null, 2), 1, 3).Complete);
    }

    [Fact]
    public async Task PagingStopsWhenServerRepeatsThePreviousPage()
    {
        var pages = new List<int>();
        var (items, complete) = await MediaServerEpisodeQueue.ReadPagesAsync("season", (query, _) =>
        {
            Assert.Equal("season", query.ParentId);
            Assert.False(query.Recursive);
            Assert.Equal(MediaServerItemKind.Episode, Assert.Single(query.IncludeItemTypes!));
            pages.Add(query.StartIndex);
            return Task.FromResult(new MediaServerPage<MediaServerItem>(
                query.StartIndex == 0 ? [Episode(1), Episode(2)] : [Episode(2), Episode(3)],
                query.StartIndex, query.Limit, 100, 2));
        }, default);
        Assert.Equal(3, items.Count);
        Assert.False(complete);
        Assert.Equal(new[] { 0, 2 }, pages);
    }

    [Fact]
    public void DirectPlayOnlyReportsVerifiedEmbeddedOrExternalSubtitleIndices()
    {
        static MediaServerMediaStream Stream(int index, string type, bool external = false) =>
            new(index, type, null, null, null, external, null, null, false);
        static PlayerTrackInfo Selected(string type, long index, bool external = false) =>
            new(77, type, "", "", "", false, true, external, false, index);
        static PlayerTrackInfo SelectedExternal(long id, int? streamIndex) =>
            new(id, "sub", "", "", "", false, true, true, false, 99) { ServerStreamIndex = streamIndex };
        var map = new MediaServerTrackMap([Stream(0, "Audio"), Stream(2, "Subtitle"), Stream(3, "Subtitle", true),
            Stream(4, "Audio"), Stream(4, "Subtitle")]);
        var selected = map.Resolve([Selected("audio", 0), Selected("sub", 2)]);
        Assert.Equal(0, selected.Audio);
        Assert.Equal(2, selected.Subtitle);
        var externalSelected = map.Resolve([Selected("audio", 0), SelectedExternal(12, 3)]);
        Assert.Equal(0, externalSelected.Audio);
        Assert.Equal(3, externalSelected.Subtitle);
        var invalid = map.Resolve([Selected("audio", 2), Selected("audio", 4), Selected("sub", 2, true),
            Selected("sub", 3), Selected("sub", -1), Selected("sub", long.MaxValue)]);
        Assert.Null(invalid.Audio);
        Assert.Null(invalid.Subtitle);
        // 外挂字幕只能回传服务器确认过的外挂字幕流序号；不能拿内嵌流、未知流或缺失关联编号冒充。
        var invalidExternal = map.Resolve([
            SelectedExternal(13, 2), SelectedExternal(14, 99), SelectedExternal(15, null),
            Selected("sub", 3)]);
        Assert.Null(invalidExternal.Audio);
        Assert.Null(invalidExternal.Subtitle);
        var state = Prepared(MediaServerVendor.Emby, 2).MediaServerPlayback!.CreateState(5000, false, false, selected);
        Assert.Equal(0, state.AudioStreamIndex);
        Assert.Equal(2, state.SubtitleStreamIndex);
        var externalState = Prepared(MediaServerVendor.Emby, 2).MediaServerPlayback!.CreateState(
            5000, false, false, externalSelected);
        Assert.Equal(3, externalState.SubtitleStreamIndex);
    }

    [Theory]
    [InlineData(MediaServerVendor.Jellyfin)]
    [InlineData(MediaServerVendor.Emby)]
    public async Task RecentSessionDiscoversSeasonAndUsesNewAuthorizationOnlyWhenSelected(MediaServerVendor vendor)
    {
        var root = TestFiles.CreateDirectory("catalog-queue-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            var store = new SourcesStoreMediaServerConnectionStore();
            var product = vendor == MediaServerVendor.Emby ? "Emby Server" : "Jellyfin Server";
            var requests = 0;
            await using var server = new LocalHttpServer(request =>
            {
                var path = request.Path.Split('?')[0];
                if (path.EndsWith("/System/Info/Public"))
                    return new(200, "OK", $$"""{"Id":"srv","ProductName":"{{product}}"}""");
                if (path.EndsWith("/Items/item-2"))
                    return new(200, "OK", """{"Id":"item-2","Type":"Episode","SeriesId":"series","SeasonId":"season","ParentIndexNumber":2}""");
                if (path.EndsWith("/Items"))
                    return new(200, "OK", """
                        {"Items":[
                          {"Id":"item-3","Name":"第三集","Type":"Episode","SeriesId":"series","SeasonId":"season","ParentIndexNumber":2,"IndexNumber":3},
                          {"Id":"item-2","Name":"第二集","Type":"Episode","SeriesId":"series","SeasonId":"season","ParentIndexNumber":2,"IndexNumber":2},
                          {"Id":"item-4","Name":"别的季","Type":"Episode","SeriesId":"series","SeasonId":"other","IndexNumber":4}
                        ],"TotalRecordCount":3,"StartIndex":0}
                        """);
                if (path.EndsWith("/Items/item-3/PlaybackInfo"))
                    return new(200, "OK", """
                        {"PlaySessionId":"session","MediaSources":[{"Id":"video","Container":"mkv","SupportsDirectPlay":true,
                        "MediaStreams":[{"Type":"Audio","Index":1,"IsExternal":false}]}]}
                        """);
                if (path.EndsWith("/Videos/item-3/stream.mkv"))
                {
                    if (Interlocked.Increment(ref requests) == 2) store.Remove("conn");
                    return new(200, "OK", "x");
                }
                return new(404, "Not Found");
            });
            var connection = new MediaServerConnection("conn", vendor, "测试",
                server.Origin, "srv", null, "user", "local", "previous-token", "device");
            store.Add(connection, allowCleartext: true);
            var builder = new MediaServerEpisodeQueue(connection.ToSummary(),
                new MediaServerConnectionService(store, () => new("test", "1", "device", "device")));
            var initial = builder.Create(Prepared(vendor, 2));
            Assert.Empty(server.Requests);
            var season = Assert.IsType<PlaybackQueue>(await initial.CompleteSeasonAsync!(initial.Current, default));
            Assert.Equal(2, season.Items.Count);
            Assert.True(season.HasNext);
            Assert.Null(season.CompleteSeasonAsync);
            // 首播的补页未返回就手动选择第三集。重发的请求应当以第三集为中心。
            var partial = builder.Create(Prepared(vendor, 1), Episode(1), [Episode(1), Episode(3)]);
            var moved = partial.MoveTo(1);
            var completed = Assert.IsType<PlaybackQueue>(await moved.CompleteSeasonAsync!(moved.Current, default));
            Assert.Equal(moved.Current.MediaKey, completed.Current.MediaKey);
            Assert.True(completed.HasPrevious);
            Assert.Null(completed.CompleteSeasonAsync);
            Assert.DoesNotContain(server.Requests, request => request.Path.Contains("PlaybackInfo"));
            store.Update(connection with { AccessToken = "rotated-token" }, allowCleartext: true);
            var next = season.Items[1];
            var playable = await season.PrepareItemAsync!(next, default);
            Assert.Equal("item-3", playable.MediaServerPlayback!.ItemId);
            Assert.NotNull(playable.MediaServerPlayback.TrackMap);
            var header = vendor == MediaServerVendor.Emby ? "X-Emby-Token" : "Authorization";
            Assert.Contains("rotated-token", playable.Headers![header]);
            Assert.DoesNotContain(server.Requests, request => request.Path.EndsWith("/Items/item-3"));
            // 第二次取地址时在文件探测期间撤销连接，迟到的正确响应也不能启动播放。
            await Assert.ThrowsAsync<MediaServerException>(() => season.PrepareItemAsync!(next, default));
            Assert.Equal(2, requests);
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
