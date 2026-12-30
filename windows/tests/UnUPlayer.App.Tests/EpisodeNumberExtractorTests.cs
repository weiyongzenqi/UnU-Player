using UnUPlayer.App.Media;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class EpisodeNumberExtractorTests
{
    [Theory]
    [InlineData("Title - 03 [1080p]", 3)]
    [InlineData("Title - 03.mkv", 3)]
    [InlineData("[Group] Foo Bar - 12 [1080p][x264]", 12)]
    [InlineData("Foo - 1080p - 05.mkv", 5)]
    [InlineData("Foo - 720p.mkv", null)]
    [InlineData("Title - 07 - 预告.mkv", 7)]
    [InlineData("Title_09_.mkv", 9)]
    [InlineData("Title - 04", 4)]
    [InlineData("Title - 06（修正）.mkv", 6)]
    [InlineData("S01E12.mkv", 12)]
    [InlineData("某番 第3话.mkv", 3)]
    [InlineData("某番 第 08 話.mkv", 8)]
    [InlineData("Foo EP05.mkv", 5)]
    [InlineData("Foo E 02.mkv", 2)]
    [InlineData("Steins;Gate 0.mkv", null)]
    [InlineData("[Group] Title [03].mkv", 3)]
    [InlineData("readme.txt", null)]
    [InlineData("", null)]
    public void ExtractEpisodeMatchesAndroidRules(string name, int? expected)
    {
        Assert.Equal(expected, EpisodeNumberExtractor.ExtractEpisode(name));
    }

    [Fact]
    public void ExtractSeasonAndFormatSxxExxPreserveRawDigits()
    {
        Assert.Equal(1, EpisodeNumberExtractor.ExtractSeason("S01E12.mkv"));
        Assert.Null(EpisodeNumberExtractor.ExtractSeason("某番 第3话.mkv"));
        Assert.Equal("S01E12", EpisodeNumberExtractor.FormatSxxExx("Show S01E12.mkv"));
        Assert.Equal("S1E2", EpisodeNumberExtractor.FormatSxxExx("Show S1E2.mkv"));
        Assert.Null(EpisodeNumberExtractor.FormatSxxExx("Show 03.mkv"));
        Assert.Null(EpisodeNumberExtractor.ExtractSeason(null));
        Assert.Null(EpisodeNumberExtractor.FormatSxxExx(null));
    }
}
