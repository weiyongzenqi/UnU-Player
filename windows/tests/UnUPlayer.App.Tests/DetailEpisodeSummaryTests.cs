using Microsoft.UI.Xaml;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class DetailEpisodeSummaryTests
{
    [Fact]
    public void EpisodeRowsKeepBroadcastOrderAndOmitMissingFields()
    {
        var rows = DetailEpisodeSummary.From([
            new(3, 2, null, "最后", null, null),
            new(2, 1, 7, "  第七话 ", " 2026-02-04 ", " 简介 "),
            new(1, 1, null, "  ", " ", null),
        ]);

        Assert.Equal(new[] { "01", "07", "02" }, rows.Select(row => row.Number));
        Assert.Equal("未命名", rows[0].Title);
        Assert.Equal(Visibility.Collapsed, rows[0].DateVisibility);
        Assert.Equal(Visibility.Collapsed, rows[0].PlotVisibility);
        Assert.Equal("第七话", rows[1].Title);
        Assert.Equal("2026-02-04", rows[1].AirDate);
        Assert.Equal("简介", rows[1].Plot);
        Assert.Equal(Visibility.Visible, rows[1].DateVisibility);
        Assert.Equal(Visibility.Visible, rows[1].PlotVisibility);
    }

    [Fact]
    public void FullEpisodePageRangeKeepsLastEpisode()
    {
        var rows = DetailEpisodeSummary.From(Enumerable.Range(1, 300)
            .Select(i => new BangumiScrapeEpisode(i, i, i, null, null, null)).ToList());
        Assert.Equal(300, rows.Count);
        Assert.Equal("300", rows[^1].Number);
        Assert.Empty(DetailEpisodeSummary.From([]));
    }
}
