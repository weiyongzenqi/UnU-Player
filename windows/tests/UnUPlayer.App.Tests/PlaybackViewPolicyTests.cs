using System.Globalization;
using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackViewPolicyTests
{
    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, false, false)]
    public void CursorOnlyHidesOverActivePlayingVideoWithControlsHidden(
        bool controlsHidden, bool running, bool active, bool inside, bool expected) =>
        Assert.Equal(expected, PlaybackViewPolicy.HideCursor(controlsHidden, running, active, inside));

    [Fact]
    public void PendingRetryOnlyCoalescesTheSameLoadAndItem()
    {
        (long Generation, int Index) pending = (42, 3);
        Assert.True(PlaybackViewPolicy.IsPendingRetry(pending, 42, 3, 0));
        Assert.True(PlaybackViewPolicy.IsPendingRetry(pending, 42, 3, 18.5));
        Assert.False(PlaybackViewPolicy.IsPendingRetry(pending, 42, 4, null));
        Assert.False(PlaybackViewPolicy.IsPendingRetry(pending, 42, 3, null));
        Assert.False(PlaybackViewPolicy.IsPendingRetry(pending, 43, 3, 0));
        Assert.False(PlaybackViewPolicy.IsPendingRetry(pending, 42, 4, 0));
        Assert.False(PlaybackViewPolicy.IsPendingRetry(null, 42, 3, 0));
    }

    [Fact]
    public void BackgroundOrPausedPlaybackDoesNotPollPerformanceCounters()
    {
        Assert.Equal(TechnicalSampling.None, PlaybackViewPolicy.Sampling(false, true, true, true));
        Assert.Equal(TechnicalSampling.None, PlaybackViewPolicy.Sampling(true, false, false, true));
        Assert.Equal(TechnicalSampling.None, PlaybackViewPolicy.Sampling(true, true, false, false));
        Assert.Equal(TechnicalSampling.Snapshot, PlaybackViewPolicy.Sampling(true, false, true, true));
        Assert.Equal(TechnicalSampling.Overlay, PlaybackViewPolicy.Sampling(true, true, false, true));
        Assert.Equal(TechnicalSampling.Details, PlaybackViewPolicy.Sampling(true, true, true, true));
        Assert.Equal(TechnicalSampling.Details, PlaybackViewPolicy.Sampling(true, true, true, false));
    }

    [Theory]
    [InlineData(-1000, "-100")]
    [InlineData(-12, "-12")]
    [InlineData(0, "0")]
    [InlineData(42, "42")]
    [InlineData(1000, "100")]
    public void VideoBrightnessUsesMpvRange(int value, string expected) =>
        Assert.Equal(expected, PlaybackViewPolicy.BrightnessArgument(value));

    [Fact]
    public void RetryKeepsTheLastValidPositionOnlyForErrors()
    {
        Assert.Equal(34.5, PlaybackViewPolicy.RetryPosition("ERROR: network", 34.5));
        Assert.Equal(0d, PlaybackViewPolicy.RetryPosition("ERROR", double.NaN));
        Assert.Equal(0d, PlaybackViewPolicy.RetryPosition("ERROR", -1));
        Assert.Null(PlaybackViewPolicy.RetryPosition("EOF", 100));
        Assert.Null(PlaybackViewPolicy.RetryPosition("STOP", 12));
    }

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, true, false)]
    public void IdleControlsHideUnlessAnInteractionOrEndStateRequiresThem(
        bool ended, bool interacting, bool panel, bool keyboard, bool expected)
    {
        Assert.Equal(1400, PlaybackViewPolicy.HideDelayMs);
        Assert.Equal(expected, PlaybackViewPolicy.CanHide(ended, interacting, panel, keyboard));
    }

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(50, -1)]
    [InlineData(100, 0)]
    [InlineData(125, 0.321928)]
    [InlineData(200, 1)]
    [InlineData(400, 2)]
    [InlineData(999, 2)]
    public void ZoomConvertsPercentToClampedMpvExponent(int percent, double expected)
    {
        var text = PlaybackViewPolicy.ZoomArgument(percent);
        Assert.Equal(expected, double.Parse(text, CultureInfo.InvariantCulture), 6);
    }
}
