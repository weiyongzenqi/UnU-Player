namespace UnUPlayer.App.Schedule;

/// <summary>一轮时间表查询只保留一个等待执行的界面回调，每次最多提交一批路径，给滚动与输入留出机会。</summary>
internal sealed class SchedulePosterBatch(Func<Action, bool> enqueue, Func<bool> isCurrent, Action<long, string> apply)
{
    internal const int BatchSize = 32;
    private readonly Queue<(long Id, string Path)> _paths = new();
    private bool _queued;
    private bool _stopped;

    // 磁盘枚举、网络工作者可同时提交。上游已按条目去重，队列只保存本轮列表的路径。
    internal void Publish(SchedulePosterTarget target, string path)
    {
        lock (_paths)
        {
            if (_stopped) return;
            _paths.Enqueue((target.SubjectId, path));
            if (_queued) return;
            _queued = true;
        }
        if (!enqueue(Drain)) Stop();
    }

    private void Drain()
    {
        if (!isCurrent())
        {
            Stop();
            return;
        }
        for (var i = 0; i < BatchSize; i++)
        {
            (long Id, string Path) next;
            lock (_paths)
            {
                if (!_paths.TryDequeue(out next))
                {
                    _queued = false;
                    return;
                }
            }
            apply(next.Id, next.Path);
        }
        lock (_paths)
        {
            if (_paths.Count == 0)
            {
                _queued = false;
                return;
            }
        }
        if (!enqueue(Drain)) Stop();
    }

    private void Stop()
    {
        lock (_paths)
        {
            _stopped = true;
            _paths.Clear();
        }
    }
}
