namespace UnUPlayer.App.Library;

/// <summary>讨论版分页累积：按主题 id 去重保序、维护总条数与下一页偏移，并限制已加载条数上限。</summary>
public sealed class BangumiTopicAccumulator
{
    public const int PageSize = BangumiCommentClient.DefaultTopicPageSize;
    public const int MaxLoadedTopics = 100;

    private readonly List<BangumiTopic> _topics = [];
    private readonly HashSet<long> _ids = [];

    public IReadOnlyList<BangumiTopic> Topics => _topics;
    public int Total { get; private set; }
    public int NextOffset { get; private set; }
    public bool HasMore { get; private set; }

    public void Reset()
    {
        _topics.Clear();
        _ids.Clear();
        Total = 0;
        NextOffset = 0;
        HasMore = false;
    }

    public void Apply(BangumiTopicPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Total >= 0) Total = page.Total;
        foreach (var topic in page.Topics)
        {
            if (_topics.Count >= MaxLoadedTopics) break;
            if (topic.Id <= 0 || !_ids.Add(topic.Id)) continue;
            _topics.Add(topic);
        }
        var advanced = page.NextOffset > page.Offset || page.NextOffset > NextOffset;
        NextOffset = Math.Max(page.NextOffset, NextOffset);
        if (page.NextOffset < page.Offset) NextOffset = Math.Max(page.Offset, NextOffset);
        HasMore = page.HasMore &&
            _topics.Count < MaxLoadedTopics &&
            advanced &&
            NextOffset > page.Offset;
        if (_topics.Count >= MaxLoadedTopics || Total <= NextOffset) HasMore = false;
    }
}
