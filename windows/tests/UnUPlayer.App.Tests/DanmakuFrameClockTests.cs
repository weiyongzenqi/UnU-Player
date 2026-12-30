using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuFrameClockTests
{
    [Fact]
    public void EachPresentConsumesOnlyItsOwnReadySignal()
    {
        using var ready = new Semaphore(1, 4);
        for (var i = 0; i < 60; i++)
        {
            Assert.True(DanmakuFrameClock.ConsumeReadySignal(ready, null));
            Assert.Equal(0, ready.Release());
        }
        Assert.False(DanmakuFrameClock.ConsumeReadySignal(ready, ready));
        Assert.True(ready.WaitOne(0));
        using var replacement = new Semaphore(1, 1);
        ready.Close();
        DanmakuFrameClock.ConsumeReadySignal(replacement, ready);
        Assert.False(replacement.WaitOne(0));
        Assert.False(DanmakuFrameClock.ConsumeReadySignal(null, null));
        Assert.False(DanmakuFrameClock.ConsumeReadySignal(replacement, null, timedOut: true));
        replacement.Release();
        Assert.True(DanmakuFrameClock.ConsumeReadySignal(replacement, null, timedOut: true));
    }

    [Fact]
    public void DelayedCompositeCannotPresentOrReleaseNextLoadsGate()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(7));
        gate.OnFileStarted(7);
        Assert.Equal(7, gate.TryReleaseOnPresent(7, gate.CaptureFrameToken()));
        var update = new VideoFrameRequest(7, gate.CaptureFrameToken());
        Assert.False(update.CanReuse(7, VideoFrameSource.Cached));
        var prepared = update with { Prepared = true };
        Assert.True(prepared.CanReuse(7, VideoFrameSource.Cached));
        Assert.False(prepared.CanReuse(7, VideoFrameSource.Empty));

        Assert.True(gate.BeginLoad(8));
        gate.OnFileStarted(8);
        Assert.False(prepared.CanReuse(8, VideoFrameSource.Cached));
        Assert.False(prepared.CanReuse(8, VideoFrameSource.Empty));
        Assert.Equal(0, gate.TryReleaseOnPresent(8, prepared.Token));
        Assert.True(gate.IsActive);
        var current = new VideoFrameRequest(8, gate.CaptureFrameToken());
        Assert.Equal(8, gate.TryReleaseOnPresent(8, current.Token));
    }

    [Theory]
    [InlineData(0, 50)]
    [InlineData(42, 8)]
    [InlineData(49.5, 1)]
    [InlineData(50, 0)]
    [InlineData(62, 0)]
    public void DisplayWaitUsesRemainingBudgetAcrossEarlyWakes(double elapsedMs, int remainingMs)
    {
        Assert.Equal(remainingMs, DanmakuFrameClock.RemainingWaitMs(elapsedMs));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(240)]
    public void ScrollMovesEveryRefreshEvenWhenSourceOnlyAdvancesAt24Fps(int refresh)
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([new DanmakuEntry(0, DanmakuMode.Scroll, 0xffffff, "滚动", DanmakuSource.Dandanplay)]);
        engine.Advance(0, 1920, 1080, 0, _ => 120);
        var entry = Assert.Single(engine.Active);
        for (var i = 1; i <= refresh; i++)
        {
            var position = (i * 24 / refresh) * 1000.0 / 24;
            var before = entry.X;
            Assert.True(engine.Advance(position, 1920, 1080, 1f / refresh, _ => throw new InvalidOperationException()));
            Assert.True(entry.X < before);
            Assert.InRange(Math.Abs(entry.X - (1920d - 240d * i / refresh)), 0, 0.03);
        }
        engine.SetPaused(true);
        engine.Advance(1000, 1920, 1080, 0.05f, _ => 120);
        Assert.False(engine.Advance(1000, 1920, 1080, 0.05f, _ => 120));
    }

    [Fact]
    public void NewlyActivatedCommentDoesNotMoveTwiceDuringTheSameFrame()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([new DanmakuEntry(0.005, DanmakuMode.Scroll, 0xffffff, "滚动", DanmakuSource.Dandanplay)]);
        engine.Advance(0, 800, 600, 0, _ => 100);
        engine.Advance(15, 800, 600, 0.015f, _ => 100);
        Assert.Equal(799f, Assert.Single(engine.Active).X, 3);
    }

    [Fact]
    public void EarlyVideoWakeCanOnlyWaitForAnActiveVisibleDisplay()
    {
        const int active = DanmakuFrameClock.FollowDisplay;
        Assert.True(DanmakuFrameClock.CanCoalesce(active, true, false, false, 4));
        Assert.False(DanmakuFrameClock.CanCoalesce(active, false, false, false, 4));
        Assert.False(DanmakuFrameClock.CanCoalesce(active, true, true, false, 4));
        Assert.False(DanmakuFrameClock.CanCoalesce(active, true, false, true, 4));
        Assert.False(DanmakuFrameClock.CanCoalesce(active, true, false, false, 50));
        Assert.False(DanmakuFrameClock.CanCoalesce(Timeout.Infinite, true, false, false, 4));
        Assert.Equal(4, DanmakuFrameClock.FallbackDelay(13));
        Assert.Equal(1, DanmakuFrameClock.FallbackDelay(50));
    }
}
