using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackProgressStateTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(37.5, 37.5)]
    [InlineData(double.NaN, 0)]
    [InlineData(-1, 0)]
    public void DurationBeforeFirstPositionUsesOnlyNewResumePoint(double start, double expected)
    {
        var progress = new PlaybackProgressState();
        progress.Reset(1, 0);
        progress.UpdatePosition(950, 1000);
        progress.UpdateDuration(1200);

        progress.Reset(2, start);
        Assert.Equal(0, progress.Duration);
        progress.UpdateDuration(600);
        Assert.Equal(expected, progress.Position);
        Assert.Equal(600, progress.Duration);
        Assert.True(progress.UpdatePosition(42, 1001));
    }

    [Fact]
    public void EqualDurationIsRestoredWithoutPropertyNotificationOnSecondLoad()
    {
        var progress = new PlaybackProgressState();
        progress.Reset(1, 0);
        progress.UpdateDuration(602.5);
        progress.UpdatePosition(490, 900);
        progress.Reset(2, 10);
        Assert.True(progress.RefreshDurationOnLoad("602.500000"));
        Assert.Equal(10, progress.Position);
        Assert.Equal(602.5, progress.Duration);
        Assert.False(progress.RefreshDurationOnLoad("602.5"));
        Assert.False(progress.RefreshDurationOnLoad(""));
        Assert.Equal(602.5, progress.Duration);
    }

    [Fact]
    public void RequiresMatchingCommandStartAndLatestRequest()
    {
        var progress = new PlaybackProgressState();
        Assert.False(progress.IsCurrent(0, 0));
        progress.Reset(1, 0);
        Assert.True(progress.IsCurrent(1, 1));
        Assert.False(progress.IsCurrent(1, 2));
        Assert.False(progress.IsCurrent(2, 2));
        progress.Reset(2, 0);
        Assert.False(progress.IsCurrent(0, 2));
        Assert.False(progress.IsCurrent(1, 2));
        Assert.True(progress.IsCurrent(2, 2));
    }

    [Fact]
    public void PositionBeforeDurationKeepsFullPrecisionWhileUiIsThrottled()
    {
        var progress = new PlaybackProgressState();
        progress.Reset(1, 50);
        progress.UpdateDuration(900);
        progress.Reset(2, 0);
        Assert.True(progress.UpdatePosition(1, 0));
        Assert.Equal(0, progress.Duration);
        Assert.False(progress.UpdatePosition(1.199, 199));
        progress.UpdateDuration(1200);
        Assert.Equal(1.199, progress.Position);
        Assert.True(progress.UpdatePosition(1.2, 200));
    }
}
