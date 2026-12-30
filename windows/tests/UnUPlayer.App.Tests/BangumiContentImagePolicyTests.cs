using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiContentImagePolicyTests
{
    [Fact]
    public void ClassifiesOfficialImagesAsAutoLoadAndExternalAsClickToLoad()
    {
        Assert.Equal(
            BangumiImageUrlPolicy.AutoLoad,
            BangumiContentImagePolicy.Classify("https://lain.bgm.tv/pic/photo/l/1.jpg"));
        Assert.Equal(
            BangumiImageUrlPolicy.AutoLoad,
            BangumiContentImagePolicy.Classify("https://LAIN.BGM.TV:443/pic/photo/l/1.jpg?r=1"));
        Assert.Equal(
            BangumiImageUrlPolicy.AutoLoad,
            BangumiContentImagePolicy.Classify("https://lain.bgm.tv/img/smiles/bgm/01.png"));
        Assert.Equal(
            BangumiImageUrlPolicy.ClickToLoad,
            BangumiContentImagePolicy.Classify("https://example.com/a.png"));
        Assert.Equal(
            BangumiImageUrlPolicy.ClickToLoad,
            BangumiContentImagePolicy.Classify("http://lain.bgm.tv/a.png"));
        Assert.Equal(
            BangumiImageUrlPolicy.ClickToLoad,
            BangumiContentImagePolicy.Classify("http://example.com/a.png"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///tmp/a.png")]
    [InlineData("https://user:pass@lain.bgm.tv/a.png")]
    [InlineData("https://@lain.bgm.tv/a.png")]
    [InlineData("https://lain.bgm.tv/a.png#fragment")]
    [InlineData("https://lain.bgm.tv:8443/a.png")]
    [InlineData("https://lain.bgm.tv/a b.png")]
    [InlineData("https://lain.bgm.tv\\@evil.test/a.png")]
    [InlineData("https://lain.bgm.tv/a.png\n")]
    [InlineData(null)]
    public void RejectsUnsafeUrls(string? value)
    {
        Assert.Equal(BangumiImageUrlPolicy.Reject, BangumiContentImagePolicy.Classify(value));
        Assert.Null(BangumiContentImagePolicy.Normalize(value));
    }

    [Fact]
    public void RejectsOversizedUrlsAndNormalizesHostAndDefaultPort()
    {
        Assert.Null(BangumiContentImagePolicy.Normalize(
            "https://lain.bgm.tv/" + new string('a', BangumiContentImagePolicy.MaxUrlChars)));
        Assert.Equal(
            "https://lain.bgm.tv/pic/a.png?x=1",
            BangumiContentImagePolicy.Normalize(" https://LAIN.BGM.TV:443/pic/a.png?x=1 "));
        Assert.Equal("lain.bgm.tv", BangumiContentImagePolicy.HostLabel("https://LAIN.BGM.TV:443/pic/a.png"));
        Assert.Equal("example.com", BangumiContentImagePolicy.HostLabel("https://example.com/a.png"));
        Assert.Equal("外链", BangumiContentImagePolicy.HostLabel("javascript:alert(1)"));
    }
}
