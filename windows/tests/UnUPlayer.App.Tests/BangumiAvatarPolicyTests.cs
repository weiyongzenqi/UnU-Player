using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiAvatarPolicyTests
{
    [Fact]
    public void SelectsFirstAllowedCandidateWithSmallPriority()
    {
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/s/1.jpg",
            BangumiAvatarPolicy.SelectAvatarUrl(
                "https://lain.bgm.tv/pic/user/s/1.jpg",
                "https://lain.bgm.tv/pic/user/m/1.jpg",
                "https://lain.bgm.tv/pic/user/l/1.jpg"));
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/m/1.jpg?r=1",
            BangumiAvatarPolicy.SelectAvatarUrl(
                "http://lain.bgm.tv/pic/user/s/1.jpg",
                " https://lain.bgm.tv/pic/user/m/1.jpg?r=1 ",
                "https://lain.bgm.tv/pic/user/l/1.jpg"));
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/l/1.jpg",
            BangumiAvatarPolicy.SelectAvatarUrl(null, " ", "https://lain.bgm.tv/pic/user/l/1.jpg"));
        Assert.Null(BangumiAvatarPolicy.SelectAvatarUrl(null, "not a url", "https://evil.example.test/a.jpg"));
    }

    [Theory]
    [InlineData("https://lain.bgm.tv/pic/user/s/1.jpg", true)]
    [InlineData(" https://LAIN.BGM.TV/pic/user/s/1.jpg?r=1 ", true)]
    [InlineData("http://lain.bgm.tv/pic/user/s/1.jpg", false)]
    [InlineData("https://user:pass@lain.bgm.tv/pic/user/s/1.jpg", false)]
    [InlineData("https://@lain.bgm.tv/pic/user/s/1.jpg", false)]
    [InlineData("https://lain.bgm.tv/pic/user/s/1.jpg#fragment", false)]
    [InlineData("https://lain.bgm.tv.evil.test/a.jpg", false)]
    [InlineData("https://lain.bgm.tv:8443/a.jpg", false)]
    [InlineData("https://lain.bgm.tv/a b.jpg", false)]
    [InlineData("https://lain.bgm.tv\\@evil.test/a.jpg", false)]
    [InlineData("https://evil.example.test/a.jpg", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ValidatesAllowedHttpsAvatarUrls(string? value, bool expected)
    {
        Assert.Equal(expected, BangumiAvatarPolicy.IsAllowedAvatarUrl(value));
    }

    [Fact]
    public void CanonicalizesSchemeHostAndDefaultPort()
    {
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/s/1.jpg?r=1",
            BangumiAvatarPolicy.Normalize(" https://LAIN.BGM.TV:443/pic/user/s/1.jpg?r=1 "));
        Assert.Equal(
            "https://lain.bgm.tv/pic/user/s/1.jpg?r=1",
            BangumiAvatarPolicy.SelectAvatarUrl(
                null,
                "https://LAIN.BGM.TV:443/pic/user/s/1.jpg?r=1",
                "https://lain.bgm.tv/pic/user/l/1.jpg"));
    }

    [Fact]
    public void RejectsControlCharactersAndOversizedUrls()
    {
        var withControl = "https://lain.bgm.tv/pic/user/s/1.jpg\n";
        Assert.False(BangumiAvatarPolicy.IsAllowedAvatarUrl(withControl));
        var oversized = "https://lain.bgm.tv/" + new string('a', BangumiAvatarPolicy.MaxUrlChars);
        Assert.False(BangumiAvatarPolicy.IsAllowedAvatarUrl(oversized));
    }
}
