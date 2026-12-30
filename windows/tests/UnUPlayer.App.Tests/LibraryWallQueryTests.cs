using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryWallQueryTests
{
    [Theory]
    [InlineData(null, true, "")]
    [InlineData(0, true, "")]
    [InlineData(1, false, "")]
    [InlineData(1, true, "第1季")]
    [InlineData(2, false, "第2季")]
    public void SeasonBadgeUsesNumberInsteadOfCount(int? number, bool first, string text) =>
        Assert.Equal(text, LibraryPosterCard.Badge(number, first));

    [Fact]
    public async Task ReleaseMonthDefaultsToNewestFirstAndKeepsUnknownLast()
    {
        var state = new LibraryWallState();
        var unknown = Summary("a", "A", null, 2030, 1);
        var spring = Summary("b", "B", null, 2026, 2) with { ReleaseMonth = LibraryWallQuery.Month("2026-04-12") };
        var summer = Summary("c", "C", null, null, 3) with { ReleaseMonth = LibraryWallQuery.Month("2026-07") };
        Assert.True(await state.CompleteAsync(state.BeginLoad(), [unknown, spring, summer], null));
        Assert.True(state.GroupByMonth);
        Assert.Equal(["C", "B", "A"], state.Items.Select(card => card.Title));
        Assert.Equal("2026-7月", new LibraryMonthGroup(202607, []).Label);
        Assert.Equal("日期未知", new LibraryMonthGroup(0, []).Label);
        foreach (var date in new[] { null, "", "2026", "2026-13", "2026-00", "0000-07", "2026-a1" })
            Assert.Equal(0, LibraryWallQuery.Month(date));
        Assert.True(await state.FilterAsync("", LibraryWallSort.Title));
        Assert.False(state.GroupByMonth);
        Assert.Equal(["A", "B", "C"], state.Items.Select(card => card.Title));
    }

    [Fact]
    public void FiltersByTitleOrOriginalTitleIgnoringCaseAndControlCharacters()
    {
        var frieren = Summary("a", "葬送的芙莉莲", "Sousou no Frieren", 2023, 100);
        var example = Summary("b", "Example Anime", null, 2025, 300);
        var mushoku = Summary("c", "无职转生", "Mushoku Tensei", 2024, 200);
        var all = new[] { frieren, example, mushoku };

        Assert.Equal(["a"], LibraryWallQuery.Apply(all, "frieren", LibraryWallSort.Title).Select(item => item.Id));
        Assert.Equal(["b"], LibraryWallQuery.Apply(all, "  EXAMPLE\t\n ", LibraryWallSort.Title).Select(item => item.Id));
        Assert.Equal(["c"], LibraryWallQuery.Apply(all, "无职", LibraryWallSort.Title).Select(item => item.Id));
        Assert.Empty(LibraryWallQuery.Apply(all, "不存在的番剧", LibraryWallSort.Title));
        Assert.Equal(3, LibraryWallQuery.Apply(all, null, LibraryWallSort.Title).Count);
        Assert.Equal(3, LibraryWallQuery.Apply(all, " \r\n ", LibraryWallSort.Title).Count);
        Assert.Equal(["a", "b", "c"], all.Select(item => item.Id));
        Assert.Empty(LibraryWallQuery.Apply(null, "x", LibraryWallSort.Title));
        Assert.Empty(LibraryWallQuery.Apply([], "x", LibraryWallSort.Title));
    }

    [Fact]
    public void SortsByTitleYearAndRecentWithStableTieBreakers()
    {
        var summaries = new[]
        {
            Summary("id-2", "Beta", null, 2024, 200),
            Summary("id-3", "alpha", null, null, 300),
            Summary("id-4", "Alpha", null, 2025, 100),
            Summary("id-1", "gamma", null, 2024, 200),
        };

        Assert.Equal(
            ["id-3", "id-4", "id-2", "id-1"],
            LibraryWallQuery.Apply(summaries, "", LibraryWallSort.Title).Select(item => item.Id));
        Assert.Equal(
            ["id-4", "id-2", "id-1", "id-3"],
            LibraryWallQuery.Apply(summaries, "", LibraryWallSort.YearDescending).Select(item => item.Id));
        Assert.Equal(
            ["id-3", "id-2", "id-1", "id-4"],
            LibraryWallQuery.Apply(summaries, "", LibraryWallSort.Recent).Select(item => item.Id));
        Assert.Equal(["id-2", "id-3", "id-4", "id-1"], summaries.Select(item => item.Id));
    }

    [Fact]
    public void PinyinSortOrdersChineseTitlesByPronunciation()
    {
        var all = new[]
        {
            Summary("z", "葬送的芙莉莲", null, 2023, 300),
            Summary("a", "阿凡达", null, 2024, 100),
            Summary("j", "进击的巨人", null, 2024, 200),
        };
        Assert.Equal(
            ["a", "j", "z"],
            LibraryWallQuery.Apply(all, "", LibraryWallSort.TitlePinyin).Select(item => item.Id));
    }

    [Fact]
    public void NormalizesQueryAndTruncatesAtSurrogateBoundary()
    {
        Assert.Equal(string.Empty, LibraryWallQuery.NormalizeQuery(null));
        Assert.Equal(string.Empty, LibraryWallQuery.NormalizeQuery(" \r\n\t"));
        Assert.Equal(string.Empty, LibraryWallQuery.NormalizeQuery("\u0001\u0002"));
        Assert.Equal("ab c", LibraryWallQuery.NormalizeQuery("  a\u0001b\n c  "));

        var exact = new string('a', 98) + "😀";
        Assert.Equal(exact, LibraryWallQuery.NormalizeQuery(exact));
        var over = new string('a', 99) + "😀";
        var truncated = LibraryWallQuery.NormalizeQuery(over);
        Assert.Equal(99, truncated.Length);
        Assert.Equal(new string('a', 99), truncated);
        Assert.Equal(new string('a', 100), LibraryWallQuery.NormalizeQuery(new string('a', 150)));
        Assert.Equal(
            new string('a', 99),
            LibraryWallQuery.NormalizeQuery(new string('a', 99) + " " + new string('b', 5)));
        Assert.Equal(string.Empty, LibraryWallQuery.NormalizeQuery("\uD83D"));
        Assert.Equal("abc", LibraryWallQuery.NormalizeQuery("abc\uD83D  "));
        Assert.Equal("abc", LibraryWallQuery.NormalizeQuery("\uD83Dabc"));
        Assert.Equal("abc", LibraryWallQuery.NormalizeQuery("abc\uDC00"));
        Assert.Equal("abc", LibraryWallQuery.NormalizeQuery("a\uD83Db\uDC00c"));
        Assert.Equal("😀a", LibraryWallQuery.NormalizeQuery("\uD83D\uDE00\uD83Da"));
        Assert.Equal(new string('a', 99), LibraryWallQuery.NormalizeQuery(new string('a', 99) + "\uDC00"));
        Assert.Equal(new string('a', 99), LibraryWallQuery.NormalizeQuery(new string('a', 99) + "\uD83D\uDC00"));
    }

    private static LibraryShowSummary Summary(
        string id,
        string title,
        string? originalTitle,
        int? year,
        long scannedAtMs) =>
        new(
            Id: id,
            LibraryId: "lib-1",
            SourceKind: "local",
            Title: title,
            OriginalTitle: originalTitle,
            Year: year,
            TmdbId: null,
            PosterPath: null,
            Genres: [],
            SeasonCount: 1,
            EpisodeCount: 12,
            ScannedAtMs: scannedAtMs,
            BangumiSubjectId: null,
            ScrapedAtMs: 0,
            MatchLocked: false);
}
