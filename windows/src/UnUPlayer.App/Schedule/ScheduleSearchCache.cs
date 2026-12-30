namespace UnUPlayer.App.Schedule;

/// <summary>保留短期成功的搜索元数据。每次显示时重新匹配本地库和观看状态。</summary>
internal sealed class ScheduleSearchCache
{
    internal const int Capacity = 8;
    internal const long LifetimeMs = 90_000;
    private sealed record Snapshot(long At, IReadOnlyList<ScheduleEntry> Entries);
    private readonly Dictionary<string, Snapshot> _entries = new(StringComparer.Ordinal);
    private long _gateway;

    internal IReadOnlyList<ScheduleEntry>? Find(string query, long gateway, long now)
    {
        if (gateway != _gateway || !_entries.TryGetValue(query, out var entry)) return null;
        if (now >= entry.At && now - entry.At < LifetimeMs) return entry.Entries;
        _entries.Remove(query);
        return null;
    }

    internal void Remember(string query, long gateway, long now, IReadOnlyList<ScheduleEntry> entries)
    {
        if (gateway != _gateway)
        {
            _entries.Clear();
            _gateway = gateway;
        }
        if (entries.Count == 0) return;
        if (_entries.Count >= Capacity && !_entries.ContainsKey(query))
            _entries.Remove(_entries.MinBy(pair => pair.Value.At).Key);
        _entries[query] = new Snapshot(now, entries.Take(ScheduleSearchMapper.MaxResults)
            .Select(item => item with { Status = ScheduleStatus.None, LibraryMatch = null }).ToArray());
    }
}
