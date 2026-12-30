using UnUPlayer.App.Library;
using Xunit;
using static UnUPlayer.App.Library.BangumiRichTextNode;

namespace UnUPlayer.App.Tests;

public sealed class BangumiRichTextLayoutTests
{
    [Fact]
    public void SplitsTopLevelImagesAroundTextAndSkipsEmptyTextParts()
    {
        var nodes = new List<BangumiRichTextNode>
        {
            new Text("前"),
            new ImagePlaceholder("https://lain.bgm.tv/a.png"),
            new Text("中"),
            new ImagePlaceholder("https://lain.bgm.tv/b.png"),
        };
        var segments = BangumiRichTextLayout.SplitSegments(nodes);
        Assert.Equal(4, segments.Count);
        Assert.Equal("前", Assert.IsType<BangumiRichTextSegment.TextPart>(segments[0]).Nodes
            .OfType<Text>().Single().Value);
        Assert.Equal("https://lain.bgm.tv/a.png",
            Assert.IsType<BangumiRichTextSegment.ImagePart>(segments[1]).Url);
        Assert.Equal("https://lain.bgm.tv/b.png",
            Assert.IsType<BangumiRichTextSegment.ImagePart>(segments[3]).Url);

        var leadingAndTrailing = BangumiRichTextLayout.SplitSegments(
        [
            new ImagePlaceholder("https://lain.bgm.tv/a.png"),
            new Text("中"),
            new ImagePlaceholder("https://lain.bgm.tv/b.png"),
        ]);
        Assert.Equal(3, leadingAndTrailing.Count);
        Assert.IsType<BangumiRichTextSegment.ImagePart>(leadingAndTrailing[0]);
        Assert.IsType<BangumiRichTextSegment.TextPart>(leadingAndTrailing[1]);
        Assert.IsType<BangumiRichTextSegment.ImagePart>(leadingAndTrailing[2]);

        var consecutive = BangumiRichTextLayout.SplitSegments(
        [
            new ImagePlaceholder("https://lain.bgm.tv/a.png"),
            new ImagePlaceholder("https://lain.bgm.tv/b.png"),
        ]);
        Assert.Equal(2, consecutive.Count);
        Assert.All(consecutive, segment => Assert.IsType<BangumiRichTextSegment.ImagePart>(segment));
    }

    [Fact]
    public void KeepsNestedAndInvalidImagesInsideTextPart()
    {
        var nodes = new List<BangumiRichTextNode>
        {
            new Text("a"),
            new Styled(BangumiTextStyle.Bold, [new ImagePlaceholder("https://lain.bgm.tv/nested.png")]),
            new Link("https://bgm.tv/", [new ImagePlaceholder("https://lain.bgm.tv/link.png")]),
            new ImagePlaceholder(null),
        };
        var segments = BangumiRichTextLayout.SplitSegments(nodes);
        var text = Assert.IsType<BangumiRichTextSegment.TextPart>(Assert.Single(segments));
        Assert.Equal(4, text.Nodes.Count);
    }

    [Fact]
    public void NoImagesProducesSingleTextPartAndEmptyProducesNone()
    {
        var segments = BangumiRichTextLayout.SplitSegments([new Text("hello")]);
        Assert.Single(segments);
        Assert.IsType<BangumiRichTextSegment.TextPart>(segments[0]);
        Assert.Empty(BangumiRichTextLayout.SplitSegments([]));
    }

    [Fact]
    public void ParsesSafeColorsAndSizes()
    {
        Assert.Equal(new BangumiRichTextColor(255, 255, 0, 0), BangumiRichTextLayout.ParseColor("red"));
        Assert.Equal(new BangumiRichTextColor(255, 17, 34, 51), BangumiRichTextLayout.ParseColor("#112233"));
        Assert.Equal(new BangumiRichTextColor(128, 17, 34, 51), BangumiRichTextLayout.ParseColor("#80112233"));
        Assert.Null(BangumiRichTextLayout.ParseColor("#12345"));
        Assert.Null(BangumiRichTextLayout.ParseColor("#zzzzzz"));
        Assert.Null(BangumiRichTextLayout.ParseColor("notacolor"));

        Assert.Equal(16, BangumiRichTextLayout.ParseSize("16"));
        Assert.Equal(8, BangumiRichTextLayout.ParseSize("+8"));
        Assert.Null(BangumiRichTextLayout.ParseSize("7"));
        Assert.Null(BangumiRichTextLayout.ParseSize("49"));
        Assert.Null(BangumiRichTextLayout.ParseSize("abc"));
    }

