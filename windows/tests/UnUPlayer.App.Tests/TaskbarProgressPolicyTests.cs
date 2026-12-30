using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class TaskbarProgressPolicyTests
{
    [Fact]
    public void ResolvesPlayingPausedAndEndedStates()
    {
        var playing = TaskbarProgressPolicy.Resolve(false, false, 25, 100);
        Assert.Equal(TaskbarProgressState.Normal, playing.State);
        Assert.Equal(250UL, playing.Completed);
        Assert.Equal(1000UL, playing.Total);

        var paused = TaskbarProgressPolicy.Resolve(false, true, 25, 100);
        Assert.Equal(TaskbarProgressState.Paused, paused.State);
        Assert.Equal(250UL, paused.Completed);
        Assert.Equal(1000UL, paused.Total);

        var ended = TaskbarProgressPolicy.Resolve(true, true, 100, 100);
        Assert.Equal(TaskbarProgressState.NoProgress, ended.State);
        Assert.Equal(0UL, ended.Completed);
        Assert.Equal(0UL, ended.Total);

        var pausedWithoutDuration = TaskbarProgressPolicy.Resolve(false, true, 10, 0);
        Assert.Equal(TaskbarProgressState.NoProgress, pausedWithoutDuration.State);
        Assert.Equal(0UL, pausedWithoutDuration.Completed);
    }

    [Fact]
    public void PreservesUserPauseWhenLoadingNewMedia()
    {
        Assert.True(TaskbarProgressPolicy.ResolveRunningOnLoad(false));
        Assert.False(TaskbarProgressPolicy.ResolveRunningOnLoad(true));
        var playing = TaskbarProgressPolicy.Resolve(
            false,
            !TaskbarProgressPolicy.ResolveRunningOnLoad(false),
            25,
            100);
        Assert.Equal(TaskbarProgressState.Normal, playing.State);
        var paused = TaskbarProgressPolicy.Resolve(
            false,
            !TaskbarProgressPolicy.ResolveRunningOnLoad(true),
            25,
            100);
        Assert.Equal(TaskbarProgressState.Paused, paused.State);
        Assert.Equal(250UL, paused.Completed);
    }

    [Fact]
    public void HandlesInvalidDurationAndPositionBoundaries()
    {
        foreach (var duration in new[] { 0d, -1d, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            var snapshot = TaskbarProgressPolicy.Resolve(false, false, 10, duration);
            Assert.Equal(TaskbarProgressState.NoProgress, snapshot.State);
            Assert.Equal(0UL, snapshot.Completed);
            Assert.Equal(0UL, snapshot.Total);
        }

        Assert.Equal(0UL, TaskbarProgressPolicy.Resolve(false, false, -10, 100).Completed);
        Assert.Equal(0UL, TaskbarProgressPolicy.Resolve(false, false, double.NaN, 100).Completed);
        Assert.Equal(0UL, TaskbarProgressPolicy.Resolve(false, false, double.PositiveInfinity, 100).Completed);
        Assert.Equal(0UL, TaskbarProgressPolicy.Resolve(false, false, double.NegativeInfinity, 100).Completed);
        Assert.Equal(1000UL, TaskbarProgressPolicy.Resolve(false, false, 150, 100).Completed);
        Assert.Equal(1000UL, TaskbarProgressPolicy.Resolve(false, false, 100, 100).Completed);
        Assert.Equal(1UL, TaskbarProgressPolicy.Resolve(false, false, 0.05, 100).Completed);
        Assert.Equal(2UL, TaskbarProgressPolicy.Resolve(false, false, 0.15, 100).Completed);
        Assert.Equal(999UL, TaskbarProgressPolicy.Resolve(false, false, 99.9, 100).Completed);
    }
}
