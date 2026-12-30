using UnUPlayer.App.Danmaku;
using Xunit;

namespace UnUPlayer.App.Tests;

public class ManualMatchLabelsTests
{
    [Theory]
    [InlineData("11", "第11话 标题", "2026-12-10T00:00:00", "第11话 标题    ·    2026-12-10")]
    [InlineData("1", "第11集 标题", "", "第 1 话  第11集 标题")]
    [InlineData("3", "第 3 話", "2026-02-31", "第 3 話")]
    [InlineData("3", "", "", "第 3 话")]
    [InlineData("", "", "", "条目 12")]
    public void FormatsEpisode(string number, string title, string date, string expected) =>
        Assert.Equal(expected, ManualMatchLabels.Episode(number, title, date, 12));
}
