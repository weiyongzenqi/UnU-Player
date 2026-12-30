using UnUPlayer.App.Data;
using UnUPlayer.App.Library;
using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackEpisodeInfoTests
{
    [Fact]
    public async Task LocalSidecarIsReadByExactPathWithoutOnlineScraping()
    {
        var data = TestFiles.CreateDirectory("episode-side-panel-");
        var media = TestFiles.CreateDirectory("episode-side-media-");
        SourcesStore.ResetForTests();
        try
        {
            SourcesStore.Configure(data);
            var video = Path.Combine(media, "S01E01.mkv");
            File.WriteAllText(video, "");
            File.WriteAllText(Path.Combine(media, "tvshow.nfo"), "<tvshow><title>春日</title></tvshow>");
            File.WriteAllText(Path.ChangeExtension(video, ".nfo"),
                "<episodedetails><title>开篇</title><plot>花开了</plot><episode>1</episode></episodedetails>");
            var target = LibraryScanTarget.AddLocal(media, "首播", LibraryScanMode.Nfo, []);
            Assert.Equal(1, (await target.ScanAsync(default)).Episodes);
            var info = Assert.IsType<PlaybackEpisodeInfo>(
                SourcesStore.FindPlaybackEpisode(PlaybackEpisodeInfo.MediaKey(null, video)));
            Assert.Equal("开篇", info.Title);
            Assert.Equal("花开了", info.Plot);
            Assert.Null(info.Binding);
            Assert.Null(SourcesStore.FindPlaybackEpisode(MediaKeys.Local(Path.Combine(data, "S01E01.mkv"))));
        }
        finally
        {
            SourcesStore.ResetForTests();
            TestFiles.TryDeleteDirectory(data);
            TestFiles.TryDeleteDirectory(media);
        }
    }

    [Fact]
    public void SeasonBindingOverridesShowAndRejectsAmbiguousEpisodeNumbers()
    {
        var info = new PlaybackEpisodeInfo(2, 13, null, null, null, new BangumiIni(23, -12), 39);
        var first = new BangumiScrapeEpisode(123, 1, 1, "第一集", null, null);
        Assert.Equal(23L, info.Binding?.Id);
        Assert.Equal(first, info.Resolve([first, first with { EpisodeId = 2, EpisodeNumber = 13 }]));
        Assert.Null(info.Resolve([first, first with { EpisodeId = 2 }]));
        Assert.Null((info with { SeasonBinding = null }).Binding);
        Assert.Null((info with { Season = 0 }).Binding);
        Assert.Null((info with { Episode = 0 }).Binding);
        Assert.Equal(39L, (info with { SeasonBinding = null, Season = 1 }).Binding?.Id);
    }

    [Fact]
    public void RemoteLookupUsesOnlySourceSpecificStableKey()
    {
        var media = new PlayableMedia("https://cdn.invalid/video", "S01E01", MediaSourceKind.WebDav,
            MediaKeys.WebDav("source", "/video.mkv"));
        Assert.Equal(media.MediaKey, PlaybackEpisodeInfo.MediaKey(media, null));
        Assert.Null(PlaybackEpisodeInfo.MediaKey(media with { MediaKey = null }, null));
        Assert.Null(PlaybackEpisodeInfo.MediaKey(media with { SourceKind = MediaSourceKind.Smb }, null));
        Assert.Null(PlaybackEpisodeInfo.MediaKey(media with { SourceKind = MediaSourceKind.Emby }, null));
    }

    [Fact]
    public void FlattenedCommentsRetainReplyTargets()
    {
        var author = new BangumiCommentAuthor(1, "user", "柚子", null);
        var reply = new BangumiEpisodeCommentReply(2, author with { Nickname = "椰子" }, 0, "同感", 1, null);
        var thread = new BangumiEpisodeCommentThread(1, author, 0, "真好", [reply], 0);
        var rows = PlaybackCommentRow.FromThreads([thread]).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal("柚子", rows[0].Author);
        Assert.Contains("椰子", rows[1].Author);
        Assert.Contains("柚子", rows[1].Author);
        Assert.Equal("同感", rows[1].Body);
    }
}
