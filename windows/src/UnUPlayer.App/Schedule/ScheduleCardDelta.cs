namespace UnUPlayer.App.Schedule;

/// <summary>放送时刻跨日或用户改变标记时，只增删变动的卡片。大范围换页、重排及海报变更重新绑定。</summary>
internal sealed record ScheduleCardDelta(IReadOnlyList<int> Removals, IReadOnlyList<int> Insertions)
{
    private const int MaxEdits = 24;

    internal static ScheduleCardDelta? Plan(IReadOnlyList<ScheduleEntry> before, IReadOnlyList<ScheduleEntry> after)
    {
        if (before.Count == 0 || after.Count == 0 || Math.Abs(before.Count - after.Count) > MaxEdits) return null;
        var positions = new Dictionary<long, int>(before.Count);
        for (var i = 0; i < before.Count; i++)
            if (!positions.TryAdd(before[i].SubjectId, i)) return null;
        var incoming = new HashSet<long>();
        var additions = new List<int>();
        var prior = -1;
        for (var i = 0; i < after.Count; i++)
        {
            var item = after[i];
            if (!incoming.Add(item.SubjectId)) return null;
            if (!positions.TryGetValue(item.SubjectId, out var position))
            {
                additions.Add(i);
                if (additions.Count > MaxEdits) return null;
                continue;
            }
            if (position <= prior || before[position].PosterUrl != item.PosterUrl) return null;
            prior = position;
        }
        if (prior < 0) return null;
        var removed = new List<int>();
        for (var i = before.Count - 1; i >= 0; i--)
            if (!incoming.Contains(before[i].SubjectId)) removed.Add(i);
        return removed.Count + additions.Count <= MaxEdits ? new(removed, additions) : null;
    }
}
