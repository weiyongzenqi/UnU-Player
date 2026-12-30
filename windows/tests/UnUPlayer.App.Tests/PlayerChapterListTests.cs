using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlayerChapterListTests
{
    [Fact]
    public void ParsesChapterNodesWithMixedTimesAndSkipsInvalidEntries()
    {
        var node = new List<object?>
        {
            new Dictionary<string, object?> { ["title"] = " Intro ", ["time"] = 0L },
            new Dictionary<string, object?> { ["title"] = "Part A", ["time"] = 125.5d },
            new Dictionary<string, object?> { ["title"] = 42L, ["time"] = "bad" },
            new Dictionary<string, object?> { ["title"] = "Negative", ["time"] = -1.0d },
            "not-a-map",
            new Dictionary<string, object?> { ["title"] = "Part B", ["time"] = 3661 },
        };

        var chapters = PlayerChapterListParser.Parse(node);

        Assert.Equal(3, chapters.Count);
        Assert.Equal(new PlayerChapterInfo(0, "Intro", 0), chapters[0]);
        Assert.Equal("章节 1 · 00:00:00 · Intro", chapters[0].DisplayLabel);
        Assert.Equal(new PlayerChapterInfo(1, "Part A", 125.5), chapters[1]);
        Assert.Equal("章节 2 · 00:02:05 · Part A", chapters[1].DisplayLabel);
        Assert.Equal(new PlayerChapterInfo(5, "Part B", 3661), chapters[2]);
        Assert.Equal("章节 6 · 01:01:01 · Part B", chapters[2].DisplayLabel);
    }

    [Fact]
    public void HandlesMalformedNodesAndSanitizesTitles()
    {
        Assert.Empty(PlayerChapterListParser.Parse(null));
        Assert.Empty(PlayerChapterListParser.Parse("bad"));
        Assert.Empty(PlayerChapterListParser.Parse(new Dictionary<string, object?>()));

        var longTitle = new string('a', 118) + "\U0001F600" + "tail";
        var node = new List<object?>
        {
            null,
            new Dictionary<string, object?> { ["title"] = "Line1\nLine2\t", ["time"] = double.NaN },
            new Dictionary<string, object?> { ["title"] = "Line1\nLine2\t", ["time"] = 1.0d },
            new Dictionary<string, object?> { ["title"] = longTitle, ["time"] = 2.0d },
            new Dictionary<string, object?> { ["time"] = 3.0d },
        };

        var chapters = PlayerChapterListParser.Parse(node);
        Assert.Equal(3, chapters.Count);
        Assert.Equal("Line1Line2", chapters[0].Title);
        Assert.Equal(2, chapters[0].Index);
        Assert.Equal(120, chapters[1].Title.Length);
        Assert.False(chapters[1].Title.Contains('\uFFFD'));
        Assert.Equal(string.Empty, chapters[2].Title);
        Assert.Equal("章节 5 · 00:00:03", chapters[2].DisplayLabel);
    }

    [Fact]
    public void FindsCurrentChapterByPositionAndFormatsBoundaries()
    {
        var chapters = new List<PlayerChapterInfo>
        {
            new(0, "", 10),
            new(1, "", 70),
            new(2, "", 3600),
        };

        Assert.Equal(-1, PlayerChapterListParser.FindCurrentPosition([], 50));
        Assert.Equal(-1, PlayerChapterListParser.FindCurrentPosition(chapters, 9.99));
        Assert.Equal(0, PlayerChapterListParser.FindCurrentPosition(chapters, 10));
        Assert.Equal(0, PlayerChapterListParser.FindCurrentPosition(chapters, 69.99));
        Assert.Equal(1, PlayerChapterListParser.FindCurrentPosition(chapters, 70));
        Assert.Equal(2, PlayerChapterListParser.FindCurrentPosition(chapters, 4000));
        Assert.Equal(-1, PlayerChapterListParser.FindCurrentPosition(chapters, double.NaN));

        Assert.Equal("00:00:00", PlayerChapterListParser.FormatTime(0));
        Assert.Equal("00:00:59", PlayerChapterListParser.FormatTime(59.9));
        Assert.Equal("00:01:00", PlayerChapterListParser.FormatTime(60));
        Assert.Equal("01:01:01", PlayerChapterListParser.FormatTime(3661));
        Assert.Equal("00:00:00", PlayerChapterListParser.FormatTime(-5));
        Assert.Equal("00:00:00", PlayerChapterListParser.FormatTime(double.PositiveInfinity));
        Assert.Equal("00:00:00", PlayerChapterListParser.FormatTime(double.NegativeInfinity));
        Assert.Equal("596523:14:07", PlayerChapterListParser.FormatTime(double.MaxValue));
    }

    [Fact]
    public void TruncatesSurrogateBoundaryAndSkipsInfiniteTimes()
    {
        var splitTitle = new string('a', 119) + "\U0001F600" + "tail";
        var chapters = PlayerChapterListParser.Parse(new List<object?>
        {
            new Dictionary<string, object?> { ["title"] = splitTitle, ["time"] = 4.0f },
            new Dictionary<string, object?> { ["title"] = "Infinity", ["time"] = double.PositiveInfinity },
            new Dictionary<string, object?> { ["title"] = "NegativeInfinity", ["time"] = float.NegativeInfinity },
        });

        var chapter = Assert.Single(chapters);
        Assert.Equal(0, chapter.Index);
        Assert.Equal(119, chapter.Title.Length);
        Assert.Equal(new string('a', 119), chapter.Title);
        Assert.False(chapter.Title.Contains('\uFFFD'));
        Assert.Equal(4.0, chapter.StartSeconds);
    }
}
