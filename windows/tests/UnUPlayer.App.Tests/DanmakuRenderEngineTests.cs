using UnUPlayer.App.Danmaku;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DanmakuRenderEngineTests
{
    [Fact]
    public void NextWakeReusesHiddenPrefixUntilSeekConfigChangeOrReplacement()
    {
        var engine = new DanmakuRenderEngine();
        var entries = new CountingEntries(200_000);
        engine.SetConfig(new DanmakuRenderConfig(HideScroll: true));
        engine.Load(entries);
        engine.Advance(0, 1280, 720, 0, _ => 100);
        Assert.Equal(20_000, engine.NextWakePositionMs);
        var initial = entries.Reads;
        for (var i = 1; i <= 60; i++)
        {
            engine.Advance(i * 10, 1280, 720, 0.01f, _ => 100);
            Assert.Equal(20_000, engine.NextWakePositionMs);
        }
        Assert.InRange(entries.Reads - initial, 0, 120);
        engine.OnSeek(30_000);
        Assert.Null(engine.NextWakePositionMs);
        engine.OnSeek(0);
        Assert.Equal(20_000, engine.NextWakePositionMs);
        engine.SetConfig(new DanmakuRenderConfig());
        Assert.Equal(10_000, engine.NextWakePositionMs);
        engine.SetConfig(new DanmakuRenderConfig(HideScroll: true));
        Assert.Equal(20_000, engine.NextWakePositionMs);
        engine.Load([Entry(2, "替换", DanmakuMode.Bottom)]);
        Assert.Equal(2000, engine.NextWakePositionMs);
    }

    [Fact]
    public void HidingAllModesSkipsEvenDueEntriesAndDoesNotQueueBatches()
    {
        var engine = new DanmakuRenderEngine();
        var entries = new CountingEntries(200_000);
        engine.Load(entries);
        engine.SetConfig(new DanmakuRenderConfig(HideTop: true, HideBottom: true, HideScroll: true));
        var initial = entries.Reads;
        engine.Advance(10_000, 1280, 720, 0, _ => throw new InvalidOperationException());
        Assert.False(engine.ActivationDeferred);
        Assert.Null(engine.NextWakePositionMs);
        Assert.Equal(initial, entries.Reads);
    }

    private sealed class CountingEntries(int count) : IReadOnlyList<DanmakuEntry>
    {
        private readonly DanmakuEntry _hidden = Entry(10, "滚动", DanmakuMode.Scroll);
        private readonly DanmakuEntry _visible = Entry(20, "固定", DanmakuMode.Top);
        public int Reads { get; private set; }
        public int Count => count;
        public DanmakuEntry this[int index]
        {
            get
            {
                Reads++;
                return index == count - 1 ? _visible : _hidden;
            }
        }
        public IEnumerator<DanmakuEntry> GetEnumerator() => throw new NotSupportedException();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DenseSeekContinuesUnconsumedEntriesAndStopsAfterLastBatch(bool paused)
    {
        var engine = new DanmakuRenderEngine();
        var entries = Enumerable.Range(0, 31).Select(i => Entry(10, $"弹幕{i}", DanmakuMode.Top)).ToArray();
        engine.Load(entries);
        engine.SetPaused(paused);
        engine.OnSeek(10200, rebuildPaused: paused);
        var measured = new List<DanmakuEntry>();
        float Measure(DanmakuEntry entry)
        {
            measured.Add(entry);
            return 120;
        }

        Assert.Equal(!paused, engine.Advance(10200, 1920, 1080, 0, Measure));
        Assert.Equal(12, measured.Count);
        Assert.True(engine.ActivationDeferred);
        Assert.Equal(!paused, engine.Advance(10200, 1920, 1080, 0, Measure));
        Assert.Equal(24, measured.Count);
        Assert.True(engine.ActivationDeferred);
        Assert.True(engine.Advance(10200, 1920, 1080, 0, Measure));
        Assert.False(engine.ActivationDeferred);
        Assert.Equal(entries, measured);
        Assert.Equal(entries, engine.Active.Select(item => item.Entry));
        Assert.False(engine.Advance(10200, 1920, 1080, 0, Measure));
        Assert.Equal(entries.Length, measured.Count);
    }

    [Fact]
    public void WarmGlyphsDoNotConsumeRasterBudgetAndSeekDiscardsPendingWork()
    {
        var engine = new DanmakuRenderEngine();
        var entries = Enumerable.Range(0, 12).Select(i => Entry(1, $"新{i}", DanmakuMode.Top))
            .Concat(Enumerable.Repeat(Entry(1, "缓存", DanmakuMode.Top), 4))
            .Append(Entry(1, "稍后", DanmakuMode.Top))
            .Append(Entry(20, "跳转后", DanmakuMode.Bottom)).ToArray();
        engine.Load(entries);
        engine.Advance(1000, 1920, 1080, 0, _ => 120, entry => entry.Text == "缓存");
        Assert.Equal(16, engine.Active.Count);
        Assert.True(engine.ActivationDeferred);
        engine.OnSeek(20000);
        Assert.False(engine.ActivationDeferred);
        engine.Advance(20000, 1920, 1080, 0, _ => 120);
        Assert.Equal("跳转后", Assert.Single(engine.Active).Entry.Text);
    }

    [Fact]
    public void FixedOnlyBacklogContinuesPastHiddenBatchesWithoutRepeatedRedraw()
    {
        var engine = new DanmakuRenderEngine();
        engine.SetConfig(new DanmakuRenderConfig(HideScroll: true));
        engine.Load(Enumerable.Repeat(Entry(0, "隐藏", DanmakuMode.Scroll), 512)
            .Append(Entry(0, "最后一条", DanmakuMode.Top)).ToArray());
        engine.SetPaused(true);
        engine.OnSeek(0, rebuildPaused: true);
        for (var i = 0; i < 2; i++)
        {
            Assert.False(engine.Advance(0, 1280, 720, 0, _ => throw new InvalidOperationException()));
            Assert.True(engine.ActivationDeferred);
            Assert.Empty(engine.Active);
        }
        Assert.True(engine.Advance(0, 1280, 720, 0, _ => 100));
        Assert.Equal("最后一条", Assert.Single(engine.Active).Entry.Text);
        Assert.False(engine.ActivationDeferred);
        Assert.False(engine.Advance(0, 1280, 720, 0, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void LaneAllocatorsReserveTransactionallyAndExpire()
    {
        var scroll = new ScrollLaneAllocator(1);
        Assert.Equal(0, scroll.FindAvailableLane(0.0, 100f));
        Assert.Equal(0, scroll.FindAvailableLane(0.0, 100f));
        scroll.Occupy(0, 0.0, 200f);
        Assert.Equal(-1, scroll.FindAvailableLane(1.0, 100f));
        Assert.Equal(0, scroll.FindAvailableLane(2.0, 100f));
        scroll.Reset();
        Assert.Equal(0, scroll.FindAvailableLane(0.0, 100f));
        Assert.Equal(-1, new ScrollLaneAllocator(1).FindAvailableLane(0.0, 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => scroll.Occupy(1, 0.0, 10f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScrollLaneAllocator(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => scroll.Occupy(0, 0.0, -1f));

        var fixedLanes = new FixedLaneAllocator(1);
        Assert.Equal(0, fixedLanes.FindAvailableLane(0.0));
        Assert.Equal(0, fixedLanes.FindAvailableLane(0.0));
        fixedLanes.Occupy(0, 0.0, 5.0);
        Assert.Equal(-1, fixedLanes.FindAvailableLane(4.999));
        Assert.Equal(0, fixedLanes.FindAvailableLane(5.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixedLanes.Occupy(-1, 0.0, 1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedLaneAllocator(-1));
    }

    [Fact]
    public void ScrollEntriesActivateMoveFreezeAndResume()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "hello", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 100f;

        Assert.True(engine.Advance(0, 1000f, 500f, 0.016f, Measure));
        var active = Assert.Single(engine.Active);
        Assert.Equal(0, active.Lane);
        Assert.Equal(1000f, active.X, 3);
        Assert.Equal(24f, engine.LaneHeight, 3);
        Assert.Equal(20, engine.LaneCount);
        Assert.Null(engine.NextWakePositionMs);

        engine.SetPaused(true);
        Assert.True(engine.Advance(16, 1000f, 500f, 0.05f, Measure));
        Assert.Equal(1000f, active.X, 3);
        Assert.False(engine.Advance(32, 1000f, 500f, 0.05f, Measure));
        Assert.Equal(1000f, active.X, 3);

        engine.SetPaused(false);
        // 恢复首帧忽略跨暂停墙钟增量，只按视频位置对账，不产生跳变。
        Assert.True(engine.Advance(48, 1000f, 500f, 0.1f, Measure));
        Assert.Equal(1000f, active.X, 3);
        Assert.True(engine.Advance(64, 1000f, 500f, 0.016f, Measure));
        Assert.Equal(998f, active.X, 3);

        engine.SetRate(2f);
        Assert.True(engine.Advance(80, 1000f, 500f, 0.016f, Measure));
        Assert.Equal(994f, active.X, 3);

        // 以不超过 seek 阈值的步进推进到滚动寿命结束，验证自然回收（X < -Width）而非 seek 清空。
        for (var step = 1; step <= 60 && engine.Active.Count > 0; step++)
        {
            engine.Advance(80 + step * 100, 1000f, 500f, 0.1f, Measure);
        }
        Assert.Empty(engine.Active);
        Assert.Null(engine.NextWakePositionMs);
    }

    [Fact]
    public void PausedEngineSkipsActivationAndResumeDoesNotJump()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "paused", DanmakuMode.Scroll)]);
        var measured = 0;
        float Measure(DanmakuEntry _)
        {
            measured++;
            return 100f;
        }

        engine.SetPaused(true);
        Assert.True(engine.Advance(0, 1000f, 500f, 0.016f, Measure));
        Assert.Empty(engine.Active);
        Assert.Equal(0, measured);
        Assert.False(engine.Advance(1000, 1000f, 500f, 0.0f, Measure));
        Assert.Empty(engine.Active);
        Assert.Equal(0, measured);

        engine.SetPaused(false);
        Assert.True(engine.Advance(1000, 1000f, 500f, 0.5f, Measure));
        var active = Assert.Single(engine.Active);
        Assert.Equal(1, measured);
        Assert.Equal(875f, active.X, 3);
        Assert.True(engine.Advance(1016, 1000f, 500f, 0.016f, Measure));
        Assert.Equal(873f, active.X, 3);
    }

    [Fact]
    public void ConfigChangesApplyWhilePausedAndRebuildFrozenActive()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "one", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 100f;

        Assert.True(engine.Advance(0, 1000f, 600f, 0.016f, Measure));
        Assert.Equal(1000f, Assert.Single(engine.Active).X, 3);
        engine.SetPaused(true);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.0f, Measure));
        Assert.False(engine.Advance(0, 1000f, 600f, 0.0f, Measure));

        // 仅透明度变更：保留冻结活跃项，但暂停态仍必须触发一次重绘。
        engine.SetConfig(new DanmakuRenderConfig(Opacity: 0.5f));
        Assert.True(engine.Advance(0, 1000f, 600f, 0.0f, Measure));
        Assert.Equal(1000f, Assert.Single(engine.Active).X, 3);
        Assert.False(engine.Advance(0, 1000f, 600f, 0.0f, Measure));

        // 布局类配置在暂停态按当前位置和无墙钟增量重建活跃项，再次请求重绘。
        engine.SetConfig(new DanmakuRenderConfig(Opacity: 0.5f, FontSize: 32f));
        Assert.True(engine.Advance(0, 1000f, 600f, 0.5f, Measure));
        Assert.Equal(1000f, Assert.Single(engine.Active).X, 3);
        Assert.Equal(48f, engine.LaneHeight, 3);
        Assert.False(engine.Advance(0, 1000f, 600f, 0.0f, Measure));

        // 暂停态重新启用显示时也能立即重建已加载条目，而不是等恢复播放。
        var reenabled = new DanmakuRenderEngine();
        reenabled.Load([Entry(0.0, "top", DanmakuMode.Top)]);
        reenabled.SetConfig(new DanmakuRenderConfig(Enabled: false));
        reenabled.SetPaused(true);
        Assert.True(reenabled.Advance(0, 1000f, 600f, 0.0f, Measure));
        Assert.False(reenabled.Advance(0, 1000f, 600f, 0.0f, Measure));
        reenabled.SetConfig(new DanmakuRenderConfig(Enabled: true));
        Assert.True(reenabled.Advance(0, 1000f, 600f, 0.0f, Measure));
        Assert.Single(reenabled.Active);
        Assert.False(reenabled.Advance(0, 1000f, 600f, 0.0f, Measure));
    }

    [Theory]
    [InlineData(800, 450, 1f, 16f)]
    [InlineData(1280, 720, 1.5f, 24f)]
    [InlineData(1920, 1080, 1f, 30f)]
    [InlineData(3440, 1440, 1.25f, 40f)]
    [InlineData(3840, 2159, 1.5f, 60f)]
    [InlineData(7680, 4320, 1f, 48f)]
    [InlineData(720, 1280, 1f, 16f)]
    public void AutomaticSizeTracksViewportAndUsesSameMetricsForLanesAndStroke(int width, int height, float dpi, float expected)
    {
        var engine = new DanmakuRenderEngine();
        engine.SetViewportScale(width, height, dpi);
        engine.Advance(0, width, height, 0, _ => 100f);
        Assert.Equal(expected, engine.FontPx);
        Assert.Equal(expected / 8f, engine.StrokePx);
        Assert.Equal(expected * DanmakuRenderEngine.LineHeightFactor, engine.LaneHeight);
    }

    [Fact]
    public void ResizeRedrawsPausedTextAndRespectsManualOverrideAcrossViewports()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0, "窗口大小", DanmakuMode.Scroll)]);
        void Layout(int w, int h, float expected)
        {
            engine.SetViewportScale(w, h, 1.5f);
            engine.Advance(0, w, h, 0, _ => engine.FontPx * 4f);
            Assert.Equal(expected, engine.FontPx);
            Assert.Equal(expected * 4f, Assert.Single(engine.Active).Width);
        }
        Layout(1200, 675, 24f);
        engine.SetPaused(true);
        Layout(3840, 2160, 60f);
        Layout(1200, 675, 24f);
        engine.SetConfig(new DanmakuRenderConfig(FontSize: 22f));
        Layout(1200, 675, 33f);
        Layout(3840, 2160, 33f);
        engine.SetConfig(new DanmakuRenderConfig(FontSize: 0f));
        Layout(3840, 2160, 60f);
    }

    [Fact]
    public void FirstDpiScaleDoesNotBypassPausedFirstFrameGate()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "paused", DanmakuMode.Scroll)]);
        var measured = 0;
        float Measure(DanmakuEntry _)
        {
            measured++;
            return 100f;
        }

        engine.SetPaused(true);
        engine.SetFontScalePx(1.25f);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.0f, Measure));
        Assert.Empty(engine.Active);
        Assert.Equal(0, measured);
        var firstScaleLaneHeight = engine.LaneHeight;
        var firstScaleLaneCount = engine.LaneCount;

        // 视口已记录后的缩放变化仍可在暂停态立即重建并显示。
        engine.SetPaused(false);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.016f, Measure));
        Assert.Single(engine.Active);
        Assert.Equal(firstScaleLaneHeight, engine.LaneHeight, 3);
        Assert.Equal(firstScaleLaneCount, engine.LaneCount);
        engine.SetPaused(true);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.0f, Measure));
        var before = Assert.Single(engine.Active).Width;
        engine.SetFontScalePx(2.0f);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.0f, Measure));
        Assert.Single(engine.Active);
        Assert.Equal(before, engine.Active[0].Width, 3);
        Assert.True(engine.LaneHeight > firstScaleLaneHeight);
        Assert.False(engine.Advance(0, 1000f, 600f, 0.0f, Measure));
    }

    [Fact]
    public void ReloadResetsViewportSoOldDpiCannotBypassPausedFirstFrameGate()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "first", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 100f;
        Assert.True(engine.Advance(0, 1000f, 600f, 0.016f, Measure));
        Assert.Single(engine.Active);
        engine.SetPaused(true);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.0f, Measure));

        // 新媒体重新加载后旧视口/字体缩放记录必须失效；此时设置缩放不得绕过首帧门控。
        engine.SetPaused(true);
        engine.Load([Entry(0.0, "second", DanmakuMode.Scroll)]);
        var measured = 0;
        float MeasureSecond(DanmakuEntry _)
        {
            measured++;
            return 100f;
        }
        engine.SetFontScalePx(1.5f);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.0f, MeasureSecond));
        Assert.Empty(engine.Active);
        Assert.Equal(0, measured);

        // 恢复播放后的首个视频帧记录新视口并可正常激活。
        engine.SetPaused(false);
        Assert.True(engine.Advance(0, 1000f, 600f, 0.016f, MeasureSecond));
        Assert.Single(engine.Active);
    }

    [Fact]
    public void FixedOnlyEntriesDoNotRequestOverlayFramesAndWakeSkipsHidden()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "top", DanmakuMode.Top)]);
        float Measure(DanmakuEntry _) => 80f;

        Assert.True(engine.Advance(0, 1000f, 600f, 0.016f, Measure));
        Assert.Single(engine.Active);
        Assert.False(engine.HasActiveScroll);
        // 仅固定弹幕活跃时，视频帧推进不需要额外叠层帧；但到期点仍必须成为唤醒位置。
        Assert.Equal(5001, engine.NextWakePositionMs);
        Assert.False(engine.Advance(100, 1000f, 600f, 0.1f, Measure));
        Assert.True(engine.Advance(5001, 1000f, 600f, 0.1f, Measure));
        Assert.Empty(engine.Active);
        Assert.Null(engine.NextWakePositionMs);

        engine.SetConfig(new DanmakuRenderConfig(HideScroll: true, HideTop: true, HideBottom: true));
        engine.Load([
            Entry(0.05, "scroll", DanmakuMode.Scroll),
            Entry(0.06, "special", DanmakuMode.Special),
            Entry(0.07, "top", DanmakuMode.Top),
        ]);
        Assert.Null(engine.NextWakePositionMs);

        engine.SetConfig(new DanmakuRenderConfig(HideScroll: true));
        engine.Load([
            Entry(0.05, "scroll", DanmakuMode.Scroll),
            Entry(0.06, "special", DanmakuMode.Special),
            Entry(0.07, "top", DanmakuMode.Top),
        ]);
        Assert.Equal(70, engine.NextWakePositionMs);
    }

    [Fact]
    public void NextWakeHandlesTimeOffsetFixedExpiryAndAbsurdTimestamps()
    {
        var engine = new DanmakuRenderEngine();
        engine.SetConfig(new DanmakuRenderConfig(TimeOffsetSec: 2.0));
        engine.Load([Entry(0.0, "top", DanmakuMode.Top)]);
        float Measure(DanmakuEntry _) => 50f;

        Assert.Equal(2000, engine.NextWakePositionMs);
        Assert.True(engine.Advance(2000, 1000f, 600f, 0.016f, Measure));
        Assert.Single(engine.Active);
        Assert.Equal(7001, engine.NextWakePositionMs);

        var absurd = new DanmakuRenderEngine();
        absurd.Load([Entry(1e20, "far", DanmakuMode.Scroll)]);
        Assert.Null(absurd.NextWakePositionMs);
        absurd.Advance(0, 1000f, 600f, 0.016f, Measure);
        Assert.Empty(absurd.Active);
        Assert.False(absurd.Advance(16, 1000f, 600f, 0.016f, Measure));
    }

    [Fact]
    public void TimeOffsetDelaysActivationAndSeekReactivates()
    {
        var engine = new DanmakuRenderEngine();
        engine.SetConfig(new DanmakuRenderConfig(TimeOffsetSec: 2.0));
        engine.Load([Entry(0.0, "a", DanmakuMode.Scroll), Entry(10.0, "b", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 80f;

        Assert.Equal(2000, engine.NextWakePositionMs);
        Assert.True(engine.Advance(0, 1000f, 500f, 0.016f, Measure));
        Assert.Empty(engine.Active);
        Assert.True(engine.Advance(2000, 1000f, 500f, 0.016f, Measure));
        var first = Assert.Single(engine.Active);
        Assert.Equal("a", first.Entry.Text);

        // 大幅位置跳变按 seek 清空并重新激活当前应显示的弹幕。
        engine.Advance(0, 1000f, 500f, 0.016f, Measure);
        Assert.Empty(engine.Active);
        engine.Advance(1000, 1000f, 500f, 0.016f, Measure);
        Assert.Empty(engine.Active);

        engine.OnSeek(12000);
        Assert.True(engine.Advance(12000, 1000f, 500f, 0.016f, Measure));
        var current = Assert.Single(engine.Active);
        Assert.Equal("b", current.Entry.Text);

        // 时间偏移变化时按新偏移换算 cursor 基准。
        engine.SetConfig(new DanmakuRenderConfig(TimeOffsetSec: 0.0));
        Assert.True(engine.Advance(10000, 1000f, 500f, 0.016f, Measure));
        var shifted = Assert.Single(engine.Active);
        Assert.Equal("b", shifted.Entry.Text);
    }

    [Fact]
    public void FixedTopAndBottomEntriesOccupyLanesAndExpire()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([
            Entry(0.0, "top-a", DanmakuMode.Top),
            Entry(0.0, "top-b", DanmakuMode.Top),
            Entry(0.0, "bottom-a", DanmakuMode.Bottom),
            Entry(0.0, "scroll-a", DanmakuMode.Scroll),
        ]);
        float Measure(DanmakuEntry _) => 120f;

        engine.Advance(0, 1000f, 600f, 0.016f, Measure);
        Assert.Equal(4, engine.Active.Count);
        var topA = engine.Active.Single(item => item.Entry.Text == "top-a");
        var topB = engine.Active.Single(item => item.Entry.Text == "top-b");
        var bottom = engine.Active.Single(item => item.Entry.Text == "bottom-a");
        Assert.Equal(0, topA.Lane);
        Assert.Equal(1, topB.Lane);
        Assert.Equal(0, bottom.Lane);
        Assert.Equal(0f, engine.LaneY(DanmakuMode.Top, topA.Lane, 600f), 3);
        Assert.Equal(24f, engine.LaneY(DanmakuMode.Top, topB.Lane, 600f), 3);
        Assert.Equal(600f - 24f, engine.LaneY(DanmakuMode.Bottom, bottom.Lane, 600f), 3);
        Assert.Equal(440f, topA.X, 3);
        Assert.Equal(440f, bottom.X, 3);

        for (var step = 1; step <= 6 && engine.Active.Any(item => item.Entry.Mode != DanmakuMode.Scroll); step++)
        {
            engine.Advance(step * 900, 1000f, 600f, 0.1f, Measure);
        }
        Assert.DoesNotContain(engine.Active, item => item.Entry.Mode == DanmakuMode.Top);
        Assert.DoesNotContain(engine.Active, item => item.Entry.Mode == DanmakuMode.Bottom);
    }

    [Fact]
    public void SeekMidLifeRestoresScrollPositionAndUsesEntryTimeForLanes()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "mid", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 100f;

        engine.OnSeek(3000);
        Assert.True(engine.Advance(3000, 1000f, 500f, 0f, Measure));
        var active = Assert.Single(engine.Active);
        // 基准速度 = 1000 / 8 = 125 px/s；已播放 3 秒，应从 1000 - 3*125 = 625 开始。
        Assert.Equal(625f, active.X, 3);

        // 两条弹幕在 0s 与 0.8s 激活：轨道命中间隔按 entry.TimeSec 计算，允许共用同一条轨道。
        var lanes = new DanmakuRenderEngine();
        lanes.Load([Entry(0.0, "a", DanmakuMode.Scroll), Entry(0.8, "b", DanmakuMode.Scroll)]);
        lanes.Advance(800, 1000f, 500f, 0f, Measure);
        Assert.Equal(2, lanes.Active.Count);
        Assert.Equal(0, lanes.Active[0].Lane);
        Assert.Equal(0, lanes.Active[1].Lane);
        Assert.Equal(900f, lanes.Active[0].X, 3);
        Assert.Equal(1000f, lanes.Active[1].X, 3);
    }

    [Fact]
    public void DisabledConfigClearsActiveAndStopsActivation()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "one", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 100f;
        Assert.True(engine.Advance(0, 1000f, 500f, 0.016f, Measure));
        Assert.Single(engine.Active);

        engine.SetConfig(new DanmakuRenderConfig(Enabled: false));
        Assert.True(engine.Advance(16, 1000f, 500f, 0.016f, Measure));
        Assert.Empty(engine.Active);
        Assert.False(engine.Advance(32, 1000f, 500f, 0.016f, Measure));

        engine.SetConfig(new DanmakuRenderConfig(Enabled: true));
        Assert.True(engine.Advance(48, 1000f, 500f, 0.016f, Measure));
        Assert.Single(engine.Active);

        // 最后一帧自然回收也要报告 dirty，保证调用方清掉残留叠层。
        var last = new DanmakuRenderEngine();
        last.Load([Entry(0.0, "last", DanmakuMode.Scroll)]);
        last.Advance(0, 1000f, 500f, 0.016f, Measure);
        var removedDirty = false;
        for (var step = 1; step <= 120 && last.Active.Count > 0; step++)
        {
            removedDirty = last.Advance(step * 100, 1000f, 500f, 0.1f, Measure);
        }
        Assert.Empty(last.Active);
        Assert.True(removedDirty);
    }

    [Fact]
    public void HiddenModesAndMaxOnScreenSkipEntries()
    {
        var engine = new DanmakuRenderEngine();
        engine.SetConfig(new DanmakuRenderConfig(HideScroll: true, HideTop: true, MaxOnScreen: 2));
        engine.Load([
            Entry(0.0, "scroll", DanmakuMode.Scroll),
            Entry(0.0, "top", DanmakuMode.Top),
            Entry(0.0, "bottom-1", DanmakuMode.Bottom),
            Entry(0.0, "bottom-2", DanmakuMode.Bottom),
            Entry(0.0, "bottom-3", DanmakuMode.Bottom),
            Entry(0.0, "reverse", DanmakuMode.Reverse),
            Entry(0.0, "special", DanmakuMode.Special),
        ]);
        float Measure(DanmakuEntry _) => 60f;

        engine.Advance(0, 1000f, 600f, 0.016f, Measure);
        Assert.Equal(2, engine.Active.Count);
        Assert.All(engine.Active, item => Assert.Equal(DanmakuMode.Bottom, item.Entry.Mode));
        Assert.Equal(["bottom-1", "bottom-2"], engine.Active.Select(item => item.Entry.Text).ToArray());
    }

    [Fact]
    public void ViewportAndConfigChangesRebuildLanesAndActiveItems()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "one", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 100f;

        engine.Advance(0, 1000f, 600f, 0.016f, Measure);
        Assert.Single(engine.Active);
        Assert.Equal(24f, engine.LaneHeight, 3);
        Assert.Equal(25, engine.LaneCount);

        engine.SetConfig(new DanmakuRenderConfig(FontSize: 32f, DisplayArea: 0.5f));
        Assert.True(engine.Advance(16, 1000f, 600f, 0.016f, Measure));
        Assert.Single(engine.Active);
        Assert.Equal(48f, engine.LaneHeight, 3);
        Assert.Equal(6, engine.LaneCount);

        engine.SetFontScalePx(2f);
        engine.Advance(32, 1000f, 600f, 0.016f, Measure);
        Assert.Single(engine.Active);
        Assert.Equal(96f, engine.LaneHeight, 3);
        Assert.Equal(3, engine.LaneCount);

        // 尺寸变化重置轨道并重新激活；无效测量不会产生活跃项。
        engine.Advance(48, 800f, 300f, 0.016f, Measure);
        Assert.Single(engine.Active);
        Assert.Equal(1, engine.LaneCount);
        // 48ms 对应的当前位置已包含本帧间隔，不能在重建视口时重复推进。
        Assert.Equal(800f - 0.048f * 100f, engine.Active[0].X, 3);

        engine.Load([Entry(0.0, "bad", DanmakuMode.Scroll)]);
        engine.Advance(0, 800f, 300f, 0.016f, _ => float.NaN);
        Assert.Empty(engine.Active);
    }

    [Fact]
    public void InvalidViewportDoesNothingAndClearStopsEntries()
    {
        var engine = new DanmakuRenderEngine();
        engine.Load([Entry(0.0, "one", DanmakuMode.Scroll)]);
        float Measure(DanmakuEntry _) => 50f;
        Assert.False(engine.Advance(0, 0, 600f, 0.016f, Measure));
        engine.Advance(0, 1000f, 600f, 0.016f, Measure);
        Assert.Single(engine.Active);
        engine.Clear();
        Assert.Empty(engine.Active);
        Assert.Null(engine.NextWakePositionMs);
        Assert.True(engine.Advance(16, 1000f, 600f, 0.016f, Measure));
        Assert.False(engine.Advance(32, 1000f, 600f, 0.016f, Measure));
    }

    private static DanmakuEntry Entry(double timeSec, string text, DanmakuMode mode) =>
        new(timeSec, mode, 0xFFFFFF, text, DanmakuSource.Dandanplay);
}
