using UnUPlayer.App.MediaServer;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerCatalogTests
{
    private static MediaServerClientIdentity Client() => new("UnU Player", "0.2.5", "客厅", "device-1");

    [Fact]
    public async Task CatalogRetriesOnceOnUnauthorizedAndDownloadsValidatedImage()
    {
        var connection = new MediaServerConnection(
            "conn-1",
            MediaServerVendor.Jellyfin,
            "家庭服",
            "https://media.example.test/jellyfin",
            "srv",
            "10.11",
            "user",
            "alice",
            "token-1",
            "device-1");
        var api = new CatalogApi();
        api.PublicInfo = new MediaServerPublicInfo(
            MediaServerVendor.Jellyfin, "srv", "家庭服", "10.11", "Jellyfin Server", connection.BaseUrl);
        var store = new SingleStore(connection);
        var service = new MediaServerConnectionService(store, Client, _ => api, () => "conn-1");
        var transport = new DownloadTransport();
        using var catalog = new StoredMediaServerCatalogSource(connection.ToSummary(), service, api, transport);

        api.ListLibrariesUnauthorizedOnce = true;
        var libraries = await catalog.ListLibrariesAsync();
        Assert.Equal("lib-1", libraries.Single().Id);
        Assert.Equal(2, api.ListLibrariesCalls);
        Assert.Equal(2, api.PublicInfoCalls);

        var reference = catalog.ImageReference("item-1", imageTag: "tag-1", maxWidth: 480);
        Assert.False(string.IsNullOrWhiteSpace(reference.CacheKey));
        var root = TestFiles.CreateDirectory("ms-image-");
        try
        {
            var destination = Path.Combine(root, "poster.bin");
            Assert.True(await catalog.DownloadImageAsync(reference, destination, maxBytes: 1024));
            Assert.True(File.Exists(destination));
            Assert.False(File.Exists(destination + ".part"));
            Assert.Equal(1, transport.DownloadCalls);
            Assert.Contains("Authorization", transport.LastRequest!.Headers.Keys);
            Assert.Contains("/Items/item-1/Images/Primary", transport.LastRequest.Url);

            var tampered = reference with { CacheKey = "other-cache-key" };
            await Assert.ThrowsAsync<ArgumentException>(() => catalog.DownloadImageAsync(tampered, destination));
            Assert.Equal(1, transport.DownloadCalls);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CatalogPreparePlaybackBuildsDanmakuHintAndSwallowsDetailFailure()
    {
        var connection = new MediaServerConnection(
            "conn-1",
            MediaServerVendor.Jellyfin,
            "家庭服",
            "https://media.example.test/jellyfin",
            "srv",
            "10.11",
            "user",
            "alice",
            "token-1",
            "device-1");
        var api = new CatalogApi
        {
            PublicInfo = new MediaServerPublicInfo(
                MediaServerVendor.Jellyfin,
                "srv",
                "家庭服",
                "10.11",
                "Jellyfin Server",
                connection.BaseUrl),
            PlaybackPlan = new MediaServerPlaybackPlan(
                MediaServerVendor.Jellyfin,
                "conn-1",
                "srv",
                "user",
                "item-1",
                "source-1",
                "play-1",
                MediaServerPlayMethod.DirectPlay,
                "https://media.example.test/jellyfin/Videos/item-1/stream.mkv",
                new Dictionary<string, string>(),
                [],
                DefaultSubtitleStreamIndex: null,
                InitialPositionMs: 0),
        };
        api.DetailResponses["item-1"] = new MediaServerItemDetail(
            "item-1",
            MediaServerItemKind.Episode,
            new Dictionary<string, string> { ["Tmdb"] = "111" },
            "series-1",
            "season-1",
            "示例番",
            IndexNumber: 3,
            ParentIndexNumber: 2);
        api.DetailResponses["series-1"] = new MediaServerItemDetail(
            "series-1",
            MediaServerItemKind.Series,
            new Dictionary<string, string> { ["Tmdb"] = "456" },
            null,
            null,
            "示例番",
            null,
            null);
        var service = new MediaServerConnectionService(new SingleStore(connection), Client, _ => api, () => "conn-1");
        using var catalog = new StoredMediaServerCatalogSource(
            connection.ToSummary(),
            service,
            api,
            new DownloadTransport());

        var withHint = await catalog.PreparePlaybackAsync(new MediaServerPlaybackRequest("item-1"));
        Assert.Equal(456, withHint.DanmakuHint!.TmdbId);
        Assert.Equal(2, withHint.DanmakuHint.SeasonNumber);
        Assert.Equal(3, withHint.DanmakuHint.EpisodeNumber);
        Assert.Equal("示例番", withHint.DanmakuHint.SeriesName);
        Assert.Equal(1, api.PreparePlaybackCalls);
        Assert.Equal(2, api.DetailCalls);

        // 详情获取失败（含 401）静默降级为 null hint，不重跑 PreparePlayback。
        api.DetailError = new MediaServerHttpException("jellyfin.item-detail", 401);
        var withoutHint = await catalog.PreparePlaybackAsync(new MediaServerPlaybackRequest("item-1"));
        Assert.Equal(2, api.PreparePlaybackCalls);
        Assert.Null(withoutHint.DanmakuHint);

        // 电影/视频直接使用自身 ProviderIds 的 TMDB id。
        api.DetailError = null;
        api.DetailResponses.Clear();
        api.DetailResponses["movie-1"] = new MediaServerItemDetail(
            "movie-1",
            MediaServerItemKind.Movie,
            new Dictionary<string, string> { ["Tmdb"] = "789" },
            null,
            null,
            null,
            null,
            null);
        var movie = await catalog.PreparePlaybackAsync(new MediaServerPlaybackRequest("movie-1"));
        Assert.Equal(789, movie.DanmakuHint!.TmdbId);
        Assert.Null(movie.DanmakuHint.SeasonNumber);
        Assert.Null(movie.DanmakuHint.EpisodeNumber);

        // 剧集二跳失败保留可用的季/集/番名提示，不采用单集 ProviderIds 的集级 TMDB。
        api.DetailResponses.Clear();
        api.DetailResponses["item-2"] = new MediaServerItemDetail(
            "item-2",
            MediaServerItemKind.Episode,
            new Dictionary<string, string> { ["Tmdb"] = "111" },
            "series-2",
            "season-2",
            "示例番",
            IndexNumber: 3,
            ParentIndexNumber: 2);
        api.FailingDetailIds.Add("series-2");
        var partial = await catalog.PreparePlaybackAsync(new MediaServerPlaybackRequest("item-2"));
        Assert.NotNull(partial.DanmakuHint);
        Assert.Null(partial.DanmakuHint!.TmdbId);
        Assert.Equal(2, partial.DanmakuHint.SeasonNumber);
        Assert.Equal(3, partial.DanmakuHint.EpisodeNumber);
        Assert.Equal("示例番", partial.DanmakuHint.SeriesName);
        api.FailingDetailIds.Clear();

        // 单集缺少 SeriesId 时也不采用单集自身 ProviderIds 的 TMDB。
        api.DetailResponses["item-no-series"] = new MediaServerItemDetail(
            "item-no-series",
            MediaServerItemKind.Episode,
            new Dictionary<string, string> { ["Tmdb"] = "111" },
            null,
            "season-2",
            "示例番",
            IndexNumber: 3,
            ParentIndexNumber: 2);
        var noSeries = await catalog.PreparePlaybackAsync(new MediaServerPlaybackRequest("item-no-series"));
        Assert.NotNull(noSeries.DanmakuHint);
        Assert.Null(noSeries.DanmakuHint!.TmdbId);
        Assert.Equal(2, noSeries.DanmakuHint.SeasonNumber);
        Assert.Equal(3, noSeries.DanmakuHint.EpisodeNumber);
        Assert.Equal("示例番", noSeries.DanmakuHint.SeriesName);

        // 弹幕关闭/未配置时跳过 hint detail 请求。
        api.DetailResponses["item-3"] = api.DetailResponses["item-2"] with { Id = "item-3" };
        var detailCallsBefore = api.DetailCalls;
        using var noHintCatalog = new StoredMediaServerCatalogSource(
            connection.ToSummary(),
            service,
            api,
            new DownloadTransport(),
            shouldBuildDanmakuHint: () => false);
        var skipped = await noHintCatalog.PreparePlaybackAsync(new MediaServerPlaybackRequest("item-3"));
        Assert.Null(skipped.DanmakuHint);
        Assert.Equal(detailCallsBefore, api.DetailCalls);

        // detail 挂起时受独立短超时约束，播放计划仍及时返回。
        api.DetailDelayMs = 2000;
        using var timeoutCatalog = new StoredMediaServerCatalogSource(
            connection.ToSummary(),
            service,
            api,
            new DownloadTransport(),
            danmakuHintTimeout: TimeSpan.FromMilliseconds(50));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var timedOut = await timeoutCatalog.PreparePlaybackAsync(new MediaServerPlaybackRequest("item-3"));
        stopwatch.Stop();
        Assert.Null(timedOut.DanmakuHint);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"hint 超时约束失效: {stopwatch.Elapsed}");
        api.DetailDelayMs = 0;
    }

    [Fact]
    public async Task HintBuilderFetchesForBindingAndDegradesOnTimeoutOrCancellation()
    {
        var connection = new MediaServerConnection(
            "conn-1",
            MediaServerVendor.Jellyfin,
            "家庭服",
            "https://media.example.test/jellyfin",
            "srv",
            "10.11",
            "user",
            "alice",
            "token-1",
            "device-1");
        var api = new CatalogApi
        {
            PublicInfo = new MediaServerPublicInfo(
                MediaServerVendor.Jellyfin,
                "srv",
                "家庭服",
                "10.11",
                "Jellyfin Server",
                connection.BaseUrl),
        };
        api.DetailResponses["item-1"] = new MediaServerItemDetail(
            "item-1",
            MediaServerItemKind.Episode,
            new Dictionary<string, string> { ["Tmdb"] = "111" },
            "series-1",
            "season-1",
            "示例番",
            IndexNumber: 3,
            ParentIndexNumber: 2);
        api.DetailResponses["series-1"] = new MediaServerItemDetail(
            "series-1",
            MediaServerItemKind.Series,
            new Dictionary<string, string> { ["Tmdb"] = "456" },
            null,
            null,
            "示例番",
            null,
            null);
        var service = new MediaServerConnectionService(new SingleStore(connection), Client, _ => api, () => "conn-1");
        var binding = new MediaServerPlaybackBinding(
            MediaServerVendor.Jellyfin,
            "conn-1",
            "srv",
            "user",
            "item-1",
            "source-1",
            "play-1",
            MediaServerPlayMethod.DirectPlay);

        var hint = await MediaServerDanmakuHintBuilder.TryFetchForBindingAsync(
            service,
            binding,
            TimeSpan.FromSeconds(2),
            CancellationToken.None,
            _ => api);
        Assert.NotNull(hint);
        Assert.Equal(456, hint!.TmdbId);
        Assert.Equal(2, hint.SeasonNumber);
        Assert.Equal(3, hint.EpisodeNumber);
        Assert.Equal("示例番", hint.SeriesName);

        api.DetailDelayMs = 2000;
        var timedOut = await MediaServerDanmakuHintBuilder.TryFetchForBindingAsync(
            service,
            binding,
            TimeSpan.FromMilliseconds(50),
            CancellationToken.None,
            _ => api);
        Assert.Null(timedOut);

        api.DetailDelayMs = 0;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MediaServerDanmakuHintBuilder.TryFetchForBindingAsync(
                service,
                binding,
                TimeSpan.FromSeconds(2),
                cancelled.Token,
                _ => api));
    }

    [Fact]
    public async Task HintBuilderReturnsNullWhenEmptyAndSanitizesSeriesName()
    {
        var connection = new MediaServerConnection(
            "conn-1",
            MediaServerVendor.Jellyfin,
            "家庭服",
            "https://media.example.test/jellyfin",
            "srv",
            "10.11",
            "user",
            "alice",
            "token-1",
            "device-1");
        var api = new CatalogApi
        {
            PublicInfo = new MediaServerPublicInfo(
                MediaServerVendor.Jellyfin, "srv", "家庭服", "10.11", "Jellyfin Server", connection.BaseUrl),
        };
        api.DetailResponses["empty"] = new MediaServerItemDetail(
            "empty",
            MediaServerItemKind.Movie,
            new Dictionary<string, string>(),
            null,
            null,
            null,
            null,
            null);
        api.DetailResponses["dirty"] = new MediaServerItemDetail(
            "dirty",
            MediaServerItemKind.Series,
            new Dictionary<string, string>(),
            null,
            null,
            " \u0001示例番\u200B " + new string('长', 300) + "\n",
            null,
            null);
        var service = new MediaServerConnectionService(new SingleStore(connection), Client, _ => api, () => "conn-1");
        var binding = new MediaServerPlaybackBinding(
            MediaServerVendor.Jellyfin,
            "conn-1",
            "srv",
            "user",
            "item-1",
            "source-1",
            "play-1",
            MediaServerPlayMethod.DirectPlay);

        var empty = await MediaServerDanmakuHintBuilder.TryFetchForBindingAsync(
            service,
            binding with { ItemId = "empty" },
            TimeSpan.FromSeconds(2),
            CancellationToken.None,
            _ => api);
        Assert.Null(empty);

        var dirty = await MediaServerDanmakuHintBuilder.TryFetchForBindingAsync(
            service,
            binding with { ItemId = "dirty" },
            TimeSpan.FromSeconds(2),
            CancellationToken.None,
            _ => api);
        Assert.NotNull(dirty);
        Assert.NotNull(dirty!.SeriesName);
        Assert.StartsWith("示例番", dirty.SeriesName);
        Assert.DoesNotContain('\u0001', dirty.SeriesName);
        Assert.DoesNotContain('\u200B', dirty.SeriesName);
        Assert.DoesNotContain('\n', dirty.SeriesName);
        Assert.Equal(256, dirty.SeriesName!.Length);
    }

    private sealed class SingleStore : IMediaServerConnectionStore
    {
        private readonly MediaServerConnection _connection;

        public SingleStore(MediaServerConnection connection) => _connection = connection;

        public IReadOnlyList<MediaServerConnection> LoadAll() => [_connection];
        public void Add(MediaServerConnection connection, bool allowCleartext) => throw new NotSupportedException();
        public void Update(MediaServerConnection connection, bool allowCleartext) => throw new NotSupportedException();
        public void Remove(string id) => throw new NotSupportedException();
    }

    private sealed class DownloadTransport : IMediaServerTransport
    {
        public int DownloadCalls { get; private set; }
        public MediaServerHttpRequest? LastRequest { get; private set; }

        public Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DownloadToFileAsync(
            MediaServerHttpRequest request,
            string destinationPath,
            long maxBytes = long.MaxValue,
            CancellationToken ct = default)
        {
            DownloadCalls++;
            LastRequest = request;
            File.WriteAllBytes(destinationPath, [1, 2, 3]);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private sealed class CatalogApi : MediaServerApi
    {
        public MediaServerPublicInfo PublicInfo { get; set; } = null!;
        public int PublicInfoCalls { get; private set; }
        public int ListLibrariesCalls { get; private set; }
        public bool ListLibrariesUnauthorizedOnce { get; set; }
        public MediaServerPlaybackPlan? PlaybackPlan { get; set; }
        public int PreparePlaybackCalls { get; private set; }
        public int DetailCalls { get; private set; }
        public int DetailDelayMs { get; set; }
        public Exception? DetailError { get; set; }
        public HashSet<string> FailingDetailIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, MediaServerItemDetail> DetailResponses { get; } = new(StringComparer.Ordinal);

        public MediaServerVendor Vendor => MediaServerVendor.Jellyfin;

        public Task<MediaServerPublicInfo> GetPublicInfoAsync(string baseUrl, bool allowCleartext = false, CancellationToken ct = default)
        {
            PublicInfoCalls++;
            return Task.FromResult(PublicInfo);
        }

        public Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(MediaServerSession session, CancellationToken ct = default)
        {
            ListLibrariesCalls++;
            if (ListLibrariesUnauthorizedOnce)
            {
                ListLibrariesUnauthorizedOnce = false;
                throw new MediaServerHttpException("jellyfin.list-libraries", 401);
            }
            return Task.FromResult<IReadOnlyList<MediaServerLibrary>>([new MediaServerLibrary("lib-1", "动画", "tvshows", null)]);
        }

        public MediaServerImageRequest ImageRequest(
            MediaServerSession session,
            string itemId,
            MediaServerImageType imageType = MediaServerImageType.Primary,
            int? imageIndex = null,
            string? imageTag = null,
            int? maxWidth = null,
            int? maxHeight = null)
        {
            return MediaServerResources.BuildImageRequest(
                session,
                itemId,
                imageType,
                imageIndex,
                imageTag,
                maxWidth,
                maxHeight,
                new Dictionary<string, string>
                {
                    ["Authorization"] = MediaServerAuthentication.JellyfinTokenAuthorization(session.AccessToken),
                });
        }

        public Task<MediaServerSession> AuthenticateAsync(string baseUrl, string username, string password, MediaServerClientIdentity client, bool allowCleartext = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerSession session, MediaServerItemsQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public async Task<MediaServerItemDetail> GetItemDetailAsync(MediaServerSession session, string itemId, CancellationToken ct = default)
        {
            DetailCalls++;
            if (DetailDelayMs > 0) await Task.Delay(DetailDelayMs, ct).ConfigureAwait(false);
            if (DetailError is not null) throw DetailError;
            if (FailingDetailIds.Contains(itemId)) throw new MediaServerHttpException("jellyfin.item-detail", 401);
            if (DetailResponses.TryGetValue(itemId, out var detail)) return detail;
            throw new MediaServerHttpException("jellyfin.item-detail", 404);
        }
        public Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPlaybackPlan> PreparePlaybackAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default)
        {
            PreparePlaybackCalls++;
            if (PlaybackPlan is null) return Task.FromException<MediaServerPlaybackPlan>(new NotSupportedException());
            return Task.FromResult(PlaybackPlan with { ItemId = request.ItemId });
        }
        public Task ReportPlaybackStartedAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportPlaybackProgressAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReportPlaybackStoppedAsync(MediaServerSession session, MediaServerPlaybackState state, bool failed, CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(MediaServerSession session, CancellationToken ct = default) => Task.CompletedTask;
    }
}
