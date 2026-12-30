using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiRichTextBudgetTests
{
    [Fact]
    public void ContentEmojiCapDoesNotLeakAndPageEmojiCapAggregates()
    {
        var page = new BangumiRichTextPageBudget();
        var first = new BangumiRichTextContentBudget(page);
        for (var index = 0; index < BangumiRichTextContentBudget.MaxEmojiWidgets; index++)
        {
            Assert.True(first.TryConsumeEmojiWidget());
        }
        Assert.False(first.TryConsumeEmojiWidget());
        Assert.Equal(BangumiRichTextContentBudget.MaxEmojiWidgets, page.EmojiWidgetsUsed);

        var total = BangumiRichTextContentBudget.MaxEmojiWidgets;
        while (true)
        {
            var content = new BangumiRichTextContentBudget(page);
            var consumed = 0;
            while (content.TryConsumeEmojiWidget()) consumed++;
            if (consumed == 0) break;
            Assert.InRange(consumed, 1, BangumiRichTextContentBudget.MaxEmojiWidgets);
            total += consumed;
        }
        Assert.Equal(BangumiRichTextPageBudget.MaxEmojiWidgets, total);
        Assert.Equal(BangumiRichTextPageBudget.MaxEmojiWidgets, page.EmojiWidgetsUsed);
    }

    [Fact]
    public void ContentImageAndLineBreakCapsDoNotLeakAndPageCapsAggregate()
    {
        var imagePage = new BangumiRichTextPageBudget();
        var imageContent = new BangumiRichTextContentBudget(imagePage);
        for (var index = 0; index < BangumiRichTextContentBudget.MaxContentImages; index++)
        {
            Assert.True(imageContent.TryConsumeContentImage());
        }
        Assert.False(imageContent.TryConsumeContentImage());
        Assert.Equal(BangumiRichTextContentBudget.MaxContentImages, imagePage.ContentImagesUsed);
        var imageTotal = BangumiRichTextContentBudget.MaxContentImages;
        while (true)
        {
            var content = new BangumiRichTextContentBudget(imagePage);
            var consumed = 0;
            while (content.TryConsumeContentImage()) consumed++;
            if (consumed == 0) break;
            imageTotal += consumed;
        }
        Assert.Equal(BangumiRichTextPageBudget.MaxContentImages, imageTotal);

        var breakPage = new BangumiRichTextPageBudget();
        var breakContent = new BangumiRichTextContentBudget(breakPage);
        for (var index = 0; index < BangumiRichTextContentBudget.MaxLineBreaks; index++)
        {
            Assert.True(breakContent.TryConsumeLineBreak());
        }
        Assert.False(breakContent.TryConsumeLineBreak());
        Assert.Equal(BangumiRichTextContentBudget.MaxLineBreaks, breakPage.LineBreaksUsed);
        var breakTotal = BangumiRichTextContentBudget.MaxLineBreaks;
        while (true)
        {
            var content = new BangumiRichTextContentBudget(breakPage);
            var consumed = 0;
            while (content.TryConsumeLineBreak()) consumed++;
            if (consumed == 0) break;
            breakTotal += consumed;
        }
        Assert.Equal(BangumiRichTextPageBudget.MaxLineBreaks, breakTotal);
        Assert.Equal(BangumiRichTextPageBudget.MaxLineBreaks, breakPage.LineBreaksUsed);
    }

    [Fact]
    public void PageRichNodeReservationIsBoundedAndPartialReservationsStayExact()
    {
        var page = new BangumiRichTextPageBudget();
        for (var index = 0; index < 4; index++)
        {
            Assert.True(page.TryReserveRichNodes(1024));
        }
        Assert.Equal(BangumiRichTextPageBudget.MaxRichNodes, page.RichNodesUsed);
        Assert.False(page.TryReserveRichNodes(1));
        Assert.Equal(BangumiRichTextPageBudget.MaxRichNodes, page.RichNodesUsed);

        var partial = new BangumiRichTextPageBudget();
        Assert.True(partial.TryReserveRichNodes(4000));
        Assert.False(partial.TryReserveRichNodes(97));
        Assert.True(partial.TryReserveRichNodes(96));
        Assert.Equal(BangumiRichTextPageBudget.MaxRichNodes, partial.RichNodesUsed);
        Assert.True(partial.TryReserveRichNodes(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => partial.TryReserveRichNodes(-1));
    }
}
