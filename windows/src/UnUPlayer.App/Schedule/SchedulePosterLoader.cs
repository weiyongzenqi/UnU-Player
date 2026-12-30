namespace UnUPlayer.App.Schedule;

internal readonly record struct SchedulePosterTarget(long SubjectId, string? Url);

/// <summary>一轮查询独立的海报队列。磁盘命中直接回传，缺图限量补取，滚动时优先已实现的卡片。</summary>
internal sealed class SchedulePosterLoader
{
    internal const int MaxDownloads = 4;
    private readonly object _gate = new();
    private readonly HashSet<long> _visible = [];
    private readonly Dictionary<long, LinkedListNode<SchedulePosterTarget>> _waiting = [];
    private readonly LinkedList<SchedulePosterTarget> _pending = new();

    internal void SetVisible(long id, bool visible)
    {
        lock (_gate)
        {
            if (visible) _visible.Add(id);
            else _visible.Remove(id);
            if (!_waiting.TryGetValue(id, out var node)) return;
            _pending.Remove(node);
            if (visible) _pending.AddFirst(node);
            else _pending.AddLast(node);
        }
    }

    internal async Task RunAsync(IReadOnlyList<SchedulePosterTarget> targets,
        Func<long, string?> lookup,
        Func<SchedulePosterTarget, CancellationToken, Task<string?>>? download,
        Action<SchedulePosterTarget, string> publish,
        CancellationToken ct)
    {
        using var ready = new SemaphoreSlim(0);
        var workers = download is null ? 0 : Math.Min(targets.Count, MaxDownloads);
        var scan = Task.Run(() =>
        {
            try
            {
                var seen = new HashSet<long>();
                foreach (var target in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!seen.Add(target.SubjectId)) continue;
                    var path = lookup(target.SubjectId);
                    ct.ThrowIfCancellationRequested();
                    if (!string.IsNullOrEmpty(path))
                    {
                        publish(target, path);
                        continue;
                    }
                    if (download is null || string.IsNullOrWhiteSpace(target.Url)) continue;
                    lock (_gate)
                    {
                        var node = _visible.Contains(target.SubjectId)
                            ? _pending.AddFirst(target) : _pending.AddLast(target);
                        _waiting.Add(target.SubjectId, node);
                    }
                    ready.Release();
                }
            }
            finally
            {
                // 所有缺图均已排队，每个工作任务再消费一次信号后退出。
                if (workers > 0) ready.Release(workers);
            }
        });
        var tasks = new Task[workers + 1];
        tasks[0] = scan;
        // 首批磁盘未命中时信号可能已就绪，不能让下载的同步准备阶段占用 UI 线程。
        for (var i = 1; i <= workers; i++) tasks[i] = Task.Run(ConsumeAsync);
        await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task ConsumeAsync()
        {
            while (true)
            {
                await ready.WaitAsync(ct).ConfigureAwait(false);
                SchedulePosterTarget target;
                lock (_gate)
                {
                    if (_pending.First is not { } node) return;
                    target = node.Value;
                    _pending.RemoveFirst();
                    _waiting.Remove(target.SubjectId);
                }
                ct.ThrowIfCancellationRequested();
                var path = await download!(target, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(path)) publish(target, path);
            }
        }
    }
}
