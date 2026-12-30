using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiBbCodeParserTests
{
    [Fact]
    public void ParsesNestedStylesLinksSpoilerAndEmojis()
    {
        var parsed = BangumiBbCodeParser.Parse(
            "[b]粗体[i]斜体[/i][/b] [url=https://bgm.tv/subject/1]链接[/url] [mask]剧透[/mask] (bgm38) (musume_04)");
        var bold = Assert.IsType<BangumiRichTextNode.Styled>(parsed.Nodes[0]);
        Assert.Equal(BangumiTextStyle.Bold, bold.Style);
        var italic = Assert.IsType<BangumiRichTextNode.Styled>(bold.Children[1]);
        Assert.Equal(BangumiTextStyle.Italic, italic.Style);
        Assert.True(parsed.HasSpoiler);
        Assert.Contains(parsed.Nodes, node => node is BangumiRichTextNode.Link);
        Assert.Equal(2, parsed.Nodes.Count(node => node is BangumiRichTextNode.Emoji));
    }

    [Fact]
    public void UnknownAndMalformedClosingTagsFallBackToText()
    {
        var parsed = BangumiBbCodeParser.Parse("[foo]内容[/foo][/b][b]未闭合");
        var text = parsed.PlainText();
        Assert.Contains("[foo]内容[/foo]", text);
        Assert.Contains("[/b]", text);
        Assert.Contains("[b]未闭合", text);
    }

    [Fact]
    public void DangerousProtocolsAreRejectedAndImagesBecomePlaceholders()
    {
        var parsed = BangumiBbCodeParser.Parse(
            "[url=javascript:alert(1)]危险[/url][img]https://example.com/a.png[/img][img]file:///tmp/a.png[/img]");
        Assert.DoesNotContain(parsed.Nodes, node => node is BangumiRichTextNode.Link);
        var images = parsed.Nodes.OfType<BangumiRichTextNode.ImagePlaceholder>().ToList();
        Assert.Equal(2, images.Count);
        Assert.Equal("https://example.com/a.png", images[0].Url);
        Assert.Null(images[1].Url);
    }

    [Fact]
    public void OversizedInputIsBounded()
    {
        var parsed = BangumiBbCodeParser.Parse(new string('x', 40000));
        Assert.True(parsed.PlainText().Length <= 20003);
    }

    [Fact]
    public void ParsesPhotoTagWithDefaultAndCustomBaseAndRejectsDangerousPaths()
    {
        var defaultBase = BangumiBbCodeParser.Parse("[photo=162794]89/20/905741_IhKxi.jpg[/photo]");
        var first = Assert.IsType<BangumiRichTextNode.ImagePlaceholder>(defaultBase.Nodes.Single());
        Assert.Equal("https://lain.bgm.tv/pic/photo/l/89/20/905741_IhKxi.jpg", first.Url);

        var customBase = BangumiBbCodeParser.Parse(
            "[photo]89/20/905741_IhKxi.jpg[/photo]",
            "https://lain.bangumi.lol/");
        var second = Assert.IsType<BangumiRichTextNode.ImagePlaceholder>(customBase.Nodes.Single());
        Assert.Equal("https://lain.bangumi.lol/pic/photo/l/89/20/905741_IhKxi.jpg", second.Url);

        var dangerous = BangumiBbCodeParser.Parse(
            "[photo]../../etc/passwd[/photo][photo]/abs/path.jpg[/photo][photo]https://evil.com/x.jpg[/photo][photo]a//b.jpg[/photo]");
        var images = dangerous.Nodes.OfType<BangumiRichTextNode.ImagePlaceholder>().ToList();
        Assert.Equal(4, images.Count);
        Assert.All(images, image => Assert.Null(image.Url));
    }

    [Fact]
    public void UnclosedPhotoTagFallsBackToText()
    {
        var parsed = BangumiBbCodeParser.Parse("[photo=1]89/20/x.jpg 没有闭合");
        Assert.DoesNotContain(parsed.Nodes, node => node is BangumiRichTextNode.ImagePlaceholder);
        Assert.Contains("[photo=1]", parsed.PlainText());
    }

    [Fact]
    public void ParsesTextEmojisAndStyledColorAndSize()
    {
        var parsed = BangumiBbCodeParser.Parse("哈哈哈 (=w=) (= =') (T_T) (bgm1) (blake_03)");
        Assert.Equal(
            ["=w=", "= ='", "T_T", "bgm1", "blake_03"],
            parsed.Nodes.OfType<BangumiRichTextNode.Emoji>().Select(node => node.Code));

        var styled = BangumiBbCodeParser.Parse("[color=#ff0000]红[/color][size=16]大[/size]");
        var color = Assert.IsType<BangumiRichTextNode.Styled>(styled.Nodes[0]);
        Assert.Equal(BangumiTextStyle.Color, color.Style);
        Assert.Equal("#ff0000", color.Value);
        var size = Assert.IsType<BangumiRichTextNode.Styled>(styled.Nodes[1]);
        Assert.Equal(BangumiTextStyle.Size, size.Style);
        Assert.Equal("16", size.Value);
    }

    [Fact]
    public void RejectsUnsafeColorsAndSizesAndMismatchedTagContainingBracket()
    {
        var parsed = BangumiBbCodeParser.Parse("[color=red;x]x[/color][size=99]y[/size][foo[spoiler]z");
        Assert.DoesNotContain(parsed.Nodes, node => node is BangumiRichTextNode.Styled styled &&
            (styled.Style == BangumiTextStyle.Color || styled.Style == BangumiTextStyle.Size));
        Assert.Contains("[color=red;x]", parsed.PlainText());
        Assert.Contains("[size=99]", parsed.PlainText());
    }

    [Fact]
    public void NodeBudgetIsSharedAcrossNestedFrames()
    {
        var source = string.Concat(Enumerable.Repeat("[b](bgm1)[/b]", 1500));
        var parsed = BangumiBbCodeParser.Parse(source);
        Assert.InRange(CountNodes(parsed.Nodes), 1, 1024);
        var deep = BangumiBbCodeParser.Parse("[b][i][u][s][quote](bgm1)[/quote][/s][/u][/i][/b]");
        Assert.InRange(CountNodes(deep.Nodes), 1, 1024);
    }

    [Fact]
    public void NodeBudgetPreservesAcceptedContentAndAvoidsDoubleCharging()
    {
        var unclosed = BangumiBbCodeParser.Parse(
            "[b]" + string.Concat(Enumerable.Repeat("(bgm1)", 1023)));
        Assert.Equal(1024, CountNodes(unclosed.Nodes));
        Assert.Equal(1023, unclosed.Nodes.OfType<BangumiRichTextNode.Emoji>().Count());
        Assert.Contains(unclosed.Nodes, node => node is BangumiRichTextNode.Text { Value: "[b]" });

        var unclosedFull = BangumiBbCodeParser.Parse(
            "[b]" + string.Concat(Enumerable.Repeat("(bgm1)", 1024)));
        Assert.Equal(1024, CountNodes(unclosedFull.Nodes));
        Assert.Equal(1024, unclosedFull.Nodes.OfType<BangumiRichTextNode.Emoji>().Count());

        var closedFull = BangumiBbCodeParser.Parse(
            "[b]" + string.Concat(Enumerable.Repeat("(bgm1)", 1024)) + "[/b]");
        Assert.Equal(1024, CountNodes(closedFull.Nodes));
        Assert.Equal(1024, closedFull.Nodes.OfType<BangumiRichTextNode.Emoji>().Count());
        Assert.DoesNotContain(closedFull.Nodes, node => node is BangumiRichTextNode.Styled);

        var closedExact = BangumiBbCodeParser.Parse(
            "[b]" + string.Concat(Enumerable.Repeat("(bgm1)", 1023)) + "[/b]");
        Assert.Equal(1024, CountNodes(closedExact.Nodes));
        var wrapper = Assert.IsType<BangumiRichTextNode.Styled>(closedExact.Nodes.Single());
        Assert.Equal(1023, wrapper.Children.OfType<BangumiRichTextNode.Emoji>().Count());

        Assert.Equal("[b]abc", BangumiBbCodeParser.Parse("[b]abc").PlainText());
    }

    [Fact]
    public void AttributedAndMalformedSpoilersStayHidden()
    {
        var attributed = BangumiBbCodeParser.Parse(
            "[spoiler=x]秘密[/spoiler]公开 [mask=y]机密[/mask]");
        Assert.True(attributed.HasSpoiler);
        Assert.Equal(2, attributed.Nodes.Count(node =>
            node is BangumiRichTextNode.Styled { Style: BangumiTextStyle.Spoiler }));
        var visibleText = string.Concat(attributed.Nodes
            .OfType<BangumiRichTextNode.Text>()
            .Select(node => node.Value));
        Assert.DoesNotContain("秘密", visibleText);
        Assert.DoesNotContain("机密", visibleText);
        Assert.Contains("公开", visibleText);

        var unclosed = BangumiBbCodeParser.Parse("前[spoiler]秘密");
        Assert.True(unclosed.HasSpoiler);
        Assert.DoesNotContain("秘密", unclosed.PlainText());
        Assert.Contains("[剧透内容]", unclosed.PlainText());

        var malformed = BangumiBbCodeParser.Parse("前[spoiler?]秘密后");
        Assert.True(malformed.HasSpoiler);
        Assert.DoesNotContain("秘密", malformed.PlainText());
        Assert.Contains("[剧透内容]", malformed.PlainText());

        var missingClose = BangumiBbCodeParser.Parse("前[spoiler 秘密后");
        Assert.True(missingClose.HasSpoiler);
        Assert.DoesNotContain("秘密", missingClose.PlainText());
        Assert.Contains("[剧透内容]", missingClose.PlainText());
    }

    [Fact]
    public void SanitizesControlCharactersAndSurrogatesAndCutsSurrogateBoundary()
    {
        var parsed = BangumiBbCodeParser.Parse("a\u0000b\r\nc\td\ud800e\udc00f \U0001F600");
        var text = parsed.PlainText();
        Assert.Equal("ab\nc def \U0001F600", text);
        Assert.Equal(-1, text.IndexOf('\u0000'));
        Assert.Equal(-1, text.IndexOf('\ud800'));
        Assert.Equal(-1, text.IndexOf('\udc00'));
        Assert.DoesNotContain(text, ch => char.IsControl(ch) && ch != '\n');

        var boundary = new string('x', BangumiBbCodeParser.MaxInputLength - 1) + "\U0001F600tail";
        var boundaryText = BangumiBbCodeParser.Parse(boundary).PlainText();
        Assert.DoesNotContain("\ud800", boundaryText);
        Assert.DoesNotContain("\udc00", boundaryText);
        Assert.EndsWith("...", boundaryText);
        Assert.True(boundaryText.Length <= BangumiBbCodeParser.MaxInputLength + 3);
    }

    [Fact]
    public void PathologicalDelimitersStayBounded()
    {
        var brackets = BangumiBbCodeParser.Parse(new string('[', 20000));
        Assert.True(brackets.PlainText().Length <= 20003);
        Assert.InRange(CountNodes(brackets.Nodes), 0, 1024);

        var parens = BangumiBbCodeParser.Parse(new string('(', 20000));
        Assert.True(parens.PlainText().Length <= 20003);
        Assert.InRange(CountNodes(parens.Nodes), 0, 1024);

        var parensBeforeTag = BangumiBbCodeParser.Parse(new string('(', 19997) + "[x]");
        Assert.True(parensBeforeTag.PlainText().Length <= 20003);
        Assert.InRange(CountNodes(parensBeforeTag.Nodes), 0, 1024);

        var mixed = BangumiBbCodeParser.Parse(string.Concat(Enumerable.Repeat("[x](", 5000)));
        Assert.True(mixed.PlainText().Length <= 20003);
        Assert.InRange(CountNodes(mixed.Nodes), 0, 1024);

        var unclosedImages = BangumiBbCodeParser.Parse(string.Concat(Enumerable.Repeat("[img]", 4000)));
        Assert.True(unclosedImages.PlainText().Length <= 20003);
        Assert.InRange(CountNodes(unclosedImages.Nodes), 0, 1024);
    }

    [Fact]
    public void RejectsShortHexColorsConsistentWithLayoutAndEmptyUserInfoUrls()
    {
        var parsed = BangumiBbCodeParser.Parse(
            "[color=#abc]x[/color][color=#abcd]y[/color][color=#112233]z[/color]");
        var styled = Assert.Single(parsed.Nodes.OfType<BangumiRichTextNode.Styled>());
        Assert.Equal("#112233", styled.Value);
        Assert.Contains("[color=#abc]", parsed.PlainText());
        Assert.Contains("[color=#abcd]", parsed.PlainText());
        Assert.Null(BangumiBbCodeParser.SafeRemoteUrl("https://@lain.bgm.tv/a.png"));
        Assert.Null(BangumiBbCodeParser.SafeRemoteUrl("https://@evil.test/a.png"));
    }

    private static int CountNodes(IReadOnlyList<BangumiRichTextNode> nodes)
    {
        var count = 0;
        foreach (var node in nodes)
        {
            count++;
            if (node is BangumiRichTextNode.Styled styled) count += CountNodes(styled.Children);
            else if (node is BangumiRichTextNode.Link link) count += CountNodes(link.Children);
        }
        return count;
    }
}
