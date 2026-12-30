using System.Text.RegularExpressions;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiCommentFormatTests
{
    [Fact]
    public void FormatsMetaLineWithRatingCollectTypeAndTimestamp()
    {
        var comment = Comment(123, rating: 8, collectType: 2, updatedAtSeconds: 1710000000);
        var meta = BangumiCommentFormat.MetaLine(comment);
        var parts = meta.Split(" · ", StringSplitOptions.None);
        Assert.Equal(3, parts.Length);
        Assert.Equal("★ 8/10", parts[0]);
        Assert.Equal("看过", parts[1]);
        Assert.Matches(new Regex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$"), parts[2]);
        Assert.Equal("想看", BangumiCommentFormat.CollectTypeLabel(1));
        Assert.Equal("在看", BangumiCommentFormat.CollectTypeLabel(3));
        Assert.Equal("搁置", BangumiCommentFormat.CollectTypeLabel(4));
        Assert.Equal("抛弃", BangumiCommentFormat.CollectTypeLabel(5));
        Assert.Null(BangumiCommentFormat.CollectTypeLabel(0));
        Assert.Null(BangumiCommentFormat.CollectTypeLabel(null));

        Assert.Equal(string.Empty, BangumiCommentFormat.MetaLine(Comment(1, rating: null, collectType: null, updatedAtSeconds: 0)));
        Assert.Equal("★ 10/10", BangumiCommentFormat.MetaLine(Comment(1, rating: 10, collectType: null, updatedAtSeconds: 0)));
        Assert.Equal("★ 10/10", BangumiCommentFormat.MetaLine(Comment(1, rating: 10, collectType: 6, updatedAtSeconds: -1)));
        Assert.Equal(string.Empty, BangumiCommentFormat.TimestampLabel(long.MaxValue));
        Assert.Throws<ArgumentNullException>(() => BangumiCommentFormat.MetaLine(null!));
    }

    [Fact]
    public void AccumulatesPagesDeduplicatesAndCapsLoadedComments()
    {
        var accumulator = new BangumiCommentAccumulator();
        Assert.Empty(accumulator.Comments);
        Assert.False(accumulator.HasMore);
        Assert.Equal(0, accumulator.NextOffset);

        accumulator.Apply(Page([1, 2, 2, 0, -1], total: 105, offset: 0, limit: 20));
        Assert.Equal([1, 2], accumulator.Comments.Select(comment => comment.Id));
        Assert.Equal(105, accumulator.Total);
        Assert.Equal(20, accumulator.NextOffset);
        Assert.True(accumulator.HasMore);

        accumulator.Apply(Page([2, 3, 4], total: 105, offset: 20, limit: 20));
        Assert.Equal([1, 2, 3, 4], accumulator.Comments.Select(comment => comment.Id));
        Assert.Equal(40, accumulator.NextOffset);
        Assert.True(accumulator.HasMore);

        accumulator.Reset();
        Assert.Empty(accumulator.Comments);
        Assert.False(accumulator.HasMore);
        Assert.Equal(0, accumulator.NextOffset);
        Assert.Equal(0, accumulator.Total);

        accumulator.Apply(Page(Enumerable.Range(1, 20).ToArray(), total: 105, offset: 0, limit: 20));
        var pageOffset = 20;
        while (accumulator.HasMore)
        {
            accumulator.Apply(Page(Enumerable.Range(pageOffset + 1, 20).ToArray(), total: 105, offset: pageOffset, limit: 20));
            pageOffset += 20;
        }
        Assert.Equal(BangumiCommentAccumulator.MaxLoadedComments, accumulator.Comments.Count);
        Assert.Equal(BangumiCommentAccumulator.MaxLoadedComments, accumulator.NextOffset);
        Assert.False(accumulator.HasMore);
        Assert.Equal(BangumiCommentAccumulator.MaxLoadedComments, pageOffset);

        accumulator.Reset();
        accumulator.Apply(Page([1], total: 1, offset: 0, limit: 20));
        Assert.False(accumulator.HasMore);
        Assert.Equal(1, accumulator.NextOffset);
        Assert.Equal(1, accumulator.Total);

        accumulator.Reset();
        accumulator.Apply(Page([1], total: 50, offset: 0, limit: 0));
        Assert.False(accumulator.HasMore);

        var extreme = new BangumiSubjectCommentPage(
            [Comment(1, null, null, 0)],
            int.MaxValue,
            int.MaxValue - 5,
            20);
        Assert.False(extreme.HasMore);
        Assert.Equal(int.MaxValue, extreme.NextOffset);
    }

    private static BangumiSubjectCommentPage Page(
        int[] ids,
        int total,
        int offset,
        int limit)
    {
        var comments = ids.Select(id => Comment(id, null, null, 0)).ToList();
        var page = new BangumiSubjectCommentPage(comments, total, offset, limit);
        return page;
    }

    private static BangumiSubjectComment Comment(
        long id,
        int? rating,
        int? collectType,
        long updatedAtSeconds) =>
        new(
            id,
            new BangumiCommentAuthor(1, "user", "nick", null),
            rating,
            collectType,
            updatedAtSeconds,
            "内容");
}
