namespace UnUPlayer.App.Library;

/// <summary>长评的分页累积：按评论 id 去重保序、维护总条数与下一页偏移，并限制已加载条数上限。</summary>
public sealed class BangumiReviewAccumulator
{
    public const int PageSize = BangumiCommentClient.DefaultReviewPageSize;
    public const int MaxLoadedReviews = 100;

    private readonly List<BangumiReview> _reviews = [];
    private readonly HashSet<long> _ids = [];

    public IReadOnlyList<BangumiReview> Reviews => _reviews;
    public int Total { get; private set; }
    public int NextOffset { get; private set; }
    public bool HasMore { get; private set; }

    public void Reset()
    {
        _reviews.Clear();
        _ids.Clear();
        Total = 0;
        NextOffset = 0;
        HasMore = false;
    }

    public void Apply(BangumiReviewPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Total >= 0) Total = page.Total;
        foreach (var review in page.Reviews)
        {
            if (_reviews.Count >= MaxLoadedReviews) break;
            if (review.Id <= 0 || !_ids.Add(review.Id)) continue;
            _reviews.Add(review);
        }
        var advanced = page.NextOffset > page.Offset || page.NextOffset > NextOffset;
        NextOffset = Math.Max(page.NextOffset, NextOffset);
        if (page.NextOffset < page.Offset) NextOffset = Math.Max(page.Offset, NextOffset);
        HasMore = page.HasMore &&
            _reviews.Count < MaxLoadedReviews &&
            advanced &&
            NextOffset > page.Offset;
        if (_reviews.Count >= MaxLoadedReviews || Total <= NextOffset) HasMore = false;
    }
}
