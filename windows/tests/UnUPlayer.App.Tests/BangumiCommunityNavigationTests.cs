using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class BangumiCommunityNavigationTests
{
    [Fact]
    public void HostPageNameMapsBothHosts()
    {
        Assert.Equal("library", BangumiCommunityNavigation.HostPageName(BangumiCommunityHost.Library));
        Assert.Equal("schedule", BangumiCommunityNavigation.HostPageName(BangumiCommunityHost.Schedule));
    }

    [Fact]
    public void BothHostsOfferAllCommunityTabs()
    {
        foreach (var host in Enum.GetValues<BangumiCommunityHost>())
        foreach (var tab in Enum.GetValues<BangumiCommunityTab>())
            Assert.True(BangumiCommunityNavigation.IsTabAvailable(host, tab));
    }

    [Fact]
    public void OnlineEpisodesUseStableIdsEvenWhenSeveralHaveTheSameNumber()
    {
        var part = new BangumiScrapeEpisode(42, 2.5, null, " 番外 ", null, null);
        var choices = CommunityEpisodeChoice.ForSchedule([
            part, part, part with { EpisodeId = 0 },
            new BangumiScrapeEpisode(21, 2, 2, "下", null, null),
            new BangumiScrapeEpisode(20, 2, 2, "上", null, null),
        ]);
        Assert.Equal([20L, 21L, 42L], choices.Select(item => item.Mapping.Episode!.EpisodeId));
        Assert.All(choices, item => Assert.True(item.Mapping.IsMapped));
        Assert.Equal($"第 {2.5:00.##} 集 · 番外", choices[2].Label);
        Assert.Empty(CommunityEpisodeChoice.ForSchedule([]));

        var unnamed = new BangumiScrapeEpisode(50, 3, 3, null, null, null);
        var duplicate = CommunityEpisodeChoice.ForSchedule([unnamed, unnamed with { EpisodeId = 51 }]);
        Assert.Equal(["第 03 集 · ID 50", "第 03 集 · ID 51"], duplicate.Select(item => item.Label));
    }

    [Fact]
    public void LibraryChoicesStillUseTheSeasonOffsetAndReportConflicts()
    {
        var local = new LibraryEpisodeRecord("ep", "season", 2, 13, "13.mkv", "13.mkv",
            null, null, 10, "重逢", null, null, null, null, 24);
        var first = new BangumiScrapeEpisode(10, 1, 1, "第一集", null, null);
        var choice = Assert.Single(CommunityEpisodeChoice.ForLibrary([local], [first], -12));
        Assert.Equal("第 13 集 · 重逢", choice.Label);
        Assert.Equal(first, choice.Mapping.Episode);
        var conflict = Assert.Single(CommunityEpisodeChoice.ForLibrary([local], [first, first with { EpisodeId = 11 }], -12));
        Assert.Equal(BangumiEpisodeMapStatus.Conflict, conflict.Mapping.Status);
        Assert.EndsWith("（匹配到多集）", conflict.Label);
    }

    [Fact]
    public void ResolveInitialTabFallsBackToCommentsOnlyForUnavailableTab()
    {
        Assert.Equal(BangumiCommunityTab.Comments,
            BangumiCommunityNavigation.ResolveInitialTab(BangumiCommunityHost.Schedule, (BangumiCommunityTab)42));
        Assert.Equal(
            BangumiCommunityTab.Episodes,
            BangumiCommunityNavigation.ResolveInitialTab(BangumiCommunityHost.Schedule, BangumiCommunityTab.Episodes));
        Assert.Equal(
            BangumiCommunityTab.Topics,
            BangumiCommunityNavigation.ResolveInitialTab(BangumiCommunityHost.Schedule, BangumiCommunityTab.Topics));
        Assert.Equal(
            BangumiCommunityTab.Reviews,
            BangumiCommunityNavigation.ResolveInitialTab(BangumiCommunityHost.Library, BangumiCommunityTab.Reviews));
        Assert.Equal(
            BangumiCommunityTab.Episodes,
            BangumiCommunityNavigation.ResolveInitialTab(BangumiCommunityHost.Library, BangumiCommunityTab.Episodes));
    }

    [Fact]
    public void ResolveBackgroundControlActionTracksControlsWhenOverlayOpen()
    {
        Assert.Equal(
            BackgroundControlAction.SetDesiredState,
            BangumiCommunityNavigation.ResolveBackgroundControlAction(overlayOpen: false, desiredEnabled: true));
        Assert.Equal(
            BackgroundControlAction.SetDesiredState,
            BangumiCommunityNavigation.ResolveBackgroundControlAction(overlayOpen: false, desiredEnabled: false));
        Assert.Equal(
            BackgroundControlAction.SuppressAndTrack,
            BangumiCommunityNavigation.ResolveBackgroundControlAction(overlayOpen: true, desiredEnabled: true));
        Assert.Equal(
            BackgroundControlAction.SuppressAndUntrack,
            BangumiCommunityNavigation.ResolveBackgroundControlAction(overlayOpen: true, desiredEnabled: false));
    }

    [Fact]
    public void BuildTitleFormatsLabelsAndTrimsShowTitle()
    {
        Assert.Equal("Bangumi 吐槽箱", BangumiCommunityNavigation.BuildTitle(BangumiCommunityTab.Comments, null));
        Assert.Equal("Bangumi 吐槽箱", BangumiCommunityNavigation.BuildTitle(BangumiCommunityTab.Comments, "   "));
        Assert.Equal(
            "Bangumi 讨论版 · 示例番",
            BangumiCommunityNavigation.BuildTitle(BangumiCommunityTab.Topics, "  示例番  "));
        Assert.Equal(
            "Bangumi 长评 · 示例番",
            BangumiCommunityNavigation.BuildTitle(BangumiCommunityTab.Reviews, "示例番"));
        Assert.Equal(
            "Bangumi 单集吐槽 · 示例番",
            BangumiCommunityNavigation.BuildTitle(BangumiCommunityTab.Episodes, "示例番"));
    }
}
