using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlayerServerSubtitleTrackerTests
{
    private static PlayerTrackInfo Subtitle(
        long id, string title = "", string language = "", string? path = null) =>
        new(id, "sub", title, language, "ass", false, false, true, false)
        {
            ExternalPath = path,
        };

    [Fact]
    public void IdenticalMetadataDelayedLocalAndServerTracksPairByExternalPath()
    {
        var tracker = new PlayerServerSubtitleTracker();
        tracker.RecordServerAdded(5, "简体中文", "chi", [], [], @"C:\tmp\server.ass");
        tracker.RecordLocalAdded([], [], "简体中文", "chi", @"C:\media\local.ass");
        var local = Subtitle(3, "简体中文", "chi", @"C:\media\local.ass");
        tracker.ObserveTracks([local]);
        Assert.False(tracker.TryGetStreamIndex(local.Id, out _));
        Assert.True(tracker.HasPending);

        var server = Subtitle(4, "简体中文", "chi", @"C:\tmp\server.ass");
        tracker.ObserveTracks([local, server]);
        Assert.True(tracker.TryGetStreamIndex(server.Id, out var streamIndex));
        Assert.Equal(5, streamIndex);
        Assert.False(tracker.TryGetStreamIndex(local.Id, out _));
        Assert.False(tracker.HasPending);
    }

    [Fact]
    public void StalePendingWithDifferentPathDoesNotCaptureLaterServerSubtitle()
    {
        var tracker = new PlayerServerSubtitleTracker();
        tracker.RecordServerAdded(5, "简体中文", "chi", [], [], @"C:\tmp\old.ass");
        tracker.RecordServerAdded(7, "简体中文", "chi", [], [], @"C:\tmp\new.ass");
        var server = Subtitle(1, "简体中文", "chi", @"C:\tmp\new.ass");
        tracker.ObserveTracks([server]);
        Assert.True(tracker.TryGetStreamIndex(server.Id, out var streamIndex));
        Assert.Equal(7, streamIndex);
        Assert.True(tracker.HasPending);
    }

    [Fact]
    public void LocalSubtitleDoesNotConsumePendingServerStream()
    {
        var tracker = new PlayerServerSubtitleTracker();
        // 服务器字幕命令成功时轨道尚未出现在 track-list，进入待匹配。
        tracker.RecordServerAdded(5, "简体中文", "chi", [], []);
        Assert.True(tracker.HasPending);

        // 本地字幕同样可能延迟出现在 track-list；登记本地项后不得抢占服务器流号。
        tracker.RecordLocalAdded([], [], "英文外挂", "eng");
        var local = Subtitle(7, "英文外挂", "eng");
        tracker.ObserveTracks([local]);
        Assert.False(tracker.TryGetStreamIndex(local.Id, out _));
        Assert.True(tracker.HasPending);

        var server = Subtitle(8, "简体中文", "chi");
        tracker.ObserveTracks([local, server]);
        Assert.True(tracker.TryGetStreamIndex(server.Id, out var streamIndex));
        Assert.Equal(5, streamIndex);
        Assert.False(tracker.TryGetStreamIndex(local.Id, out _));
        Assert.False(tracker.HasPending);
    }

    [Fact]
    public void MetadataLessLocalAndServerSubtitlesPairInAddOrder()
    {
        var tracker = new PlayerServerSubtitleTracker();
        tracker.RecordServerAdded(13, null, null, [], []);
        tracker.RecordLocalAdded([], []);
        var server = Subtitle(1);
        var local = Subtitle(2);
        tracker.ObserveTracks([server, local]);
        Assert.True(tracker.TryGetStreamIndex(server.Id, out var streamIndex));
        Assert.Equal(13, streamIndex);
        Assert.False(tracker.TryGetStreamIndex(local.Id, out _));
        Assert.False(tracker.HasPending);
    }

    [Fact]
    public void PendingSubtitlesMatchByMetadataInsteadOfTrackOrder()
    {
        var tracker = new PlayerServerSubtitleTracker();
        tracker.RecordServerAdded(7, "English", "eng", [], []);
        var english = Subtitle(2, "English", "eng");
        var chinese = Subtitle(1, "简体中文", "chi");

        tracker.RecordServerAdded(8, "简体中文", "chi", [], [chinese, english]);

        Assert.True(tracker.TryGetStreamIndex(english.Id, out var englishStream));
        Assert.Equal(7, englishStream);
        Assert.True(tracker.TryGetStreamIndex(chinese.Id, out var chineseStream));
        Assert.Equal(8, chineseStream);
        Assert.False(tracker.HasPending);
    }

    [Fact]
    public void MismatchedTrackKeepsPendingUntilMatchingMetadataArrives()
    {
        var tracker = new PlayerServerSubtitleTracker();
        tracker.RecordServerAdded(9, "简体中文", "chi", [], []);
        var english = Subtitle(3, "English", "eng");
        tracker.ObserveTracks([english]);
        Assert.False(tracker.TryGetStreamIndex(english.Id, out _));
        Assert.True(tracker.HasPending);

        var chinese = Subtitle(4, "简体中文", "chi");
        tracker.ObserveTracks([english, chinese]);
        Assert.True(tracker.TryGetStreamIndex(chinese.Id, out var streamIndex));
        Assert.Equal(9, streamIndex);
        Assert.False(tracker.HasPending);
    }

    [Fact]
    public void MetadataLessServerSubtitleFallsBackToFifoAndResetClearsState()
    {
        var tracker = new PlayerServerSubtitleTracker();
        tracker.RecordServerAdded(11, null, null, [], []);
        var first = Subtitle(1);
        tracker.ObserveTracks([first]);
        Assert.True(tracker.TryGetStreamIndex(first.Id, out var streamIndex));
        Assert.Equal(11, streamIndex);
        Assert.False(tracker.HasPending);

        tracker.Reset();
        Assert.Equal(0, tracker.TrackCount);
        Assert.False(tracker.TryGetStreamIndex(first.Id, out _));
        Assert.False(tracker.HasPending);
    }
}
