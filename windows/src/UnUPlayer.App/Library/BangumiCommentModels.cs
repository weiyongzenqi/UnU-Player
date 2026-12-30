namespace UnUPlayer.App.Library;

public sealed record BangumiCommentAuthor(
    long Id,
    string Username,
    string Nickname,
    string? Signature,
    string? AvatarUrl = null)
{
    public string DisplayName => !string.IsNullOrWhiteSpace(Nickname)
        ? Nickname
        : (!string.IsNullOrWhiteSpace(Username) ? Username : "Bangumi 用户");
}

public sealed record BangumiSubjectComment(
    long Id,
    BangumiCommentAuthor Author,
    int? Rating,
    int? CollectType,
    long UpdatedAtSeconds,
    string Content,
    BangumiRichText? RichContent = null);

public sealed record BangumiSubjectCommentPage(
    IReadOnlyList<BangumiSubjectComment> Comments,
    int Total,
    int Offset,
    int Limit)
{
    public bool HasMore => Comments.Count > 0 && (long)Offset + Limit < Total;
    public int NextOffset => (int)Math.Min((long)Offset + Limit, Total);
}

public sealed class BangumiCommentApiException : Exception
{
    public int? StatusCode { get; }

    public BangumiCommentApiException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
