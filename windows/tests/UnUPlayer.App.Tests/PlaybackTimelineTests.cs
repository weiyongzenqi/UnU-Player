using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackTimelineTests
{
    [Theory]
    [InlineData(-50, 0)]
    [InlineData(25, 15)]
    [InlineData(100, 60)]
    [InlineData(190, 60)]
    public void ClickAndDragClampToBoundsAndCommitOnlyOnce(double x, double expected)
    {
        var timeline = new PlaybackTimelineState();
        timeline.Update(20, 60);
        timeline.Preview(80, 100);
        timeline.Preview(x, 100);
        Assert.True(timeline.IsSeeking);
        Assert.Equal(expected, timeline.Position);
        Assert.Equal(expected, timeline.Finish(commit: true));
        Assert.False(timeline.IsSeeking);
        Assert.Null(timeline.Finish(commit: true));
        Assert.Equal(expected, timeline.Position);
    }

    [Fact]
    public void PlaybackUpdatesDoNotOverridePreviewAndCancelRestoresLatestPosition()
    {
        var timeline = new PlaybackTimelineState();
        timeline.Update(20, 100);
        timeline.Preview(50, 100);
        timeline.Update(21, 100);
        Assert.Equal(50, timeline.Position);
        Assert.Null(timeline.Finish(commit: false));
        Assert.Equal(21, timeline.Position);
        Assert.Null(timeline.Finish(commit: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void UnknownDurationCancelsPreviewAndPreventsSeek(double duration)
    {
        var timeline = new PlaybackTimelineState();
        timeline.Update(10, 60);
        timeline.Preview(25, 100);
        timeline.Update(0, duration);
        timeline.Preview(50, 100);
        Assert.False(timeline.IsSeeking);
        Assert.Equal(0, timeline.Position);
        Assert.Null(timeline.Finish(commit: true));
    }

    [Fact]
    public void HoverTimeAndPlacementHandleEdgesAndLongMedia()
    {
        Assert.Equal(0, PlaybackTimelineState.Fraction(12, 0));
        Assert.Equal(0, PlaybackTimelineState.BubbleLeft(0, 240, 90));
        Assert.Equal(75, PlaybackTimelineState.BubbleLeft(120, 240, 90));
        Assert.Equal(150, PlaybackTimelineState.BubbleLeft(248, 240, 90));
        Assert.Equal(0, PlaybackTimelineState.BubbleLeft(10, 40, 90));
        Assert.Equal("00:00", PlaybackTimelineState.FormatTime(0));
        Assert.Equal("59:59", PlaybackTimelineState.FormatTime(3599));
        Assert.Equal("01:00:00", PlaybackTimelineState.FormatTime(3600));
        Assert.Equal("25:02:04", PlaybackTimelineState.FormatTime(90124));
    }
}
