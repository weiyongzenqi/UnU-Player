using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaControlPolicyTests
{
    [Fact]
    public void ResolvesPlaybackStatusFromSnapshot()
    {
        var noMedia = new MediaControlSnapshot(false, "测试", Ended: true, Paused: true, 10, 100, false, false);
        Assert.Equal(MediaControlPlaybackStatus.Closed, MediaControlPolicy.ResolveStatus(noMedia));

        var ended = new MediaControlSnapshot(true, "测试", Ended: true, Paused: true, 100, 100, false, false);
        Assert.Equal(MediaControlPlaybackStatus.Stopped, MediaControlPolicy.ResolveStatus(ended));

        var paused = new MediaControlSnapshot(true, "测试", Ended: false, Paused: true, 25, 100, true, false);
        Assert.Equal(MediaControlPlaybackStatus.Paused, MediaControlPolicy.ResolveStatus(paused));

        var playing = new MediaControlSnapshot(true, "测试", Ended: false, Paused: false, 25, 100, true, true);
        Assert.Equal(MediaControlPlaybackStatus.Playing, MediaControlPolicy.ResolveStatus(playing));
    }

    [Fact]
    public void NormalizesTitleFallbacksAndControls()
    {
        Assert.Equal("UnU-Player", MediaControlPolicy.NormalizeTitle(null));
        Assert.Equal("UnU-Player", MediaControlPolicy.NormalizeTitle(""));
        Assert.Equal("UnU-Player", MediaControlPolicy.NormalizeTitle(" \t\n "));
        Assert.Equal("测试 视频 标题", MediaControlPolicy.NormalizeTitle("  测试\t视频\n标题  "));
        Assert.Equal("abc", MediaControlPolicy.NormalizeTitle("a\u0001b\u0007c"));
        Assert.Equal("第 1 集", MediaControlPolicy.NormalizeTitle("第\r\n1\t集"));
    }

    [Fact]
    public void TruncatesTitleWithoutSplittingSurrogatePairs()
    {
        var emoji = char.ConvertFromUtf32(0x1F600);
        var full = new string('a', 254) + emoji;
        var normalizedFull = MediaControlPolicy.NormalizeTitle(full);
        Assert.Equal(256, normalizedFull.Length);
        Assert.EndsWith(emoji, normalizedFull, StringComparison.Ordinal);

        var boundary = new string('a', 255) + emoji;
        var normalizedBoundary = MediaControlPolicy.NormalizeTitle(boundary);
        Assert.Equal(255, normalizedBoundary.Length);
        Assert.Equal(new string('a', 255), normalizedBoundary);

        var trailingSpace = new string('a', 255) + " b";
        Assert.Equal(new string('a', 255), MediaControlPolicy.NormalizeTitle(trailingSpace));

        Assert.Equal("a", MediaControlPolicy.NormalizeTitle("a\uD83D"));
        Assert.Equal("ab", MediaControlPolicy.NormalizeTitle("a\uDE00b"));
        Assert.Equal(256, MediaControlPolicy.NormalizeTitle(new string('b', 300)).Length);
    }

    [Fact]
    public void ForcesEndedTimelineToDuration()
    {
        var ended = new MediaControlSnapshot(true, "测试", Ended: true, Paused: false, 95, 100, false, false);
        Assert.Equal(new MediaControlTimeline(100, 100), MediaControlPolicy.ResolveTimeline(ended));

        var endedNoDuration = new MediaControlSnapshot(true, "测试", Ended: true, Paused: false, 95, 0, false, false);
        Assert.Equal(new MediaControlTimeline(0, 0), MediaControlPolicy.ResolveTimeline(endedNoDuration));

        var playing = new MediaControlSnapshot(true, "测试", Ended: false, Paused: false, 95, 100, false, false);
        Assert.Equal(new MediaControlTimeline(95, 100), MediaControlPolicy.ResolveTimeline(playing));

        var noMedia = new MediaControlSnapshot(false, "测试", Ended: true, Paused: false, 95, 100, false, false);
        Assert.Equal(new MediaControlTimeline(0, 0), MediaControlPolicy.ResolveTimeline(noMedia));
    }

    [Fact]
    public void NormalizesTimelineAndSeekBounds()
    {
        Assert.Equal(new MediaControlTimeline(30, 120), MediaControlPolicy.ResolveTimeline(30, 120));
        Assert.Equal(new MediaControlTimeline(100, 100), MediaControlPolicy.ResolveTimeline(150, 100));
        Assert.Equal(new MediaControlTimeline(0, 0), MediaControlPolicy.ResolveTimeline(10, 0));
        Assert.Equal(new MediaControlTimeline(0, 0), MediaControlPolicy.ResolveTimeline(10, -1));
        Assert.Equal(new MediaControlTimeline(0, 0), MediaControlPolicy.ResolveTimeline(10, double.NaN));
        Assert.Equal(new MediaControlTimeline(0, 0), MediaControlPolicy.ResolveTimeline(10, double.PositiveInfinity));
        Assert.Equal(new MediaControlTimeline(0, 0), MediaControlPolicy.ResolveTimeline(10, double.NegativeInfinity));
        Assert.Equal(new MediaControlTimeline(0, 100), MediaControlPolicy.ResolveTimeline(-10, 100));
        Assert.Equal(new MediaControlTimeline(0, 100), MediaControlPolicy.ResolveTimeline(double.NaN, 100));
        Assert.Equal(new MediaControlTimeline(0, 100), MediaControlPolicy.ResolveTimeline(double.PositiveInfinity, 100));
        Assert.Equal(new MediaControlTimeline(0, 100), MediaControlPolicy.ResolveTimeline(double.NegativeInfinity, 100));

        var huge = MediaControlPolicy.ResolveTimeline(double.MaxValue, double.MaxValue);
        Assert.True(huge.DurationSeconds > 0);
        Assert.True(huge.DurationSeconds <= TimeSpan.MaxValue.TotalSeconds);
        Assert.Equal(huge.DurationSeconds, huge.PositionSeconds);
        Assert.True(TimeSpan.FromSeconds(huge.PositionSeconds) <= TimeSpan.MaxValue);
        Assert.True(TimeSpan.FromSeconds(huge.DurationSeconds) <= TimeSpan.MaxValue);

        Assert.True(MediaControlPolicy.TryResolveSeekPosition(50, 100, out var target));
        Assert.Equal(50, target);
        Assert.True(MediaControlPolicy.TryResolveSeekPosition(150, 100, out target));
        Assert.Equal(100, target);
        Assert.True(MediaControlPolicy.TryResolveSeekPosition(0, 100, out target));
        Assert.Equal(0, target);
        Assert.True(MediaControlPolicy.TryResolveSeekPosition(5, 0, out target));
        Assert.Equal(5, target);
        Assert.True(MediaControlPolicy.TryResolveSeekPosition(double.MaxValue, 0, out target));
        Assert.True(target > 0 && target <= TimeSpan.MaxValue.TotalSeconds);

        Assert.False(MediaControlPolicy.TryResolveSeekPosition(-1, 100, out target));
        Assert.Equal(0, target);
        Assert.False(MediaControlPolicy.TryResolveSeekPosition(double.NaN, 100, out target));
        Assert.False(MediaControlPolicy.TryResolveSeekPosition(double.PositiveInfinity, 100, out target));
        Assert.False(MediaControlPolicy.TryResolveSeekPosition(double.NegativeInfinity, 100, out target));
    }
}
