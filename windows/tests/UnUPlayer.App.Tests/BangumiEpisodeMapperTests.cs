using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiEpisodeMapperTests
{
    [Fact]
    public void MapsLocalEpisodeNumberWithoutOffset()
    {
        var episodes = new[]
        {
            Episode(1001, 1),
            Episode(1002, 2.0),
        };
        var result = BangumiEpisodeMapper.Map(2, episodes);
        Assert.True(result.IsMapped);
        Assert.Equal(1002, result.Episode!.EpisodeId);
    }

    [Fact]
    public void NegativeOffsetTakesPrecedenceBeforeOriginalCoordinate()
    {
        var episodes = new[]
        {
            Episode(101, 1),
            Episode(112, 12),
        };
        var shifted = BangumiEpisodeMapper.Map(12, episodes, -11);
        Assert.Equal(BangumiEpisodeMapStatus.Mapped, shifted.Status);
        Assert.Equal(101, shifted.Episode!.EpisodeId);

        var fallback = BangumiEpisodeMapper.Map(12, [Episode(112, 12)], -11);
        Assert.Equal(BangumiEpisodeMapStatus.Mapped, fallback.Status);
        Assert.Equal(112, fallback.Episode!.EpisodeId);

        var outOfRangeShift = BangumiEpisodeMapper.Map(4, [Episode(104, 4)], -11);
        Assert.Equal(BangumiEpisodeMapStatus.Mapped, outOfRangeShift.Status);
        Assert.Equal(104, outOfRangeShift.Episode!.EpisodeId);
    }

    [Fact]
    public void PositiveOffsetIsIgnored()
    {
        var result = BangumiEpisodeMapper.Map(2, [Episode(103, 3)], 1);
        Assert.Equal(BangumiEpisodeMapStatus.NotFound, result.Status);
        Assert.Null(result.Episode);

        var originalCoordinate = BangumiEpisodeMapper.Map(2, [Episode(102, 2)], 1);
        Assert.Equal(BangumiEpisodeMapStatus.Mapped, originalCoordinate.Status);
        Assert.Equal(102, originalCoordinate.Episode!.EpisodeId);
    }

    [Fact]
    public void InvalidEpisodeNumbersAndDuplicateMatchesAreRejected()
    {
        var episodes = new[]
        {
            Episode(0, 1),
            Episode(1001, 1),
            Episode(1002, 1),
            Episode(1003, 1.5),
            Episode(1004, double.NaN),
            Episode(1005, -1),
            EpisodeWith(1006, 1, null),
            EpisodeWith(1007, 1, double.PositiveInfinity),
        };
        Assert.Equal(
            BangumiEpisodeMapStatus.InvalidLocalEpisode,
            BangumiEpisodeMapper.Map(0, episodes).Status);
        Assert.Equal(
            BangumiEpisodeMapStatus.InvalidLocalEpisode,
            BangumiEpisodeMapper.Map(-2, episodes).Status);
        Assert.Equal(BangumiEpisodeMapStatus.Conflict, BangumiEpisodeMapper.Map(1, episodes).Status);
        Assert.Equal(BangumiEpisodeMapStatus.NotFound, BangumiEpisodeMapper.Map(2, episodes).Status);
    }

    [Fact]
    public void UsesEpisodeNumberInsteadOfSort()
    {
        var episodes = new[]
        {
            EpisodeWith(9001, sort: 99, number: 2),
            EpisodeWith(9002, sort: 2, number: 99),
        };
        var result = BangumiEpisodeMapper.Map(2, episodes);
        Assert.Equal(BangumiEpisodeMapStatus.Mapped, result.Status);
        Assert.Equal(9001, result.Episode!.EpisodeId);
    }

    [Fact]
    public void NonFiniteAndMissingEpisodeNumbersAreIgnored()
    {
        var episodes = new[]
        {
            EpisodeWith(1, sort: 1, number: null),
            EpisodeWith(2, sort: 2, number: double.PositiveInfinity),
            EpisodeWith(3, sort: 3, number: double.NaN),
            EpisodeWith(4, sort: 4, number: 2.0),
        };
        Assert.Equal(BangumiEpisodeMapStatus.NotFound, BangumiEpisodeMapper.Map(1, episodes).Status);
        Assert.Equal(BangumiEpisodeMapStatus.NotFound, BangumiEpisodeMapper.Map(3, episodes).Status);
        Assert.Equal(BangumiEpisodeMapStatus.NotFound, BangumiEpisodeMapper.Map(4, episodes).Status);
        var mapped = BangumiEpisodeMapper.Map(2, episodes);
        Assert.Equal(BangumiEpisodeMapStatus.Mapped, mapped.Status);
        Assert.Equal(4, mapped.Episode!.EpisodeId);
    }

    [Fact]
    public void NegativeOffsetSupportsNearLongMaxAndDetectsConflicts()
    {
        const long localEpisode = long.MaxValue;
        const long offset = -2047;
        const long shiftedCoordinate = localEpisode + offset;
        var nearMax = BangumiEpisodeMapper.Map(
            localEpisode,
            [EpisodeWith(9001, sort: 1, number: shiftedCoordinate)],
            offset);
        Assert.Equal(BangumiEpisodeMapStatus.Mapped, nearMax.Status);
        Assert.Equal(9001, nearMax.Episode!.EpisodeId);

        var conflict = BangumiEpisodeMapper.Map(12, [Episode(1, 1), Episode(2, 1)], -11);
        Assert.Equal(BangumiEpisodeMapStatus.Conflict, conflict.Status);
        Assert.Null(conflict.Episode);
    }

    private static BangumiScrapeEpisode Episode(long id, double number) =>
        EpisodeWith(id, number, number);

    private static BangumiScrapeEpisode EpisodeWith(long id, double sort, double? number) =>
        new(id, sort, number, $"第 {number} 集", null, null);
}
