namespace UnUPlayer.App.Schedule;

/// <summary>仅界面线程访问。复用最近看过的海报，按像素估计内存，不随条目数量增长。</summary>
internal sealed class SchedulePosterFrames<T> where T : class
{
    internal const int Limit = 24;
    internal const int LibraryLimit = 64;
    internal const int PixelBudget = 10 * 1024 * 1024 / 4;
    private readonly int _limit;

    internal SchedulePosterFrames(int limit = Limit) => _limit = Math.Clamp(limit, 1, LibraryLimit);
    private sealed record Frame(string Path, T Image, int Pixels, long Version, string ResolvedPath);
    private readonly Dictionary<string, LinkedListNode<Frame>> _frames = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Frame> _order = new();
    private int _pixels;

    internal int Count => _frames.Count;

    // 只用于后台复核前的回显。未核验的路径不能提升缓存优先级，也不能令其他版本提前失效。
    internal T? Peek(string path) => _frames.TryGetValue(path, out var node) ? node.Value.Image : null;

    internal void Forget(string path, T expected)
    {
        if (_frames.TryGetValue(path, out var node) && ReferenceEquals(node.Value.Image, expected)) Remove(node);
    }

    // WebDAV 索引可能保存 .jpg 候选，而下载后得到 .png 或 .webp。索引键负责同步回显，
    // 后台确认的真实路径与版本共同决定可否跳过解码。两个名字只占一个缓存槽。
    internal T? Find(string path, long version = 0, string? resolvedPath = null)
    {
        if (!_frames.TryGetValue(path, out var node)) return null;
        if (node.Value.Version != version ||
            !string.Equals(node.Value.ResolvedPath, resolvedPath ?? path, StringComparison.OrdinalIgnoreCase))
        {
            Remove(node);
            return null;
        }
        _order.Remove(node);
        _order.AddFirst(node);
        return node.Value.Image;
    }

    internal void Remember(string path, T image, int width, int height, long version = 0,
        string? resolvedPath = null, IReadOnlySet<string>? preferred = null)
    {
        if (_frames.TryGetValue(path, out var previous)) Remove(previous);
        if (width <= 0 || height <= 0 || (long)width * height > PixelBudget) return;
        var pixels = width * height;
        // 远距离回顶时优先保留首屏。至多让出三分之一预算，其余仍按访问顺序淘汰。
        var reserved = 0;
        var candidate = _order.Last;
        while (candidate is not null && (_pixels + pixels > PixelBudget || Count >= _limit))
        {
            var older = candidate;
            candidate = older.Previous;
            if (preferred?.Contains(older.Value.Path) == true &&
                reserved + older.Value.Pixels <= PixelBudget / 3 && candidate is not null)
            {
                reserved += older.Value.Pixels;
                continue;
            }
            Remove(older);
        }
        // 新图特别大时，上面的优先项也必须让位，硬上限始终生效。
        while (_order.Last is { } last && (_pixels + pixels > PixelBudget || Count >= _limit))
            Remove(last);
        _frames.Add(path, _order.AddFirst(new Frame(path, image, pixels, version, resolvedPath ?? path)));
        _pixels += pixels;
    }

    private void Remove(LinkedListNode<Frame> node)
    {
        _frames.Remove(node.Value.Path);
        _order.Remove(node);
        _pixels -= node.Value.Pixels;
    }

    internal void Clear()
    {
        _frames.Clear();
        _order.Clear();
        _pixels = 0;
    }
}
