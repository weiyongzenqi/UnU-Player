using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiCommentTextTests
{
    [Fact]
    public void NormalizesEmptyAndWhitespaceToEmpty()
    {
        Assert.Equal(string.Empty, BangumiCommentText.Normalize(null));
        Assert.Equal(string.Empty, BangumiCommentText.Normalize(""));
        Assert.Equal(string.Empty, BangumiCommentText.Normalize(" \r\n\t "));
        Assert.Equal(string.Empty, BangumiCommentText.Normalize("[b][/b][i][/i]"));
        Assert.Equal("[图片]", BangumiCommentText.Normalize("[img]https://lain.bgm.tv/a.png[/img]"));
    }

    [Fact]
    public void StripsSupportedFormattingTagsAndKeepsText()
    {
        Assert.Equal(
            "粗体 斜体 下划线 删除 引用 颜色 字号 链接",
            BangumiCommentText.Normalize(
                "[b]粗体[/b] [i]斜体[/i] [u]下划线[/u] [s]删除[/s] [quote]引用[/quote] [color=#ff0000]颜色[/color] [size=18]字号[/size] [url=https://example.com]链接[/url]"));
        Assert.Equal("https://example.com", BangumiCommentText.Normalize("[url]https://example.com[/url]"));
        Assert.Equal("粗体[/i]", BangumiCommentText.Normalize("[b]粗体[/i]"));
        Assert.Equal("[unknown]文本[/unknown]", BangumiCommentText.Normalize("[unknown]文本[/unknown]"));
        Assert.Equal("[未闭合", BangumiCommentText.Normalize("[未闭合"));
    }

    [Fact]
    public void ReplacesImagesAndSuppressesSpoilerContent()
    {
        Assert.Equal(
            "前[图片]中[图片]后",
            BangumiCommentText.Normalize(
                "前[img]https://lain.bgm.tv/a.png[/img]中[photo=123]p/a.jpg[/photo]后"));
        Assert.Equal("[img]无闭合", BangumiCommentText.Normalize("[img]无闭合"));
        Assert.Equal(
            "前[剧透内容]后",
            BangumiCommentText.Normalize("前[mask]秘密[b]嵌套[/b][/mask]后"));
        Assert.Equal(
            "前[剧透内容]后",
            BangumiCommentText.Normalize("前[spoiler]秘密[/spoiler]后"));
        Assert.Equal("[剧透内容]", BangumiCommentText.Normalize("[spoiler]未闭合的秘密"));
        Assert.Equal(
            "外[剧透内容]尾",
            BangumiCommentText.Normalize("外[spoiler]甲[spoiler]乙[/spoiler]丙[/spoiler]尾"));
    }

    [Fact]
    public void NormalizesLineBreaksControlsAndSurrogates()
    {
        Assert.Equal(
            "第一行\n第二行\n\n第三行",
            BangumiCommentText.Normalize("  第一行\r\n第二行\n\n\n\n第三行  "));
        Assert.Equal("a b", BangumiCommentText.Normalize("a\tb"));
        Assert.Equal("abc", BangumiCommentText.Normalize("a\u0001b\u0007c"));
        Assert.Equal("😀abc", BangumiCommentText.Normalize("\uD83D\uDE00\uD83Dabc\uDC00"));
        Assert.Equal("甲\n\n乙", BangumiCommentText.Normalize("甲\r\n\r\n\r\n\r\n乙"));
    }

    [Fact]
    public void HandlesDeepNestingMalformedAndOversizedTagsWithoutLeakingSpoilers()
    {
        var deep = string.Concat(Enumerable.Repeat("[b]", 16)) + "[spoiler]秘密[/spoiler]";
        Assert.Equal("[剧透内容]", BangumiCommentText.Normalize(deep));
        var nested = string.Concat(Enumerable.Repeat("[b]", 15)) +
            "[spoiler]外[spoiler]内[/spoiler]尾[/spoiler]";
        Assert.Equal("[剧透内容]", BangumiCommentText.Normalize(nested));
        Assert.Equal("[剧透内容]", BangumiCommentText.Normalize("[spoiler extra]秘密[/spoiler]后续"));
        Assert.Equal("[剧透内容]", BangumiCommentText.Normalize("[spoiler!]秘密[/spoiler]后续"));
        Assert.Equal(
            "[剧透内容]",
            BangumiCommentText.Normalize("[spoiler=" + new string('a', 3000) + "]秘密[/spoiler]"));
        var longUrl = "[url=https://example.com/" + new string('a', 200) + "]链接[/url]";
        Assert.Equal("链接", BangumiCommentText.Normalize(longUrl));
        Assert.Equal("前[剧透内容]后", BangumiCommentText.Normalize("前[mask]秘密[/mask]后"));
        Assert.Equal("[[剧透内容]", BangumiCommentText.Normalize("[[spoiler]秘密[/spoiler]"));
        Assert.Equal("[foo[剧透内容]", BangumiCommentText.Normalize("[foo[spoiler]秘密[/spoiler]"));
        Assert.Equal("[url=[剧透内容]", BangumiCommentText.Normalize("[url=[spoiler]秘密[/spoiler]"));
        Assert.Equal("[color=red[剧透内容]", BangumiCommentText.Normalize("[color=red[spoiler]秘密[/spoiler]"));
    }

    [Fact]
    public void TruncatesAtMaxOutputCharsOnSurrogateBoundary()
    {
        Assert.Equal(new string('a', 4000), BangumiCommentText.Normalize(new string('a', 5000)));
        var emojiAtBoundary = new string('a', 3999) + "😀";
        Assert.Equal(new string('a', 3999), BangumiCommentText.Normalize(emojiAtBoundary));
        var exactEmoji = new string('a', 3998) + "😀";
        Assert.Equal(4000, BangumiCommentText.Normalize(exactEmoji).Length);
        Assert.Equal(exactEmoji, BangumiCommentText.Normalize(exactEmoji));
        Assert.Equal(
            new string('a', 3998),
            BangumiCommentText.Normalize(new string('a', 3998) + "[spoiler]x[/spoiler]"));
        Assert.EndsWith(
            "[剧透内容]",
            BangumiCommentText.Normalize(new string('a', 3994) + "[spoiler]x[/spoiler]"));
        Assert.EndsWith(
            "[图片]",
            BangumiCommentText.Normalize(new string('a', 3996) + "[img]x[/img]"));
    }
}
