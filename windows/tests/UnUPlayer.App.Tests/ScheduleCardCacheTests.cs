using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ScheduleCardCacheTests
{
    [Fact]
    public void PosterFramesEvictLeastRecentAndStayUnderPixelBudget()
    {
        var frames = new SchedulePosterFrames<object>();
        var first = new object();
        frames.Remember("A", first, 1024, 1024);
        frames.Remember("B", new object(), 1024, 1024);
        Assert.Same(first, frames.Find("a"));
        frames.Remember("C", new object(), 1024, 1024);
        Assert.Equal(2, frames.Count);
        Assert.Null(frames.Find("B"));
        Assert.Same(first, frames.Find("A"));
        frames.Remember("A", new object(), int.MaxValue, int.MaxValue);
        Assert.Null(frames.Find("A"));
        Assert.NotNull(frames.Find("C"));
        frames.Clear();
        Assert.Equal(0, frames.Count);
        Assert.Null(frames.Find("C"));
    }

    [Fact]
    public void TinyAndReplacementPostersAlsoHaveAFixedLimit()
    {
        var frames = new SchedulePosterFrames<object>();
        for (var i = 0; i <= SchedulePosterFrames<object>.Limit; i++)
            frames.Remember($"p{i}", new object(), 2, 3);
        Assert.Null(frames.Find("p0"));
        var replacement = new object();
        frames.Remember("p1", replacement, 20, 30);
        Assert.Same(replacement, frames.Find("p1"));
        Assert.Equal(SchedulePosterFrames<object>.Limit, frames.Count);
    }

    [Fact]
    public void SearchCacheIsScopedToGatewayAndNeverReplaysWatchStatus()
    {
        var cache = new ScheduleSearchCache();
        var entry = new ScheduleEntry(12, "样本", null, 1, null, null, null, null, null, null, null, ScheduleStatus.Watching);
        cache.Remember("空", 8, 100, []);
        Assert.Null(cache.Find("空", 8, 101));
        cache.Remember("样本", 8, 100, [entry]);
        Assert.Null(cache.Find("样本", 9, 101));
        var cached = Assert.Single(cache.Find("样本", 8, 101)!);
        Assert.Equal(ScheduleStatus.None, cached.Status);
        Assert.Equal(ScheduleStatus.Watching, entry.Status);
        Assert.Null(cache.Find("样本", 8, 100 + ScheduleSearchCache.LifetimeMs));

        for (var i = 0; i <= ScheduleSearchCache.Capacity; i++)
            cache.Remember($"q{i}", 8, 200 + i, [entry]);
        Assert.Null(cache.Find("q0", 8, 300));
        Assert.NotNull(cache.Find("q1", 8, 300));
        cache.Remember("切换", 9, 301, [entry]);
        Assert.Null(cache.Find("q1", 8, 302));
    }
}
