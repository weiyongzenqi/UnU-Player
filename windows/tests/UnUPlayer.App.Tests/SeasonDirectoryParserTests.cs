using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SeasonDirectoryParserTests
{
    [Fact]
    public void RecognizesSeasonDirectoryVariantsCaseInsensitively()
    {
        foreach (var name in new[]
        {
            "Season 1",
            "season 01",
            "某番-Season_03-[1080p]",
            "S01",
            "s 2",
            "第1季",
            "第 01 季",
            "[BDRip] 某番 第02季 完结",
            "合集_第三季_CHS",
            "2025年第2季度新番",
        })
        {
            Assert.True(SeasonDirectoryParser.IsSeasonDirectory(name), name);
        }

        foreach (var name in new[]
        {
            "Specials",
            "Movie",
            "Season",
            "Offseason2",
            "S01E02",
            "Class05",
            "Pass01",
            "Videos2024",
            "S01 第2季",
        })
        {
            Assert.False(SeasonDirectoryParser.IsSeasonDirectory(name), name);
        }
    }

    [Fact]
    public void ExtractsSeasonNumbersAndRejectsConflicts()
    {
        Assert.Equal(1, SeasonDirectoryParser.ExtractSeasonNumber("Season 1"));
        Assert.Equal(1, SeasonDirectoryParser.ExtractSeasonNumber("Season 01"));
        Assert.Equal(2, SeasonDirectoryParser.ExtractSeasonNumber("S02"));
        Assert.Equal(3, SeasonDirectoryParser.ExtractSeasonNumber("第3季"));
        Assert.Equal(4, SeasonDirectoryParser.ExtractSeasonNumber("第 4 季"));
        Assert.Equal(12, SeasonDirectoryParser.ExtractSeasonNumber("[BD] 第十二季 完结"));
        Assert.Equal(2, SeasonDirectoryParser.ExtractSeasonNumber("某番 第2季度"));
        Assert.Null(SeasonDirectoryParser.ExtractSeasonNumber("Season"));
        Assert.Null(SeasonDirectoryParser.ExtractSeasonNumber("Class05"));
        Assert.Null(SeasonDirectoryParser.ExtractSeasonNumber("S01 第2季"));
        Assert.Null(SeasonDirectoryParser.ExtractSeasonNumber(null));
        Assert.Null(SeasonDirectoryParser.ExtractSeasonNumber(""));
    }

    [Fact]
    public void CalendarQuarterDoesNotInheritSeasonNumberWhileNormalSeasonDoes()
    {
        var calendar = SeasonDirectoryParser.Parse("2025年第2季度新番");
        Assert.NotNull(calendar);
        Assert.Equal(2, calendar!.SeasonNumber);
        Assert.Null(calendar.InheritedSeasonNumber);
        Assert.Equal(string.Empty, calendar.TitleHint);
        Assert.Null(SeasonDirectoryParser.SeasonNumberHint("2025年第2季度新番"));

        var season = SeasonDirectoryParser.Parse("[BDRip] 某番 第02季 完结");
        Assert.NotNull(season);
        Assert.Equal(2, season!.SeasonNumber);
        Assert.Equal(2, season.InheritedSeasonNumber);
        Assert.Equal("某番", season.TitleHint);
        Assert.Equal(2, SeasonDirectoryParser.SeasonNumberHint("[BDRip] 某番 第02季 完结"));
    }

    [Fact]
    public void NumericSortPrefixSeasonDirectoriesRemainSeasonsOfParentShow()
    {
        var numericPrefix = SeasonDirectoryParser.Parse("1.第一季");
        Assert.NotNull(numericPrefix);
        Assert.Equal(1, numericPrefix!.SeasonNumber);
        Assert.Equal(1, numericPrefix.InheritedSeasonNumber);
        Assert.Equal("1", numericPrefix.TitleHint);
        Assert.Equal(2, SeasonDirectoryParser.Parse("10.第二季")?.SeasonNumber);
        Assert.Equal("一", SeasonDirectoryParser.Parse("一.第一季")?.TitleHint);

        var parentTitle = SeasonDirectoryParser.NormalizeTitleHint("B The Beginning");
        Assert.Equal("bthebeginning", parentTitle);
        Assert.True(SeasonDirectoryParser.IsLikelySeasonOfShow(parentTitle, numericPrefix));
        Assert.True(SeasonDirectoryParser.IsLikelySeasonOfShow(
            parentTitle,
            SeasonDirectoryParser.Parse("10.第二季")));
        Assert.False(SeasonDirectoryParser.IsLikelySeasonOfShow(
            parentTitle,
            SeasonDirectoryParser.Parse("Another Show 第2季")));
        Assert.True(SeasonDirectoryParser.IsLikelySeasonOfShow(
            parentTitle,
            SeasonDirectoryParser.Parse("B The Beginning 第2季")));
        Assert.False(SeasonDirectoryParser.IsLikelySeasonOfShow(
            parentTitle,
            SeasonDirectoryParser.Parse("2025年第2季度新番")));
        Assert.False(SeasonDirectoryParser.IsLikelySeasonOfShow(parentTitle, null));
    }

    [Fact]
    public void ParsesChineseNumeralsEdgeCases()
    {
        Assert.Equal(10, SeasonDirectoryParser.ExtractSeasonNumber("第十季"));
        Assert.Equal(20, SeasonDirectoryParser.ExtractSeasonNumber("第二十季"));
        Assert.Equal(21, SeasonDirectoryParser.ExtractSeasonNumber("第二十一季"));
        Assert.Equal(105, SeasonDirectoryParser.ExtractSeasonNumber("第一百零五季"));
        Assert.Equal(2, SeasonDirectoryParser.ExtractSeasonNumber("第〇二季"));
        Assert.Null(SeasonDirectoryParser.Parse("第甲乙季"));
    }
}
