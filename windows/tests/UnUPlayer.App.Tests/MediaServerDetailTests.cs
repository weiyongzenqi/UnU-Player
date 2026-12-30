using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerDetailTests
{
    [Fact]
    public void PresenterBuildsMetadataOverviewProvidersAndResumeAction()
    {
        var item = new MediaServerItem(
            "item-1",
            " 第一话 ",
            MediaServerItemKind.Episode,
            IsFolder: false,
            MediaType: "Video",
            Container: "mkv",
            RunTimeMs: 1_440_000,
            Overview: "简介第一行\r\n简介第二行\u0001",
            ProductionYear: 2026,
            SeriesName: "测试番剧",
            IndexNumber: 2,
            ParentIndexNumber: 1,
            PrimaryImageTag: "tag",
            UserData: new MediaServerUserData(120_000, Played: false, PlayedPercentage: 8));
        var detail = new MediaServerItemDetail(
            "item-1",
            MediaServerItemKind.Episode,
            new Dictionary<string, string>
            {
                ["Tmdb"] = "12345",
                ["Imdb"] = "tt1234567",
                ["Custom"] = "value\nbad",
                ["Empty"] = " ",
            },
            "series-1",
            "season-1",
            "测试番剧",
            2,
            1);
        var view = MediaServerDetailPresenter.Present(item, detail, resumeSeconds: 125.5);
        Assert.Equal("第一话", view.Title);
        Assert.Equal("集 · 测试番剧 · S01E02 · 24:00 · 2026", view.MetadataLine);
        Assert.Equal("简介第一行\n简介第二行", view.Overview);
        Assert.Equal("TMDB 12345 · IMDb tt1234567 · Custom valuebad", view.ProviderLine);
        Assert.Equal("继续观看 02:05", view.PlayLabel);
        Assert.Equal(125.5, view.ResumeSeconds);

        var playFromStart = MediaServerDetailPresenter.Present(item with { Overview = null }, null, resumeSeconds: 0.2);
        Assert.Equal("播放", playFromStart.PlayLabel);
        Assert.Null(playFromStart.ResumeSeconds);
        Assert.Equal("暂无简介", playFromStart.Overview);
        Assert.Equal(string.Empty, playFromStart.ProviderLine);
        Assert.Equal("集 · 测试番剧 · S01E02 · 24:00 · 2026", playFromStart.MetadataLine);

        var played = MediaServerDetailPresenter.Present(
            item with { UserData = new MediaServerUserData(1_400_000, Played: true, PlayedPercentage: 100) },
            detail,
            resumeSeconds: null);
        Assert.Contains("已看完", played.MetadataLine);
        Assert.Equal("播放", played.PlayLabel);

        var emptyName = MediaServerDetailPresenter.Present(item with { Name = " ", Kind = MediaServerItemKind.Unknown, ProductionYear = null }, null, null);
        Assert.Equal("item-1", emptyName.Title);
        Assert.Equal("视频 · 测试番剧 · 24:00", emptyName.MetadataLine);
    }

    [Fact]
    public void PresenterBoundsOverviewProvidersAndExtractsTmdbId()
    {
        var longOverview = new string('a', MediaServerDetailPresenter.MaxOverviewChars - 1) + "😀tail";
        var providers = new Dictionary<string, string>
        {
            ["Tmdb"] = "12345",
            ["Imdb"] = "tt1234567",
        };
        for (var i = 0; i < 120; i++) providers[$"Extra{i:000}"] = "value";
        var item = new MediaServerItem(
            "item-1",
            "标题",
            MediaServerItemKind.Movie,
            IsFolder: false,
            MediaType: "Video",
            Container: "mkv",
            RunTimeMs: null,
            Overview: longOverview,
            ProductionYear: null,
            SeriesName: null,
            IndexNumber: null,
            ParentIndexNumber: null,
            PrimaryImageTag: null,
            UserData: null);
        var detail = new MediaServerItemDetail(
            "item-1",
            MediaServerItemKind.Movie,
            providers,
            null,
            null,
            null,
            null,
            null);
        var view = MediaServerDetailPresenter.Present(item, detail, null);
        Assert.EndsWith("…", view.Overview);
        Assert.Equal(MediaServerDetailPresenter.MaxOverviewChars, view.Overview.Length);
        Assert.DoesNotContain('\uFFFD', view.Overview);
        Assert.DoesNotContain("a😀", view.Overview);
        var parts = view.ProviderLine.Split(" · ");
        Assert.Equal(MediaServerDetailPresenter.MaxProviderParts, parts.Length);
        Assert.StartsWith("TMDB 12345 · IMDb tt1234567", view.ProviderLine);
        Assert.Equal(12345, MediaServerDetailPresenter.ExtractTmdbId(providers));
        Assert.Equal(12345, MediaServerDetailPresenter.ExtractTmdbId(new Dictionary<string, string> { ["tmdb"] = " 12345 " }));
        Assert.Null(MediaServerDetailPresenter.ExtractTmdbId(new Dictionary<string, string> { ["Tmdb"] = "abc" }));
        Assert.Null(MediaServerDetailPresenter.ExtractTmdbId(new Dictionary<string, string> { ["Tmdb"] = "0" }));
        Assert.Null(MediaServerDetailPresenter.ExtractTmdbId(new Dictionary<string, string> { ["Tmdb"] = new string('9', 30) }));
        Assert.Null(MediaServerDetailPresenter.ExtractTmdbId(null));
        // 非法的同名不同大小写键不应阻止后续合法 TMDB id 被找到。
        var mixedTmdb = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["TMDB"] = "bad",
            ["Tmdb"] = "12345",
        };
        Assert.Equal(12345, MediaServerDetailPresenter.ExtractTmdbId(mixedTmdb));
        // ProviderIds 扫描上限按实际遍历条数限制，大量非法键耗尽预算后不再扫描后续条目。
        var noisyProviders = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < MediaServerDetailPresenter.MaxProviderEntries; i++)
        {
            noisyProviders[new string('\u0001', i + 1)] = "bad";
        }
        noisyProviders["Tmdb"] = "12345";
        var noisyView = MediaServerDetailPresenter.Present(item, detail with { ProviderIds = noisyProviders }, null);
        Assert.Equal(string.Empty, noisyView.ProviderLine);
        Assert.Throws<ArgumentException>(() => new MediaServerItemsQuery(ParentId: "bad\u0001id").Validate());
        Assert.Throws<ArgumentException>(() => new MediaServerPlaybackRequest("bad\u0001id").Validate());
        Assert.Throws<ArgumentException>(() => MediaServerResources.BuildImageReference(
            MediaServerVendor.Jellyfin,
            "server-1",
            "bad\u0001id",
            MediaServerImageType.Primary,
            imageIndex: null,
            imageTag: null,
            maxWidth: null,
            maxHeight: null));
    }

    [Fact]
    public void ImageCacheEnforcesCapacityAndCleansPartsAndCache()
    {
        var root = TestFiles.CreateDirectory("ms-image-cache-");
        try
        {
            var directory = MediaServerImageCache.CacheDirectory(root);
            Directory.CreateDirectory(directory);
            var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var files = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                var key = new string((char)('a' + i), MediaServerImageCache.CacheKeyLength);
                var path = MediaServerImageCache.PathForCacheKey(root, key);
                File.WriteAllBytes(path, new byte[100]);
                File.SetLastWriteTimeUtc(path, baseTime.AddMinutes(i));
                files.Add(path);
            }
            var unrelated = Path.Combine(directory, "notes.txt");
            File.WriteAllText(unrelated, "keep");
            var zeroByte = MediaServerImageCache.PathForCacheKey(root, new string('z', MediaServerImageCache.CacheKeyLength));
            File.WriteAllBytes(zeroByte, []);

            var removed = MediaServerImageCache.EnforceLimits(root, maxBytes: 250, maxEntries: 10);
            Assert.Equal(3, removed);
            Assert.False(File.Exists(files[0]));
            Assert.False(File.Exists(files[1]));
            Assert.False(File.Exists(zeroByte));
            Assert.True(File.Exists(files[2]));
            Assert.True(File.Exists(files[3]));
            Assert.True(File.Exists(unrelated));

            var removedByEntries = MediaServerImageCache.EnforceLimits(root, maxBytes: 10_000, maxEntries: 1);
            Assert.Equal(1, removedByEntries);
            Assert.False(File.Exists(files[2]));
            Assert.True(File.Exists(files[3]));

            var oldPart = Path.Combine(directory, new string('a', MediaServerImageCache.CacheKeyLength) + ".img.old.part");
            var freshPart = Path.Combine(directory, new string('b', MediaServerImageCache.CacheKeyLength) + ".img.new.part");
            File.WriteAllText(oldPart, "old");
            File.WriteAllText(freshPart, "new");
            File.SetLastWriteTimeUtc(oldPart, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(freshPart, DateTime.UtcNow);
            var cleanedParts = MediaServerImageCache.CleanupOrphanedParts(root, DateTime.UtcNow.AddHours(-1));
            Assert.Equal(1, cleanedParts);
            Assert.False(File.Exists(oldPart));
            Assert.True(File.Exists(freshPart));

            var cleared = MediaServerImageCache.ClearCache(root);
            Assert.True(cleared >= 2);
            Assert.False(File.Exists(files[3]));
            Assert.False(File.Exists(freshPart));
            Assert.True(File.Exists(unrelated));
            Assert.Equal(0, MediaServerImageCache.EnforceLimits(Path.Combine(root, "missing")));
            Assert.Equal(0, MediaServerImageCache.CleanupAtStartup(root, DateTime.UtcNow));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ImageCacheKeyGateSerializesOnlySameKey()
    {
        var key = new string('k', MediaServerImageCache.CacheKeyLength);
        var otherKey = new string('m', MediaServerImageCache.CacheKeyLength);
        var first = await MediaServerImageCache.AcquireKeyAsync(key);
        var secondTask = MediaServerImageCache.AcquireKeyAsync(key);
        await Assert.ThrowsAnyAsync<TimeoutException>(() =>
            secondTask.WaitAsync(TimeSpan.FromMilliseconds(150)));
        using (var other = await MediaServerImageCache.AcquireKeyAsync(otherKey).WaitAsync(TimeSpan.FromSeconds(2)))
        {
            Assert.NotNull(other);
        }
        first.Dispose();
        using (var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2)))
        {
            Assert.NotNull(second);
        }
        await Assert.ThrowsAsync<ArgumentException>(() => MediaServerImageCache.AcquireKeyAsync("../escape"));
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                MediaServerImageCache.AcquireKeyAsync(key, cts.Token));
        }
    }

    [Fact]
    public void ImageCacheValidatesKeyAndBuildsSafePath()
    {
        var key = new string('a', MediaServerImageCache.CacheKeyLength);
        Assert.True(MediaServerImageCache.IsValidCacheKey(key));
        Assert.True(MediaServerImageCache.IsValidCacheKey("A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8S9t0U1v"));
        var path = MediaServerImageCache.PathForCacheKey("D:/data/cache", key);
        Assert.Equal(Path.Combine("D:/data/cache", "media-server-images", key + ".img"), path);
        Assert.False(MediaServerImageCache.IsValidCacheKey("../escape"));
        Assert.False(MediaServerImageCache.IsValidCacheKey(new string('a', 42)));
        Assert.False(MediaServerImageCache.IsValidCacheKey(new string('a', 43) + "/"));
        Assert.Throws<ArgumentException>(() => MediaServerImageCache.PathForCacheKey("D:/cache", "../escape"));
        Assert.Throws<ArgumentException>(() => MediaServerImageCache.PathForCacheKey(" ", key));
    }
}
