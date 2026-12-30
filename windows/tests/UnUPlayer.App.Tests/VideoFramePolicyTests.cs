using UnUPlayer.App.Danmaku;
using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class VideoFramePolicyTests
{
    [Fact]
    public void ResizeCoalescesIntermediateBuffersButStillFitsTheVisiblePanel()
    {
        var initial = new VideoPanelLayout(1280, 720, 1f);
        Assert.True(initial.ReadyToResize(0));
        var dragging = new VideoPanelLayout(1920, 1080, 1f) { RequestedAtMs = 100 };
        var final = new VideoPanelLayout(3840, 2160, 1.5f) { RequestedAtMs = 160 };
        Assert.False(dragging.ReadyToResize(160));
        Assert.False(final.ReadyToResize(279));
        Assert.Equal(2f, final.TransformFor(initial.Width, initial.Height).M11);
        Assert.True(final.ReadyToResize(280));
    }

    [Theory]
    [InlineData(1920, 1080, 1.5f, 1920, 1080, 2f / 3f, 0, 0)]
    [InlineData(3840, 2160, 1.5f, 1280, 720, 2, 0, 0)]
    [InlineData(3840, 2160, 5f, 3840, 2160, 0.2f, 0, 0)]
    [InlineData(1280, 720, 2, 3840, 2160, 1f / 6f, 0, 0)]
    [InlineData(1920, 1440, 1.5f, 1280, 720, 1, 0, 120)]
    [InlineData(2560, 1080, 1, 1920, 1080, 1, 320, 0)]
    public void VideoIsCenteredWithoutCroppingWhenPausedOrDpiChanges(
        int width, int height, float dpi, int bufferWidth, int bufferHeight, float factor, float left, float top)
    {
        var matrix = new VideoPanelLayout(width, height, dpi).TransformFor(bufferWidth, bufferHeight);
        Assert.Equal(factor, matrix.M11, 5);
        Assert.Equal(factor, matrix.M22, 5);
        Assert.Equal(left, matrix.M31, 3);
        Assert.Equal(top, matrix.M32, 3);
    }

    [Fact]
    public void ResizeOnlyRefreshesAnExistingVisibleFrameWithoutNewVideo()
    {
        static VideoFrameAction Select(VideoFrameSource source, bool visible = true, bool overlay = false,
            bool changed = true) => VideoFramePolicy.Select(source, false, visible, overlay, false, true, changed);
        Assert.Equal(VideoFrameAction.RefreshPresented, Select(VideoFrameSource.Presented));
        Assert.Equal(VideoFrameAction.CapturePresented, Select(VideoFrameSource.Presented, overlay: true));
        Assert.Equal(VideoFrameAction.Replay, Select(VideoFrameSource.Cached));
        Assert.Equal(VideoFrameAction.Idle, Select(VideoFrameSource.Empty));
        Assert.Equal(VideoFrameAction.Idle, Select(VideoFrameSource.Presented, changed: false));
        Assert.Equal(VideoFrameAction.Idle, Select(VideoFrameSource.Cached, visible: false));
    }

    [Fact]
    public void HiddenPlaybackOnlyPresentsTheArmedFirstFrameOfTheCurrentLoad()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(5));
        Assert.False(VideoFramePolicy.NeedsFirstPresent(gate.CaptureFrameToken(), 5));
        gate.OnFileStarted(5);
        var frame = gate.CaptureFrameToken();
        Assert.False(VideoFramePolicy.NeedsFirstPresent(frame, 6));
        Assert.True(VideoFramePolicy.NeedsFirstPresent(frame, 5));
        Assert.Equal(5, gate.TryReleaseOnPresent(5, frame));
        Assert.False(VideoFramePolicy.NeedsFirstPresent(gate.CaptureFrameToken(), 5));
        gate.RequestPause(true);
        Assert.False(gate.BeginLoad(6));
        gate.OnFileStarted(6);
        Assert.False(VideoFramePolicy.NeedsFirstPresent(gate.CaptureFrameToken(), 6));
    }

    [Fact]
    public void OverlayScaleChangesOnlyWhenTheNewLayoutFitsTheAppliedSwapChain()
    {
        var layout = new VideoPanelLayout(1920, 1080, 1.5f);
        Assert.Equal(1f, layout.ScaleFor(1280, 720, 1f));
        Assert.Equal(1f, layout.ScaleFor(1920, 720, 1f));
        Assert.Equal(1.5f, layout.ScaleFor(1920, 1080, 1f));
    }

    [Fact]
    public void NewFrameUsesDirectTargetOnlyWithoutVisibleOverlayAndWithReadablePreviousPage()
    {
        foreach (var source in Enum.GetValues<VideoFrameSource>())
        {
            Assert.Equal(VideoFrameAction.Direct, VideoFramePolicy.Select(source, true, true, false, true, true));
            Assert.Equal(VideoFrameAction.Composite, VideoFramePolicy.Select(source, true, true, true, false, true));
            Assert.Equal(VideoFrameAction.Composite, VideoFramePolicy.Select(source, true, true, false, false, false));
        }
    }

    [Fact]
    public void PausedOverlayCapturesCleanFrameOnceAndReplaysToEraseLastComment()
    {
        Assert.Equal(VideoFrameAction.Idle, Paused(VideoFrameSource.Empty, true, true));
        Assert.Equal(VideoFrameAction.Idle, Paused(VideoFrameSource.Presented, false, true));
        Assert.Equal(VideoFrameAction.CapturePresented, Paused(VideoFrameSource.Presented, true, true));
        Assert.Equal(VideoFrameAction.Idle, Paused(VideoFrameSource.Cached, true, false));
        Assert.Equal(VideoFrameAction.Replay, Paused(VideoFrameSource.Cached, true, true));
        Assert.Equal(VideoFrameAction.Replay, Paused(VideoFrameSource.Cached, false, true));
        Assert.Equal(VideoFrameAction.Idle, Paused(VideoFrameSource.Presented, false, false));
    }

    [Fact]
    public void HiddenPlaybackConsumesVideoOnlyAndRestoresTheLatestFrameOnce()
    {
        foreach (var source in Enum.GetValues<VideoFrameSource>())
        {
            Assert.Equal(VideoFrameAction.CacheHidden, VideoFramePolicy.Select(source, true, false, true, true, true));
            Assert.Equal(VideoFrameAction.Idle, VideoFramePolicy.Select(source, false, false, true, true, true));
        }
        Assert.Equal(VideoFrameAction.Replay, Paused(VideoFrameSource.Hidden, false, false));
        Assert.Equal(VideoFrameAction.Idle, Paused(VideoFrameSource.Presented, false, false));
    }

    [Fact]
    public void ReplacingCommentsWhilePausedActivatesCurrentEntriesWithoutPeriodicRedraws()
    {
        var engine = new DanmakuRenderEngine();
        engine.SetPaused(true);
        engine.Load([new DanmakuEntry(1, DanmakuMode.Top, 0xffffff, "测试", DanmakuSource.Dandanplay)]);
        engine.OnSeek(1500);
        engine.Advance(1500, 1280, 720, 0, _ => throw new InvalidOperationException("首帧门控中不能初始化图集"));
        Assert.Empty(engine.Active);

        engine.OnSeek(1500, rebuildPaused: true);
        Assert.True(engine.Advance(1500, 1280, 720, 0, _ => 100));
        Assert.Single(engine.Active);
        Assert.False(engine.Advance(1500, 1280, 720, 0, _ => 100));
        Assert.True(engine.Advance(1500, 960, 540, 0, _ => 100));
        Assert.Equal(430f, Assert.Single(engine.Active).X);
        engine.Clear();
        Assert.True(engine.Advance(1500, 960, 540, 0, _ => 100));
        Assert.Empty(engine.Active);
        Assert.False(engine.Advance(1500, 960, 540, 0, _ => 100));
    }

    private static VideoFrameAction Paused(VideoFrameSource source, bool overlay, bool dirty) =>
        VideoFramePolicy.Select(source, false, true, overlay, dirty, true);
}
