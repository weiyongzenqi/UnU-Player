using System.Text.Json.Nodes;
using UnUPlayer.App.AniRss;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class AniRssWizardStateTests
{
    [Fact]
    public void BuildsRequestWithOrderedStandbyFiltersAdvancedAndPreviewStaleness()
    {
        var combo = new AniRssFilterCombination([new AniRssFilterOption("简体", "CHS|GB")]);
        var primary = Group("主组", "https://rss.example/main.xml");
        var second = Group("备二", "https://rss.example/second.xml", [combo]);
        var third = Group("备三", "https://rss.example/third.xml");
        var candidate = Candidate("测试番剧", 42, 100, verified: true);
        var state = new AniRssWizardState();
        state.Reset(42, "测试番剧");
        state.ApplySearchResults([candidate]);
        state.SelectCandidate(candidate);
        state.ApplyGroups([primary, second, third]);

        Assert.Same(primary, state.PrimaryGroup);
        Assert.True(state.SetStandby(second, true));
        Assert.True(state.SetStandby(third, true));
        Assert.True(state.MoveStandby(third.Rss, -1));
        Assert.Equal(new[] { third.Rss, second.Rss }, state.StandbyGroups.Select(group => group.Rss));
        Assert.True(state.SelectFilter(second, combo));
        Assert.False(state.SelectFilter(primary, combo));
        state.CustomPathEnabled = true;
        state.CustomPath = " /downloads/{title} ";
        state.OffsetEnabled = true;
        state.OffsetText = "-12";
        state.PriorityEnabled = true;
        state.PriorityText = "简日, 1080P\n简日";

        Assert.True(state.TryBuildRequest(out var request, out var error));
        Assert.Null(error);
        Assert.NotNull(request);
        Assert.Equal(42, request!.SubjectId);
        Assert.Equal("测试番剧", request.Title);
        Assert.Same(primary, request.PrimaryGroup);
        Assert.Equal(new[] { third.Rss, second.Rss }, request.StandbyGroups.Select(group => group.Rss));
        Assert.Equal("/downloads/{title}", request.CustomDownloadPath);
        Assert.Equal(-12, request.EpisodeOffset);
        Assert.Equal(new[] { "简日", "1080P" }, request.CustomPriorityKeywords);
        Assert.Single(request.FilterCombinationsByRss);
        Assert.Same(combo, request.FilterCombinationsByRss[second.Rss]);

        var prepared = new AniRssPreparedSubscription(42, "测试番剧", new JsonObject());
        state.ApplyPreview(request, prepared, new AniRssPreview("/downloads", [], []));
        Assert.True(state.IsPreviewCurrent(request));
        Assert.False(state.SetStandby(second, true));
        Assert.True(state.IsPreviewCurrent(request));

        state.OffsetText = "+3";
        Assert.True(state.TryBuildRequest(out var changed, out _));
        Assert.False(state.IsPreviewCurrent(changed));
        Assert.False(AniRssWizardState.RequestsEqual(request, changed));
        Assert.True(state.TryBuildRequest(out var rebuilt, out _));
        Assert.True(AniRssWizardState.RequestsEqual(changed, rebuilt));
        state.SelectFilter(second, null);
        Assert.True(state.TryBuildRequest(out var noFilter, out _));
        Assert.False(AniRssWizardState.RequestsEqual(changed, noFilter));
    }

    [Fact]
    public void RejectsInvalidAdvancedInputsWithoutThrowing()
    {
        var primary = Group("主组", "https://rss.example/main.xml");
        var state = ReadyState(primary);

        state.CustomPathEnabled = true;
        state.CustomPath = "   ";
        Assert.False(state.TryBuildRequest(out var request, out var error));
        Assert.Null(request);
        Assert.Contains("自定义下载路径", error ?? string.Empty);

        state.CustomPath = "/downloads/\n{title}";
        Assert.False(state.TryBuildRequest(out _, out error));
        Assert.Contains("控制字符", error ?? string.Empty);

        state.CustomPath = "/" + new string('a', AniRssWizardState.MaxCustomPathChars);
        Assert.False(state.TryBuildRequest(out _, out error));
        Assert.Contains("不能超过", error ?? string.Empty);

        state.CustomPathEnabled = false;
        state.OffsetEnabled = true;
        foreach (var invalid in new[] { "", "abc", "1.5", "100001", "-100001" })
        {
            state.OffsetText = invalid;
            Assert.False(state.TryBuildRequest(out _, out error), invalid);
            Assert.Contains("剧集偏移", error ?? string.Empty);
        }
        state.OffsetText = "100000";
        Assert.True(state.TryBuildRequest(out var maxOffset, out _));
        Assert.Equal(100000, maxOffset!.EpisodeOffset);

        state.OffsetEnabled = false;
        state.PriorityEnabled = true;
        state.PriorityText = "ok," + new string('a', AniRssWizardState.MaxPriorityKeywordChars + 1);
        Assert.False(state.TryBuildRequest(out _, out error));
        Assert.Contains("单个优先关键词", error ?? string.Empty);

        state.PriorityText = string.Join(",", Enumerable.Range(0, AniRssWizardState.MaxPriorityKeywords + 1).Select(i => $"k{i}"));
        Assert.False(state.TryBuildRequest(out _, out error));
        Assert.Contains("优先关键词不能超过", error ?? string.Empty);

        state.PriorityText = " , \n ";
        Assert.True(state.TryBuildRequest(out var emptyPriority, out _));
        Assert.Null(emptyPriority!.CustomPriorityKeywords);
    }

    [Fact]
    public void ParsesPriorityKeywordsAndRejectsControlCharacters()
    {
        Assert.True(AniRssWizardState.TryParsePriorityKeywords(
            " 简日，1080P\r\n简日, HEVC ",
            out var keywords,
            out var error));
        Assert.Null(error);
        Assert.Equal(new[] { "简日", "1080P", "HEVC" }, keywords);

        Assert.False(AniRssWizardState.TryParsePriorityKeywords("a\0b", out _, out error));
        Assert.Contains("控制字符", error ?? string.Empty);

        Assert.True(AniRssWizardState.TryParsePriorityKeywords(" , \n ", out var empty, out _));
        Assert.Empty(empty);
    }

    [Fact]
    public void UnverifiedIdentityRequiresConfirmationAndFiltersOnlySelectedGroups()
    {
        var unverified = new AniRssGroup(
            "待确认组",
            "https://rss.example/unverified.xml",
            null,
            null,
            [],
            [],
            [],
            false);
        var other = Group("另一组", "https://rss.example/other.xml", [new AniRssFilterCombination([])]);
        var candidate = Candidate("待确认番剧", 42, 101, verified: false);
        var state = new AniRssWizardState();
        state.Reset(42, "待确认番剧");
        state.ApplySearchResults([candidate]);
        state.SelectCandidate(candidate);
        state.ApplyGroups([unverified, other]);

        Assert.False(state.TryBuildRequest(out _, out var error));
        Assert.Contains("身份", error ?? string.Empty);
        Assert.True(state.SelectFilter(unverified, null));

        state.UnverifiedConfirmed = true;
        Assert.True(state.TryBuildRequest(out var request, out _));
        Assert.True(request!.UnverifiedIdentityConfirmed);

        state.UnverifiedConfirmed = false;
        state.SelectPrimary(other);
        Assert.Equal(other.Rss, state.PrimaryGroup!.Rss);
        Assert.Empty(state.StandbyGroups);
        Assert.False(state.SetStandby(other, true));
        Assert.True(state.SetStandby(unverified, true));
        Assert.False(state.TryBuildRequest(out _, out error));
        Assert.Contains("Bangumi 身份", error ?? string.Empty);
        state.UnverifiedConfirmed = true;
        Assert.True(state.TryBuildRequest(out var switched, out _));
        Assert.Same(other, switched!.PrimaryGroup);
        Assert.Equal(new[] { unverified.Rss }, switched.StandbyGroups.Select(group => group.Rss));
    }

    [Fact]
    public void ReorderingStandbyKeepsPreviewVisibleButStaleAndPrimaryChangeKeepsFilter()
    {
        var combo = new AniRssFilterCombination([new AniRssFilterOption("简体", "CHS|GB")]);
        var primary = Group("主组", "https://rss.example/main.xml");
        var second = Group("备二", "https://rss.example/second.xml", [combo]);
        var third = Group("备三", "https://rss.example/third.xml");
        var state = ReadyState(primary);
        state.ApplyGroups([primary, second, third]);
        Assert.True(state.SetStandby(second, true));
        Assert.True(state.SetStandby(third, true));
        Assert.True(state.SelectFilter(second, combo));
        Assert.True(state.TryBuildRequest(out var request, out _));
        state.ApplyPreview(
            request!,
            new AniRssPreparedSubscription(42, "测试番剧", new JsonObject()),
            new AniRssPreview("/downloads", [], []));
        Assert.True(state.IsPreviewCurrent(request));

        Assert.True(state.MoveStandby(third.Rss, -1));
        Assert.True(state.HasPreview);
        Assert.True(state.TryBuildRequest(out var reordered, out _));
        Assert.False(state.IsPreviewCurrent(reordered));

        state.SelectPrimary(second);
        Assert.True(state.TryBuildRequest(out var switched, out _));
        Assert.Same(second, switched!.PrimaryGroup);
        Assert.Equal(combo, switched.FilterCombinationsByRss[second.Rss]);
        Assert.False(state.IsPreviewCurrent(switched));
    }

    [Fact]
    public void SearchChangesAndResetClearSelectionsAndPreview()
    {
        var primary = Group("主组", "https://rss.example/main.xml");
        var state = ReadyState(primary);
        state.CustomPathEnabled = true;
        state.CustomPath = "/downloads/x";
        state.AdvancedExpanded = true;
        Assert.True(state.TryBuildRequest(out var request, out _));
        state.ApplyPreview(request!, new AniRssPreparedSubscription(42, "测试番剧", new JsonObject()), new AniRssPreview("", [], []));
        Assert.True(state.HasPreview);

        state.Query = "其他搜索词";
        state.ApplySearchResults([]);
        Assert.Empty(state.Candidates);
        Assert.Null(state.SelectedCandidate);
        Assert.Null(state.PrimaryGroup);
        Assert.False(state.HasPreview);

        state.Reset(99, " 新番剧 ");
        Assert.Equal(99, state.SubjectId);
        Assert.Equal("新番剧", state.Title);
        Assert.Equal("新番剧", state.Query);
        Assert.False(state.CustomPathEnabled);
        Assert.Equal(string.Empty, state.CustomPath);
        Assert.False(state.AdvancedExpanded);
        Assert.Equal("0", state.OffsetText);
        Assert.False(state.HasPreview);
        Assert.False(state.TryBuildRequest(out var empty, out var error));
        Assert.Null(empty);
        Assert.Contains("主字幕组", error ?? string.Empty);
    }

    private static AniRssWizardState ReadyState(AniRssGroup primary)
    {
        var candidate = Candidate("测试番剧", 42, 100, verified: true);
        var state = new AniRssWizardState();
        state.Reset(42, "测试番剧");
        state.ApplySearchResults([candidate]);
        state.SelectCandidate(candidate);
        state.ApplyGroups([primary]);
        return state;
    }

    private static AniRssMikanCandidate Candidate(string title, long subjectId, long mikanId, bool verified) =>
        new(
            title,
            $"https://mikanani.me/Home/Bangumi/{mikanId}",
            verified ? $"https://bgm.tv/subject/{subjectId}" : null,
            verified ? subjectId : null,
            mikanId,
            "星期日",
            null,
            8.5,
            false,
            verified);

    private static AniRssGroup Group(
        string label,
        string rss,
        IReadOnlyList<AniRssFilterCombination>? combinations = null) =>
        new(
            label,
            rss,
            "https://bgm.tv/subject/42",
            null,
            [],
            combinations ?? [],
            [],
            true);
}
