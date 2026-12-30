using System.Collections.Concurrent;
using UnUPlayer.App.Schedule;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SchedulePosterLoaderTests
{
    [Fact]
    public async Task CachedImagesBypassBusyDownloadsAndVisibleTilesGoNext()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var loader = new SchedulePosterLoader();
        var started = new ConcurrentQueue<long>();
        var published = new ConcurrentQueue<long>();
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOthers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var targets = Enumerable.Range(1, 12).Select(id => new SchedulePosterTarget(id, "poster")).ToList();
        targets.Add(targets[0]);
        var count = 0;
        async Task<string?> Download(SchedulePosterTarget target, CancellationToken ct)
        {
            started.Enqueue(target.SubjectId);
            var index = Interlocked.Increment(ref count);
            if (index == SchedulePosterLoader.MaxDownloads) full.TrySetResult();
            if (index > SchedulePosterLoader.MaxDownloads) next.TrySetResult(target.SubjectId);
            await (index == 1 ? releaseOne : releaseOthers).Task.WaitAsync(ct);
            return "download";
        }
        var run = loader.RunAsync(targets, id => id == 12 ? "cached" : null, Download, (item, path) =>
        {
            published.Enqueue(item.SubjectId);
            if (path == "cached") cached.TrySetResult();
        }, token);
        await Task.WhenAll(full.Task, cached.Task).WaitAsync(token);
        Assert.Equal(4, started.Count);
        Assert.Equal(12, Assert.Single(published));
        loader.SetVisible(11, true);
        releaseOne.TrySetResult();
        Assert.Equal(11, await next.Task.WaitAsync(token));
        releaseOthers.TrySetResult();
        await run.WaitAsync(token);
        Assert.Equal(11, started.Count);
        Assert.Equal(12, published.Count);
        Assert.Equal(12, published.Distinct().Count());
    }

    [Fact]
    public async Task CacheOnlySkipsMissingAndCanceledDownloadsCannotPublish()
    {
        SchedulePosterTarget[] targets = [new(1, "remote"), new(2, null)];
        var offline = new List<long>();
        await new SchedulePosterLoader().RunAsync(targets, id => id == 2 ? "cache" : null,
            null, (target, _) => offline.Add(target.SubjectId), default);
        Assert.Equal(2, Assert.Single(offline));
        using var cts = new CancellationTokenSource();
        var published = 0;
        var load = new SchedulePosterLoader().RunAsync(targets, _ => null, (_, _) =>
        {
            cts.Cancel();
            return Task.FromResult<string?>("late");
        }, (_, _) => Interlocked.Increment(ref published), cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
        Assert.Equal(0, published);
    }
}
