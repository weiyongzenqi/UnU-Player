namespace UnUPlayer.App.Library;

/// <summary>Bangumi 吐槽箱摘要格式化：评分、收藏标签与本地更新时间。</summary>
public static class BangumiCommentFormat
{
    public static string? CollectTypeLabel(int? type) => type switch
    {
        1 => "想看",
        2 => "看过",
        3 => "在看",
        4 => "搁置",
        5 => "抛弃",
        _ => null,
    };

    public static string TimestampLabel(long updatedAtSeconds)
    {
        if (updatedAtSeconds <= 0) return string.Empty;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(updatedAtSeconds)
                .ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm");
        }
        catch (ArgumentOutOfRangeException)
        {
            return string.Empty;
        }
    }

    public static string MetaLine(BangumiSubjectComment comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        var parts = new List<string>(3);
        if (comment.Rating is int rating && rating is >= 1 and <= 10)
        {
            parts.Add($"★ {rating}/10");
        }
        var collectLabel = CollectTypeLabel(comment.CollectType);
        if (collectLabel is not null) parts.Add(collectLabel);
        var timestamp = TimestampLabel(comment.UpdatedAtSeconds);
        if (timestamp.Length > 0) parts.Add(timestamp);
        return string.Join(" · ", parts);
    }
}
