using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiEmojiCatalogTests
{
    [Theory]
    [InlineData("bgm24", "img/smiles/tv/01.gif")]
    [InlineData("bgm100", "img/smiles/tv/77.gif")]
    [InlineData("bgm104", "img/smiles/tv/81.gif")]
    [InlineData("bgm105", "img/smiles/tv/82.gif")]
    [InlineData("bgm125", "img/smiles/tv/102.gif")]
    [InlineData("bgm126", null)]
    [InlineData("bgm1", "img/smiles/bgm/01.png")]
    [InlineData("bgm10", "img/smiles/bgm/10.png")]
    [InlineData("bgm11", "img/smiles/bgm/11.gif")]
    [InlineData("bgm22", "img/smiles/bgm/22.png")]
    [InlineData("bgm23", "img/smiles/bgm/23.gif")]
    [InlineData("bgm200", "img/smiles/tv_vs/bgm_200.png")]
    [InlineData("bgm238", "img/smiles/tv_vs/bgm_238.png")]
    [InlineData("bgm239", null)]
    [InlineData("bgm500", "img/smiles/tv_500/bgm_500.gif")]
    [InlineData("bgm502", "img/smiles/tv_500/bgm_502.png")]
    [InlineData("bgm529", "img/smiles/tv_500/bgm_529.png")]
    [InlineData("bgm530", null)]
    [InlineData("bgm150", null)]
    [InlineData("bgm300", null)]
    [InlineData("bgm", null)]
    [InlineData("bgm24a", null)]
    [InlineData("bgm99999", null)]
    [InlineData("musume_1", "img/smiles/musume/musume_01.gif")]
    [InlineData("musume_7", "img/smiles/musume/musume_07.gif")]
    [InlineData("musume_118", "img/smiles/musume/musume_118.gif")]
    [InlineData("musume_119", null)]
    [InlineData("blake_03", "img/smiles/blake/blake_03.gif")]
    [InlineData("blake_118", "img/smiles/blake/blake_118.gif")]
    [InlineData("blake_", null)]
    [InlineData("blake_abc", null)]
    [InlineData("=A=", "img/smiles/1.gif")]
    [InlineData("T_T", "img/smiles/9.gif")]
    [InlineData("= ='", "img/smiles/12.gif")]
    [InlineData("LOL", "img/smiles/16.gif")]
    [InlineData("lol", null)]
    public void MapsEmojiCodesToOfficialPaths(string code, string? expected)
    {
        Assert.Equal(expected, BangumiEmojiCatalog.ImagePath(code));
    }

    [Fact]
    public void RejectsEmptyAndNonEmojiCodes()
    {
        Assert.Null(BangumiEmojiCatalog.ImagePath(null));
        Assert.Null(BangumiEmojiCatalog.ImagePath(string.Empty));
        Assert.Null(BangumiEmojiCatalog.ImagePath("unknown"));
    }
}