    [Fact]
    public void TruncatesNodesByPlainBudgetAndKeepsEmojiAndImagesAsSingleChar()
    {
        var nodes = new List<BangumiRichTextNode>
        {
            new Text("ab"),
            new Emoji("bgm1"),
            new ImagePlaceholder("https://lain.bgm.tv/a.png"),
            new Text("cd"),
        };
        Assert.Equal(6, BangumiRichTextLayout.CountChars(nodes));
        var exact = BangumiRichTextLayout.TruncateNodes(nodes, 6);
        Assert.Equal(6, BangumiRichTextLayout.CountChars(exact));
        Assert.DoesNotContain(exact.OfType<Text>(), text => text.Value.EndsWith("…"));

        var truncated = BangumiRichTextLayout.TruncateNodes(nodes, 4);
        Assert.Equal(5, BangumiRichTextLayout.CountChars(truncated));
        Assert.Equal("…", Assert.IsType<Text>(truncated[^1]).Value);

        var mid = BangumiRichTextLayout.TruncateNodes([new Text("abcdef")], 3);
        Assert.Equal("abc…", Assert.IsType<Text>(mid.Single()).Value);

        var styled = BangumiRichTextLayout.TruncateNodes(
            [new Styled(BangumiTextStyle.Bold, [new Text("abcdef")])], 3);
        var styledNode = Assert.IsType<Styled>(styled.Single());
        Assert.Equal("abc…", Assert.IsType<Text>(styledNode.Children.Single()).Value);

        var zero = BangumiRichTextLayout.TruncateNodes(nodes, 0);
        Assert.Equal("…", Assert.IsType<Text>(zero.Single()).Value);

        var shortNodes = BangumiRichTextLayout.TruncateNodes([new Text("hello")], 10);
        Assert.Equal("hello", Assert.IsType<Text>(shortNodes.Single()).Value);
    }

    [Fact]
    public void TruncationDoesNotSplitSurrogatePairs()
    {
        var truncated = BangumiRichTextLayout.TruncateNodes([new Text("a\U0001F600b")], 2);
        var value = Assert.IsType<Text>(truncated.Single()).Value;
        Assert.Equal("a…", value);
        Assert.DoesNotContain("\ud83d", value);
        Assert.DoesNotContain("\ude00", value);
    }

    [Fact]
    public void SpoilerCountsAsMarkerAndDoesNotHideFollowingVisibleText()
    {
        var parsed = BangumiBbCodeParser.Parse(
            "[spoiler]" + new string('x', 5000) + "[/spoiler]hello");
        Assert.Equal(6, BangumiRichTextLayout.CountChars(parsed.Nodes));
        var kept = BangumiRichTextLayout.TruncateNodes(parsed.Nodes, 4000);
        Assert.Contains(kept, node => node is Text { Value: "hello" });
        Assert.Equal(6, BangumiRichTextLayout.CountChars(kept));

        var truncated = BangumiRichTextLayout.TruncateNodes(
        [
            new Styled(BangumiTextStyle.Spoiler, [new Text("secret")]),
            new Text("abcdef"),
        ], 3);
        Assert.Equal(4, BangumiRichTextLayout.CountChars(truncated));
        Assert.Equal("ab…", Assert.IsType<Text>(truncated[^1]).Value);

        var afterSpoiler = BangumiRichTextLayout.TruncateNodes(
        [
            new Styled(BangumiTextStyle.Spoiler, [new Text("secret")]),
            new Text("abcdef"),
        ], 1);
        Assert.Equal(2, afterSpoiler.Count);
        Assert.Equal(BangumiTextStyle.Spoiler,
            Assert.IsType<Styled>(afterSpoiler[0]).Style);
        Assert.Equal("…", Assert.IsType<Text>(afterSpoiler[1]).Value);
        Assert.Equal(2, BangumiRichTextLayout.CountChars(afterSpoiler));

        Assert.Equal(1, BangumiRichTextLayout.CountRenderedNodes(
            [new Styled(BangumiTextStyle.Spoiler, [new Text("secret"), new Emoji("bgm1")])]));
        Assert.Equal(3, BangumiRichTextLayout.CountRenderedNodes(
            [new Text("a"), new Styled(BangumiTextStyle.Bold, [new Emoji("bgm1")])]));
    }
}
