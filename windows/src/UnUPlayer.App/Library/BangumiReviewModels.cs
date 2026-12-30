namespace UnUPlayer.App.Library;

public sealed record BangumiReview(
    long Id,
    long BlogId,
    string Title,
    BangumiCommentAuthor Author,
    string Summary,
    int ReplyCount,
    long CreatedAtSeconds);

public sealed record BangumiReviewPage(
    IReadOnlyList<BangumiReview> Reviews,
    int Total,
    int Offset,
    int Limit)
{
    public bool HasMore => Reviews.Count > 0 && (long)Offset + Limit < Total;
    public int NextOffset => (int)Math.Min((long)Offset + Limit, Total);
}

public sealed record BangumiReviewDetail(
    long ReviewId,
    string Title,
    BangumiTopicReply MainPost,
    IReadOnlyList<BangumiTopicReply> Replies);
