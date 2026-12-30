namespace UnUPlayer.App.Library;

public sealed record BangumiTopic(
    long Id,
    string Title,
    BangumiCommentAuthor Author,
    int ReplyCount,
    long CreatedAtSeconds,
    long UpdatedAtSeconds);

public sealed record BangumiTopicPage(
    IReadOnlyList<BangumiTopic> Topics,
    int Total,
    int Offset,
    int Limit)
{
    public bool HasMore => Topics.Count > 0 && (long)Offset + Limit < Total;
    public int NextOffset => (int)Math.Min((long)Offset + Limit, Total);
}

public sealed record BangumiTopicReply(
    long Id,
    BangumiCommentAuthor Author,
    long CreatedAtSeconds,
    string Content,
    long RelatedCommentId,
    string? ReplyToAuthorName,
    BangumiRichText? RichContent = null);

public sealed record BangumiTopicDetail(
    long TopicId,
    BangumiTopicReply MainReply,
    IReadOnlyList<BangumiTopicReply> Replies);
