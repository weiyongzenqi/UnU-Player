namespace UnUPlayer.App.Library;

/// <summary>Bangumi 单集评论的一条回复（只读文本与回复对象展示名，含可选富文本节点）。</summary>
public sealed record BangumiEpisodeCommentReply(
    long Id,
    BangumiCommentAuthor Author,
    long CreatedAtSeconds,
    string Content,
    long RelatedCommentId,
    string? ReplyToAuthorName,
    BangumiRichText? RichContent = null);

/// <summary>Bangumi 单集评论主楼及回复列表；ReactionCount 为 reactions 中用户数总和。</summary>
public sealed record BangumiEpisodeCommentThread(
    long Id,
    BangumiCommentAuthor Author,
    long CreatedAtSeconds,
    string Content,
    IReadOnlyList<BangumiEpisodeCommentReply> Replies,
    int ReactionCount,
    BangumiRichText? RichContent = null);
