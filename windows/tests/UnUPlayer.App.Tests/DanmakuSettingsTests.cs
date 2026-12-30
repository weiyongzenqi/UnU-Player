using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuSettingsTests
{
    [Fact]
    public void DanmakuSettingsNormalizeClampsDropsPlaintextAndCanonicalizesOrder()
    {
        var settings = new DanmakuSettings
        {
            AppId = "  app-id\u0001  ",
            AppSecretProtected = "plain-secret-should-be-dropped",
            Opacity = double.NaN,
            FontSize = 99,
            DisplayArea = 0.1,
            SpeedMultiplier = 5,
            MaxOnScreen = -5,
            StrokeWidth = 9,
            TimeOffsetSec = 99,
            MatchPriority = "hash, tmdb_database,unknown",
            TmdbIdPattern = "(?=x)x",
        };
        settings.Normalize();

        Assert.Equal("app-id", settings.AppId);
        Assert.Equal(string.Empty, settings.AppSecretProtected);
        Assert.Equal(1.0, settings.Opacity);
        Assert.Equal(48.0, settings.FontSize);
        Assert.Equal(0.3, settings.DisplayArea, 3);
        Assert.Equal(2.0, settings.SpeedMultiplier);
        Assert.Equal(0, settings.MaxOnScreen);
        Assert.Equal(6.0, settings.StrokeWidth);
        Assert.Equal(5.0, settings.TimeOffsetSec);
        Assert.Equal("HASH,TMDB_DATABASE", settings.MatchPriority);
        Assert.Equal(DanmakuMatcher.DefaultTmdbIdPattern, settings.TmdbIdPattern);

        var render = settings.ToRenderConfig();
        Assert.True(render.Enabled);
        Assert.Equal(48f, render.FontSize);
        Assert.Equal(0.3f, render.DisplayArea, 3);
        Assert.Equal(2f, render.SpeedMultiplier);
        Assert.Equal(6f, render.StrokeWidth);
        Assert.Equal(5.0, render.TimeOffsetSec);
        var match = settings.ToMatchConfig();
        Assert.Equal([DanmakuMatchMethod.Hash, DanmakuMatchMethod.TmdbDatabase], match.MatchOrder);

        settings.MatchPriority = "   ";
        settings.Normalize();
        Assert.Empty(settings.MatchPriority);
        Assert.Empty(settings.ToMatchConfig().MatchOrder);
        Assert.Equal(DanmakuMatcher.DefaultMatchOrderText, new DanmakuSettings().MatchPriority);

        settings.Opacity = 0.0;
        settings.FontSize = -10;
        settings.DisplayArea = 2.0;
        settings.SpeedMultiplier = 0.0;
        settings.MaxOnScreen = 99_999;
        settings.StrokeWidth = -1;
        settings.TimeOffsetSec = -99;
        settings.Normalize();
        Assert.Equal(0.2, settings.Opacity, 3);
        Assert.Equal(0.0, settings.FontSize);
        Assert.Equal(1.0, settings.DisplayArea);
        Assert.Equal(0.5, settings.SpeedMultiplier);
        Assert.Equal(DanmakuRenderEngine.MaxOnScreenHardLimit, settings.MaxOnScreen);
        Assert.Equal(0.0, settings.StrokeWidth);
        Assert.Equal(-5.0, settings.TimeOffsetSec);
    }

    [Fact]
    public void ProtectedSecretIsPreservedAndSettingsStoreNeverWritesPlaintext()
    {
        var root = TestFiles.CreateDirectory("danmaku-settings-");
        try
        {
            SettingsStore.LoadFrom(root);
            var protectedSecret = DanmakuAccess.ProtectAppSecret("  app-secret-value  ");
            Assert.StartsWith(SecretVault.ProtectedPrefix, protectedSecret);
            Assert.DoesNotContain("app-secret-value", protectedSecret);

            var settings = SettingsStore.Current.Danmaku;
            settings.AppId = "app-id";
            settings.UseProxy = false;
            settings.AppSecretProtected = protectedSecret;
            settings.Opacity = 0.75;
            settings.MatchPriority = "TMDB_PATH,HASH";
            settings.AllowRemoteHash = true;
            settings.AllowMediaServerHash = true;
            settings.TmdbIdPattern = @"tmdb-(\d+)";
            settings.Normalize();
            Assert.Equal(protectedSecret, settings.AppSecretProtected);
            Assert.True(DanmakuAccess.IsConfigured(settings));
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();

            var json = File.ReadAllText(Path.Combine(root, "settings.json"));
            Assert.DoesNotContain("app-secret-value", json);
            Assert.Contains(SecretVault.ProtectedPrefix, json);

            SettingsStore.LoadFrom(root);
            var loaded = SettingsStore.Current.Danmaku;
            Assert.False(loaded.UseProxy);
            Assert.Equal("app-id", loaded.AppId);
            Assert.Equal(protectedSecret, loaded.AppSecretProtected);
            Assert.Equal(0.75, loaded.Opacity);
            Assert.Equal("TMDB_PATH,HASH", loaded.MatchPriority);
            Assert.True(loaded.AllowRemoteHash);
            Assert.True(loaded.AllowMediaServerHash);
            Assert.Equal(@"tmdb-(\d+)", loaded.TmdbIdPattern);
            Assert.Equal(
                "app-secret-value",
                SecretVault.Unprotect(DanmakuSettings.AppSecretPurpose, loaded.AppSecretProtected));

            // 旧版或手写 JSON 中的明文 AppSecret 加载时直接丢弃，不进入运行内存。
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"danmaku":{"appSecretProtected":"plain-secret","opacity":9,"matchPriority":"bad"}}""");
            SettingsStore.LoadFrom(root);
            var legacy = SettingsStore.Current.Danmaku;
            Assert.Equal(string.Empty, legacy.AppSecretProtected);
            Assert.Equal(1.0, legacy.Opacity);
            Assert.Equal(DanmakuMatcher.DefaultMatchOrderText, legacy.MatchPriority);
            Assert.False(legacy.AllowRemoteHash);
            Assert.False(legacy.AllowMediaServerHash);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task DanmakuAccessUsesProxyBearerOrDecryptedDirectSignature()
    {
        var settings = new DanmakuSettings { UseProxy = true };
        Assert.True(DanmakuAccess.IsConfigured(settings));
        Assert.StartsWith("https://", DandanplayProxyConfig.ProxyUrl);
        Assert.NotEmpty(DandanplayProxyConfig.ApiKey);
        var proxyHandler = new RecordingHandler();
        using (var proxyClient = DanmakuAccess.CreateClient(settings, new HttpClient(proxyHandler), TimeSpan.Zero))
        {
            Assert.NotNull(proxyClient);
            await proxyClient!.SearchAnimeAsync("示例");
        }
        var proxyRequest = Assert.Single(proxyHandler.Requests);
        Assert.StartsWith(DandanplayProxyConfig.ProxyUrl + "/api/v2/search/anime", proxyRequest.Uri);
        Assert.Null(proxyRequest.AppId);
        Assert.NotNull(proxyRequest.Authorization);
        Assert.StartsWith("Bearer ", proxyRequest.Authorization);

        var direct = new DanmakuSettings
        {
            UseProxy = false,
            AppId = "app-id",
            AppSecretProtected = DanmakuAccess.ProtectAppSecret("direct-secret"),
        };
        Assert.True(DanmakuAccess.IsConfigured(direct));
        var directHandler = new RecordingHandler();
        using (var directClient = DanmakuAccess.CreateClient(direct, new HttpClient(directHandler), TimeSpan.Zero))
        {
            Assert.NotNull(directClient);
            await directClient!.SearchAnimeAsync("示例");
        }
        var directRequest = Assert.Single(directHandler.Requests);
        Assert.Equal("app-id", directRequest.AppId);
        Assert.Null(directRequest.Authorization);
        Assert.False(string.IsNullOrEmpty(directRequest.Signature));

        var missing = new DanmakuSettings { UseProxy = false };
        Assert.False(DanmakuAccess.IsConfigured(missing));
        Assert.Null(DanmakuAccess.CreateClient(missing, new HttpClient(new RecordingHandler())));

        var wrongPurpose = new DanmakuSettings
        {
            UseProxy = false,
            AppId = "app-id",
            AppSecretProtected = SecretVault.Protect("other:purpose", "secret"),
        };
        Assert.Throws<SecretProtectionException>(
            () => DanmakuAccess.CreateClient(wrongPurpose, new HttpClient(new RecordingHandler())));
    }

    [Fact]
    public async Task PlaybackLoaderBuildsLocalRequestLoadsAndCaches()
    {
        var root = TestFiles.CreateDirectory("danmaku-loader-");
        try
        {
            var videoPath = Path.Combine(root, "Episode 03.mkv");
            var content = Encoding.UTF8.GetBytes("UnU-Player test video bytes");
            await File.WriteAllBytesAsync(videoPath, content);
            var expectedHash = Convert.ToHexString(MD5.HashData(content)).ToLowerInvariant();
            var settings = new DanmakuSettings
            {
                UseProxy = false,
                AppId = "app-id",
                AppSecretProtected = DanmakuAccess.ProtectAppSecret("direct-secret"),
                MatchPriority = "HASH",
            };
            Assert.True(DanmakuPlaybackLoader.ShouldAutoLoad(settings));
            settings.Enabled = false;
            Assert.False(DanmakuPlaybackLoader.ShouldAutoLoad(settings));
            settings.Enabled = true;

            var source = new DanmakuPlaybackSource(
                "Episode 03.mkv",
                videoPath,
                LocalFilePath: videoPath,
                TmdbId: 12345,
                SeasonNumber: 2,
                EpisodeNumber: 3);
            var request = DanmakuPlaybackLoader.BuildRequest(source, settings);
            Assert.Equal("Episode 03.mkv", request.FileName);
            Assert.Equal(videoPath, request.UrlOrPath);
            Assert.Equal(12345, request.DatabaseTmdbId);
            Assert.Equal(2, request.SeasonHint);
            Assert.Equal(3, request.EpisodeHint);
            Assert.NotNull(request.HashProvider);
            var hash = await request.HashProvider!(CancellationToken.None);
            Assert.NotNull(hash);
            Assert.Equal(content.Length, hash!.Value.FileSize);
            Assert.Equal(expectedHash, hash.Value.FileHash);

            var remote = DanmakuPlaybackLoader.BuildRequest(
                new DanmakuPlaybackSource("remote.mkv", "https://example.invalid/remote.mkv"),
                settings);
            Assert.Null(remote.HashProvider);
            Assert.Null(remote.DatabaseTmdbId);

            var handler = new DanmakuStubHandler();
            var loader = new DanmakuPlaybackLoader(
                Path.Combine(root, "cache"),
                _ => new DandanplayClient(
                    "app-id",
                    "direct-secret",
                    new HttpClient(handler),
                    minRequestInterval: TimeSpan.Zero));
            var first = await loader.LoadAsync(settings, source);
            Assert.NotNull(first.Match);
            Assert.Equal(900, first.Match!.EpisodeId);
            Assert.Equal(DanmakuMatchMethod.Hash, first.Match.MatchMethod);
            Assert.False(first.FromCache);
            var entry = Assert.Single(first.Entries);
            Assert.Equal("hello", entry.Text);
            Assert.Equal(["POST /api/v2/match", "GET /api/v2/comment/900?withRelated=true&chConvert=1"], handler.Seen);

            var second = await loader.LoadAsync(settings, source);
            Assert.NotNull(second.Match);
            Assert.True(second.FromCache);
            Assert.Empty(handler.Seen.Skip(2));
            Assert.Equal(DanmakuMatchMethod.Hash, second.Match!.MatchMethod);

            // 关闭总开关或直连未配置时不创建客户端、不访问网络。
            var disabled = settings.Clone();
            disabled.Enabled = false;
            var calls = 0;
            var guardedLoader = new DanmakuPlaybackLoader(
                Path.Combine(root, "cache"),
                _ =>
                {
                    calls++;
                    return null;
                });
            var skipped = await guardedLoader.LoadAsync(disabled, source);
            Assert.Null(skipped.Match);
            Assert.Empty(skipped.Entries);
            Assert.Equal(0, calls);

            var unconfigured = new DanmakuSettings { UseProxy = false };
            Assert.False(DanmakuPlaybackLoader.ShouldAutoLoad(unconfigured));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ManualMatchSearchKeywordPrefersSeriesAndFallsBackToCleanedFileName()
    {
        Assert.Equal(string.Empty, DanmakuPlaybackLoader.ResolveManualSearchKeyword(null));
        Assert.Equal("示例番", DanmakuPlaybackLoader.ResolveManualSearchKeyword(
            new DanmakuPlaybackSource(
                "第3话",
                "https://media.example.test/stream",
                SeriesName: "  示例番  ")));
        const string fileName = "[Group] 示例番 - 01 [1080p].mkv";
        var keyword = DanmakuPlaybackLoader.ResolveManualSearchKeyword(
            new DanmakuPlaybackSource(fileName, "https://media.example.test/stream"));
        Assert.Equal(DanmakuMatcher.CleanSearchKeyword(fileName), keyword);
        Assert.NotEqual(string.Empty, keyword);
        Assert.Equal(string.Empty, DanmakuPlaybackLoader.ResolveManualSearchKeyword(
            new DanmakuPlaybackSource("   ", "https://media.example.test/stream")));
    }

    [Fact]
    public async Task ManualMatchLoadsSelectedEpisodeAndCachesWithoutAutoMatch()
    {
        var root = TestFiles.CreateDirectory("danmaku-manual-");
        try
        {
            var settings = new DanmakuSettings
            {
                UseProxy = false,
                AppId = "app-id",
                AppSecretProtected = DanmakuAccess.ProtectAppSecret("direct-secret"),
                Enabled = false,
            };
            var handler = new DanmakuStubHandler();
            var loader = new DanmakuPlaybackLoader(
                Path.Combine(root, "cache"),
                _ => new DandanplayClient(
                    "app-id",
                    "direct-secret",
                    new HttpClient(handler),
                    minRequestInterval: TimeSpan.Zero));

            // 手动匹配只要求凭证可用，不受自动加载总开关限制。
            var first = await loader.LoadManualAsync(settings, 901);
            Assert.NotNull(first.Match);
            Assert.Equal(901, first.Match!.EpisodeId);
            Assert.Equal(DanmakuMatchMethod.Manual, first.Match.MatchMethod);
            Assert.False(first.FromCache);
            Assert.Equal("manual", Assert.Single(first.Entries).Text);
            Assert.Equal(["GET /api/v2/comment/901?withRelated=true&chConvert=1"], handler.Seen);

            var second = await loader.LoadManualAsync(settings, 901);
            Assert.NotNull(second.Match);
            Assert.True(second.FromCache);
            Assert.Equal("manual", Assert.Single(second.Entries).Text);
            var refreshed = await loader.LoadManualAsync(settings, 901, refresh: true);
            Assert.False(refreshed.FromCache);
            Assert.Equal(2, handler.Seen.Count);
            Assert.Equal("manual", Assert.Single(refreshed.Entries).Text);

            var calls = 0;
            var unconfigured = new DanmakuSettings { UseProxy = false };
            var guardedLoader = new DanmakuPlaybackLoader(
                Path.Combine(root, "cache"),
                _ =>
                {
                    calls++;
                    return null;
                });
            var skipped = await guardedLoader.LoadManualAsync(unconfigured, 901);
            Assert.Null(skipped.Match);
            Assert.Empty(skipped.Entries);
            Assert.Equal(0, calls);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loader.LoadManualAsync(settings, 0));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void MediaServerHintMergeFillsMetadataAndPreservesExistingFields()
    {
        var hint = new MediaServerDanmakuHint(9001, 2, 3, "示例番");
        var episodeOnly = new DanmakuPlaybackSource(
            "第3话",
            "https://media.example.test/stream",
            SeasonNumber: 2,
            EpisodeNumber: 3);
        Assert.True(PlayerWindow.NeedsMediaServerDanmakuHint(episodeOnly));
        var mergedEpisode = PlayerWindow.MergeMediaServerDanmakuHint(episodeOnly, hint, "第3话");
        Assert.Equal("示例番 S02E03 第3话", mergedEpisode.FileName);
        Assert.Equal(9001, mergedEpisode.TmdbId);
        Assert.Equal(2, mergedEpisode.SeasonNumber);
        Assert.Equal(3, mergedEpisode.EpisodeNumber);
        Assert.Equal("示例番", mergedEpisode.SeriesName);
        Assert.False(PlayerWindow.NeedsMediaServerDanmakuHint(mergedEpisode));

        var source = new DanmakuPlaybackSource("第3话", "https://media.example.test/stream");
        Assert.True(PlayerWindow.NeedsMediaServerDanmakuHint(source));
        var merged = PlayerWindow.MergeMediaServerDanmakuHint(source, hint, "第3话");
        Assert.Equal("示例番 S02E03 第3话", merged.FileName);
        Assert.Equal(9001, merged.TmdbId);
        Assert.Equal(2, merged.SeasonNumber);
        Assert.Equal(3, merged.EpisodeNumber);
        Assert.Equal("示例番", merged.SeriesName);
        Assert.False(PlayerWindow.NeedsMediaServerDanmakuHint(merged));

        var existing = source with
        {
            TmdbId = 111,
            SeasonNumber = 1,
            EpisodeNumber = 1,
            SeriesName = "已有番",
        };
        var preserved = PlayerWindow.MergeMediaServerDanmakuHint(existing, hint, "第3话");
        Assert.Equal("已有番 S01E01 第3话", preserved.FileName);
        Assert.Equal(111, preserved.TmdbId);
        Assert.Equal(1, preserved.SeasonNumber);
        Assert.Equal(1, preserved.EpisodeNumber);
        Assert.Equal("已有番", preserved.SeriesName);
    }

    [Fact]
    public void PlaybackSourcePrefersMediaServerFileNameAndStructuredHints()
    {
        var hint = new MediaServerDanmakuHint(
            TmdbId: 9001,
            SeasonNumber: 2,
            EpisodeNumber: 3,
            SeriesName: "示例番");
        var mediaServer = new PlayableMedia(
            "https://media.example.test/jellyfin/Videos/item-9/stream.mkv",
            "第3话",
            MediaSourceKind.Jellyfin,
            MediaKey: "jellyfin:v2:stable:item-9",
            DanmakuFileName: "示例番 S02E03 第3话",
            DanmakuHint: hint);
        var source = DanmakuPlaybackLoader.CreatePlaybackSource(mediaServer);
        Assert.Equal("示例番 S02E03 第3话", source.FileName);
        Assert.Equal(mediaServer.Url, source.UrlOrPath);
        Assert.Null(source.LocalFilePath);
        Assert.Equal(9001, source.TmdbId);
        Assert.Equal(2, source.SeasonNumber);
        Assert.Equal(3, source.EpisodeNumber);
        Assert.Equal("示例番", source.SeriesName);

        var settings = new DanmakuSettings { UseProxy = true, MatchPriority = "TMDB_DATABASE" };
        var request = DanmakuPlaybackLoader.BuildRequest(source, settings);
        Assert.Equal("示例番 S02E03 第3话", request.FileName);
        Assert.Equal(9001, request.DatabaseTmdbId);
        Assert.Equal(2, request.SeasonHint);
        Assert.Equal(3, request.EpisodeHint);

        // 播放器/库元数据优先于服务器提示。
        var overridden = DanmakuPlaybackLoader.CreatePlaybackSource(mediaServer with
        {
            TmdbId = 111,
            SeasonNumber = 1,
            EpisodeNumber = 1,
        });
        Assert.Equal(111, overridden.TmdbId);
        Assert.Equal(1, overridden.SeasonNumber);
        Assert.Equal(1, overridden.EpisodeNumber);

        // 无显式弹幕文件名时媒体服务器用提示番名/季集/标题构造可读名称，而不是合成 stream 路径。
        var withoutExplicitName = new PlayableMedia(
            "https://media.example.test/jellyfin/Videos/item-9/stream",
            "第3话",
            MediaSourceKind.Emby,
            DanmakuHint: hint);
        Assert.Equal("示例番 S02E03 第3话", DanmakuPlaybackLoader.CreatePlaybackSource(withoutExplicitName).FileName);

        // WebDAV 等文件型远程来源仍使用 URL 真实文件名。
        var webDav = new PlayableMedia(
            "https://dav.example.test/Anime/%E7%AC%AC03%E8%AF%9D.mkv",
            "第3话",
            MediaSourceKind.WebDav);
        Assert.Equal("第03话.mkv", DanmakuPlaybackLoader.CreatePlaybackSource(webDav).FileName);

        // 本地来源继续提供本地路径用于 16MiB MD5 哈希。
        var localPath = "D:/videos/episode.mkv";
        var local = new PlayableMedia(localPath, "episode.mkv", MediaSourceKind.Local);
        var localSource = DanmakuPlaybackLoader.CreatePlaybackSource(local);
        Assert.Equal("episode.mkv", localSource.FileName);
        Assert.Equal(localPath, localSource.LocalFilePath);
    }

    [Fact]
    public void ManualMatchCachePersistsRecentWriteLimitAndRecoversFromCorruption()
    {
        var root = TestFiles.CreateDirectory("danmaku-manual-cache-");
        try
        {
            var path = DanmakuManualMatchCache.GetPath(root);
            var cache = new DanmakuManualMatchCache(path);
            Assert.Null(cache.Load("file:missing"));
            Assert.Null(cache.Load("  "));

            cache.Save("file:aaa", new DanmakuManualMatchCacheEntry
            {
                EpisodeId = 900,
                AnimeId = 8,
                AnimeTitle = " 示例番\u0001 ",
                EpisodeTitle = "第1话",
                UpdatedAtMs = 100,
            });
            cache.Save("file:bbb", new DanmakuManualMatchCacheEntry
            {
                EpisodeId = 901,
                AnimeId = 8,
                AnimeTitle = "示例番",
                EpisodeTitle = "第2话",
                UpdatedAtMs = 99999,
            });
            var reloaded = new DanmakuManualMatchCache(path).Load("file:aaa");
            Assert.NotNull(reloaded);
            Assert.Equal(900, reloaded!.EpisodeId);
            Assert.Equal("示例番", reloaded.AnimeTitle);
            Assert.Equal("manual", reloaded.MatchMethod);

            // 按最近写入时间保留上限 200：写入第 201 条后淘汰 updatedAt 最旧项。
            for (var i = 0; i < DanmakuManualMatchCache.MaxEntries; i++)
            {
                cache.Save($"file:bulk-{i}", new DanmakuManualMatchCacheEntry
                {
                    EpisodeId = 1000 + i,
                    UpdatedAtMs = 1000 + i,
                });
            }
            Assert.Null(cache.Load("file:aaa"));
            Assert.NotNull(cache.Load("file:bbb"));
            Assert.Null(cache.Load("file:bulk-0"));
            Assert.NotNull(cache.Load($"file:bulk-{DanmakuManualMatchCache.MaxEntries - 1}"));

            cache.Clear("file:bbb");
            Assert.Null(new DanmakuManualMatchCache(path).Load("file:bbb"));

            // 损坏文件不抛出，后续保存可恢复。
            File.WriteAllText(path, "{broken");
            Assert.Null(cache.Load("file:bulk-0"));
            cache.Save("file:ccc", new DanmakuManualMatchCacheEntry { EpisodeId = 1200, UpdatedAtMs = 5000 });
            Assert.Equal(1200, new DanmakuManualMatchCache(path).Load("file:ccc")!.EpisodeId);
            Assert.True(DanmakuManualMatchCache.IsPermanentFailure(404));
            Assert.True(DanmakuManualMatchCache.IsPermanentFailure(410));
            Assert.False(DanmakuManualMatchCache.IsPermanentFailure(503));
            Assert.False(DanmakuManualMatchCache.IsPermanentFailure(401));
            Assert.False(DanmakuManualMatchCache.IsPermanentFailure(null));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManualMatchKeyPrefersLocalHashThenMediaKeyOrUrl()
    {
        var root = TestFiles.CreateDirectory("danmaku-manual-key-");
        try
        {
            var file = Path.Combine(root, "episode.mkv");
            await File.WriteAllBytesAsync(file, new byte[1024]);
            var local = new DanmakuPlaybackSource("episode.mkv", file, file, MediaKey: "local:" + file);
            var (firstKey, fingerprint) = await DanmakuPlaybackLoader.ResolveManualMatchKeyAsync(local);
            var (secondKey, secondFingerprint) = await DanmakuPlaybackLoader.ResolveManualMatchKeyAsync(local);
            Assert.NotNull(firstKey);
            Assert.StartsWith("file:", firstKey);
            Assert.Equal(firstKey, secondKey);
            Assert.NotNull(fingerprint);
            Assert.Equal(1024, fingerprint!.FileSize);
            Assert.Equal(fingerprint.FileHash, secondFingerprint!.FileHash);

            var remote = new DanmakuPlaybackSource(
                "ep.mkv",
                "https://media.example.test/stream",
                MediaKey: "jellyfin:v2:stable:item-1");
            var (mediaKey, noFingerprint) = await DanmakuPlaybackLoader.ResolveManualMatchKeyAsync(remote);
            Assert.Equal("media:jellyfin:v2:stable:item-1", mediaKey);
            Assert.Null(noFingerprint);

            var urlOnly = new DanmakuPlaybackSource(
                "ep.mkv",
                "https://media.example.test/ep.mkv?token=secret-value");
            var (urlKey, _) = await DanmakuPlaybackLoader.ResolveManualMatchKeyAsync(urlOnly);
            Assert.NotNull(urlKey);
            Assert.StartsWith("url:", urlKey);
            Assert.Equal(4 + 64, urlKey!.Length);
            Assert.DoesNotContain("secret-value", urlKey);
            Assert.DoesNotContain("media.example.test", urlKey);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                DanmakuPlaybackLoader.ResolveManualMatchKeyAsync(local, cancelled.Token));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ShowOverridesAreSparseAndApplyOnlyCustomizedFields()
    {
        var global = new DanmakuSettings
        {
            Opacity = 0.8,
            FontSize = 20,
            SpeedMultiplier = 1.2,
            MaxOnScreen = 100,
            TimeOffsetSec = 1.0,
            MatchPriority = "TMDB_DATABASE,HASH",
        };
        var overrideSettings = new ShowOverrideSettings
        {
            DanmakuOpacity = 0.5,
            DanmakuFontSize = 99,
            DanmakuMatchPriority = "HASH",
            DanmakuHideTop = true,
        };
        var effective = overrideSettings.ApplyTo(global);
        Assert.Equal(0.5, effective.Opacity);
        Assert.Equal(48, effective.FontSize);
        Assert.Equal(1.2, effective.SpeedMultiplier);
        Assert.Equal(100, effective.MaxOnScreen);
        Assert.Equal("HASH", effective.MatchPriority);
        Assert.True(effective.HideTop);
        Assert.False(effective.HideScroll);
        // 原全局对象不得被覆盖修改。
        Assert.Equal(0.8, global.Opacity);
        Assert.Equal(20, global.FontSize);

        var json = ShowOverrideJson.Encode(overrideSettings);
        Assert.Contains("danmakuOpacity", json);
        Assert.DoesNotContain("danmakuSpeedMultiplier", json);
        var decoded = ShowOverrideJson.Decode(json);
        Assert.NotNull(decoded);
        Assert.Equal(0.5, decoded!.DanmakuOpacity);
        Assert.Equal("HASH", decoded.DanmakuMatchPriority);
        Assert.True(decoded.DanmakuHideTop);
        Assert.Null(decoded.DanmakuSpeedMultiplier);
        Assert.True(new ShowOverrideSettings().IsEmpty());
        Assert.Null(ShowOverrideJson.Decode("{broken"));
        Assert.Null(ShowOverrideJson.Decode(""));

        Assert.Equal("tmdb:123", ShowOverrideIdentity.KeyFor(123, "lib", "/show"));
        Assert.Equal("show:lib:/root/show", ShowOverrideIdentity.KeyFor(null, "lib", " /root/show "));

        // 字段补丁与叠加：只修改指定字段，可清除单字段，不覆盖其他已保存字段。
        var patched = ShowOverrideOperations.ApplyPatches(
            new ShowOverrideSettings { DanmakuOpacity = 0.6 },
            [
                new ShowOverridePatch(ShowOverrideField.FontSize, Number: 30),
                new ShowOverridePatch(ShowOverrideField.HideTop, Flag: true),
            ]);
        Assert.Equal(0.6, patched.DanmakuOpacity);
        Assert.Equal(30, patched.DanmakuFontSize);
        Assert.True(patched.DanmakuHideTop);
        var cleared = ShowOverrideOperations.ApplyPatches(
            patched,
            [new ShowOverridePatch(ShowOverrideField.Opacity)]);
        Assert.Null(cleared.DanmakuOpacity);
        Assert.Equal(30, cleared.DanmakuFontSize);
        Assert.True(cleared.DanmakuHideTop);
        var overlaid = ShowOverrideOperations.Overlay(
            new ShowOverrideSettings { DanmakuOpacity = 0.4, DanmakuFontSize = 26 },
            new ShowOverrideSettings { DanmakuOpacity = 0.9, DanmakuHideBottom = true });
        Assert.Equal(0.9, overlaid.DanmakuOpacity);
        Assert.Equal(26, overlaid.DanmakuFontSize);
        Assert.True(overlaid.DanmakuHideBottom);
    }

    [Fact]
    public void ShowOverrideStorePersistsOverwritesAndClears()
    {
        var root = TestFiles.CreateDirectory("show-override-store-");
        try
        {
            SourcesStore.ResetForTests();
            SourcesStore.Configure(root);
            const string key = "tmdb:12345";
            Assert.Null(SourcesStore.GetShowOverride(key));
            var first = new ShowOverrideSettings { DanmakuOpacity = 0.6 };
            SourcesStore.UpsertShowOverride(key, ShowOverrideJson.Encode(first), 100);
            var loaded = SourcesStore.GetShowOverride(key);
            Assert.NotNull(loaded);
            Assert.Equal(0.6, loaded!.DanmakuOpacity);

            // 字段补丁读改写：保留已有字段，只改/清除补丁指定字段。
            SourcesStore.ApplyShowOverridePatches(
                key,
                [
                    new ShowOverridePatch(ShowOverrideField.FontSize, Number: 26),
                    new ShowOverridePatch(ShowOverrideField.HideTop, Flag: true),
                ],
                150);
            loaded = SourcesStore.GetShowOverride(key);
            Assert.NotNull(loaded);
            Assert.Equal(0.6, loaded!.DanmakuOpacity);
            Assert.Equal(26, loaded.DanmakuFontSize);
            Assert.True(loaded.DanmakuHideTop);
            SourcesStore.ApplyShowOverridePatches(
                key,
                [new ShowOverridePatch(ShowOverrideField.Opacity)],
                160);
            loaded = SourcesStore.GetShowOverride(key);
            Assert.NotNull(loaded);
            Assert.Null(loaded!.DanmakuOpacity);
            Assert.Equal(26, loaded.DanmakuFontSize);
            Assert.True(loaded.DanmakuHideTop);
            // 清除最后一个字段后记录自动删除。
            SourcesStore.ApplyShowOverridePatches(
                key,
                [
                    new ShowOverridePatch(ShowOverrideField.FontSize),
                    new ShowOverridePatch(ShowOverrideField.HideTop),
                ],
                170);
            Assert.Null(SourcesStore.GetShowOverride(key));

            var second = new ShowOverrideSettings { DanmakuFontSize = 28, DanmakuHideBottom = true };
            SourcesStore.UpsertShowOverride(key, ShowOverrideJson.Encode(second), 200);
            loaded = SourcesStore.GetShowOverride(key);
            Assert.Equal(28, loaded!.DanmakuFontSize);
            Assert.Null(loaded.DanmakuOpacity);
            Assert.True(loaded.DanmakuHideBottom);

            SourcesStore.ClearShowOverride(key);
            Assert.Null(SourcesStore.GetShowOverride(key));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertShowOverride(" ", "{}", 1));
            Assert.Throws<ArgumentException>(() => SourcesStore.UpsertShowOverride(key, "{broken", 1));
            Assert.Null(SourcesStore.GetShowOverride(" "));
            SourcesStore.ClearShowOverride(" ");
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private sealed class RecordingRequest
    {
        public string Uri { get; init; } = string.Empty;
        public string? AppId { get; init; }
        public string? Signature { get; init; }
        public string? Authorization { get; init; }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<RecordingRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new RecordingRequest
            {
                Uri = request.RequestUri?.ToString() ?? string.Empty,
                AppId = Header(request, "X-AppId"),
                Signature = Header(request, "X-Signature"),
                Authorization = Header(request, "Authorization"),
            });
            return Task.FromResult(JsonResponse("""{"animes":[]}"""));
        }

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    private sealed class DanmakuStubHandler : HttpMessageHandler
    {
        public List<string> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.PathAndQuery ?? string.Empty;
            Seen.Add($"{request.Method.Method} {path}");
            if (request.Method == HttpMethod.Post && path == "/api/v2/match")
            {
                return Task.FromResult(JsonResponse(
                    """{"isMatched":true,"matches":[{"episodeId":900,"animeId":8,"animeTitle":"示例","episodeTitle":"第1话","shift":0}]}"""));
            }
            if (path.StartsWith("/api/v2/comment/900", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(
                    """{"comments":[{"p":"1.5,1,16777215,0,0,0,0,u","m":"hello"}]}"""));
            }
            if (path.StartsWith("/api/v2/comment/901", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(
                    """{"comments":[{"p":"2.0,1,16777215,0,0,0,0,u","m":"manual"}]}"""));
            }
            return Task.FromResult(JsonResponse("{}"));
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}
