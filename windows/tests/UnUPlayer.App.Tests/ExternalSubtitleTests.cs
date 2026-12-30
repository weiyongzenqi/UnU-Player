using UnUPlayer.App.Media;
using UnUPlayer.App.MediaServer;
using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ExternalSubtitleTests
{
    [Fact]
    public void SubtitleCommandBuildsArgumentsAndSanitizesMetadata()
    {
        Assert.Equal(
            ["sub-add", "D:/subs/a.srt"],
            PlayerSubtitleCommand.BuildAddArgs("D:/subs/a.srt"));
        Assert.Equal(
            ["sub-add", "D:/subs/a.srt", "select"],
            PlayerSubtitleCommand.BuildAddArgs("D:/subs/a.srt", select: true));
        Assert.Equal(
            ["sub-add", "D:/subs/a.ass", "select", "简体中文", "chi"],
            PlayerSubtitleCommand.BuildAddArgs("D:/subs/a.ass", " 简体中文 ", "chi", select: true));
        Assert.Equal(
            ["sub-add", "D:/subs/a.srt", "auto", "外挂字幕", "eng"],
            PlayerSubtitleCommand.BuildAddArgs("D:/subs/a.srt", null, "eng"));
        var longTitle = new string('标', PlayerSubtitleCommand.MaxTitleLength + 10);
        var sanitized = PlayerSubtitleCommand.BuildAddArgs(
            "D:/subs/a.srt",
            "bad\nline" + longTitle,
            "eng\r\n",
            select: false);
        Assert.Equal("auto", sanitized[2]);
        Assert.DoesNotContain('\n', sanitized[3]);
        Assert.DoesNotContain('\r', sanitized[3]);
        Assert.Equal(PlayerSubtitleCommand.MaxTitleLength, sanitized[3].Length);
        Assert.Equal("eng", sanitized[4]);
        Assert.Equal(5, sanitized.Length);
        Assert.Throws<ArgumentException>(() => PlayerSubtitleCommand.BuildAddArgs(" "));
    }

    [Fact]
    public void SubtitleUrlValidationAndExtensionSelection()
    {
        Assert.True(MediaServerExternalSubtitleLoader.IsValidSubtitleUrl(
            "https://media.example.test/jellyfin/Videos/1/Subtitles/2/Stream.ass"));
        Assert.False(MediaServerExternalSubtitleLoader.IsValidSubtitleUrl(
            "https://media.example.test/sub.srt?api_key=secret"));
        Assert.False(MediaServerExternalSubtitleLoader.IsValidSubtitleUrl(
            "https://user:password@media.example.test/sub.srt"));
        Assert.False(MediaServerExternalSubtitleLoader.IsValidSubtitleUrl(
            "https://media.example.test/sub.srt#frag"));
        Assert.False(MediaServerExternalSubtitleLoader.IsValidSubtitleUrl(
            "ftp://media.example.test/sub.srt"));
        Assert.False(MediaServerExternalSubtitleLoader.IsValidSubtitleUrl(""));

        Assert.Equal(
            ".ass",
            MediaServerExternalSubtitleLoader.ChooseExtension("unknown", "https://media.example.test/Sub/Stream.ASS"));
        Assert.Equal(
            ".srt",
            MediaServerExternalSubtitleLoader.ChooseExtension("subrip", "https://media.example.test/subtitle"));
        Assert.Equal(
            ".vtt",
            MediaServerExternalSubtitleLoader.ChooseExtension("webvtt", "https://media.example.test/subtitle"));
        Assert.Equal(
            ".srt",
            MediaServerExternalSubtitleLoader.ChooseExtension(null, "https://media.example.test/subtitle"));
        Assert.Equal(
            ".sup",
            MediaServerExternalSubtitleLoader.ChooseExtension("pgs", "https://media.example.test/subtitle"));
    }

    [Fact]
    public async Task SubtitleLoaderDownloadsWithHeadersAndValidatesBeforeTransport()
    {
        var root = TestFiles.CreateDirectory("ms-subtitle-");
        try
        {
            var transport = new FakeTransport();
            var loader = new MediaServerExternalSubtitleLoader(transport);
            var headers = new Dictionary<string, string> { ["Authorization"] = "MediaBrowser Token=\"token-1\"" };
            var subtitle = new PlayableExternalSubtitle(
                "https://media.example.test/jellyfin/Videos/1/Subtitles/2/Stream.ass",
                "简体",
                "chi",
                "ass",
                IsDefault: true);
            var path = await loader.DownloadAsync(subtitle, headers, root);
            Assert.True(File.Exists(path));
            Assert.EndsWith(".ass", path, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(subtitle.Url, transport.LastRequest!.Url);
            Assert.Equal("MediaBrowser Token=\"token-1\"", transport.LastRequest.Headers["Authorization"]);
            Assert.Equal(MediaServerExternalSubtitleLoader.DefaultMaxSubtitleBytes, transport.LastMaxBytes);
            Assert.Equal("subtitle-content", File.ReadAllText(path));
            Assert.DoesNotContain("token-1", subtitle.ToString());
            Assert.DoesNotContain(subtitle.Url, subtitle.ToString());

            transport.Calls.Clear();
            await Assert.ThrowsAsync<ArgumentException>(() => loader.DownloadAsync(
                subtitle with { Url = "https://media.example.test/sub.srt?token=secret" },
                headers,
                root));
            Assert.Empty(transport.Calls);

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loader.DownloadAsync(subtitle, headers, root, canceled.Token));
            Assert.Empty(transport.Calls);
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void PlayableFactoryMapsExternalSubtitlesDefaultFlagAndBinding()
    {
        var plan = new MediaServerPlaybackPlan(
            MediaServerVendor.Jellyfin,
            "conn-1",
            "srv",
            "user",
            "item-1",
            "source-1",
            "play-1",
            MediaServerPlayMethod.DirectPlay,
            "https://media.example.test/jellyfin/Videos/item-1/stream.mkv",
            new Dictionary<string, string> { ["Authorization"] = "MediaBrowser Token=\"token-1\"" },
            [
                new MediaServerExternalSubtitle(
                    2,
                    "https://media.example.test/jellyfin/Videos/item-1/Subtitles/2/Stream.ass",
                    " 简体\n中文 ",
                    "chi",
                    "ass"),
                new MediaServerExternalSubtitle(
                    3,
                    "https://media.example.test/jellyfin/Videos/item-1/Subtitles/3/Stream.srt",
                    "English",
                    "eng",
                    "srt"),
                new MediaServerExternalSubtitle(
                    4,
                    "https://evil.example.test/sub.srt",
                    "bad",
                    "eng",
                    "srt"),
            ],
            DefaultSubtitleStreamIndex: 2,
            InitialPositionMs: 500);
        var playable = MediaServerPlayableFactory.CreatePlaybackMedia(
            plan,
            " 第一话 ",
            MediaSourceKind.Jellyfin,
            "jellyfin:v2:stable:item-1",
            tmdbId: 42,
            seasonNumber: 1,
            episodeNumber: 2,
            initialPositionSeconds: 12.5);

        Assert.Equal("第一话", playable.Title);
        Assert.Equal("https://media.example.test/jellyfin/Videos/item-1/stream.mkv", playable.Url);
        Assert.Equal(MediaSourceKind.Jellyfin, playable.SourceKind);
        Assert.Equal("jellyfin:v2:stable:item-1", playable.MediaKey);
        Assert.Equal(42, playable.TmdbId);
        Assert.Equal(1, playable.SeasonNumber);
        Assert.Equal(2, playable.EpisodeNumber);
        Assert.Equal(12.5, playable.InitialPositionSeconds);
        Assert.Equal(plan.Headers["Authorization"], playable.Headers!["Authorization"]);
        // 默认流是外挂字幕时不得按 ff-index 映射内嵌字幕，交回默认外挂字幕加载选中。
        Assert.Null(playable.PreferredSubtitleStreamIndex);
        Assert.NotNull(playable.MediaServerPlayback);
        Assert.Equal("conn-1", playable.MediaServerPlayback!.ConnectionId);
        Assert.Equal("play-1", playable.MediaServerPlayback.PlaySessionId);
        Assert.NotNull(playable.ExternalSubtitles);
        Assert.Equal(2, playable.ExternalSubtitles!.Count);
        Assert.Equal("简体中文", playable.ExternalSubtitles[0].Title);
        Assert.Equal("chi", playable.ExternalSubtitles[0].Language);
        Assert.True(playable.ExternalSubtitles[0].IsDefault);
        Assert.Equal(2, playable.ExternalSubtitles[0].ServerStreamIndex);
        Assert.Equal(3, playable.ExternalSubtitles[1].ServerStreamIndex);
        Assert.False(playable.ExternalSubtitles[1].IsDefault);
        Assert.DoesNotContain("token-1", playable.ToString());
        Assert.DoesNotContain("Stream.ass", playable.ExternalSubtitles[0].ToString());

        var withoutSubtitles = plan with { ExternalSubtitles = [] };
        Assert.Null(MediaServerPlayableFactory.CreatePlaybackMedia(
            withoutSubtitles,
            " ",
            MediaSourceKind.Jellyfin,
            "key").ExternalSubtitles);
        Assert.Equal(2, MediaServerPlayableFactory.CreatePlaybackMedia(
            withoutSubtitles,
            " ",
            MediaSourceKind.Jellyfin,
            "key").PreferredSubtitleStreamIndex);
        Assert.Equal("item-1", MediaServerPlayableFactory.CreatePlaybackMedia(
            withoutSubtitles,
            " ",
            MediaSourceKind.Jellyfin,
            "key").Title);
        // 默认外挂字幕外侧索引仍保留内嵌默认流映射，便于服务器混用内嵌与外挂字幕。
        Assert.Equal(77, MediaServerPlayableFactory.CreatePlaybackMedia(
            plan with { DefaultSubtitleStreamIndex = 77 },
            "测试",
            MediaSourceKind.Jellyfin,
            "key").PreferredSubtitleStreamIndex);

        // plan.Url 无效时必须 fail-closed，跳过全部外部字幕。
        foreach (var invalidMediaUrl in new string?[] { null, "", "relative", "ftp://media.example.test/item.mkv" })
        {
            var invalid = MediaServerPlayableFactory.CreatePlaybackMedia(
                plan with { Url = invalidMediaUrl! },
                "测试",
                MediaSourceKind.Jellyfin,
                "key");
            Assert.Null(invalid.ExternalSubtitles);
        }

        // 同源但 scheme/port 不同的字幕必须被拒绝。
        var crossOrigin = plan with
        {
            Url = "https://media.example.test/jellyfin/Videos/item-1/stream.mkv",
            ExternalSubtitles =
            [
                new MediaServerExternalSubtitle(1, "http://media.example.test/sub.srt", "http", "eng", "srt"),
                new MediaServerExternalSubtitle(2, "https://media.example.test:8443/sub.srt", "port", "eng", "srt"),
            ],
        };
        Assert.Null(MediaServerPlayableFactory.CreatePlaybackMedia(
            crossOrigin,
            "测试",
            MediaSourceKind.Jellyfin,
            "key").ExternalSubtitles);

        // 按 StreamIndex 稳定排序、去重并限制数量。
        var sorted = plan with
        {
            ExternalSubtitles =
            [
                new MediaServerExternalSubtitle(9, "https://media.example.test/jellyfin/sub-9.srt", "九", "chi", "srt"),
                new MediaServerExternalSubtitle(4, "https://media.example.test/jellyfin/sub-4.srt", "四", "chi", "srt"),
                new MediaServerExternalSubtitle(4, "https://media.example.test/jellyfin/sub-4b.srt", "重复", "chi", "srt"),
                new MediaServerExternalSubtitle(5, "https://media.example.test/jellyfin/sub-4.srt", "重复URL", "chi", "srt"),
            ],
        };
        var sortedPlayable = MediaServerPlayableFactory.CreatePlaybackMedia(
            sorted,
            "测试",
            MediaSourceKind.Jellyfin,
            "key");
        Assert.NotNull(sortedPlayable.ExternalSubtitles);
        Assert.Equal(2, sortedPlayable.ExternalSubtitles!.Count);
        Assert.Equal("四", sortedPlayable.ExternalSubtitles[0].Title);
        Assert.Equal("九", sortedPlayable.ExternalSubtitles[1].Title);

        var many = plan with
        {
            ExternalSubtitles = Enumerable.Range(0, MediaServerPlayableFactory.MaxExternalSubtitles + 4)
                .Select(index => new MediaServerExternalSubtitle(
                    index + 10,
                    $"https://media.example.test/jellyfin/sub-{index}.srt",
                    $"字幕{index}",
                    "chi",
                    "srt"))
                .ToList(),
        };
        var limited = MediaServerPlayableFactory.CreatePlaybackMedia(
            many,
            "测试",
            MediaSourceKind.Jellyfin,
            "key");
        Assert.Equal(MediaServerPlayableFactory.MaxExternalSubtitles, limited.ExternalSubtitles!.Count);

        // 默认外部字幕位于数量上限之外时仍必须入选，且双空标题回退为“外挂字幕”。
        var defaultBeyondLimit = plan with
        {
            ExternalSubtitles = Enumerable.Range(0, 10)
                .Select(index => new MediaServerExternalSubtitle(
                    index + 10,
                    $"https://media.example.test/jellyfin/sub-{index}.srt",
                    null,
                    null,
                    "srt"))
                .ToList(),
            DefaultSubtitleStreamIndex = 19,
        };
        var selectedDefault = MediaServerPlayableFactory.CreatePlaybackMedia(
            defaultBeyondLimit,
            "测试",
            MediaSourceKind.Jellyfin,
            "key");
        Assert.Equal(MediaServerPlayableFactory.MaxExternalSubtitles, selectedDefault.ExternalSubtitles!.Count);
        var defaultItem = Assert.Single(selectedDefault.ExternalSubtitles, item => item.IsDefault);
        Assert.EndsWith("sub-9.srt", defaultItem.Url, StringComparison.Ordinal);
        Assert.Null(selectedDefault.PreferredSubtitleStreamIndex);
        Assert.All(selectedDefault.ExternalSubtitles, item => Assert.Equal("外挂字幕", item.Title));
        Assert.DoesNotContain(selectedDefault.ExternalSubtitles, item => item.Url.EndsWith("sub-7.srt", StringComparison.Ordinal));
    }

    [Fact]
    public void PlayableFactoryPropagatesDanmakuHintAndBuildsReadableFileName()
    {
        var plan = new MediaServerPlaybackPlan(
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
            InitialPositionMs: 0,
            DanmakuHint: new MediaServerDanmakuHint(456, 2, 3, "示例番"));
        var playable = MediaServerPlayableFactory.CreatePlaybackMedia(
            plan,
            " 第3话 ",
            MediaSourceKind.Jellyfin,
            "key");
        Assert.Equal("示例番 S02E03 第3话", playable.DanmakuFileName);
        Assert.Equal(plan.DanmakuHint, playable.DanmakuHint);
        Assert.Equal("示例番 S02E03 第3话", MediaServerPlayableFactory.BuildDanmakuFileName(
            "第3话",
            new MediaServerDanmakuHint(456, 2, 3, "示例番")));
        Assert.Equal("示例番 第3话", MediaServerPlayableFactory.BuildDanmakuFileName(
            "示例番 第3话",
            new MediaServerDanmakuHint(456, 2, 3, "示例番")));
        Assert.Equal("第3话", MediaServerPlayableFactory.BuildDanmakuFileName(" 第3话 ", null));
        Assert.Null(MediaServerPlayableFactory.BuildDanmakuFileName(" ", null));
        Assert.Equal("示例番", MediaServerPlayableFactory.BuildDanmakuFileName(" ", new MediaServerDanmakuHint(456, 2, 3, "示例番")));
        Assert.Equal("示例番 第3话", MediaServerPlayableFactory.BuildDanmakuFileName(
            "第3话",
            new MediaServerDanmakuHint(456, null, null, "示例番")));
    }

    [Fact]
    public void StaleSubtitleTempCleanupRemovesOnlyOldPrefixedFiles()
    {
        var root = TestFiles.CreateDirectory("ms-subtitle-cleanup-");
        try
        {
            Assert.Equal(0, MediaServerExternalSubtitleLoader.CleanupStaleFiles(
                Path.Combine(root, "missing"),
                DateTime.UtcNow));
            var stale = Path.Combine(root, "sub-old.srt");
            var stalePart = Path.Combine(root, "sub-old2.srt.part");
            var fresh = Path.Combine(root, "sub-new.srt");
            var unrelated = Path.Combine(root, "other.srt");
            File.WriteAllText(stale, "old");
            File.WriteAllText(stalePart, "old");
            File.WriteAllText(fresh, "new");
            File.WriteAllText(unrelated, "other");
            var oldTime = DateTime.UtcNow.AddHours(-2);
            File.SetLastWriteTimeUtc(stale, oldTime);
            File.SetLastWriteTimeUtc(stalePart, oldTime);
            File.SetLastWriteTimeUtc(unrelated, oldTime);
            var removed = MediaServerExternalSubtitleLoader.CleanupStaleFiles(
                root,
                DateTime.UtcNow.AddHours(-1));
            Assert.Equal(2, removed);
            Assert.False(File.Exists(stale));
            Assert.False(File.Exists(stalePart));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    private sealed class FakeTransport : IMediaServerTransport
    {
        public List<string> Calls { get; } = [];
        public MediaServerHttpRequest? LastRequest { get; private set; }
        public long LastMaxBytes { get; private set; }

        public Task<MediaServerHttpResponse> ExecuteAsync(MediaServerHttpRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DownloadToFileAsync(
            MediaServerHttpRequest request,
            string destinationPath,
            long maxBytes = MediaServerLimits.DefaultMaxImageBytes,
            CancellationToken ct = default)
        {
            Calls.Add(destinationPath);
            LastRequest = request;
            LastMaxBytes = maxBytes;
            File.WriteAllText(destinationPath, "subtitle-content");
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
