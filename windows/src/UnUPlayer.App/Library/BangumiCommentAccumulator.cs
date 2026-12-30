namespace UnUPlayer.App.Library;

/// <summary>吐槽箱分页累积：按评论 id 去重保序、维护总条数与下一页偏移，并限制已加载条数上限。</summary>
public sealed class BangumiCommentAccumulator
{
    public const int PageSize = BangumiCommentClient.DefaultPageSize;
    public const int MaxLoadedComments = 100;

    private readonly List<BangumiSubjectComment> _comments = [];
    private readonly HashSet<long> _ids = [];

    public IReadOnlyList<BangumiSubjectComment> Comments => _comments;
    public int Total { get; private set; }
    public int NextOffset { get; private set; }
    public bool HasMore { get; private set; }

    public void Reset()
    {
        _comments.Clear();
        _ids.Clear();
        Total = 0;
        NextOffset = 0;
        HasMore = false;
    }

    public void Apply(BangumiSubjectCommentPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Total >= 0) Total = page.Total;
        foreach (var comment in page.Comments)
        {
            if (_comments.Count >= MaxLoadedComments) break;
            if (comment.Id <= 0 || !_ids.Add(comment.Id)) continue;
            _comments.Add(comment);
        }
        var advanced = page.NextOffset > page.Offset || page.NextOffset > NextOffset;
        NextOffset = Math.Max(page.NextOffset, NextOffset);
        if (page.NextOffset < page.Offset) NextOffset = Math.Max(page.Offset, NextOffset);
        HasMore = page.HasMore &&
            _comments.Count < MaxLoadedComments &&
            advanced &&
            NextOffset > page.Offset;
        if (_comments.Count >= MaxLoadedComments || Total <= NextOffset) HasMore = false;
    }
}
