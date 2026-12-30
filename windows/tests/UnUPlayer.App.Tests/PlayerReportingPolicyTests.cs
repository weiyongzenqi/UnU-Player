using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlayerReportingPolicyTests
{
    [Fact]
    public void PlaybackStartRequiresCurrentNonZeroGeneration()
    {
        Assert.True(PlayerReportingPolicy.ShouldStartFromStatus("播放中 · codec=hevc", 3, 3));
        Assert.False(PlayerReportingPolicy.ShouldStartFromStatus("播放中 · codec=hevc", 2, 3));
        Assert.False(PlayerReportingPolicy.ShouldStartFromStatus("播放中 · codec=hevc", 0, 3));
        Assert.False(PlayerReportingPolicy.ShouldStartFromStatus("就绪", 3, 3));
        Assert.False(PlayerReportingPolicy.ShouldStartFromStatus(null, 3, 3));
    }

    [Fact]
    public void OnlyFatalErrorsStopMediaServerReporting()
    {
        Assert.True(PlayerReportingPolicy.ShouldStopOnError(PlayerErrorKind.Fatal));
        Assert.False(PlayerReportingPolicy.ShouldStopOnError(PlayerErrorKind.NonFatal));
    }
}
