using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class RightArrowPressTests
{
    [Theory]
    [InlineData(1.25, 1.5)]
    [InlineData(2, 2.5)]
    [InlineData(3, 3.5)]
    [InlineData(3, 4)]
    public void ConfiguredHoldRestoresOriginalRate(double speed, double temporary)
    {
        var key = new RightArrowPress();
        Assert.True(key.Begin(0, repeat: false));
        Assert.True(key.TryHold(speed, paused: false, temporary));
        var result = key.Finish(1000, released: true);
        Assert.False(result.Seek);
        Assert.Equal(speed, result.Restore);
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(4, 3.5)]
    [InlineData(1, double.NaN)]
    [InlineData(1, 5)]
    public void HoldNeverSlowsDownOrSeeksWhenRateIsRejected(double speed, double temporary)
    {
        var key = new RightArrowPress();
        Assert.True(key.Begin(0, repeat: false));
        Assert.False(key.TryHold(speed, paused: false, temporary));
        Assert.False(key.IsPressed);
        var result = key.Finish(1000, released: true);
        Assert.False(result.Seek);
        Assert.Null(result.Restore);
    }

    [Fact]
    public void ShortPressSeeksOnceOnReleaseDespiteKeyRepeats()
    {
        var key = new RightArrowPress();
        Assert.True(key.Begin(100, repeat: false));
        Assert.False(key.Begin(200, repeat: true));
        Assert.False(key.Begin(300, repeat: false));
        var result = key.Finish(599, released: true);
        Assert.True(result.Seek);
        Assert.Null(result.Restore);
        Assert.False(key.Finish(599, released: true).Seek);
        Assert.False(key.TryHold(1, paused: false));
    }

    [Theory]
    [InlineData(0.75, true)]
    [InlineData(1.25, true)]
    [InlineData(1.5, false)]
    [InlineData(2.0, true)]
    public void HoldRestoresOriginalSpeedOnlyOnceOnReleaseOrCancellation(double speed, bool released)
    {
        var key = new RightArrowPress();
        Assert.True(key.Begin(0, repeat: false));
        Assert.True(key.TryHold(speed, paused: false));
        Assert.False(key.Begin(550, repeat: true));
        Assert.False(key.TryHold(2, paused: false));
        var result = key.Finish(1500, released);
        Assert.False(result.Seek);
        Assert.Equal(speed, result.Restore);
        Assert.False(key.IsPressed);
        Assert.Null(key.Finish(1501, released: true).Restore);
    }

    [Fact]
    public void CancelledPressCannotBeRearmedByAutoRepeatAfterFocusOrFileChanges()
    {
        var key = new RightArrowPress();
        Assert.True(key.Begin(100, repeat: false));
        Assert.False(key.Finish(120, released: false).Seek);
        Assert.False(key.Begin(140, repeat: true));
        Assert.False(key.TryHold(1, paused: false));
        Assert.False(key.Finish(150, released: true).Seek);
        Assert.True(key.Begin(160, repeat: false));
        Assert.True(key.Finish(170, released: true).Seek);
    }

    [Fact]
    public void DelayedTimerCannotTurnHoldIntoShortSeek()
    {
        var key = new RightArrowPress();
        Assert.True(key.Begin(0, repeat: false));
        Assert.False(key.Begin(400, repeat: true));
        Assert.False(key.Finish(500, released: true).Seek);
        Assert.False(key.TryHold(1.25, paused: false));
    }

    [Fact]
    public void HoldingWhilePausedDoesNotChangeSpeedOrSeek()
    {
        var key = new RightArrowPress();
        Assert.True(key.Begin(0, repeat: false));
        Assert.False(key.TryHold(1.5, paused: true));
        var result = key.Finish(1000, released: true);
        Assert.False(result.Seek);
        Assert.Null(result.Restore);
    }
}
